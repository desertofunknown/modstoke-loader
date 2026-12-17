// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Globalization;
using HarmonyLib;

namespace Modstoke.Sons.Gameplay;

public static partial class PlayerModifiers
{
    // Channels with no field to hold them: they scale an amount the game passes in, at the moment it passes it. Each
    // hook goes in the first time its channel is modified and costs one comparison per call while it isn't.
    private static HarmonyLib.Harmony _scalarHarmony;
    private static Action<string> _scalarWarning;
    private static bool _swingHooked, _liftHooked, _capHooked;
    [ThreadStatic] private static int _lifting;
    private static float _swingFrom = float.NaN, _swingTo, _liftFrom = float.NaN, _liftTo, _capFrom = float.NaN, _capTo;

    /// <summary>Takes the Harmony instance the gameplay runtime gates on; null where Harmony isn't safe.</summary>
    internal static void InstallScalars(HarmonyLib.Harmony harmony, Action<string> warning)
    {
        _scalarHarmony = harmony;
        _scalarWarning = warning;
        EnsureScalarHooks();
    }

    private static void EnsureScalarHooks()
    {
        if (_scalarHarmony == null) return;
        if (!_swingHooked && IsActive(ModChannel.SwingStaminaCost))
        {
            _swingHooked = true;
            Patch(AccessTools.Method(typeof(PlayerStats), nameof(PlayerStats.OnSwingWeapon), new[] { typeof(float), typeof(float) }),
                nameof(BeforeSwing));
        }
        if (!_liftHooked && IsActive(ModChannel.LiftStrengthGain))
        {
            _liftHooked = true;
            Patch(AccessTools.Method(typeof(Vitals), nameof(Vitals.GainStrengthFromLiftingItem), new[] { typeof(int) }), nameof(EnterLift),
                nameof(LeaveLift));
            // Ahead of every other prefix, so the held-item capture and the strength mirror both see the scaled gain.
            Patch(AccessTools.Method(typeof(Vitals), nameof(Vitals.GainStrength), new[] { typeof(float) }), nameof(BeforeStrength),
                priority: HarmonyLib.Priority.First + 200);
        }
        if (!_capHooked && IsActive(ModChannel.StaminaCap))
        {
            _capHooked = true;
            // PlayerStats.UpdateVitality is compiled into PlayerStats.Update, so it can't be hooked itself. Every caller of
            // SetVitality works its value out afresh (from hydration, fullness and rest, or the full ceiling) and SetVitality
            // only clamps and stores it, so scaling each call never compounds.
            Patch(AccessTools.Method(typeof(Vitals), nameof(Vitals.SetVitality), new[] { typeof(float) }), nameof(BeforeVitality));
        }
        EnsureMovementHooks();
    }

    private static void Patch(System.Reflection.MethodInfo target, string prefix, string finalizer = null, int priority = HarmonyLib.Priority.Normal)
    {
        try
        {
            if (target == null) throw new MissingMethodException("target not found");
            _scalarHarmony.Patch(target, prefix: new HarmonyMethod(typeof(PlayerModifiers), prefix) { priority = priority },
                finalizer: finalizer == null ? null : new HarmonyMethod(typeof(PlayerModifiers), finalizer));
        }
        catch (Exception error)
        {
            _scalarWarning?.Invoke("Modifier hook " + target?.DeclaringType?.Name + "." + target?.Name + " was not installed: " + error.Message);
        }
    }

    // The game pays the scaled cost, and GameplayFeeders' postfix reports that scaled cost as the swing's stamina.
    private static void BeforeSwing(ref float __0)
    {
        if (!IsActive(ModChannel.SwingStaminaCost) || !(__0 > 0)) return;
        var scale = Compose(ModChannel.SwingStaminaCost, 1f);
        if (!float.IsFinite(scale)) return;
        _swingFrom = __0;
        __0 *= Math.Max(0f, scale);
        _swingTo = __0;
    }

    // Lifting a log or a stone calls GainStrength once from inside; only that gain is scaled, never one from swinging.
    // The game still makes the one call, so the strength mirror sees one gain.
    private static void EnterLift() => _lifting++;

    private static Exception LeaveLift(Exception __exception)
    {
        if (_lifting > 0) _lifting--;
        return __exception;
    }

    private static void BeforeStrength(ref float __0)
    {
        if (_lifting == 0 || !IsActive(ModChannel.LiftStrengthGain) || !(__0 > 0)) return;
        var scale = Compose(ModChannel.LiftStrengthGain, 1f);
        if (!float.IsFinite(scale)) return;
        _liftFrom = __0;
        __0 *= Math.Max(0f, scale);
        _liftTo = __0;
    }

    // The local player's vitality only; the ceiling is set again every frame, so it follows the channel within a frame and
    // is the game's own again once the last modifier goes.
    private static void BeforeVitality(Vitals __instance, ref float __0)
    {
        if (!IsActive(ModChannel.StaminaCap) || !(__0 > 0) || __instance.Pointer != NativeSinks.LocalVitals) return;
        var scale = Compose(ModChannel.StaminaCap, 1f);
        if (!float.IsFinite(scale)) return;
        _capFrom = __0;
        __0 *= Math.Clamp(scale, 0f, 1f);
        _capTo = __0;
    }

    private static bool TryDescribeScalar(ModChannel channel, out string text)
    {
        text = channel switch
        {
            ModChannel.StaminaCap => Scalar("scales the stamina ceiling the game sets each frame (Vitals.SetVitality)", _capHooked, _capFrom,
                _capTo, "ceiling"),
            ModChannel.SwingStaminaCost => Scalar("scales each swing's stamina cost (PlayerStats.OnSwingWeapon)", _swingHooked, _swingFrom, _swingTo,
                "swing"),
            ModChannel.LiftStrengthGain => Scalar("scales the strength a lift gives (Vitals.GainStrength inside GainStrengthFromLiftingItem)",
                _liftHooked, _liftFrom, _liftTo, "lift"),
            _ => null
        };
        return text != null;
    }

    private static string Scalar(string what, bool hooked, float from, float to, string last)
    {
        if (!hooked || _scalarHarmony == null) return what + "; not hooked (Harmony isn't available in this game build)";
        return what + (float.IsNaN(from) ? "; nothing scaled yet" : "; last " + last + " " + from.ToString("0.###", CultureInfo.InvariantCulture)
            + " -> " + to.ToString("0.###", CultureInfo.InvariantCulture));
    }
}
