// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Globalization;
using Ballistics;
using Il2CppInterop.Runtime;
using Modstoke.Loader;
using Sons.Items.Core;
using TheForest.Utils;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.HighDefinition;

namespace Modstoke.Sons.Combat;

// The trace of a tracer round (AmmunitionRound.Tracer), drawn along the round's own flight in the game's bullet
// simulation. A 7.62 mm trace lights between 13 and 140 m from the muzzle (RWS's M62-pattern round) and the M62's burns
// out at 900 m (FM 3-21.8), some rounds' at up to 950; each round lights and burns out at its own point in those. The
// compound burns for a time, so both points become flight times by the round's speed and drag, and a round slowed by
// what it went through still burns out on time. It is drawn as the eye keeps it: a streak over the last 40 ms of the
// round's flight, back no further than where it lit, in game time so a paused or slowed world keeps it. Its light is
// spread over what is drawn of it, so it is a hard point from behind and a thin line from the side, and fades with
// distance. Game thread only.
internal static unsafe class Tracers
{
    private const float LightsFrom = 13, LightsTo = 140, BurnsOutFrom = 900, BurnsOutTo = 950, Persistence = .04f;
    // The glow's own half width in metres, and the least drawn, in pixels, so a far trace doesn't break up.
    private const float GlowHalfWidth = .02f, LeastHalfPixels = 1.5f;
    // How it shows: no maker publishes a trace's candela, so it is set to read in the game as night firing does, a hard
    // red point near and a clear one at its burnout. By day it keeps a set brightness on screen: a burning trace stays a
    // bright orange point to the eye as far as it shows.
    private const float Candela = 3000, MostNits = 5000, DayGlow = 1.2f;
    private const int MostDrawn = 16;
    // BulletData as the game lays it out: the round's info, its place and velocity, the life it has left, the offset of
    // the bullet it draws from the place, the weapon that fired it, and the record's size.
    private const int InfoAt = 0, PositionAt = 0x8, VelocityAt = 0x14, LifeAt = 0x2C, OffsetAt = 0x38, WeaponAt = 0x48, RecordSize = 0x68;
    private static readonly Color TraceRed = new(1, .32f, .1f, 1);
    private static readonly int UnlitColor = Shader.PropertyToID("_UnlitColor"), EmissiveColor = Shader.PropertyToID("_EmissiveColor");

    // The ammunition infos whose rounds burn a trace, found again in each world.
    private static readonly HashSet<IntPtr> Infos = new();
    private static readonly Material[] Materials = new Material[MostDrawn];
    private static IDisposable _layer;
    private static BulletHandler _handler;
    private static Camera _camera;
    private static Transform _eye;
    private static Shader _shader;
    private static Mesh _mesh;
    private static Texture2D _texture;
    private static IntPtr _listType;
    private static int _bulletsAt, _itemsAt, _sizeAt, _speedAt, _dragAt, _lifetimeAt, _drawLayer;
    private static float _density, _lookAgain;
    private static bool _drag, _failed, _warm;
    // What the last frame found, and the last trace drawn, for the console.
    private static int _inFlight, _tracing, _shown;
    private static float _flown, _lit, _burnout, _distance, _half, _nits, _testUntil;
    private static Vector3 _from, _to, _testFrom, _testTo;

    internal static void Watch()
    {
        if (_layer != null || _failed || GameBuild.IsDedicatedServer) return;
        try
        {
            ReadLayout();
            if (!AfterAnimation.TryAddLayer("modstoke.tracers", AfterAnimation.WeaponPoseOrder + 50, Draw, out _layer, out var status))
                throw new InvalidOperationException(status);
        }
        catch (Exception error)
        {
            _failed = true;
            RuntimeEntryPoint.LogSource?.LogWarning("Tracer rounds burn no trace: " + error.Message);
        }
    }

    // The rounds are read straight from the handler's list, which the game moves in its LateUpdate, just before this.
    private static void ReadLayout()
    {
        var record = Il2CppClassPointerStore<BulletData>.NativeClassPtr;
        uint alignment = 0;
        if (record == IntPtr.Zero || IL2CPP.il2cpp_class_value_size(record, ref alignment) != RecordSize)
            throw new InvalidOperationException("the game's bullet record has changed.");
        foreach (var (name, at) in new[]
                 {
                     ("info", InfoAt), ("position", PositionAt), ("velocity", VelocityAt), ("lifeTime", LifeAt), ("visualOffset", OffsetAt),
                     ("weapon", WeaponAt)
                 })
            if (Offset(record, name) != 2 * IntPtr.Size + at) throw new InvalidOperationException("the game's bullet record has changed.");
        _bulletsAt = Offset(Il2CppClassPointerStore<BulletHandler>.NativeClassPtr, "Bullets");
        _speedAt = Offset(Il2CppClassPointerStore<BulletInfo>.NativeClassPtr, "maxSpeed");
        _dragAt = Offset(Il2CppClassPointerStore<BulletInfo>.NativeClassPtr, "precalculatedDrag");
        _lifetimeAt = Offset(Il2CppClassPointerStore<Ballistics.Weapon>.NativeClassPtr, "lifetime");
    }

