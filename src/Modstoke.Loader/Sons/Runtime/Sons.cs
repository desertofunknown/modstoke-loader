// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper
//
// SonsSdk remains an upstream compatibility reference, but this API is
// implemented by Modstoke Loader so it can evolve independently.

using System;
using System.IO;
using BepInEx;
using Modstoke.Loader;
using global::Sons.Gui;
using TheForest.Utils;
using UnityEngine;

namespace Modstoke.Sons
{
    public static class GameRuntime
    {
        public const string ApiVersion = "0.1";
        public const string StateServiceKey = "openacai.sons.state";
        public const string EnvironmentServiceKey = "openacai.sons.environment";

        private const string TitleSceneName = "SonsTitleScene";
        private const string LoadingSceneName = "SonsMainLoading";
        private const string GameSceneName = "SonsMain";
        private static readonly object SyncRoot = new object();
        private static GameState _state = GameState.CreateUnknown();
        private static EnvironmentSnapshot _environment = EnvironmentSnapshot.CreateUnknown();
        private static MenuContentSnapshot _content;
        private static long _contentExpiresAt;
        private static bool _initialized;
        private static bool _lastObservedWorldState;
        private static bool _hasObservedWorldState;
        private static bool _lastObservedPauseState;
        private static bool _lastObservedPauseKnown;
        private static bool _hasObservedPauseState;

        public static event Action<global::Modstoke.Sons.LifecycleEvent> Lifecycle;
        public static event Action<global::Modstoke.Sons.SceneEvent> SceneChanged;
        public static event Action<WorldEvent> WorldChanged;
        public static event Action<PauseMenuEvent> PauseMenuChanged;

        public static GameState State
        {
            get
            {
                lock (SyncRoot)
                {
                    return _state;
                }
            }
        }

        public static EnvironmentSnapshot Environment
        {
            get
            {
                lock (SyncRoot)
                {
                    return _environment;
                }
            }
        }

        public static bool IsTitleScene => string.Equals(State.SceneKind, SceneKind.Title, StringComparison.Ordinal);
        public static bool IsLoadingScene => string.Equals(State.SceneKind, SceneKind.Loading, StringComparison.Ordinal);
        public static bool IsGameScene => string.Equals(State.SceneKind, SceneKind.Game, StringComparison.Ordinal);
        public static bool IsInWorld => State.IsInWorld;

        /// <summary>
        /// True while a world is loaded: the game scene is current and not unloading, and no scene or save load is
        /// running. Unlike <see cref="IsInWorld"/>, which follows the player's view and is false while the inventory,
        /// a book or the pause menu is open, this stays true for the whole world. Keep per-world objects (bodies,
        /// models, attachments) alive while it holds and tear them down when it goes false.
        /// </summary>
        public static bool IsWorldLoaded
        {
            get
            {
                var state = State;
                if (!string.Equals(state.SceneKind, SceneKind.Game, StringComparison.Ordinal)
                    || IsUnloadPhase(state.ScenePhase))
                    return false;
                try
                {
                    return !global::Sons.Loading.LoadScene._isLoading && !SavesLoading();
                }
                catch (Exception)
                {
                    return false;
                }
            }
        }

        // Asked many times a frame, so the save manager is kept and tested by its native pointer: asking the game for it
        // and testing it with Unity's bool operator each time left two boxed answers on the game's heap.
        private static global::Sons.Save.SaveGameManager _saves;

        private static bool SavesLoading()
        {
            var saves = _saves;
            if (saves is null || saves.WasCollected || saves.m_CachedPtr == IntPtr.Zero)
                _saves = saves = global::Sons.Save.SaveGameManager.TryGetInstance(out var found) ? found : null;
            return saves is not null && saves.m_CachedPtr != IntPtr.Zero && saves._loadingInProgress;
        }

        /// <summary>
        /// True while the game loads scenes: from the title's continue until the world's scenes are in, and for the
        /// menus' own scene loads. Unity runs its loading queue in order, so an asset bundle unloaded now waits behind
        /// the world's scenes, which wait at 90% to be let in, and the scenes queued after it never start: the loading
        /// screen stays for good. Hold bundle unloads until this is false.
        /// </summary>
        public static bool IsSceneLoading
        {
            get
            {
                try
                {
                    return global::Sons.Loading.LoadScene._isLoading;
                }
                catch (Exception)
                {
                    return false;
                }
            }
        }

        /// <summary>
        /// True from the loading screen closing until the player's view reaches the world: a few seconds of black and
        /// then the game's fade in, with the world and the player already loaded. One-time setup for a new world
        /// (models, attachments, inventory layouts) belongs here instead of on the first frame the player can see.
        /// Some things, such as the player's camera, only exist in the fade's last part, so setup that needs them
        /// keeps retrying until they do.
        /// </summary>
        public static bool IsWorldStarting
        {
            get
            {
                if (!IsGameScene || State.IsInWorld) return false;
                try
                {
                    return !global::Sons.Loading.LoadScene._isLoading
                        && LocalPlayer.CurrentView == TheForest.Items.Inventory.PlayerInventory.PlayerViews.Loading;
                }
                catch (Exception)
                {
                    return false;
                }
            }
        }

