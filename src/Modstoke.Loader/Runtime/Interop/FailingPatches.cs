// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using HarmonyLib;

namespace Modstoke.Loader
{
    /// <summary>
    /// A mod's patch on a game method that keeps throwing comes off that method. A call whose patch throws hands the game
    /// a default value in place of the method's own result, so such a patch breaks the method on every call as well as
    /// filling the log. Our Il2CppInterop build reports each failed call; with an older one nothing changes here.
    /// </summary>
    internal static class FailingPatches
    {
        // The patch's own code, as the interop reports it; the other phases are the bridge's conversions.
        private const int PatchPhase = -2;
        private const int FailuresBeforeRemoval = 20;
        private static readonly ConcurrentDictionary<string, byte> Handled = new(StringComparer.Ordinal);

        internal static void Initialize()
        {
            var failed = Type.GetType("Il2CppInterop.HarmonySupport.PatchFailures, Il2CppInterop.HarmonySupport")
                ?.GetField("Failed", BindingFlags.Public | BindingFlags.Static);
            if (failed?.FieldType == typeof(Action<Exception, string, int, int>))
                failed.SetValue(null, (Action<Exception, string, int, int>)OnFailed);
        }

        // Inside the failed call, on whatever thread made it: the patch comes off on the game thread once it has returned.
        private static void OnFailed(Exception error, string method, int phase, int count)
        {
            if (phase == PatchPhase && count >= FailuresBeforeRemoval && Handled.TryAdd(method, 0))
                Host.Post(() => Remove(error, method, count));
        }

        private static void Remove(Exception error, string method, int count)
        {
            var original = HarmonyLib.Harmony.GetAllPatchedMethods().FirstOrDefault(patched => patched.FullDescription() == method);
            var info = original == null ? null : HarmonyLib.Harmony.GetPatchInfo(original);
            if (info == null)
                return;
            var patches = info.Prefixes.Concat(info.Postfixes).Concat(info.Finalizers).Concat(info.Transpilers)
                .Concat(info.ILManipulators).Where(patch => patch.PatchMethod != null).ToList();
            var assembly = Thrower(error, patches);
            if (assembly == null)
            {
                RuntimeEntryPoint.LogSource?.LogWarning("A patch on " + method + " failed " + count
                    + " times, and the error does not show whose patch it is, so it stays.");
                return;
            }
            var removed = 0;
            foreach (var patch in patches.Where(patch => patch.PatchMethod.DeclaringType?.Assembly == assembly))
            {
                try
                {
                    new HarmonyLib.Harmony(patch.owner).Unpatch(original, patch.PatchMethod);
                    removed++;
                }
                catch (Exception unpatch)
                {
                    RuntimeEntryPoint.LogSource?.LogWarning("Could not take " + patch.PatchMethod.Name + " off " + method
                        + ": " + unpatch.Message);
                }
            }
            if (removed == 0)
                return;
            var mod = HostMods.FindByAssembly(assembly.Location);
            var name = mod?.Name ?? assembly.GetName().Name;
            RuntimeEntryPoint.LogSource?.LogWarning(name + "'s patch on " + method + " failed " + count
                + " times, so it came off and the game's own method runs again. Its last error: " + Message(error));
            HostEvents.Emit("patch-removed", new { mod = mod?.Id, assembly = assembly.GetName().Name, method, failures = count,
                error = Message(error) });
        }

        // The patch method on the error's path, or failing that (it may be inlined) the outermost frame from a patch's
        // assembly: deeper frames can be shared code another patch called.
        private static Assembly Thrower(Exception error, List<Patch> patches)
        {
            var frames = new StackTrace(error, false).GetFrames();
            var methods = patches.Select(patch => patch.PatchMethod).ToHashSet();
            var exact = frames.Select(frame => frame.GetMethod()).OfType<MethodInfo>().FirstOrDefault(methods.Contains);
            if (exact != null)
                return exact.DeclaringType?.Assembly;
            var assemblies = patches.Select(patch => patch.PatchMethod.DeclaringType?.Assembly).Where(found => found != null)
                .ToHashSet();
            return frames.Select(frame => frame.GetMethod()?.DeclaringType?.Assembly).LastOrDefault(found =>
                found != null && assemblies.Contains(found));
        }

        private static string Message(Exception error)
        {
            try { return error.GetType().Name + ": " + error.Message; }
            catch { return error.GetType().FullName; }
        }
    }
}