    private static int Offset(IntPtr type, string name)
    {
        var field = type == IntPtr.Zero ? IntPtr.Zero : IL2CPP.il2cpp_class_get_field_from_name(type, name);
        if (field == IntPtr.Zero) throw new InvalidOperationException("the game has no " + name + " field.");
        return (int)IL2CPP.il2cpp_field_get_offset(field);
    }

    private static void Draw()
    {
        _inFlight = _tracing = _shown = 0;
        if (!EnsureLook() || !Eye(out var eye, out var pixel)) return;
        if (!_warm)
        {
            // The first streak binds the game's drawing calls, some milliseconds and some hundreds of KB: one is drawn
            // here, with the world, far under the ground, rather than on the first shot.
            _warm = true;
            DrawStreak(0, eye - Vector3.up * 5000, eye - Vector3.up * 5001, eye, pixel);
            (_from, _to, _distance, _half, _nits) = (default, default, 0, 0, 0);
        }
        if (Time.unscaledTime < _testUntil) DrawStreak(_shown++, _testFrom, _testTo, eye, pixel);
        var list = Bullets();
        if (list == IntPtr.Zero) return;
        var count = *(int*)(list + _sizeAt);
        var array = *(IntPtr*)(list + _itemsAt);
        if (count <= 0 || array == IntPtr.Zero) return;
        _inFlight = count;
        count = Math.Min(count, (int)IL2CPP.il2cpp_array_length(array));
        // Array data follows the object header, the bounds pointer and the length.
        var records = (byte*)array + 4 * IntPtr.Size;
        for (var i = 0; i < count && _shown < MostDrawn; i++)
        {
            var record = records + i * RecordSize;
            var info = *(IntPtr*)(record + InfoAt);
            if (info == IntPtr.Zero || !Infos.Contains(info)) continue;
            _tracing++;
            if (Streak(record, info, out var from, out var to)) DrawStreak(_shown++, from, to, eye, pixel);
        }
    }

    // For tests: a trace 10 m long from some metres ahead of the eye and 2 m to its left, drawn as a round's is, for some
    // seconds.
    internal static string Test(float seconds, float ahead)
    {
        if (_layer == null) return "No tracer round is registered, so nothing draws traces.";
        var camera = LocalPlayer.MainCam;
        if (camera == null || !camera) return "No view.";
        var view = camera.transform;
        _testFrom = view.position + view.forward * ahead - view.right * 2;
        _testTo = _testFrom + view.forward * 10;
        _testUntil = Time.unscaledTime + seconds;
        return string.Format(CultureInfo.InvariantCulture, "A trace from {0} to {1} for {2:0} s.", _testFrom, _testTo, seconds);
    }

    internal static string Status()
    {
        var state = _failed ? "off (failed)" : _layer == null ? "off (no tracer rounds)" : "on";
        return string.Format(CultureInfo.InvariantCulture,
            "tracers {0}; {1} kinds of tracer round; last frame {2} rounds in flight, {3} tracers, {4} drawn; the last trace drawn had flown "
            + "{5:0.000} s (lit {6:0.000} to {7:0.000} s), from {8} to {9}, {10:0.0} m away, {11:0.000} m half wide at {12:0} nits, on layer {13}",
            state, Infos.Count, _inFlight, _tracing, _shown, _flown, _lit, _burnout, _from, _to, _distance, _half, _nits, _drawLayer);
    }

    // The live handler's list of rounds in flight, or none; a new world's handler brings its own items to look through.
    private static IntPtr Bullets()
    {
        if (_handler == null || _handler.WasCollected || !_handler)
        {
            if (Time.unscaledTime < _lookAgain) return IntPtr.Zero;
            _lookAgain = Time.unscaledTime + 1;
            _handler = BulletHandler._instance;
            if (_handler == null || !_handler) return IntPtr.Zero;
            var settings = _handler.ballisticSettings;
            _drag = settings != null && settings && settings.BulletDrag;
            _density = settings != null && settings && settings.AirDensity > 0 ? settings.AirDensity : 1.22f;
            Infos.Clear();
        }
        if (Infos.Count == 0)
        {
            if (Time.unscaledTime < _lookAgain) return IntPtr.Zero;
            _lookAgain = Time.unscaledTime + 1;
            if (!FindTracers()) return IntPtr.Zero;
        }
        var list = *(IntPtr*)(_handler.Pointer + _bulletsAt);
        if (list == IntPtr.Zero) return IntPtr.Zero;
        var type = IL2CPP.il2cpp_object_get_class(list);
        if (type != _listType)
        {
            _itemsAt = Offset(type, "_items");
            _sizeAt = Offset(type, "_size");
            _listType = type;
        }
        return list;
    }