        internal static void Initialize()
        {
            if (_initialized)
            {
                return;
            }

            _initialized = true;
            EngineBootConfig.Ensure();
            GcWriteBarrierPatch.Apply();
            AsyncComputeSwitch.Apply();
            RigPadGuard.Initialize();
            // The game thread never waits for a blocking full collection of the mods' managed heap; background ones
            // still run. Server collection with parallel heaps comes from the runtime configuration.
            System.Runtime.GCSettings.LatencyMode = System.Runtime.GCLatencyMode.SustainedLowLatency;
            // The heap count as the runtime took it, which an environment variable can set apart from the configuration.
            var heaps = GC.GetConfigurationVariables().TryGetValue("HeapCount", out var count) ? " on " + count + " heap(s)" : "";
            RuntimeEntryPoint.LogSource?.LogInfo("Managed collection: " + (System.Runtime.GCSettings.IsServerGC ? "server" : "workstation")
                + heaps + ", " + System.Runtime.GCSettings.LatencyMode + ".");
            RefreshEnvironment();
            RegisterMenuProvider();
            SaveData.RegisterMenuProvider();
            SaveLifecycle.Initialize();
            SaveRegistry.Initialize();
            // After the registry, so a save's sidecar files are written before its copy is taken.
            SaveHistory.Initialize();
            GameOverHost.Initialize();
            PhotoUiHider.Start();
            HeldReflection.Initialize();
            MapLayers.Initialize();
            SetState(GameState.CreateUnknown());
            MenuBridgeState.Initialize();
            PublishLifecycle("OpenACAISonsInitialized");
        }

        internal static void RefreshEnvironment()
        {
            var snapshot = EnvironmentSnapshot.Create();
            lock (SyncRoot)
            {
                _environment = snapshot;
                Modding.SetService(EnvironmentServiceKey, _environment);
            }

            SaveData.Refresh();
            Assets.Refresh();
            _content = null;
        }

        internal static void PublishLifecycle(string name)
        {
            Action<global::Modstoke.Sons.LifecycleEvent> handlers;
            var timestamp = DateTimeOffset.UtcNow;
            var evt = new global::Modstoke.Sons.LifecycleEvent(name, timestamp);
            lock (SyncRoot)
            {
                _state = _state.WithLifecycle(name, timestamp);
                Modding.SetService(StateServiceKey, _state);
                handlers = Lifecycle;
            }

            Modding.Dispatch("OpenACAISons.Lifecycle." + name, handlers, evt);
            RuntimeEntryPoint.RequestLoaderStateRefresh("sons-lifecycle-" + name);
        }

        internal static void PublishScene(string phase, int buildIndex, string sceneName)
        {
            var kind = ClassifyScene(sceneName);
            var timestamp = DateTimeOffset.UtcNow;
            global::Modstoke.Sons.SceneEvent evt;
            Action<global::Modstoke.Sons.SceneEvent> handlers;

            lock (SyncRoot)
            {
                var sameScene = _state.BuildIndex == buildIndex
                    && string.Equals(_state.SceneName, sceneName, StringComparison.OrdinalIgnoreCase);
                var loaded = string.Equals(phase, "Loaded", StringComparison.OrdinalIgnoreCase);
                // Sub-scenes load alongside the live game or title scene (the title brings the options and multiplayer
                // menus); they are not a scene change until that scene unloads.
                var alongside = loaded && !sameScene && kind == SceneKind.Other
                    && (string.Equals(_state.SceneKind, SceneKind.Game, StringComparison.Ordinal)
                        || string.Equals(_state.SceneKind, SceneKind.Title, StringComparison.Ordinal))
                    && !IsUnloadPhase(_state.ScenePhase);
                // Delayed initialization of an older scene must not replace a newer load.
                var updateCurrentScene = !alongside && (loaded || (sameScene && !IsUnloadPhase(_state.ScenePhase)));

                if (updateCurrentScene)
                {
                    _state = _state.WithScene(buildIndex, sceneName, kind, phase, timestamp);
                    Modding.SetService(StateServiceKey, _state);
                }

                evt = new global::Modstoke.Sons.SceneEvent(phase, buildIndex, sceneName, kind, timestamp);
                handlers = SceneChanged;
            }

            Modding.Dispatch("OpenACAISons.SceneChanged", handlers, evt);
            RuntimeEntryPoint.RequestLoaderStateRefresh("sons-scene-" + phase);
        }

