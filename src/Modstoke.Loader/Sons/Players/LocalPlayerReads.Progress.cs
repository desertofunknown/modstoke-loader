// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using TheForest.Utils;
using UnityEngine;

namespace Modstoke.Sons
{
    public static partial class LocalPlayerReads
    {
        /// <summary>Most crafted-counter entries a read walks; a larger player state fails without partial counts.</summary>
        public const int MaximumPlayerStateEntries = 8192;

        /// <summary>
        /// Copies the local player's strength progress, the ratings clothing, armour and food add to, the days survived
        /// and the death count on the initialized Unity thread. Stored fields only: no game accessor runs and nothing is
        /// written. False always returns a null snapshot; a snapshot retains no native objects.
        /// </summary>
        /// <remarks>
        /// In multiplayer each client owns these values for its own player, as vanilla does; they are what this game
        /// shows, never a server's record.
        /// </remarks>
        public static bool TryReadProgress(out LocalPlayerProgressSnapshot snapshot, out LocalPlayerReadStatus status)
        {
            snapshot = null;
            try
            {
                status = CheckReadiness();
                if (status != LocalPlayerReadStatus.Success)
                    return false;

                var world = GameRuntime.State;
                if (!world.IsInWorld || !LocalPlayer.IsInWorld)
                {
                    status = LocalPlayerReadStatus.WorldUnavailable;
                    return false;
                }

                var local = LocalPlayer._instance;
                var playerStats = LocalPlayer._Stats_k__BackingField;
                var vitals = LocalPlayer._Vitals_k__BackingField;
                if (!Live(local) || !Live(playerStats) || !Live(vitals)
                    || !Same(local._stats, playerStats) || !Same(local._vitals, vitals)
                    || !Same(playerStats._vitals, vitals))
                {
                    status = LocalPlayerReadStatus.PlayerUnavailable;
                    return false;
                }

                int frame = Time.frameCount;
                var read = new LocalPlayerProgressSnapshot(frame, vitals._currentStrengthLevel, vitals._maxStrengthLevel,
                    vitals._currentStrength, vitals._requiredCurrentStrengthPerLevel, vitals._strengthBoostModifier,
                    playerStats._stealthRating, playerStats._treeCutDamageMultiplier, playerStats._thermalRating,
                    playerStats._comfortRating, playerStats._waterResistRating, playerStats.DaySurvived,
                    playerStats._playerDeathCount);
                if (!float.IsFinite(read.CurrentStrength) || !float.IsFinite(read.RequiredStrength)
                    || !float.IsFinite(read.StrengthBoost) || !float.IsFinite(read.StealthRating)
                    || !float.IsFinite(read.TreeCutDamageMultiplier) || !float.IsFinite(read.ThermalRating)
                    || !float.IsFinite(read.ComfortRating) || !float.IsFinite(read.WaterResistRating)
                    || read.StrengthLevel < 0 || read.MaximumStrengthLevel < read.StrengthLevel
                    || read.DaysSurvived < 0 || read.DeathCount < 0)
                {
                    status = LocalPlayerReadStatus.InvalidState;
                    return false;
                }

                var currentWorld = GameRuntime.State;
                if (!currentWorld.IsInWorld || currentWorld.WorldEventCount != world.WorldEventCount
                    || !LocalPlayer.IsInWorld || frame != Time.frameCount
                    || !Same(local, LocalPlayer._instance)
                    || !Same(playerStats, LocalPlayer._Stats_k__BackingField)
                    || !Same(vitals, LocalPlayer._Vitals_k__BackingField))
                {
                    status = LocalPlayerReadStatus.ContextChanged;
                    return false;
                }
                status = CheckReadiness();
                if (status != LocalPlayerReadStatus.Success)
                    return false;

                snapshot = read;
                return true;
            }
            catch (Exception)
            {
                status = LocalPlayerReadStatus.Failed;
                return false;
            }
        }

