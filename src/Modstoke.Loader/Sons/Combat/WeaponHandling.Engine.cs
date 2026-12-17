// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Il2CppInterop.Runtime;
using Modstoke.Loader;
using UnityEngine;
using Quat = System.Numerics.Quaternion;
using Vec = System.Numerics.Vector3;

namespace Modstoke.Sons.Combat
{
    // What the weapon pose reads and writes each frame goes through the engine's own internal calls and its sums through
    // System.Numerics, as the hand layer's do. The interop's wrappers for the game's own methods (a transform's place, the
    // clock) invoke them through its runtime, which boxes every value they return on the game's heap. Unity's vector,
    // quaternion and Mathf sums are not among them: the interop carries them as plain managed code, which boxes nothing.
    public static unsafe partial class WeaponHandling
    {
        private static delegate* unmanaged<IntPtr, Vec*, void> _getPosition, _getLocalPosition, _setLocalPosition;
        private static delegate* unmanaged<IntPtr, Quat*, void> _getRotation, _setRotation, _getLocalRotation, _setLocalRotation;
        private static delegate* unmanaged<IntPtr, Vec*, Quat*, void> _setPositionAndRotation;
        private static delegate* unmanaged<IntPtr, Matrix4x4*, void> _getLocalToWorld;
        private static delegate* unmanaged<int> _frameCount;
        private static string _engineMissing;

        // Once, with the first rig, and each call run once there so its first use in play costs what any other does: false
        // (the pose left off) if the engine lacks one of them.
        private static bool Engine(Transform rehearse)
        {
            if (_engineMissing == null)
            {
                var missing = "";
                IntPtr Call(string name)
                {
                    var found = IL2CPP.il2cpp_resolve_icall(name);
                    if (found == IntPtr.Zero && missing.Length == 0) missing = "The engine has no " + name + ".";
                    return found;
                }
                _getPosition = (delegate* unmanaged<IntPtr, Vec*, void>)Call("UnityEngine.Transform::get_position_Injected");
                _getRotation = (delegate* unmanaged<IntPtr, Quat*, void>)Call("UnityEngine.Transform::get_rotation_Injected");
                _setRotation = (delegate* unmanaged<IntPtr, Quat*, void>)Call("UnityEngine.Transform::set_rotation_Injected");
                _getLocalPosition = (delegate* unmanaged<IntPtr, Vec*, void>)Call("UnityEngine.Transform::get_localPosition_Injected");
                _setLocalPosition = (delegate* unmanaged<IntPtr, Vec*, void>)Call("UnityEngine.Transform::set_localPosition_Injected");
                _getLocalRotation = (delegate* unmanaged<IntPtr, Quat*, void>)Call("UnityEngine.Transform::get_localRotation_Injected");
                _setLocalRotation = (delegate* unmanaged<IntPtr, Quat*, void>)Call("UnityEngine.Transform::set_localRotation_Injected");
                _setPositionAndRotation = (delegate* unmanaged<IntPtr, Vec*, Quat*, void>)Call("UnityEngine.Transform::SetPositionAndRotation_Injected");
                _getLocalToWorld = (delegate* unmanaged<IntPtr, Matrix4x4*, void>)Call("UnityEngine.Transform::get_localToWorldMatrix_Injected");
                _frameCount = (delegate* unmanaged<int>)Call("UnityEngine.Time::get_frameCount");
                _engineMissing = missing;
                if (missing.Length > 0) RuntimeEntryPoint.LogSource?.LogWarning("The weapon pose is off: " + missing);
                else
                {
                    SetLocalPosition(rehearse, LocalPosition(rehearse));
                    SetLocalRotation(rehearse, LocalRotation(rehearse));
                    SetPositionAndRotation(rehearse, Position(rehearse), Rotation(rehearse));
                    SetRotation(rehearse, Rotation(rehearse));
                    LocalToWorld(rehearse);
                    FrameCount();
                }
            }
            return _engineMissing.Length == 0;
        }

