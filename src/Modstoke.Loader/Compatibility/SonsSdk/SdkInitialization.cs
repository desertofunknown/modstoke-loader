// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper
//
// Owned startup sequencing over the existing SDK services and public events.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using RedLoader;
using RedLoader.Utils;
using global::Sons.Loading;
using SonsSdk;
using SonsSdk.AssetImporting;
using SonsSdk.Building;
using SonsSdk.Networking;
using SonsSdk.Private;
using UnityEngine.SceneManagement;

namespace Modstoke.Loader
{
    internal sealed class SdkInitialization : ISdkInitializationDriver
    {
        internal static readonly SdkInitialization Instance = new();

        private bool _started;
        private bool _finished;
        private bool _eventSetupCompleted;
        private bool _dedicatedInitialization;
        private bool _completionStarted;
        private IDisposable _reveal;

        private SdkInitialization() { }

        public bool InitializationFailed { get; private set; }

        internal bool IsCompleted { get; private set; }
        internal event Action<Exception> Completed;

        public void InitTitleScene()
        {
            if (LoaderEnvironment.IsDedicatedServer || _started || IsCompleted)
                return;
            _started = true;
            // The starting screen goes up with the title, after the Endnight video, and comes down when this ends.
            GlobalOverlays.ToggleOverlay(true);
            // A world continued the moment the title shows loads while this still runs: the SUI prefabs, tooltips and
            // the mods' own setup then finish under its loading screen, not in the player's first seconds.
            _reveal = global::Modstoke.Sons.WorldReveal.HoldUntil("Shared SDK", () => IsCompleted);

            try
            {
                LegacyRedLoaderCompatibility.StartObservedCoroutine(
                    RunInitialization(InitializeClient()), ReportInitializationFailure);
            }
            catch (Exception error) { ReportInitializationFailure(error); }
        }

        public void InitDedicatedServer()
        {
            if (_started || IsCompleted)
                return;
            _started = true;
            _dedicatedInitialization = true;

            try
            {
                // Keep synchronous service setup inside the server bootstrap prefix.
                var services = InitializeServices();
                if (!services.IsCompleted)
                {
                    LegacyRedLoaderCompatibility.StartObservedCoroutine(
                        RunInitialization(WaitForServices(services)), ReportInitializationFailure);
                    return;
                }

                services.GetAwaiter().GetResult();
                if (!InitializationFailed)
                {
                    _finished = true;
                    TryCompleteInitialization();
                }
            }
            catch (Exception error)
            {
                ReportInitializationFailure(error);
                throw;
            }
        }

        public void CompleteEventSetup()
        {
            _eventSetupCompleted = true;
            TryCompleteInitialization();
        }

        private void TryCompleteInitialization()
        {
            if (IsCompleted || InitializationFailed || _completionStarted || !_eventSetupCompleted || !_finished)
                return;

            // Native server creation and the Unity driver's Start can arrive in
            // either order. Both shared services and event wiring must be ready.
            _completionStarted = true;
            try
            {
                if (_dedicatedInitialization)
                {
                    var subscribers = SdkEvents.OnSdkInitialized.BeginInvocation();
                    foreach (var subscriber in subscribers)
                    {
                        if (InitializationFailed || IsCompleted)
                            return;
                        SdkEvents.OnSdkInitialized.InvokeSubscriber(subscriber, callback => callback());
                    }

                    if (InitializationFailed || IsCompleted)
                        return;
                    SdkEvents.OnSdkLateInitialized.Invoke();
                }

                if (!InitializationFailed && !IsCompleted)
                    PublishCompletion(null);
            }
            catch (Exception error) { ReportInitializationFailure(error); }
        }

        private void PublishCompletion(Exception exception)
        {
            IsCompleted = true;
            _reveal?.Dispose();
            _reveal = null;
            var completed = Completed;
            Completed = null;

            // Claim compatibility delivery before callbacks, without using it as startup state.
            var subscribers = SdkEvents.OnSdkInitializationCompleted.BeginInvocation();
            if (completed != null)
            {
                foreach (Action<Exception> callback in completed.GetInvocationList())
                {
                    try { callback(exception); }
                    catch (Exception error) { ReportError("SDK completion observer failed", error); }
                }
            }

            foreach (var subscriber in subscribers)
                SdkEvents.OnSdkInitializationCompleted.InvokeSubscriber(subscriber, callback => callback(exception));
        }

        public void ReportInitializationFailure(Exception exception)
        {
            if (IsCompleted)
                return;

            exception ??= new InvalidOperationException("Shared SDK initialization failed without an exception.");
            InitializationFailed = true;
            PublishCompletion(exception);
            ReportError("Shared SDK initialization failed", exception);

            try
            {
                if (!LoaderEnvironment.IsDedicatedServer)
                    GlobalOverlays.ToggleOverlay(false);
            }
            catch { /* Preserve the startup failure if the overlay is only partially constructed. */ }
        }