        internal static void Tick()
        {
            try
            {
                // Each part runs on its own: one that keeps throwing is logged and skipped without stopping the rest.
                // Each is also a named scope in performance captures, so a slow frame names its owner.
                Run("Sons.Combat", TickCombat);
                Run("Sons.ItemRegistration", global::Modstoke.Sons.ItemRegistration.RepublishIntoNewDatabase);
                Run("Sons.InventoryModels", global::Modstoke.Sons.Inventory.TickItemModels);
                Run("Sons.CraftingModels", global::Modstoke.Sons.Crafting.TickItemModels);
                Run("Sons.HeldItems", global::Modstoke.Sons.HeldItems.Tick);
                Run("Sons.GameSounds", global::Modstoke.Sons.GameSounds.Tick);
                Run("Sons.HeldReflection", HeldReflection.Tick);
                Run("Sons.WeaponItems", global::Modstoke.Sons.WeaponItems.Tick);
                Run("Sons.WeaponAttachments", global::Modstoke.Sons.WeaponAttachments.Tick);
                Run("Sons.WeaponCapacity", global::Modstoke.Sons.WeaponCapacity.Tick);
                // Before the look is sampled, so the gyro's turn counts as the player's own.
                Run("Sons.GyroAim", GyroAim.Tick);
                Run("Sons.Touchpad", Touchpad.Tick);
                // Before mods update, so a handling owner reads this frame's weapon and look.
                Run("Sons.WeaponHandling", Combat.WeaponHandling.Tick);
                using (Timings.MeasureCapture("Sons.Networking"))
                {
                    Run("Networking.LobbyLabel", global::Modstoke.Sons.ContentAgreement.LabelHostedLobby);
                    Run("Networking.KickReason", global::Modstoke.Sons.KickReason.Tick);
                    Run("Networking.ServerDetails", global::Modstoke.Sons.ServerDetailsPublisher.Tick);
                    Run("Networking.BrowserBadges", global::Modstoke.Sons.ServerBrowserBadges.Tick);
                    Run("Networking.Quality", global::Modstoke.Sons.ConnectionQuality.Tick);
                    Run("Networking.Bans", global::Modstoke.Sons.NetworkBans.Tick);
                }
                Run("Sons.Localization", LocalizationStartup.Tick);
                Run("Sons.LoadingPerformance", LoadingPerformance.Tick);
                // Before the front end, which hides its screen once the loading screen covers it.
                Run("Sons.LoadingScreen", LoadingScreen.Tick);
                Run("Sons.ContentCatalog", ContentCatalog.Tick);
                Run("Sons.CraftingRecipes", CraftingRecipeRegistration.Tick);
                Run("Sons.ItemPlacements", global::Modstoke.Sons.ItemPlacements.Tick);
                Run("Sons.FrontEnd", FrontEnd.Tick);
                // After the front end, which measures the screen the toasts are scaled from.
                Run("Sons.Toasts", HudToasts.Tick);
                Run("Sons.LookNarration", LookNarration.Tick);
                Run("Sons.ConnectionWarning", ConnectionWarning.Tick);
                Run("Sons.BreakFreePrompt", BreakFreePrompt.Tick);
                Run("Sons.PromptLabel", PromptLabel.Tick);
                Run("Sons.Rejoin", Rejoin.Tick);
                Run("Sons.MultiplayerTakeover", MultiplayerTakeover.Tick);
                Run("Sons.Voice", TickVoice);
            }
            finally
            {
                // A failing combat pump must not stall world and pause events. Scene
                // transitions do not reliably describe whether the player is in the world.
                ObserveWorldState();
                ObservePauseMenu();
            }
        }

        private static void Run(string name, Action part) => UnityLifecycle.InvokeLifecycle(name, part);

        private static void TickCombat()
        {
            Combat.StrictCombatEquipmentCleanupPump.Tick();
            Combat.StrictCombatImpactParticles.Tick();
        }

        private static void TickVoice()
        {
            PlayerVoice.Tick();
            VoicePresence.Tick();
        }

        internal static void PublishPauseMenu(string phase, bool known, bool open)
        {
            var timestamp = DateTimeOffset.UtcNow;
            PauseMenuEvent evt;
            Action<PauseMenuEvent> handlers;

            lock (SyncRoot)
            {
                _state = _state.WithPauseMenu(known, open, phase, timestamp);
                Modding.SetService(StateServiceKey, _state);
                evt = new PauseMenuEvent(phase, known, open, timestamp);
                handlers = PauseMenuChanged;
            }

            _hasObservedPauseState = true;
            _lastObservedPauseState = open;
            _lastObservedPauseKnown = known;
            Modding.Dispatch("OpenACAISons.PauseMenuChanged", handlers, evt);
            RuntimeEntryPoint.RequestLoaderStateRefresh("sons-pause-" + phase);
        }