        private static Vec Position(Transform transform)
        {
            Vec p;
            _getPosition(transform.Pointer, &p);
            return p;
        }

        private static Quat Rotation(Transform transform)
        {
            Quat q;
            _getRotation(transform.Pointer, &q);
            return q;
        }

        private static void SetRotation(Transform transform, Quat q) => _setRotation(transform.Pointer, &q);

        private static Vec LocalPosition(Transform transform)
        {
            Vec p;
            _getLocalPosition(transform.Pointer, &p);
            return p;
        }

        private static void SetLocalPosition(Transform transform, Vec p) => _setLocalPosition(transform.Pointer, &p);

        private static Quat LocalRotation(Transform transform)
        {
            Quat q;
            _getLocalRotation(transform.Pointer, &q);
            return q;
        }

        private static void SetLocalRotation(Transform transform, Quat q) => _setLocalRotation(transform.Pointer, &q);

        private static void SetPositionAndRotation(Transform transform, Vec p, Quat q) => _setPositionAndRotation(transform.Pointer, &p, &q);

        private static Matrix4x4 LocalToWorld(Transform transform)
        {
            Matrix4x4 m;
            _getLocalToWorld(transform.Pointer, &m);
            return m;
        }

        // A point in a transform's own space, in the world.
        private static Vec Point(in Matrix4x4 m, Vec p)
            => new(m.m00 * p.X + m.m01 * p.Y + m.m02 * p.Z + m.m03, m.m10 * p.X + m.m11 * p.Y + m.m12 * p.Z + m.m13,
                m.m20 * p.X + m.m21 * p.Y + m.m22 * p.Z + m.m23);

        // A direction or span in a transform's own space, in the world's axes.
        private static Vec Axes(in Matrix4x4 m, Vec v)
            => new(m.m00 * v.X + m.m01 * v.Y + m.m02 * v.Z, m.m10 * v.X + m.m11 * v.Y + m.m12 * v.Z, m.m20 * v.X + m.m21 * v.Y + m.m22 * v.Z);

        private static int FrameCount() => _frameCount();

        // Unity's vectors and the System.Numerics ones have the same layout: the same floats, read as either.
        private static Vec Numerics(Vector3 v) => Unsafe.As<Vector3, Vec>(ref v);

        private static Vector3 Unity(Vec v) => Unsafe.As<Vec, Vector3>(ref v);

        private static Quaternion Unity(Quat q) => Unsafe.As<Quat, Quaternion>(ref q);

        private static Quat Numerics(Quaternion q) => Unsafe.As<Quaternion, Quat>(ref q);

        // Unity's Euler: degrees about z, then x, then y.
        private static Quat Euler(Vector3 degrees, float scale)
        {
            var radians = scale * MathF.PI / 180;
            return Quat.CreateFromYawPitchRoll(degrees.y * radians, degrees.x * radians, degrees.z * radians);
        }

        private static Vec Forward(Quat q) => Vec.Transform(Vec.UnitZ, q);

        // The turn that carries one direction onto another the short way.
        private static Quat FromTo(Vec from, Vec to)
        {
            from = Vec.Normalize(from);
            to = Vec.Normalize(to);
            var dot = Vec.Dot(from, to);
            if (dot > .999999f) return Quat.Identity;
            if (dot < -.999999f)
            {
                var side = Vec.Cross(Vec.UnitX, from);
                if (side.LengthSquared() < 1e-6f) side = Vec.Cross(Vec.UnitY, from);
                return Quat.CreateFromAxisAngle(Vec.Normalize(side), MathF.PI);
            }
            var axis = Vec.Cross(from, to);
            return Quat.Normalize(new Quat(axis, 1 + dot));
        }

        // The game's heap as its runtime counts it: a profiler on its allocations, its events on only while a measurement
        // runs, counting what the game thread allocates.
        private const int ProfileAllocations = 1 << 7;
        private static IntPtr _profiler;
        private static bool _counting;
        private static uint _gameThread;
        private static long _objects, _bytes;
        private static IntPtr _firstClass;

