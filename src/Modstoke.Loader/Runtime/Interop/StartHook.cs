// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Linq;

namespace Modstoke.Loader
{
    // The Bootstrap starts the Loader from a hook on il2cpp_runtime_invoke, and every Update, coroutine and event goes
    // through that function: half a million to two million calls a second in a world, each 12 ns slower through the
    // hook (about 0.07 ms a frame). Putting the function's code back while another thread runs into it could break that
    // call, so it isn't done at the trigger, as BepInEx does, where Unity's loading thread is busy. It's done once the
    // title has been up and still for a few seconds, when the game's other threads were seen to leave it alone. A
    // dedicated server has no title and keeps the hook.
    internal static class StartHook
    {
        private const long QuietMs = 3000;
        private static bool _done;
        private static long _nextCheck, _quietSince = -1;

        internal static void Tick()
        {
            var now = Environment.TickCount64;
            if (_done || now < _nextCheck)
                return;
            _nextCheck = now + 500;
            if (!Quiet())
            {
                _quietSince = -1;
                return;
            }
            if (_quietSince < 0)
                _quietSince = now;
            if (now - _quietSince < QuietMs)
                return;
            _done = true;
            var log = RuntimeEntryPoint.LogSource;
            try
            {
                var preloaders = AppDomain.CurrentDomain.GetAssemblies()
                    .Where(assembly => assembly.GetName().Name == "Modstoke.Preloader").ToArray();
                var type = preloaders.FirstOrDefault()?.GetType("Modstoke.Preloader.PreloaderServices");
                var services = type?.GetMethod("GetSharedInstance", Type.EmptyTypes)?.Invoke(null, null);
                var retire = type?.GetMethod("RetireRuntimeInvokeHook", Type.EmptyTypes);
                if (services == null || retire == null)
                {
                    log?.LogInfo($"The start hook on il2cpp_runtime_invoke stays in: this Preloader can't take it out ({preloaders.Length} loaded, services {services != null}, method {retire != null}).");
                    return;
                }
                if (!(bool)retire.Invoke(services, null))
                {
                    log?.LogInfo("The start hook on il2cpp_runtime_invoke stays in: the Preloader holds no hook to take out.");
                    return;
                }
                BepInEx.Unity.IL2CPP.HookStatus.MarkRuntimeInvokeUnpatched();
                log?.LogInfo("The start hook on il2cpp_runtime_invoke is out; the game's calls go straight through again.");
            }
            catch (Exception error)
            {
                log?.LogWarning("The start hook on il2cpp_runtime_invoke stays in: " + (error.InnerException ?? error).Message);
            }
        }

        private static bool Quiet()
        {
            try
            {
                if (global::RedLoader.Utils.LoaderEnvironment.IsDedicatedServer)
                {
                    _done = true;
                    return false;
                }
                return global::Modstoke.Sons.GameRuntime.IsTitleScene && !global::Sons.Loading.LoadScene._isLoading;
            }
            catch (Exception)
            {
                return false;
            }
        }
    }
}
