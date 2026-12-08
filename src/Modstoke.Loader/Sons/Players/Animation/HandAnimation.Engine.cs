// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Runtime.InteropServices;
using Il2CppInterop.Runtime;
using UnityEngine;
using Quat = System.Numerics.Quaternion;
using Vec = System.Numerics.Vector3;

namespace Modstoke.Sons
{
    // What the layer reads and writes each frame, through the engine's own internal calls (the weapon pose reads its aim
    // from the animator through them too). The interop's wrappers invoke the game's managed methods through its runtime,
    // which boxes every value they return on the game's heap: some fifty small allocations a frame, any of which may wait
    // out a collection there. These box nothing and cross once; each costs its first call some tenths of a millisecond
    // and kilobytes while the runtime builds its stub, which Warm spends under the loading screen.
    public static unsafe partial class HandAnimation
    {
        internal const int CurrentState = 0, NextState = 1;

        private static delegate* unmanaged<IntPtr, Quat*, void> _getLocalRotation, _setLocalRotation;
        private static delegate* unmanaged<IntPtr, Vec*, void> _getLocalPosition, _setLocalPosition;
        private static delegate* unmanaged<IntPtr, Matrix4x4*, void> _getLocalToWorld;
        private static delegate* unmanaged<IntPtr, Vec*, Quat*, void> _setPositionAndRotation;
        private static delegate* unmanaged<IntPtr, int, float> _getLayerWeight, _getFloat;
        private static delegate* unmanaged<IntPtr, int, int, AnimatorStateInfo*, void> _getStateInfo;
        private static delegate* unmanaged<IntPtr, int, byte> _isInTransition;
        private static delegate* unmanaged<IntPtr, int, AnimatorTransitionInfo*, void> _getTransitionInfo;
        private static delegate* unmanaged<int> _frameCount;
        private static bool _engine;

        // Once, before the first frame plays: false (and nothing played) if the engine lacks one of them.
        internal static bool Engine(out string status)
        {
            status = "";
            if (_engine) return true;
            var missing = "";
            IntPtr Call(string name)
            {
                var found = IL2CPP.il2cpp_resolve_icall(name);
                if (found == IntPtr.Zero && missing.Length == 0) missing = "The engine has no " + name + ".";
                return found;
            }
            _getLocalRotation = (delegate* unmanaged<IntPtr, Quat*, void>)Call("UnityEngine.Transform::get_localRotation_Injected");
            _setLocalRotation = (delegate* unmanaged<IntPtr, Quat*, void>)Call("UnityEngine.Transform::set_localRotation_Injected");
            _getLocalPosition = (delegate* unmanaged<IntPtr, Vec*, void>)Call("UnityEngine.Transform::get_localPosition_Injected");
            _setLocalPosition = (delegate* unmanaged<IntPtr, Vec*, void>)Call("UnityEngine.Transform::set_localPosition_Injected");
            _getLocalToWorld = (delegate* unmanaged<IntPtr, Matrix4x4*, void>)Call("UnityEngine.Transform::get_localToWorldMatrix_Injected");
            _setPositionAndRotation = (delegate* unmanaged<IntPtr, Vec*, Quat*, void>)Call("UnityEngine.Transform::SetPositionAndRotation_Injected");
            _getLayerWeight = (delegate* unmanaged<IntPtr, int, float>)Call("UnityEngine.Animator::GetLayerWeight");
            _getFloat = (delegate* unmanaged<IntPtr, int, float>)Call("UnityEngine.Animator::GetFloatID");
            _getStateInfo = (delegate* unmanaged<IntPtr, int, int, AnimatorStateInfo*, void>)Call("UnityEngine.Animator::GetAnimatorStateInfo");
            _isInTransition = (delegate* unmanaged<IntPtr, int, byte>)Call("UnityEngine.Animator::IsInTransition");
            _getTransitionInfo = (delegate* unmanaged<IntPtr, int, AnimatorTransitionInfo*, void>)Call("UnityEngine.Animator::GetAnimatorTransitionInfo");
            _frameCount = (delegate* unmanaged<int>)Call("UnityEngine.Time::get_frameCount");
            status = missing;
            if (!(_engine = missing.Length == 0)) return false;
            _cyclesPerTick = CyclesPerTick();
            return true;
        }

        // A Unity object whose engine object is still there: the interop's own null and bool checks invoke the runtime.
        private static bool Live(UnityEngine.Object value) => value is not null && !value.WasCollected && value.m_CachedPtr != IntPtr.Zero;

        private static Quat LocalRotation(IntPtr transform)
        {
            Quat q;
            _getLocalRotation(transform, &q);
            return q;
        }

        private static void SetLocalRotation(IntPtr transform, Quat q) => _setLocalRotation(transform, &q);

        private static Vec LocalPosition(IntPtr transform)
        {
            Vec p;
            _getLocalPosition(transform, &p);
            return p;
        }

        private static void SetLocalPosition(IntPtr transform, Vec p) => _setLocalPosition(transform, &p);

        private static Matrix4x4 LocalToWorld(IntPtr transform)
        {
            Matrix4x4 m;
            _getLocalToWorld(transform, &m);
            return m;
        }

        private static void SetPositionAndRotation(IntPtr transform, Vec p, Quat q) => _setPositionAndRotation(transform, &p, &q);

        private static float LayerWeight(IntPtr animator, int layer) => _getLayerWeight(animator, layer);

        internal static float Parameter(IntPtr animator, int hash) => _getFloat(animator, hash);

        internal static AnimatorStateInfo StateInfo(IntPtr animator, int layer, int which)
        {
            AnimatorStateInfo info;
            _getStateInfo(animator, layer, which, &info);
            return info;
        }

        internal static bool InTransition(IntPtr animator, int layer) => _isInTransition(animator, layer) != 0;

        internal static float TransitionTime(IntPtr animator, int layer)
        {
            AnimatorTransitionInfo info;
            _getTransitionInfo(animator, layer, &info);
            return info.m_NormalizedTime;
        }

        private static int FrameCount() => _frameCount();

        // The cycles this thread has run, which stop while it waits or another thread has its core.
        [DllImport("kernel32.dll")]
        private static extern int QueryThreadCycleTime(IntPtr thread, out ulong cycles);

        private static ulong ThreadCycles()
        {
            // The current thread's pseudo handle.
            QueryThreadCycleTime(-2, out var cycles);
            return cycles;
        }
    }
}
