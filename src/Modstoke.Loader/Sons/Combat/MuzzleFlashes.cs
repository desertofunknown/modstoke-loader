// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using HarmonyLib;
using Modstoke.Loader;
using Sons.Weapon;
using UnityEngine;
using UnityEngine.Rendering.HighDefinition;

namespace Modstoke.Sons.Combat;

// The local player's muzzle flash follows the round fired (AmmunitionRound.Flash). The game spawns one flash effect per
// gun, the same for every round. Its lights are set to the edge of what a night view holds: half as much light again
// floods the ground in front, and twice as much whites out the whole frame through the volumetric fog. So the share
// shows in the fireball, which grows by its square root, as a fireball gives its light off its surface; the lights take
// only its fourth root, at most the square root of 2, reach the square root of that, and their glow in the fog stays the
// game's own.
internal static class MuzzleFlashes
{
    private static readonly HashSet<int> Logged = new();
    private static bool _hooked, _warned;
    private static GameObject _lastEffect;
    // For tests: the next flashes' light, fireball and fog shares in place of the round's.
    private static (float Light, float Size, float Fog)? _test;

    internal static void Watch()
    {
        if (_hooked || GameBuild.IsDedicatedServer) return;
        _hooked = true;
        try
        {
            new HarmonyLib.Harmony(RuntimeEntryPoint.PluginGuid + ".sons-muzzle-flash").Patch(
                AccessTools.Method(typeof(RangedWeaponController), nameof(RangedWeaponController.OnMuzzleFlash), Type.EmptyTypes),
                postfix: new HarmonyMethod(typeof(MuzzleFlashes), nameof(AfterFlash)));
            // The game's types bind their native calls on first use, some milliseconds for these: here, with the world,
            // rather than on the first shot.
            foreach (var type in new[] { typeof(Light), typeof(HDAdditionalLightData), typeof(ParticleSystem), typeof(ParticleSystem.MainModule) })
                RuntimeHelpers.RunClassConstructor(type.TypeHandle);
            RuntimeHelpers.PrepareMethod(AccessTools.Method(typeof(MuzzleFlashes), nameof(AfterFlash)).MethodHandle);
        }
        catch (Exception error)
        {
            RuntimeEntryPoint.LogSource?.LogWarning("Every round fires the game's own muzzle flash: " + error.Message);
        }
    }

    // A round's share as the flash's light, fireball and fog glow.
    internal static (float Light, float Size, float Fog) Parts(float share)
    {
        var light = MathF.Min(MathF.Sqrt(MathF.Sqrt(share)), MathF.Sqrt(2));
        return (light, MathF.Sqrt(share), share > 1 ? 1 / light : 1);
    }

    // The game has just spawned the shot's flash: a fresh copy of its effect, whose lights and particles start this frame.
    private static void AfterFlash(RangedWeaponController __instance)
    {
        try
        {
            if (__instance == null || __instance.Pointer != WeaponHandling.ControllerPointer) return;
            using var timing = Timings.MeasureCapture("Combat.MuzzleFlash");
            var ammo = WeaponHandling.Held.AmmoItemId;
            var flash = __instance._muzzleFlashInstance;
            var effect = flash != null && flash ? flash._particlesInstance : null;
            if (effect == null || !effect) return;
            _lastEffect = effect;
            var share = WeaponRounds.RoundOf(ammo).Flash;
            if (_test == null && (!float.IsFinite(share) || share <= 0 || MathF.Abs(share - 1) < .01f)) return;
            var (light, size, fog) = _test ?? Parts(share);
            var reach = MathF.Sqrt(light);
            var lights = effect.GetComponentsInChildren<Light>(true);
            foreach (var source in lights)
            {
                // HDRP keeps its own intensity and writes the light's from it.
                var hd = source.GetComponent<HDAdditionalLightData>();
                if (hd != null && hd)
                {
                    hd.intensity *= light;
                    if (fog != 1) hd.volumetricDimmer *= fog;
                }
                else source.intensity *= light;
                source.range *= reach;
            }
            var systems = effect.GetComponentsInChildren<ParticleSystem>(true);
            foreach (var particles in systems)
            {
                var main = particles.main;
                main.startSizeMultiplier *= size;
                main.startSpeedMultiplier *= size;
            }
            if (_test == null && Logged.Add(ammo))
                RuntimeEntryPoint.LogSource?.LogInfo(string.Format(CultureInfo.InvariantCulture,
                    "Item {0}'s muzzle flash: {1} lights x{2:0.##} (fog x{3:0.##}), {4} particle systems x{5:0.##} in size.", ammo, lights.Length,
                    light, fog, systems.Length, size));
        }
        catch (Exception error)
        {
            if (_warned) return;
            _warned = true;
            RuntimeEntryPoint.LogSource?.LogWarning("A round's muzzle flash failed: " + error.Message);
        }
    }

    internal static string Test((float Light, float Size, float Fog)? parts)
    {
        _test = parts;
        return parts is { } p
            ? string.Format(CultureInfo.InvariantCulture, "The next flashes: lights x{0:0.###}, fog x{1:0.###}, fireball x{2:0.###}, whatever the round.",
                p.Light, p.Fog, p.Size)
            : "The next flashes follow their rounds again.";
    }

    // The last flash's lights and particle systems as they are now, while it lasts.
    internal static string Status()
    {
        var text = new StringBuilder(_test is { } p
            ? string.Format(CultureInfo.InvariantCulture, "Testing: lights x{0:0.###}, fog x{1:0.###}, fireball x{2:0.###}.", p.Light, p.Fog, p.Size)
            : "Flashes follow their rounds.");
        var effect = _lastEffect;
        if (effect == null || !effect) return text.Append(" No flash is alive.").ToString();
        text.Append(" Last flash ").Append(effect.name).Append(':');
        foreach (var source in effect.GetComponentsInChildren<Light>(true))
        {
            var hd = source.GetComponent<HDAdditionalLightData>();
            text.AppendFormat(CultureInfo.InvariantCulture, " light {0} ({1}, {2}) intensity {3:0.##}, range {4:0.##} m", source.name, source.type,
                source.enabled && source.gameObject.activeInHierarchy ? "on" : "off", hd != null && hd ? hd.intensity : source.intensity, source.range);
            if (hd != null && hd)
                text.AppendFormat(CultureInfo.InvariantCulture, ", fog {0} x{1:0.##};", hd.affectsVolumetric ? "on" : "off", hd.volumetricDimmer);
            else text.Append(';');
        }
        foreach (var particles in effect.GetComponentsInChildren<ParticleSystem>(true))
        {
            var main = particles.main;
            text.AppendFormat(CultureInfo.InvariantCulture, " particles {0} size x{1:0.##}, speed x{2:0.##}, {3} alive;", particles.name,
                main.startSizeMultiplier, main.startSpeedMultiplier, particles.particleCount);
        }
        return text.ToString();
    }
}