        private static void ObserveWorldState()
        {
            bool isInWorld;
            try
            {
                isInWorld = LocalPlayer.IsInWorld;
            }
            catch
            {
                return;
            }

            if (_hasObservedWorldState && _lastObservedWorldState == isInWorld)
            {
                return;
            }

            _hasObservedWorldState = true;
            _lastObservedWorldState = isInWorld;
            PublishWorldState(isInWorld ? "Entered" : "Exited", isInWorld);
        }

        internal static void ObservePauseMenu()
        {
            PauseMenu menu;
            try
            {
                menu = PauseMenu._instance;
            }
            catch
            {
                return;
            }

            var known = menu != null;
            var open = false;
            if (known)
            {
                try
                {
                    // The controller remains active while its menu panels are closed.
                    open = PauseMenu.IsActive;
                }
                catch
                {
                    open = false;
                }
            }

            if (_hasObservedPauseState && _lastObservedPauseState == open && _lastObservedPauseKnown == known)
            {
                return;
            }

            PublishPauseMenu(open ? "Opened" : "Closed", known, open);
        }

        private static void PublishWorldState(string phase, bool isInWorld)
        {
            var timestamp = DateTimeOffset.UtcNow;
            WorldEvent evt;
            Action<WorldEvent> handlers;

            lock (SyncRoot)
            {
                _state = _state.WithWorld(isInWorld, phase, timestamp);
                Modding.SetService(StateServiceKey, _state);
                evt = new WorldEvent(phase, isInWorld, _state.SceneName, _state.SceneKind, timestamp);
                handlers = WorldChanged;
            }

            Modding.Dispatch("OpenACAISons.WorldChanged", handlers, evt);
            RuntimeEntryPoint.RequestLoaderStateRefresh("sons-world-" + phase);
        }

        private static void SetState(GameState state)
        {
            lock (SyncRoot)
            {
                _state = state ?? GameState.CreateUnknown();
                Modding.SetService(StateServiceKey, _state);
            }
        }

        private static string ClassifyScene(string sceneName)
        {
            if (string.Equals(sceneName, TitleSceneName, StringComparison.OrdinalIgnoreCase))
            {
                return SceneKind.Title;
            }

            if (string.Equals(sceneName, LoadingSceneName, StringComparison.OrdinalIgnoreCase))
            {
                return SceneKind.Loading;
            }

            if (string.Equals(sceneName, GameSceneName, StringComparison.OrdinalIgnoreCase))
            {
                return SceneKind.Game;
            }

            return SceneKind.Other;
        }

        private static bool IsUnloadPhase(string phase)
        {
            return string.Equals(phase, "Unloaded", StringComparison.OrdinalIgnoreCase);
        }

        private static void RegisterMenuProvider()
        {
            if (!MenuRegistry.RegisterOrUpdateBuiltInProvider(new Provider()))
            {
                RuntimeEntryPoint.LogSource?.LogWarning("Modstoke SDK environment provider could not be registered.");
            }

            RuntimeStateStatus.Initialize();
        }

        private static MenuContentSnapshot CreateContent()
        {
            // Menu pages poll this and building it touches the disk, so a page is reused for two seconds unless the environment is refreshed.
            var content = _content;
            if (content != null && System.Environment.TickCount64 < _contentExpiresAt)
            {
                return content;
            }

            RefreshEnvironment();
            var snapshot = Environment;
            content = new MenuContentSnapshot(
                "Sons Environment",
                "Sons runtime, game, and path environment state.",
                new[]
                {
                    CreateRuntimeSection(snapshot),
                    CreatePathSection(snapshot),
                    CreateCompatibilityPathSection(snapshot)
                });
            _content = content;
            _contentExpiresAt = System.Environment.TickCount64 + 2000;
            return content;
        }

        private static MenuSectionSnapshot CreateRuntimeSection(EnvironmentSnapshot snapshot)
        {
            return new MenuSectionSnapshot(
                "Runtime",
                new[]
                {
                    Row("Service", EnvironmentServiceKey, "READY", "Public Modstoke SDK environment service."),
                    Row("Loader", snapshot.LoaderVersion, "INFO", "Modstoke Loader version."),
                    Row(".NET Runtime", snapshot.DotnetRuntimeVersion, "INFO", "CoreCLR runtime visible to Modstoke."),
                    Row("Unity", snapshot.UnityVersion, "INFO", "Unity runtime version reported by the game."),
                    Row("Product", Display(snapshot.UnityProductName), "INFO", Display(snapshot.UnityProductVersion)),
                    Row("Game Version", Display(snapshot.SonsGameVersion), string.IsNullOrWhiteSpace(snapshot.SonsGameVersion) ? "PENDING" : "INFO", "Sons version string when exposed by the game."),
                    Row("Dedicated Server", snapshot.IsDedicatedServer ? "Yes" : "No", snapshot.IsDedicatedServer ? "INFO" : "READY", "Executable classification.")
                });
        }

