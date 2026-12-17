// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Globalization;
using Sons.StatSystem;
using TheForest.Utils;
using TheForest.Utils.Settings;

namespace Modstoke.Sons.Gameplay;

public static partial class PlayerModifiers
{
    /// <summary>Writes the composed channels into the local player's fields; called first in PlayerStats.Update.</summary>
    internal static void ApplyNative(PlayerStats stats) => NativeSinks.Apply(stats);

    internal static void ResetNative() => NativeSinks.Reset();

    // The game fields each channel writes on the local player, with what the game itself holds in each. Ratings and tree
    // damage change by the game's own adds and subtracts (clothing, armour, food, the crash intro, a chop-boost item), in
    // place on whatever the field holds, so a change seen since our last write is the game's delta. External wetness and
    // the rest multiplier are set outright by the game (rain and water, sleep), so a change seen there is the game's new
    // value. Health regeneration is the game's survival setting for health a second, which the game reads only for the
    // local player's vitals; it outlives the player, so ours comes out of it when the world closes.
    private static class NativeSinks
    {
        private const int AwakeSlot = 0, AsleepSlot = 1;
        private static readonly ModChannel[] Single = { ModChannel.ThermalRating, ModChannel.WaterResistRating, ModChannel.ComfortRating,
            ModChannel.StealthRating, ModChannel.TreeCutDamage, ModChannel.StaminaRegen, ModChannel.ExternalWetness, ModChannel.HealthRegen };
        private static readonly Slot[] Fields = new Slot[(int)ModChannel.ExternalWetness + 1];
        private static readonly Slot[] Rest = { new(), new() };
        private static IntPtr _stats, _vitals;
        private static StatOverride _restAwake, _restAsleep;

        private sealed class Slot
        {
            // In double, so a run of the game's adds and subtracts lands back where the game alone would have it.
            internal double Own;
            internal float Written;
            internal bool Held;
        }

        static NativeSinks()
        {
            foreach (var channel in Single) Fields[(int)channel] = new Slot();
        }

        internal static bool Writes(ModChannel channel) => channel == ModChannel.RestRegen
            || (uint)channel < (uint)Fields.Length && Fields[(int)channel] != null;

        internal static void Apply(PlayerStats stats)
        {
            if (stats.Pointer != _stats)
            {
                Reset();
                _stats = stats.Pointer;
            }
            if (LocalVitals == IntPtr.Zero && IsActive(ModChannel.StaminaCap))
            {
                var vitals = stats._vitals;
                if (Live(vitals)) LocalVitals = vitals.Pointer;
            }
            foreach (var channel in Single)
                if (IsActive(channel)) Sync(stats, channel, Fields[(int)channel]);
            if (IsActive(ModChannel.RestRegen) && FindRest(stats))
            {
                SyncRest(_restAwake, Rest[AwakeSlot]);
                SyncRest(_restAsleep, Rest[AsleepSlot]);
            }
        }

        /// <summary>The last modifier on a channel went: its field gets the game's own value back at once.</summary>
        internal static void Release(ModChannel channel)
        {
            var stats = LocalPlayer._Stats_k__BackingField;
            var live = Live(stats) && stats.Pointer == _stats;
            if (channel == ModChannel.RestRegen)
            {
                // The override sets are the game's shared assets, so they are put back whether or not the player is about.
                if (live) FindRest(stats);
                ReturnRest();
                return;
            }
            if (!Writes(channel)) return;
            var slot = Fields[(int)channel];
            if (channel == ModChannel.HealthRegen)
            {
                ReturnSetting(slot);
                return;
            }
            if (live && slot.Held)
            {
                var read = Read(stats, channel);
                if (read != slot.Written) Own(slot, read, channel);
                Write(stats, channel, (float)slot.Own);
            }
            slot.Held = false;
        }