        /// <summary>
        /// Counts what the local player's saved state says they have crafted: the kinds of item and the total made, from
        /// the game's per-item crafted counters. Stored entries only, on the initialized Unity thread.
        /// </summary>
        /// <remarks>
        /// The counters go back to the start of the save, printing included, and walking them costs a string per entry, so
        /// read them once, as when seeding, not every frame.
        /// </remarks>
        public static bool TryReadCraftedCounts(out LocalCraftedCounts counts, out LocalPlayerReadStatus status)
        {
            counts = default;
            try
            {
                status = CheckReadiness();
                if (status != LocalPlayerReadStatus.Success)
                    return false;

                var world = GameRuntime.State;
                if (!world.IsInWorld || !LocalPlayer.IsInWorld)
                {
                    status = LocalPlayerReadStatus.WorldUnavailable;
                    return false;
                }

                var state = global::Sons.Player.PlayerState._instance;
                var entries = Live(state) ? state._data?._entries : null;
                if (!Live(entries))
                {
                    status = LocalPlayerReadStatus.PlayerUnavailable;
                    return false;
                }

                int frame = Time.frameCount, count = entries.Count;
                if (count > MaximumPlayerStateEntries)
                {
                    status = LocalPlayerReadStatus.StatLimitExceeded;
                    return false;
                }

                // The game keys each counter "crafted." and the item id, and keeps it as an int entry.
                var prefix = global::Sons.Player.PlayerState.CraftedKeyPrefix;
                int kinds = 0;
                long total = 0;
                for (int index = 0; index < count; index++)
                {
                    var entry = entries[index];
                    if (entry is null || entry.SettingType != global::Sons.Settings.SettingType.Int || entry.IntValue <= 0)
                        continue;
                    var name = entry.Name;
                    if (name == null || !name.StartsWith(prefix, StringComparison.Ordinal))
                        continue;
                    kinds++;
                    total += entry.IntValue;
                }

                if (!GameRuntime.State.IsInWorld || GameRuntime.State.WorldEventCount != world.WorldEventCount
                    || frame != Time.frameCount || !Same(state, global::Sons.Player.PlayerState._instance) || entries.Count != count)
                {
                    status = LocalPlayerReadStatus.ContextChanged;
                    return false;
                }

                counts = new LocalCraftedCounts(kinds, (int)Math.Min(total, int.MaxValue));
                status = LocalPlayerReadStatus.Success;
                return true;
            }
            catch (Exception)
            {
                status = LocalPlayerReadStatus.Failed;
                return false;
            }
        }
    }

    /// <summary>
    /// Copied local progress fields: raw stored values, not values the game would compute for display, and not an
    /// authority decision.
    /// </summary>
    public sealed class LocalPlayerProgressSnapshot
    {
        internal LocalPlayerProgressSnapshot(int frame, int strengthLevel, int maximumStrengthLevel, float currentStrength,
            float requiredStrength, float strengthBoost, float stealthRating, float treeCutDamageMultiplier, float thermalRating,
            float comfortRating, float waterResistRating, float daysSurvived, int deathCount)
        {
            Frame = frame;
            StrengthLevel = strengthLevel;
            MaximumStrengthLevel = maximumStrengthLevel;
            CurrentStrength = currentStrength;
            RequiredStrength = requiredStrength;
            StrengthBoost = strengthBoost;
            StealthRating = stealthRating;
            TreeCutDamageMultiplier = treeCutDamageMultiplier;
            ThermalRating = thermalRating;
            ComfortRating = comfortRating;
            WaterResistRating = waterResistRating;
            DaysSurvived = float.IsFinite(daysSurvived) ? (int)daysSurvived : -1;
            DeathCount = deathCount;
            ObservedAt = DateTimeOffset.UtcNow;
        }

        public int Frame { get; }
        /// <summary>Read completion time, not a simulation or replication timestamp.</summary>
        public DateTimeOffset ObservedAt { get; }
        /// <summary>Vitals._currentStrengthLevel: the game's own strength level, from 1.</summary>
        public int StrengthLevel { get; }
        /// <summary>Vitals._maxStrengthLevel, where strength stops gaining.</summary>
        public int MaximumStrengthLevel { get; }
        /// <summary>Vitals._currentStrength: strength gathered toward the next level.</summary>
        public float CurrentStrength { get; }
        /// <summary>Vitals._requiredCurrentStrengthPerLevel: the strength the next level needs.</summary>
        public float RequiredStrength { get; }
        /// <summary>Vitals._strengthBoostModifier, which scales strength gains when it differs from its default.</summary>
        public float StrengthBoost { get; }
        /// <summary>PlayerStats._stealthRating, before the game clamps it.</summary>
        public float StealthRating { get; }
        /// <summary>PlayerStats._treeCutDamageMultiplier.</summary>
        public float TreeCutDamageMultiplier { get; }
        /// <summary>PlayerStats._thermalRating, before the wetness penalty.</summary>
        public float ThermalRating { get; }
        /// <summary>PlayerStats._comfortRating, before the game clamps it.</summary>
        public float ComfortRating { get; }
        /// <summary>PlayerStats._waterResistRating, before the game clamps it.</summary>
        public float WaterResistRating { get; }
        /// <summary>PlayerStats.DaySurvived: whole days on the game's clock, as the game counts survival.</summary>
        public int DaysSurvived { get; }
        /// <summary>PlayerStats._playerDeathCount.</summary>
        public int DeathCount { get; }
    }

    /// <summary>The local player's crafted counters, summed.</summary>
    /// <param name="Kinds">How many different items they have crafted.</param>
    /// <param name="Total">How many items they have crafted in all.</param>
    public readonly record struct LocalCraftedCounts(int Kinds, int Total);
}