        private static MenuSectionSnapshot CreatePathSection(EnvironmentSnapshot snapshot)
        {
            return new MenuSectionSnapshot(
                "Modstoke Paths",
                new[]
                {
                    PathRow("Game Root", snapshot.GameRootDirectory, false),
                    PathRow("Game Executable", snapshot.GameExecutablePath, true),
                    PathRow("Unity Data", snapshot.UnityDataDirectory, false),
                    PathRow("Persistent Data", snapshot.PersistentDataDirectory, false),
                    PathRow("Game Saves", snapshot.SaveDataDirectory, false),
                    PathRow("Modstoke Home", snapshot.ModstokeHomeDirectory, false),
                    PathRow("Modstoke Root", snapshot.ModstokeRootDirectory, false),
                    PathRow("Mod Settings", snapshot.ModstokeConfigDirectory, false),
                    PathRow("Modstoke Runtime", snapshot.ModstokeRuntimeDirectory, false),
                    PathRow("Modstoke Mods", snapshot.ModstokeModsDirectory, false),
                    PathRow("Modstoke UserData", snapshot.ModstokeUserDataDirectory, false)
                });
        }

        private static MenuSectionSnapshot CreateCompatibilityPathSection(EnvironmentSnapshot snapshot)
        {
            return new MenuSectionSnapshot(
                "Compatibility Paths",
                new[]
                {
                    PathRow("Legacy Mods", snapshot.LegacyModsDirectory, false),
                    PathRow("Legacy Libs", snapshot.LegacyLibsDirectory, false),
                    PathRow("Legacy UserData", snapshot.LegacyUserDataDirectory, false),
                    PathRow("Legacy Blueprints", snapshot.LegacyBlueprintsDirectory, false),
                    PathRow("Streaming Assets", snapshot.StreamingAssetsDirectory, false),
                    PathRow("Unity Game Data", snapshot.UnityGameDataDirectory, false),
                    PathRow("Runtime Compatibility", snapshot.ModstokeRuntimeCompatibilityDirectory, false)
                });
        }

        private static MenuRowSnapshot PathRow(string label, string path, bool file)
        {
            var exists = false;
            if (!string.IsNullOrWhiteSpace(path))
            {
                try
                {
                    exists = file ? File.Exists(path) : Directory.Exists(path);
                }
                catch
                {
                    exists = false;
                }
            }

            return Row(label, ShortPath(path), string.IsNullOrWhiteSpace(path) ? "PENDING" : exists ? "READY" : "CHECK", path);
        }

        private static string Display(string value)
        {
            return string.IsNullOrWhiteSpace(value) ? "Unknown" : value;
        }

        private static string ShortPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return "Unavailable";
            }

