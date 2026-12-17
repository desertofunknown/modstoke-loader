// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using global::Sons.Settings;
using TheForest.Utils;
using SleepingManager = global::Sons.Gameplay.SleepingManager;

namespace Modstoke.Sons.Gameplay;

/// <summary>The game's own vitals a mod can change on this machine's player.</summary>
public enum Vital : byte
{
    /// <summary>Hunger: 0 starving, the game's maximum full.</summary>
    Fullness,
    /// <summary>Thirst: 0 dehydrated, the game's maximum quenched.</summary>
    Hydration,
    /// <summary>The game's energy bar (its rested stat).</summary>
    Rest,
    /// <summary>The game's sickness: maximum health is lowered by it, and the game's wrist display shows it.</summary>
    Sickness
}

/// <summary>Hunger, thirst, energy and sickness of this machine's player, changed as the game's own food and illness change them.</summary>
/// <remarks>
/// Game thread only. A mod calls it on the player's own machine, where the game keeps these; a server decides what is owed
/// and tells that machine, as with <see cref="PlayerHealth"/>. The values stay within the game's bounds, so the game's own
/// hunger and thirst damage, its sickness cap on health and its warnings follow. Losses and new sickness are refused in god
/// mode and after death; gains and cures are not.
/// </remarks>
public static class PlayerVitals
{
    /// <summary>The vital now, or NaN with no player in the world.</summary>
    public static float Get(Vital vital) => Stat(vital) is { } stat ? stat._currentValue : float.NaN;

    /// <summary>The vital's maximum, or NaN with no player in the world.</summary>
    public static float Max(Vital vital) => Stat(vital) is { } stat ? stat._max : float.NaN;

    /// <summary>Changes the vital by <paramref name="delta"/> within its bounds; returns the change made.</summary>
    public static float Change(Vital vital, float delta)
    {
        if (delta == 0 || !float.IsFinite(delta) || Stat(vital) is not { } stat) return 0f;
        // Sickness is the one that hurts going up; the others hurt going down.
        var harm = vital == Vital.Sickness ? delta > 0 : delta < 0;
        if (harm && (Cheats.GodModeEnabled || LocalPlayer._Vitals_k__BackingField._hasDied)) return 0f;
        var before = stat._currentValue;
        var after = Math.Clamp(before + delta, stat._min, stat._max);
        if (after == before) return 0f;
        stat._currentValue = after;
        return after - before;
    }

    /// <summary>Starts the game's own sleep where this machine's player stands, as a bed or a shelter does: the fade, the time
    /// it skips and what it restores. False when the game allows no sleep now (too soon after the last one, an enemy close).</summary>
    /// <remarks>For a mod's own beds and for tests. The sleep raises <see cref="GameplayEventKind.Slept"/> on waking as any other.</remarks>
    public static bool TrySleep()
    {
        var vitals = LocalPlayer._Vitals_k__BackingField;
        if (vitals is null || vitals.WasCollected || !vitals || vitals._hasDied || !SleepingManager.CanSleep()) return false;
        SleepingManager.DoSleep();
        return true;
    }

    private static global::Sons.StatSystem.Stat Stat(Vital vital)
    {
        var vitals = LocalPlayer._Vitals_k__BackingField;
        if (vitals is null || vitals.WasCollected || !vitals) return null;
        global::Sons.StatSystem.Stat stat = vital switch
        {
            Vital.Fullness => vitals._fullness,
            Vital.Hydration => vitals._hydration,
            Vital.Rest => vitals._rested,
            _ => vitals._sickness
        };
        return stat is null || stat.WasCollected ? null : stat;
    }
}