    private static bool FindTracers()
    {
        var items = ItemDatabaseManager._itemsCache;
        if (items is null || items.WasCollected) return false;
        foreach (var pair in items)
        {
            var data = pair.Value;
            if (data == null || !data || !WeaponRounds.RoundOf(pair.Key).Tracer) continue;
            var properties = data._ammoProperties;
            var info = properties != null && properties ? properties.ProjectileInfo : null;
            if (info is { WasCollected: false }) Infos.Add(info.Pointer);
        }
        if (Infos.Count > 0) RuntimeEntryPoint.LogSource?.LogInfo("Tracers: " + Infos.Count + " kinds of tracer round in this world.");
        return Infos.Count > 0;
    }

    // Where a round's trace runs this frame, from its tail to its head, or false while it is dark.
    private static bool Streak(byte* record, IntPtr info, out Vector3 from, out Vector3 to)
    {
        from = to = default;
        var velocity = *(Vector3*)(record + VelocityAt);
        var muzzle = *(float*)(info + _speedAt);
        if (velocity.sqrMagnitude < 1 || !(muzzle > 0)) return false;
        var k = _drag ? *(float*)(info + _dragAt) * _density : 0;
        var weapon = *(IntPtr*)(record + WeaponAt);
        if (weapon == IntPtr.Zero) return false;
        // A round starts with its weapon's lifetime and spends it as it flies; the record's flyTime is only the step
        // the handler has yet to move it within a frame.
        var flown = *(float*)(weapon + _lifetimeAt) - *(float*)(record + LifeAt);
        // The record carries nothing of its own round (the game pools its drawn bullets and reuses their ids), so a
        // round is known by when it was fired, to 50 ms: wider than the float error in its flight time, shorter than
        // any gun's cycle.
        var (lights, burnsOut) = Window((int)MathF.Floor((Time.time - flown) * 20));
        (_flown, _lit, _burnout) = (flown, FlightTime(lights, muzzle, k), FlightTime(burnsOut, muzzle, k));
        var head = Math.Min(flown, _burnout);
        var tail = Math.Max(flown - Math.Max(Persistence, Time.deltaTime), _lit);
        if (head <= tail) return false;
        // The drawn bullet's offset closes on the round's place within metres of the muzzle.
        var place = *(Vector3*)(record + PositionAt) + *(Vector3*)(record + OffsetAt);
        from = place - velocity * (flown - tail);
        to = place - velocity * (flown - head);
        return true;
    }

    // Each round's own points in the windows.
    private static (float Lights, float BurnsOut) Window(int id)
    {
        var h = (uint)id;
        h ^= h >> 16;
        h *= 0x7feb352d;
        h ^= h >> 15;
        h *= 0x846ca68b;
        h ^= h >> 16;
        return (LightsFrom + (LightsTo - LightsFrom) * (h & 0xFFFF) / 65535f, BurnsOutFrom + (BurnsOutTo - BurnsOutFrom) * (h >> 16) / 65535f);
    }

    // Seconds to fly a distance: speed falls by e^-kx over x metres.
    private static float FlightTime(float metres, float muzzle, float k)
        => k > 1e-7f ? (MathF.Exp(k * metres) - 1) / (k * muzzle) : metres / muzzle;

    private static bool Eye(out Vector3 eye, out float pixel)
    {
        eye = default;
        pixel = 0;
        if (_camera == null || _camera.WasCollected || !_camera)
        {
            _camera = LocalPlayer.MainCam;
            if (_camera == null || !_camera) return false;
            _eye = _camera.transform;
        }
        eye = _eye.position;
        pixel = 2 * MathF.Tan(_camera.fieldOfView * MathF.PI / 360) / Math.Max(1, Screen.height);
        return true;
    }