            var trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var fileName = Path.GetFileName(trimmed);
            return string.IsNullOrWhiteSpace(fileName) ? path : fileName;
        }

        private static MenuRowSnapshot Row(string label, string value, string status, string detail)
        {
            return new MenuRowSnapshot(label, value, status, detail);
        }

        private sealed class Provider : IMenuContentProvider
        {
            public string Id => MenuProviderIds.SonsEnvironment;
            public string DisplayName => "Sons Environment";
            public string Kind => MenuProviderKinds.Status;
            public int Priority => 718;
            public string Source => "Modstoke Loader";
            public string Description => "Show Sons environment paths and runtime state.";
            public bool RequiresAuthorization => false;
            public bool Enabled => true;

            public MenuContentSnapshot CreateContent()
            {
                return GameRuntime.CreateContent();
            }
        }
    }

    public static class SceneKind
    {
        public const string Unknown = "Unknown";
        public const string Title = "Title";
        public const string Loading = "Loading";
        public const string Game = "Game";
        public const string Other = "Other";
    }

    public sealed class GameState
    {
        private GameState(
            int buildIndex,
            string sceneName,
            string sceneKind,
            string scenePhase,
            bool isInWorld,
            string worldPhase,
            bool pauseMenuKnown,
            bool pauseMenuOpen,
            string pauseMenuPhase,
            string lastLifecycleName,
            int lifecycleEventCount,
            int sceneEventCount,
            int worldEventCount,
            int pauseMenuEventCount,
            DateTimeOffset timestampUtc)
        {
            BuildIndex = buildIndex;
            SceneName = sceneName;
            SceneKind = sceneKind;
            ScenePhase = scenePhase;
            IsInWorld = isInWorld;
            WorldPhase = worldPhase;
            PauseMenuKnown = pauseMenuKnown;
            PauseMenuOpen = pauseMenuOpen;
            PauseMenuPhase = pauseMenuPhase;
            LastLifecycleName = lastLifecycleName;
            LifecycleEventCount = lifecycleEventCount;
            SceneEventCount = sceneEventCount;
            WorldEventCount = worldEventCount;
            PauseMenuEventCount = pauseMenuEventCount;
            TimestampUtc = timestampUtc;
        }

        public int BuildIndex { get; }
        public string SceneName { get; }
        public string SceneKind { get; }
        public string ScenePhase { get; }
        public bool IsInWorld { get; }
        public string WorldPhase { get; }
        public bool PauseMenuKnown { get; }
        public bool PauseMenuOpen { get; }
        public string PauseMenuPhase { get; }
        public string LastLifecycleName { get; }
        public int LifecycleEventCount { get; }
        public int SceneEventCount { get; }
        public int WorldEventCount { get; }
        public int PauseMenuEventCount { get; }
        public DateTimeOffset TimestampUtc { get; }

        internal static GameState CreateUnknown()
        {
            return new GameState(
                -1,
                null,
                global::Modstoke.Sons.SceneKind.Unknown,
                "Unknown",
                false,
                "Unknown",
                false,
                false,
                "Unknown",
                null,
                0,
                0,
                0,
                0,
                DateTimeOffset.UtcNow);
        }

        internal GameState WithLifecycle(string name, DateTimeOffset timestampUtc)
        {
            return new GameState(
                BuildIndex,
                SceneName,
                SceneKind,
                ScenePhase,
                IsInWorld,
                WorldPhase,
                PauseMenuKnown,
                PauseMenuOpen,
                PauseMenuPhase,
                name,
                LifecycleEventCount + 1,
                SceneEventCount,
                WorldEventCount,
                PauseMenuEventCount,
                timestampUtc);
        }

        internal GameState WithScene(int buildIndex, string sceneName, string sceneKind, string phase, DateTimeOffset timestampUtc)
        {
            return new GameState(
                buildIndex,
                sceneName,
                sceneKind,
                phase,
                IsInWorld,
                WorldPhase,
                PauseMenuKnown,
                PauseMenuOpen,
                PauseMenuPhase,
                LastLifecycleName,
                LifecycleEventCount,
                SceneEventCount + 1,
                WorldEventCount,
                PauseMenuEventCount,
                timestampUtc);
        }

        internal GameState WithWorld(bool isInWorld, string phase, DateTimeOffset timestampUtc)
        {
            return new GameState(
                BuildIndex,
                SceneName,
                SceneKind,
                ScenePhase,
                isInWorld,
                phase,
                PauseMenuKnown,
                PauseMenuOpen,
                PauseMenuPhase,
                LastLifecycleName,
                LifecycleEventCount,
                SceneEventCount,
                WorldEventCount + 1,
                PauseMenuEventCount,
                timestampUtc);
        }

        internal GameState WithPauseMenu(bool known, bool open, string phase, DateTimeOffset timestampUtc)
        {
            return new GameState(
                BuildIndex,
                SceneName,
                SceneKind,
                ScenePhase,
                IsInWorld,
                WorldPhase,
                known,
                open,
                phase,
                LastLifecycleName,
                LifecycleEventCount,
                SceneEventCount,
                WorldEventCount,
                PauseMenuEventCount + 1,
                timestampUtc);
        }
    }

    public sealed class LifecycleEvent
    {
        internal LifecycleEvent(string name, DateTimeOffset timestampUtc)
        {
            Name = name;
            TimestampUtc = timestampUtc;
        }

        public string Name { get; }
        public DateTimeOffset TimestampUtc { get; }
    }

    public sealed class SceneEvent
    {
        internal SceneEvent(string phase, int buildIndex, string sceneName, string sceneKind, DateTimeOffset timestampUtc)
        {
            Phase = phase;
            BuildIndex = buildIndex;
            SceneName = sceneName;
            SceneKind = sceneKind;
            TimestampUtc = timestampUtc;
        }

        public string Phase { get; }
        public int BuildIndex { get; }
        public string SceneName { get; }
        public string SceneKind { get; }
        public DateTimeOffset TimestampUtc { get; }
    }

    public sealed class WorldEvent
    {
        internal WorldEvent(string phase, bool isInWorld, string sceneName, string sceneKind, DateTimeOffset timestampUtc)
        {
            Phase = phase;
            IsInWorld = isInWorld;
            SceneName = sceneName;
            SceneKind = sceneKind;
            TimestampUtc = timestampUtc;
        }

        public string Phase { get; }
        public bool IsInWorld { get; }
        public string SceneName { get; }
        public string SceneKind { get; }
        public DateTimeOffset TimestampUtc { get; }
    }

    public sealed class PauseMenuEvent
    {
        internal PauseMenuEvent(string phase, bool known, bool open, DateTimeOffset timestampUtc)
        {
            Phase = phase;
            Known = known;
            Open = open;
            TimestampUtc = timestampUtc;
        }

        public string Phase { get; }
        public bool Known { get; }
        public bool Open { get; }
        public DateTimeOffset TimestampUtc { get; }
    }

    public sealed class EnvironmentSnapshot
    {
        private static bool _loaderDirectoriesCreated;
        private static string _sonsGameVersion;

        private EnvironmentSnapshot(
            string generatedUtc,
            string loaderVersion,
            string dotnetRuntimeVersion,
            string unityVersion,
            string unityProductName,
            string unityProductVersion,
            string sonsGameVersion,
            string gameRootDirectory,
            string gameExecutablePath,
            string gameExecutableName,
            bool isDedicatedServer,
            string unityGameDataDirectory,
            string unityDataDirectory,
            string streamingAssetsDirectory,
            string persistentDataDirectory,
            string saveDataDirectory,
            string modstokeRootDirectory,
            string modstokeRuntimeDirectory,
            string modstokeRuntimeCompatibilityDirectory,
            string modstokeModsDirectory,
            string modstokeUserDataDirectory,
            string legacyModsDirectory,
            string legacyLibsDirectory,
            string legacyUserDataDirectory,
            string legacyBlueprintsDirectory)
        {
            GeneratedUtc = generatedUtc;
            LoaderVersion = loaderVersion;
            DotnetRuntimeVersion = dotnetRuntimeVersion;
            UnityVersion = unityVersion;
            UnityProductName = unityProductName;
            UnityProductVersion = unityProductVersion;
            SonsGameVersion = sonsGameVersion;
            GameRootDirectory = gameRootDirectory;
            GameExecutablePath = gameExecutablePath;
            GameExecutableName = gameExecutableName;
            IsDedicatedServer = isDedicatedServer;
            UnityGameDataDirectory = unityGameDataDirectory;
            UnityDataDirectory = unityDataDirectory;
            StreamingAssetsDirectory = streamingAssetsDirectory;
            PersistentDataDirectory = persistentDataDirectory;
            SaveDataDirectory = saveDataDirectory;
            ModstokeRootDirectory = modstokeRootDirectory;
            ModstokeRuntimeDirectory = modstokeRuntimeDirectory;
            ModstokeRuntimeCompatibilityDirectory = modstokeRuntimeCompatibilityDirectory;
            ModstokeModsDirectory = modstokeModsDirectory;
            ModstokeUserDataDirectory = modstokeUserDataDirectory;
            LegacyModsDirectory = legacyModsDirectory;
            LegacyLibsDirectory = legacyLibsDirectory;
            LegacyUserDataDirectory = legacyUserDataDirectory;
            LegacyBlueprintsDirectory = legacyBlueprintsDirectory;
        }

        public string GeneratedUtc { get; }
        public string LoaderVersion { get; }
        public string DotnetRuntimeVersion { get; }
        public string UnityVersion { get; }
        public string UnityProductName { get; }
        public string UnityProductVersion { get; }
        public string SonsGameVersion { get; }
        public string GameRootDirectory { get; }
        public string GameExecutablePath { get; }
        public string GameExecutableName { get; }
        public bool IsDedicatedServer { get; }
        public string UnityGameDataDirectory { get; }
        public string UnityDataDirectory { get; }
        public string StreamingAssetsDirectory { get; }
        public string PersistentDataDirectory { get; }
        public string SaveDataDirectory { get; }
        public string ModstokeRootDirectory { get; }
        public string ModstokeRuntimeDirectory { get; }
        public string ModstokeRuntimeCompatibilityDirectory { get; }
        public string ModstokeModsDirectory { get; }
        public string ModstokeUserDataDirectory { get; }
        /// <summary>
        /// Where mods keep their settings files (BepInEx's config folder). It is in the Modstoke home, so it is the game
        /// folder's BepInEx\config only for an installed copy; build settings paths from this, not the game folder.
        /// </summary>
        public string ModstokeConfigDirectory { get; } = SafeRead(() => Paths.ConfigPath);
        /// <summary>
        /// The folder that holds Modstoke's own folders (Modstoke, BepInEx, dotnet): the game folder for an installed
        /// copy, or the Modstoke home the game was started from. Never write into the game folder in its place.
        /// </summary>
        public string ModstokeHomeDirectory { get; } = SafeRead(() => LoaderPaths.HomeDirectory);
        public string LegacyModsDirectory { get; }
        public string LegacyLibsDirectory { get; }
        public string LegacyUserDataDirectory { get; }
        public string LegacyBlueprintsDirectory { get; }

        [Obsolete("Use ModstokeRootDirectory.")]
        public string OpenAcaiRootDirectory => ModstokeRootDirectory;
        [Obsolete("Use ModstokeRuntimeDirectory.")]
        public string OpenAcaiRuntimeDirectory => ModstokeRuntimeDirectory;
        [Obsolete("Use ModstokeRuntimeCompatibilityDirectory.")]
        public string OpenAcaiRuntimeCompatibilityDirectory => ModstokeRuntimeCompatibilityDirectory;
        [Obsolete("Use ModstokeModsDirectory.")]
        public string OpenAcaiModsDirectory => ModstokeModsDirectory;
        [Obsolete("Use ModstokeUserDataDirectory.")]
        public string OpenAcaiUserDataDirectory => ModstokeUserDataDirectory;

        internal static EnvironmentSnapshot Create()
        {
            EnsureLoaderDirectories();

            var gameRoot = SafeRead(() => Paths.GameRootPath);
            var executablePath = SafeRead(() => Paths.ExecutablePath);
            var executableName = Path.GetFileNameWithoutExtension(executablePath);
            var persistentDataDirectory = SafeRead(() => Application.persistentDataPath);
            var home = SafeRead(() => LoaderPaths.HomeDirectory);
            var legacyModsDirectory = Combine(home, "Mods");

            return new EnvironmentSnapshot(
                DateTimeOffset.UtcNow.ToString("O"),
                RuntimeEntryPoint.Version,
                global::System.Environment.Version.ToString(),
                SafeRead(() => Application.unityVersion),
                SafeRead(() => Application.productName),
                SafeRead(() => Application.version),
                SafeRead(GetSonsGameVersion),
                gameRoot,
                executablePath,
                executableName,
                IsDedicatedServerExecutable(executablePath),
                Combine(gameRoot, executableName + "_Data"),
                SafeRead(() => Application.dataPath),
                SafeRead(() => Application.streamingAssetsPath),
                persistentDataDirectory,
                Combine(persistentDataDirectory, "Saves"),
                SafeRead(() => LoaderPaths.RootDirectory),
                SafeRead(() => LoaderPaths.RuntimeDirectory),
                SafeRead(() => LoaderPaths.RuntimeCompatibilityDirectory),
                SafeRead(() => LoaderPaths.ModsDirectory),
                SafeRead(() => LoaderPaths.UserDataDirectory),
                legacyModsDirectory,
                Combine(home, "Libs"),
                Combine(home, "UserData"),
                Combine(legacyModsDirectory, "Blueprints"));
        }

        internal static EnvironmentSnapshot CreateUnknown()
        {
            return new EnvironmentSnapshot(
                null,
                RuntimeEntryPoint.Version,
                global::System.Environment.Version.ToString(),
                null,
                null,
                null,
                null,
                null,
                null,
                null,
                false,
                null,
                null,
                null,
                null,
                null,
                null,
                null,
                null,
                null,
                null,
                null,
                null,
                null,
                null);
        }

        // Environment refreshes are frequent; the loader roots and game version are fixed per process.
        private static void EnsureLoaderDirectories()
        {
            if (_loaderDirectoriesCreated)
            {
                return;
            }

            _loaderDirectoriesCreated = true;
            SafeCreateDirectory(() => LoaderPaths.RootDirectory);
            SafeCreateDirectory(() => LoaderPaths.RuntimeDirectory);
            SafeCreateDirectory(() => LoaderPaths.RuntimeCompatibilityDirectory);
            SafeCreateDirectory(() => LoaderPaths.ModsDirectory);
            SafeCreateDirectory(() => LoaderPaths.UserDataDirectory);
        }

        private static string GetSonsGameVersion()
        {
            if (_sonsGameVersion != null)
            {
                return _sonsGameVersion;
            }

            var versionType = Type.GetType("Sons.GameApplication.Version, Assembly-CSharp");
            var method = versionType?.GetMethod("GetVersionString", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
            return _sonsGameVersion = method?.Invoke(null, null) as string;
        }

        private static bool IsDedicatedServerExecutable(string executablePath)
        {
            var name = Path.GetFileNameWithoutExtension(executablePath);
            return !string.IsNullOrWhiteSpace(name)
                && (name.EndsWith("DS", StringComparison.OrdinalIgnoreCase)
                    || name.IndexOf("DedicatedServer", StringComparison.OrdinalIgnoreCase) >= 0);
        }

        private static string Combine(string left, string right)
        {
            return string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)
                ? null
                : Path.Combine(left, right);
        }

        private static string SafeRead(Func<string> read)
        {
            try
            {
                return read();
            }
            catch
            {
                return null;
            }
        }

        private static void SafeCreateDirectory(Func<string> readPath)
        {
            try
            {
                var path = readPath();
                // A legacy OpenACAI folder is still read from, but never extended.
                if (!string.IsNullOrWhiteSpace(path) && !LoaderPaths.IsUnderLegacyRoot(path))
                {
                    Directory.CreateDirectory(path);
                }
            }
            catch
            {
            }
        }
    }
}