        private IEnumerator RunInitialization(IEnumerator initialization)
        {
            // Own managed children so startup failures and disposal reach catalog handles.
            var routines = new Stack<IEnumerator>();
            routines.Push(initialization);
            try
            {
                while (routines.Count > 0)
                {
                    if (InitializationFailed)
                        yield break;

                    object current;
                    try
                    {
                        var routine = routines.Peek();
                        if (!routine.MoveNext())
                        {
                            routines.Pop();
                            (routine as IDisposable)?.Dispose();
                            continue;
                        }

                        current = routine.Current;
                        if (current is IEnumerator child)
                        {
                            routines.Push(child);
                            continue;
                        }
                    }
                    catch (Exception error)
                    {
                        ReportInitializationFailure(error);
                        yield break;
                    }

                    yield return current;
                }

                if (!InitializationFailed)
                {
                    _finished = true;
                    TryCompleteInitialization();
                }
            }
            finally
            {
                while (routines.Count > 0)
                {
                    var routine = routines.Pop();
                    try { (routine as IDisposable)?.Dispose(); }
                    catch (Exception error) { ReportInitializationFailure(error); }
                }

                if (!_finished && !IsCompleted)
                    ReportInitializationFailure(new OperationCanceledException("Shared SDK initialization stopped before completion."));
            }
        }

        private static IEnumerator InitializeClient()
        {
            yield return LoadBundles();
            var catalogs = LoadCatalogs();

            GameResources.Load();
            // SUI's prefabs come from the game's options scene, which normally loads within a frame or two, and start-up
            // keeps its order. When a world the player has already chosen is loading, Unity holds that scene back; the
            // save tools, world records and networking must not wait behind it, or the world arrives before them.
            var prefabs = new SideStep(InitializeUiPrefabs(), "SUI prefabs could not be prepared; screens built from them stay unavailable");
            yield return prefabs.Wait(UiPrefabHeadStart);

            yield return AddProgress(0.15f);
            yield return catalogs;
            yield return WaitForServices(InitializeServices());
            yield return AddProgress(0.15f);
            // Mods may build SUI screens as soon as the SDK reports ready. The prefab step ends by its own time limit.
            yield return prefabs.Wait(float.PositiveInfinity);
            RetryClientUi();

            var subscribers = SdkEvents.OnSdkInitialized.BeginInvocation();
            for (var i = 0; i < subscribers.Length; i++)
            {
                SdkEvents.OnSdkInitialized.InvokeSubscriber(subscribers[i], callback => callback());
                yield return AddProgress(0.4f / subscribers.Length);
            }

            SdkEvents.OnSdkLateInitialized.Invoke();
            GlobalOverlays.ToggleOverlay(false);
        }

        internal static IEnumerator InitializeUiPrefabs()
        {
            var sceneName = SonsSceneManager.OptionsMenuSceneName;
            var scene = SceneManager.GetSceneByName(sceneName);
            var ownsScene = !scene.IsValid() || !scene.isLoaded;
            using var extraction = ownsScene ? new UiPrefabScene() : null;
            if (ownsScene)
            {
                extraction.Load();
                var started = UnityEngine.Time.realtimeSinceStartup;
                var deadline = started + UiSceneWaitSeconds;
                var again = false;
                do
                {
                    yield return null;
                    // A world chosen from the title loads in Single mode once Unity lets the held-back load through,
                    // which unloads the options scene again; it is asked for once more as soon as that world is loaded,
                    // still behind the loading screen (InitTitleScene holds it there).
                    if (!again && !extraction.Loaded && (global::Modstoke.Sons.GameRuntime.IsWorldLoaded
                        || UnityEngine.Time.realtimeSinceStartup > started + UiSceneRetrySeconds))
                    {
                        again = true;
                        extraction.Load();
                    }
                }
                while (!extraction.Loaded && UnityEngine.Time.realtimeSinceStartup < deadline);
                if (!extraction.Loaded)
                    throw new TimeoutException("The options scene SUI copies its prefabs from did not load within "
                        + UiSceneWaitSeconds + " s.");
            }

            SUI.SUI.InitPrefabs();
        }

        private const float UiSceneWaitSeconds = 90f, UiSceneRetrySeconds = 30f, UiPrefabHeadStart = 2f;

        /// <summary>A start-up step run beside the others, whose failure is reported without stopping them.</summary>
        private sealed class SideStep
        {
            internal SideStep(IEnumerator step, string failure)
            {
                LegacyRedLoaderCompatibility.StartObservedCoroutine(Run(step, failure), error =>
                {
                    ReportError(failure, error);
                    Done = true;
                });
            }

            internal bool Done { get; private set; }