        [DllImport("GameAssembly")]
        private static extern void il2cpp_profiler_install(IntPtr profiler, IntPtr shutdown);

        [DllImport("GameAssembly")]
        private static extern void il2cpp_profiler_install_allocation(IntPtr callback);

        [DllImport("GameAssembly")]
        private static extern void il2cpp_profiler_set_events(int events);

        [DllImport("GameAssembly")]
        private static extern uint il2cpp_object_get_size(IntPtr obj);

        [DllImport("GameAssembly")]
        private static extern IntPtr il2cpp_class_get_name(IntPtr klass);

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static void Allocated(IntPtr profiler, IntPtr obj, IntPtr klass)
        {
            if (!_counting || GetCurrentThreadId() != _gameThread) return;
            _objects++;
            _bytes += il2cpp_object_get_size(obj);
            if (_firstClass == IntPtr.Zero) _firstClass = klass;
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static void ProfilerShutdown(IntPtr profiler) { }

        // What the game thread allocates on both heaps over runs of a piece of code: objects, bytes and the first one's class
        // on the game's heap, bytes on the Loader's.
        private static (long Objects, long Bytes, string First, long Managed) Count(int runs, Action run)
        {
            if (_profiler == IntPtr.Zero)
            {
                _profiler = Marshal.AllocHGlobal(16);
                _gameThread = GetCurrentThreadId();
                il2cpp_profiler_install(_profiler, (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, void>)&ProfilerShutdown);
                il2cpp_profiler_install_allocation((IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, void>)&Allocated);
            }
            run();
            _objects = _bytes = 0;
            _firstClass = IntPtr.Zero;
            il2cpp_profiler_set_events(ProfileAllocations);
            _counting = true;
            var managed = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < runs; i++) run();
            managed = GC.GetAllocatedBytesForCurrentThread() - managed;
            _counting = false;
            il2cpp_profiler_set_events(0);
            var first = _firstClass != IntPtr.Zero ? Marshal.PtrToStringAnsi(il2cpp_class_get_name(_firstClass)) : "none";
            return (_objects, _bytes, first, managed);
        }

        // weapon.aim heap: the pose's whole frame (the layer, its put back once the camera has drawn and the shot's hook)
        // run over and over on the game thread, against one read of a transform through the interop.
        private static ServerHostReply HeapCommand(int runs)
        {
            if (!Held.IsHeld || _leftArm == null || !Alive(_view)) return ServerHostReply.Fail("no-sights", "take out a weapon with sights first");
            var pose = Count(runs, () =>
            {
                ApplyPose();
                PutBack();
                if (_constraint is not null) AfterConstraint(_constraint);
            });
            // The mods' poses on their own: their readers are the mods' code, run inside the pose.
            var added = Count(runs, () =>
            {
                var turn = Quat.Identity;
                var shift = Vec.Zero;
                ApplyAddedPoses(Quat.Identity, ref turn, ref shift);
            });
            var view = _view;
            var interop = Count(runs, () => _ = view.position);
            var up = Vector3.up;
            var sum = Count(runs, () => _ = up + up);
            var c = CultureInfo.InvariantCulture;
            string Line((long Objects, long Bytes, string First, long Managed) counted)
                => string.Format(c, "{0:0.##} obj {1:0.#} B ({2}), {3:0.#} B managed",
                    (double)counted.Objects / runs, (double)counted.Bytes / runs, counted.First, (double)counted.Managed / runs);
            return ServerHostReply.Ok(null, string.Format(c, "{0} runs, aim weight {1:0.00}: game's heap a run, the pose {2}; its {3} added pose(s) {4}; "
                + "an interop position read {5}; a Unity vector sum {6}", runs, _aimWeight, Line(pose), AddedPoses.Count, Line(added), Line(interop), Line(sum)));
        }
    }
}
