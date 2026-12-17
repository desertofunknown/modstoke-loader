// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

namespace Modstoke.Sons.Gameplay;

/// <summary>The player values gameplay mods may modify, each with one owner that writes it into the game.</summary>
/// <remarks>
/// Values are fixed: new channels are appended, none is renumbered. Ratings, regen and tree damage go through
/// <c>PlayerModifiers</c>, which also scales each swing's stamina cost and each lift's strength as the game passes them;
/// <see cref="MeleeDamage"/> goes through <see cref="Combat.CombatMath"/> on both sides. The companion channels have no
/// game field: the authority reads them with <c>Effects.Evaluate</c>. The speed channels are multipliers on the velocity
/// the player's controller asks for (walking with crouching, running, swimming); JumpStaminaCost is reserved.
/// </remarks>
public enum ModChannel : ushort
{
    ThermalRating = 0,
    WaterResistRating = 1,
    ComfortRating = 2,
    StealthRating = 3,
    TreeCutDamage = 4,
    StrengthBoost = 5,
    RestRegen = 6,
    StaminaRegen = 7,
    HealthRegen = 8,
    WalkSpeed = 9,
    RunSpeed = 10,
    SwimSpeed = 11,
    JumpStaminaCost = 12,
    SwingStaminaCost = 13,
    LiftStrengthGain = 14,
    ConsumableSickness = 15,
    MeleeDamage = 16,
    ExternalWetness = 17,
    /// <summary>Extra queued Get orders Kelvin takes from the player; additive, base 0. No game field: the authority reads it.</summary>
    CompanionQueueSlots = 18,
    /// <summary>How much of a trust loss with Kelvin lands; a multiplier, base 1. No game field: the authority reads it.</summary>
    CompanionTrustLoss = 19,
    /// <summary>The ceiling stamina refills to, the game's vitality from hydration, fullness and rest; a multiplier, base 1.</summary>
    StaminaCap = 20,
    /// <summary>How much an aimed weapon sways; a multiplier, base 1. No game field: whoever holds the weapon handling
    /// outputs reads it with <c>PlayerModifiers.Current</c> (Modstoke Combat's sway).</summary>
    AimSway = 21
}