            internal IEnumerator Wait(float seconds)
            {
                var deadline = UnityEngine.Time.realtimeSinceStartup + seconds;
                while (!Done && UnityEngine.Time.realtimeSinceStartup < deadline)
                    yield return null;
            }

            private IEnumerator Run(IEnumerator step, string failure)
            {
                try
                {
                    while (true)
                    {
                        object current;
                        try
                        {
                            if (!step.MoveNext()) yield break;
                            current = step.Current;
                        }
                        catch (Exception error)
                        {
                            ReportError(failure, error);
                            yield break;
                        }
                        yield return current;
                    }
                }
                finally
                {
                    Done = true;
                }
            }
        }

        private static Task InitializeServices()
        {
            if (!LoaderEnvironment.IsDedicatedServer) SetUpClientUi();
            var stage = "mod save serializers";
            try
            {
                SonsSaveTools.Init();
                stage = "world records";
                global::Modstoke.Sons.WorldRecords.Initialize();
                stage = "game managers";
                global::SonsSdk.GameManagers.Init();
                stage = "network packets";
                global::SonsSdk.Networking.Packets.Init();
                stage = "entities";
                EntityManager.Init();
                stage = "asset importing";
                AssetImportingInitializer.Init();
                stage = "custom blueprints";
                return CustomBlueprintManager.Init();
            }
            catch (Exception error)
            {
                throw new InvalidOperationException("Shared SDK initialization failed at " + stage + ".", error);
            }
        }

        // Client UI is set up as far as the title screen allows. A dialog or tooltip prefab the game hasn't loaded yet
        // (its modal manager comes up with the title scene, not always before this runs) must not take the save,
        // network and world services after it down too; dialogs set themselves up again when first shown.
        internal static void SetUpClientUi()
            => _clientUiLeft = SetUp(new (string, Action)[]
            {
                ("client input", global::SonsSdk.GlobalInput.Init), ("modal dialogs", GenericModalDialog.Setup),
                ("tooltips", TooltipProvider.Setup), ("linked UI", SonsUiTools.Init)
            }, " could not be set up yet: ");

        // Steps that failed before SUI's prefabs were ready (each returns at once when already set up); tried once more.
        private static List<(string Stage, Action SetUp)> _clientUiLeft;

        private static void RetryClientUi()
        {
            var left = _clientUiLeft;
            _clientUiLeft = null;
            if (left == null || LoaderEnvironment.IsDedicatedServer) return;
            if (SetUp(left, " could not be set up: ") == null)
                RuntimeEntryPoint.LogSource?.LogInfo("Shared SDK " + string.Join(", ", left.Select(step => step.Stage))
                    + " set up once SUI's prefabs were ready.");
        }

        private static List<(string Stage, Action SetUp)> SetUp(IEnumerable<(string Stage, Action SetUp)> steps, string failed)
        {
            List<(string, Action)> left = null;
            foreach (var (stage, setUp) in steps)
            {
                try { setUp(); }
                catch (Exception error)
                {
                    (left ??= new List<(string, Action)>()).Add((stage, setUp));
                    RuntimeEntryPoint.LogSource?.LogWarning("Shared SDK " + stage + failed + error.Message);
                }
            }
            return left;
        }

        private static IEnumerator WaitForServices(Task services)
        {
            while (!services.IsCompleted)
                yield return null;

            try { services.GetAwaiter().GetResult(); }
            catch (Exception error)
            {
                throw new InvalidOperationException("Shared SDK custom blueprint initialization failed.", error);
            }
        }

        private static IEnumerator LoadBundles()
        {
            var bundles = SonsMod.RegisteredMods.SelectMany(mod => mod.AssetBundleAttrs).ToArray();
            for (var i = 0; i < bundles.Length; i++)
            {
                var bundle = bundles[i];
                try
                {
                    if (bundle.Mod.Registered)
                        bundle.LoadBundle();
                }
                catch (Exception error)
                {
                    ReportError("Couldn't initialize asset bundle " + bundle.AssetBundleName
                        + " for " + bundle.Mod.ModAssembly.FullName + ".", error);
                }

                yield return AddProgress(0.3f / bundles.Length);
            }
        }

        private static IEnumerator LoadCatalogs()
        {
            foreach (var mod in SonsMod.RegisteredMods.ToArray())
            {
                if (!mod.Registered)
                    continue;

                yield return mod.CatalogLoader != null
                    ? mod.CatalogLoader(mod)
                    : RedLoaderCatalogs.LoadCatalogs(mod);
            }
        }

        private static IEnumerator AddProgress(float amount)
        {
            GlobalOverlays.ProgressBar.AddProgress(amount);
            yield return null;
        }

        private static void ReportError(string message, Exception error)
        {
            try { RLog.Error(message + ": " + error); }
            catch { /* Diagnostic listeners cannot change startup or cleanup outcomes. */ }
        }
    }
}