        internal static bool TryGetOwn(ModChannel channel, out float own)
        {
            own = 0;
            if (!Writes(channel)) return false;
            if (channel == ModChannel.RestRegen)
            {
                own = Rest[AwakeSlot].Held ? (float)Rest[AwakeSlot].Own : 1f;
                return true;
            }
            var slot = Fields[(int)channel];
            if (slot.Held)
            {
                own = (float)slot.Own;
                return true;
            }
            var stats = LocalPlayer._Stats_k__BackingField;
            if (!Live(stats) && channel != ModChannel.HealthRegen) return false;
            own = Read(stats, channel);
            return true;
        }

        internal static bool TryDescribe(ModChannel channel, out string text)
        {
            text = null;
            var stats = LocalPlayer._Stats_k__BackingField;
            if (!Writes(channel) || !Live(stats)) return false;
            if (channel == ModChannel.RestRegen)
            {
                if (!FindRest(stats)) return false;
                text = "game fields: awake " + G(_restAwake._regenRateMultiplier) + ", asleep " + G(_restAsleep._regenRateMultiplier)
                    + " (the game alone " + G((float)Rest[AwakeSlot].Own) + " / " + G((float)Rest[AsleepSlot].Own) + ")";
                return true;
            }
            var slot = Fields[(int)channel];
            text = "game field " + FieldName(channel) + " " + G(Read(stats, channel)) + (slot.Held ? " (the game alone " + G((float)slot.Own) + ")" : "");
            return true;
        }

        // A world closing or a new player: the rest multiplier lives in assets that outlast both, so ours comes out of
        // them first; the rating fields belong to the old player and go with it.
        internal static void Reset()
        {
            ReturnRest();
            ReturnSetting(Fields[(int)ModChannel.HealthRegen]);
            foreach (var slot in Fields)
                if (slot != null) slot.Held = false;
            _stats = _vitals = LocalVitals = IntPtr.Zero;
            _restAwake = _restAsleep = null;
        }

        /// <summary>The local player's Vitals while StaminaCap is modified, found from PlayerStats.Update ahead of the
        /// vitality it sets.</summary>
        internal static IntPtr LocalVitals { get; private set; }

        private static void ReturnRest()
        {
            Return(_restAwake, Rest[AwakeSlot]);
            Return(_restAsleep, Rest[AsleepSlot]);
            Rest[AwakeSlot].Held = Rest[AsleepSlot].Held = false;
        }

        private static void Sync(PlayerStats stats, ModChannel channel, Slot slot)
        {
            var read = Read(stats, channel);
            if (!slot.Held)
            {
                slot.Own = read;
                slot.Held = true;
            }
            else if (read != slot.Written) Own(slot, read, channel);
            var final = Clamp(channel, Compose(channel, (float)slot.Own));
            if (read != final) Write(stats, channel, final);
            slot.Written = final;
        }

        private static void Own(Slot slot, float read, ModChannel channel)
        {
            if (channel is ModChannel.ExternalWetness or ModChannel.HealthRegen) slot.Own = read;
            else slot.Own += (double)read - slot.Written;
        }

        private static void ReturnSetting(Slot slot)
        {
            var survival = GameSettings.Survival;
            if (slot.Held && survival is { WasCollected: false } && survival.HealthRegenPerSecond == slot.Written)
                survival.HealthRegenPerSecond = (float)slot.Own;
            slot.Held = false;
        }

        private static void SyncRest(StatOverride rest, Slot slot)
        {
            var read = rest._regenRateMultiplier;
            if (!slot.Held || read != slot.Written) slot.Own = read;
            slot.Held = true;
            var final = Math.Max(0f, Compose(ModChannel.RestRegen, (float)slot.Own));
            if (read != final) rest._regenRateMultiplier = final;
            slot.Written = final;
        }

        private static void Return(StatOverride rest, Slot slot)
        {
            if (!slot.Held || rest == null || rest.WasCollected || rest._regenRateMultiplier != slot.Written) return;
            rest._regenRateMultiplier = (float)slot.Own;
        }

