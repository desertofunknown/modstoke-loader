// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Runtime.CompilerServices;
using Il2CppInterop.Runtime;
using Modstoke.Loader;
using UnityEngine;
using Quat = System.Numerics.Quaternion;
using Vec = System.Numerics.Vector3;

namespace Modstoke.Sons;

/// <summary>Offsets between parts of one hierarchy, summed from their local places so they keep their precision far from the world origin.</summary>
/// <remarks>
/// A world position is a float: past 512 m from the origin it is rounded to 0.06 mm steps, past 1 km to 0.12 mm and past 2 km to 0.24 mm.
/// Two world positions a few centimetres apart then differ by a rounding that changes from frame to frame: an eyepiece 8 cm from the
/// eye shows it as a jitter of a pixel or two, a sight line 20 cm long as a turn of a few hundredths of a degree. The parts' local
/// places are small numbers and carry no such rounding. Parts with no shared parent are measured through the world.
/// </remarks>
public static unsafe class LocalOffsets
{
    private const int Deepest = 64;
    private static delegate* unmanaged<IntPtr, IntPtr> _parent;
    private static delegate* unmanaged<IntPtr, Vec*, void> _localPosition, _setLocalPosition, _localScale;
    private static delegate* unmanaged<IntPtr, Quat*, void> _localRotation;
    private static delegate* unmanaged<IntPtr, Matrix4x4*, void> _localToWorld;
    // 0 not looked for, 1 found, -1 the engine lacks one of the calls (world positions are used).
    private static int _engine;

    /// <summary>Where a point in <paramref name="to"/>'s own space is from <paramref name="from"/>'s origin, in world axes.</summary>
    public static Vector3 Between(Transform from, Transform to, Vector3 point = default)
    {
        if (!Engine()) return to.TransformPoint(point) - from.position;
        var chain = stackalloc IntPtr[Deepest];
        var depth = 0;
        for (var t = from.Pointer; t != IntPtr.Zero && depth < Deepest; t = _parent(t)) chain[depth++] = t;
        var at = Unsafe.As<Vector3, Vec>(ref point);
        var shared = -1;
        var steps = 0;
        for (var t = to.Pointer; t != IntPtr.Zero && steps < Deepest; t = _parent(t), steps++)
        {
            for (var i = 0; i < depth; i++)
                if (chain[i] == t)
                {
                    shared = i;
                    break;
                }
            if (shared >= 0) break;
            at = Place(t, at);
        }
        if (shared < 0) return to.TransformPoint(point) - from.position;
        var origin = Vec.Zero;
        for (var i = 0; i < shared; i++) origin = Place(chain[i], origin);
        Matrix4x4 m;
        _localToWorld(chain[shared], &m);
        var d = at - origin;
        return new Vector3(m.m00 * d.X + m.m01 * d.Y + m.m02 * d.Z, m.m10 * d.X + m.m11 * d.Y + m.m12 * d.Z,
            m.m20 * d.X + m.m21 * d.Y + m.m22 * d.Z);
    }

    /// <summary>An offset in world axes in a part's own axes and scale, as <c>InverseTransformVector</c> gives it.</summary>
    public static Vector3 Into(Transform part, Vector3 offset)
    {
        Matrix4x4 m;
        if (Engine()) _localToWorld(part.Pointer, &m);
        else m = part.localToWorldMatrix;
        return Solve(m, offset);
    }

    /// <summary>Moves a part by an offset in world axes through its local place.</summary>
    public static void Move(Transform part, Vector3 offset)
    {
        if (!Engine())
        {
            part.position += offset;
            return;
        }
        var parent = _parent(part.Pointer);
        if (parent != IntPtr.Zero)
        {
            Matrix4x4 m;
            _localToWorld(parent, &m);
            offset = Solve(m, offset);
        }
        Vec p;
        _localPosition(part.Pointer, &p);
        p += Unsafe.As<Vector3, Vec>(ref offset);
        _setLocalPosition(part.Pointer, &p);
    }

    // A point in a part's space in its parent's: scaled, turned, then placed, as Unity composes them.
    private static Vec Place(IntPtr part, Vec point)
    {
        Vec position, scale;
        Quat rotation;
        _localPosition(part, &position);
        _localRotation(part, &rotation);
        _localScale(part, &scale);
        return Vec.Transform(point * scale, rotation) + position;
    }

    // The offset whose image under the matrix's turn and scale is the one given.
    private static Vector3 Solve(in Matrix4x4 m, Vector3 v)
    {
        float a = m.m00, b = m.m01, c = m.m02, d = m.m10, e = m.m11, f = m.m12, g = m.m20, h = m.m21, i = m.m22;
        float ei = e * i - f * h, fg = f * g - d * i, dh = d * h - e * g;
        var det = a * ei + b * fg + c * dh;
        if (MathF.Abs(det) < 1e-12f) return Vector3.zero;
        var inv = 1 / det;
        return new Vector3(
            (ei * v.x + (c * h - b * i) * v.y + (b * f - c * e) * v.z) * inv,
            (fg * v.x + (a * i - c * g) * v.y + (c * d - a * f) * v.z) * inv,
            (dh * v.x + (b * g - a * h) * v.y + (a * e - b * d) * v.z) * inv);
    }

    private static bool Engine()
    {
        if (_engine == 0)
        {
            var found = true;
            IntPtr Call(string name)
            {
                var call = IL2CPP.il2cpp_resolve_icall(name);
                found &= call != IntPtr.Zero;
                return call;
            }
            _parent = (delegate* unmanaged<IntPtr, IntPtr>)Call("UnityEngine.Transform::GetParent");
            _localPosition = (delegate* unmanaged<IntPtr, Vec*, void>)Call("UnityEngine.Transform::get_localPosition_Injected");
            _setLocalPosition = (delegate* unmanaged<IntPtr, Vec*, void>)Call("UnityEngine.Transform::set_localPosition_Injected");
            _localScale = (delegate* unmanaged<IntPtr, Vec*, void>)Call("UnityEngine.Transform::get_localScale_Injected");
            _localRotation = (delegate* unmanaged<IntPtr, Quat*, void>)Call("UnityEngine.Transform::get_localRotation_Injected");
            _localToWorld = (delegate* unmanaged<IntPtr, Matrix4x4*, void>)Call("UnityEngine.Transform::get_localToWorldMatrix_Injected");
            _engine = found ? 1 : -1;
            if (!found) RuntimeEntryPoint.LogSource?.LogWarning("The engine lacks a Transform call: offsets between parts are taken from world positions.");
        }
        return _engine > 0;
    }
}