    // A streak facing the eye, with round ends that leave a point where it comes straight at the eye or goes straight
    // away. Across, its glow's width or a pixel's either side, whichever is wider.
    private static void DrawStreak(int slot, Vector3 from, Vector3 to, Vector3 eye, float pixel)
    {
        var line = to - from;
        var view = from + line * .5f - eye;
        var distance = view.magnitude;
        if (distance < .05f) return;
        view /= distance;
        var across = Vector3.Cross(line, view);
        var side = across.magnitude;
        across = side > 1e-5f ? across / side : Vector3.Cross(view, Mathf.Abs(view.y) < .9f ? Vector3.up : Vector3.right).normalized;
        var along = Vector3.Cross(view, across);
        var half = Math.Max(GlowHalfWidth, LeastHalfPixels * pixel * distance);
        var material = MaterialFor(slot);
        _nits = Math.Min(Candela / (2 * half * (side + 2 * half)), MostNits);
        material.SetColor(EmissiveColor, TraceRed * _nits);
        (_from, _to, _distance, _half) = (from, to, distance, half);
        // The ends stretch along the line as it is seen and the body along the line itself; a hair toward the eye keeps
        // the matrix from going flat where the line lies square across the view.
        var a = across * half;
        var b = along * half;
        var c = line + view * (.001f * line.magnitude + .0001f);
        var matrix = new Matrix4x4
        {
            m00 = a.x, m10 = a.y, m20 = a.z,
            m01 = b.x, m11 = b.y, m21 = b.z,
            m02 = c.x, m12 = c.y, m22 = c.z,
            m03 = from.x, m13 = from.y, m23 = from.z, m33 = 1
        };
        Graphics.DrawMesh(_mesh, matrix, material, _drawLayer, null, 0, null, ShadowCastingMode.Off, false);
    }

    private static Material MaterialFor(int slot)
    {
        var material = Materials[slot];
        if (material != null && material) return material;
        // Blended over what is behind it rather than added: the game's day sky is near white, and added light can't
        // show over it. The unlit colour is the trace as the eye picks it out by day, the emissive its light, which
        // the exposure scales, so it outshines the night.
        material = Materials[slot] = new Material(_shader) { name = "Tracer", hideFlags = HideFlags.HideAndDontSave };
        material.SetFloat("_SurfaceType", 1);
        material.SetFloat("_BlendMode", 0);
        material.SetFloat("_DoubleSidedEnable", 1);
        HDMaterial.ValidateMaterial(material);
        material.SetTexture("_UnlitColorMap", _texture);
        // Its alpha is the blend's, which weighs the emission too.
        material.SetColor(UnlitColor, new Color(TraceRed.r * DayGlow, TraceRed.g * DayGlow, TraceRed.b * DayGlow, 1));
        return material;
    }

    // One mesh for every streak: rows for the tail's end, the tail, the head and the head's end, two vertices across.
    // The texture is soft across, round at the ends, and dims toward the tail as the eye's trace fades.
    private static bool EnsureLook()
    {
        if (_mesh != null && _mesh) return true;
        _shader = Shader.Find("HDRP/Unlit");
        if (_shader == null || !_shader) return false;
        // The game's view drops what is on the Default layer past a short way (its CullDistanceManager); its CullingNone
        // layer it draws out to the far plane.
        _drawLayer = Math.Max(0, LayerMask.NameToLayer("CullingNone"));
        _texture = new Texture2D(32, 64, TextureFormat.RGBA32, false, true)
        {
            name = "Tracer", hideFlags = HideFlags.HideAndDontSave, wrapMode = TextureWrapMode.Clamp
        };
        for (var y = 0; y < 64; y++)
            for (var x = 0; x < 32; x++)
            {
                var v = (y + .5f) / 64;
                var across = MathF.Abs(x - 15.5f) / 16;
                var along = v < .25f ? (.25f - v) * 4 : v > .75f ? (v - .75f) * 4 : 0;
                var glow = Math.Clamp((1 - MathF.Sqrt(across * across + along * along)) / .6f, 0, 1);
                var fresh = Math.Clamp((v - .25f) * 2, 0, 1);
                _texture.SetPixel(x, y, new Color(1, 1, 1, glow * glow * (.3f + .7f * fresh)));
            }
        _texture.Apply(false, true);
        _mesh = new Mesh { name = "Tracer", hideFlags = HideFlags.HideAndDontSave };
        _mesh.vertices = new[]
        {
            new Vector3(-1, -1, 0), new Vector3(1, -1, 0), new Vector3(-1, 0, 0), new Vector3(1, 0, 0),
            new Vector3(-1, 0, 1), new Vector3(1, 0, 1), new Vector3(-1, 1, 1), new Vector3(1, 1, 1)
        };
        _mesh.uv = new[]
        {
            new Vector2(0, 0), new Vector2(1, 0), new Vector2(0, .25f), new Vector2(1, .25f),
            new Vector2(0, .75f), new Vector2(1, .75f), new Vector2(0, 1), new Vector2(1, 1)
        };
        _mesh.triangles = new[] { 0, 2, 1, 1, 2, 3, 2, 4, 3, 3, 4, 5, 4, 6, 5, 5, 6, 7 };
        _mesh.RecalculateBounds();
        // A new HDRP material takes some milliseconds to set up: every streak's is made here, with the world, rather
        // than on a shot.
        for (var slot = 0; slot < MostDrawn; slot++) MaterialFor(slot);
        return true;
    }
}