        // Rested's override in the awake and the asleep set. The game sets the asleep multiplier from comfort when the
        // player lies down and puts it back to 1 on waking, both through the same field.
        private static bool FindRest(PlayerStats stats)
        {
            var vitals = stats._vitals;
            if (!Live(vitals)) return false;
            if (vitals.Pointer == _vitals && _restAwake != null && _restAsleep != null) return true;
            ReturnRest();
            _vitals = vitals.Pointer;
            var name = vitals._rested?.GetName();
            _restAwake = Find(vitals._playerAwakeStatOverrides, name);
            _restAsleep = Find(vitals._playerAsleepStatOverrides, name);
            return _restAwake != null && _restAsleep != null;
        }

        private static StatOverride Find(StatOverrideSet set, string name)
        {
            var list = Live(set) ? set._stats : null;
            if (list == null || name == null) return null;
            for (var i = 0; i < list.Count; i++)
                if (list[i] != null && list[i].IsType(name)) return list[i];
            return null;
        }

        private static float Read(PlayerStats stats, ModChannel channel) => channel switch
        {
            ModChannel.ThermalRating => stats._thermalRating,
            ModChannel.WaterResistRating => stats._waterResistRating,
            ModChannel.ComfortRating => stats._comfortRating,
            ModChannel.StealthRating => stats._stealthRating,
            ModChannel.TreeCutDamage => stats._treeCutDamageMultiplier,
            ModChannel.StaminaRegen => stats._staminaRecoverRate,
            ModChannel.ExternalWetness => stats._externalWetnessLevel,
            ModChannel.HealthRegen => GameSettings.Survival is { WasCollected: false } survival ? survival.HealthRegenPerSecond : 0f,
            _ => 0f
        };

        // Fields are written directly rather than through Modify*: the game's own Modify is a plain add, and an add of
        // the difference doesn't always land on the exact value.
        private static void Write(PlayerStats stats, ModChannel channel, float value)
        {
            switch (channel)
            {
                case ModChannel.ThermalRating: stats._thermalRating = value; break;
                case ModChannel.WaterResistRating: stats._waterResistRating = value; break;
                case ModChannel.ComfortRating: stats._comfortRating = value; break;
                case ModChannel.StealthRating: stats._stealthRating = value; break;
                case ModChannel.TreeCutDamage: stats._treeCutDamageMultiplier = value; break;
                case ModChannel.StaminaRegen: stats._staminaRecoverRate = value; break;
                case ModChannel.ExternalWetness: stats._externalWetnessLevel = value; break;
                case ModChannel.HealthRegen:
                    if (GameSettings.Survival is { WasCollected: false } survival) survival.HealthRegenPerSecond = value;
                    break;
            }
        }

        private static float Clamp(ModChannel channel, float value) => channel switch
        {
            ModChannel.ExternalWetness => Math.Clamp(value, 0f, 1f),
            ModChannel.StaminaRegen or ModChannel.TreeCutDamage or ModChannel.HealthRegen => Math.Max(0f, value),
            _ => value
        };

        private static string FieldName(ModChannel channel) => channel switch
        {
            ModChannel.ThermalRating => "_thermalRating",
            ModChannel.WaterResistRating => "_waterResistRating",
            ModChannel.ComfortRating => "_comfortRating",
            ModChannel.StealthRating => "_stealthRating",
            ModChannel.TreeCutDamage => "_treeCutDamageMultiplier",
            ModChannel.StaminaRegen => "_staminaRecoverRate",
            ModChannel.HealthRegen => "GameSettings.Survival.HealthRegenPerSecond",
            _ => "_externalWetnessLevel"
        };

        private static string G(float value) => value.ToString("R", CultureInfo.InvariantCulture);

        private static bool Live(UnityEngine.Object value) => value is not null && !value.WasCollected && value;
    }
}
