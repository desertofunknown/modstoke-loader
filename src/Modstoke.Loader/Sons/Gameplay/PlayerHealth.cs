// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using global::Sons.Player.Stats;
using global::Sons.Settings;
using TheForest.Utils;
using UnityEngine;

namespace Modstoke.Sons.Gameplay;

/// <summary>Health taken from this machine's player over time, as bleeding or poison would.</summary>
/// <remarks>
/// Game thread only. It works the way the game takes its own starvation and thirst damage: health and the target its
/// regeneration climbs to fall together, and at zero the game's own death check runs, so being downed in multiplayer,
/// the death screen and god mode all behave as for the game's own damage. No hit reaction plays. A mod calls it on the
/// player's own machine, as the game applies its own vitals there; a server decides what is owed and tells that machine.
/// </remarks>
public static class PlayerHealth
{
    /// <summary>Takes up to <paramref name="amount"/> health; returns what was taken.</summary>
    /// <returns>0 with no player in the world, in god mode, after death, or when health is already at its floor.</returns>
    public static float Take(float amount)
    {
        if (!(amount > 0) || !float.IsFinite(amount) || Cheats.GodModeEnabled) return 0f;
        var stats = LocalPlayer._Stats_k__BackingField;
        var vitals = LocalPlayer._Vitals_k__BackingField;
        if (!Live(stats) || !Live(vitals) || vitals._hasDied) return 0f;
        var health = vitals._health;
        if (health == null || health.WasCollected) return 0f;
        var before = health._currentValue;
        var after = Math.Max(health._min, before - amount);
        if (!(after < before)) return 0f;
        health._currentValue = after;
        var sickness = vitals._sickness is { WasCollected: false } sick ? sick._currentValue : 0f;
        vitals._targetHealth = Math.Min(after, health._max - sickness);
        if (after <= Mathf.Epsilon) stats.CheckDeath(DeathType.Unknown);
        return before - after;
    }

    private static bool Live(UnityEngine.Object value) => value is not null && !value.WasCollected && value;
}
