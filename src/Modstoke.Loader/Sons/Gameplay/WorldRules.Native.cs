// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using Modstoke.Loader;
using global::Sons.Gameplay.GameSetup;
using Il2CppStrings = Il2CppSystem.Collections.Generic.List<string>;

namespace Modstoke.Sons.Gameplay;

/// <summary>The game's own world rules as registry entries. Storage and replication stay the game's.</summary>
/// <remarks>
/// Values are read and written in the game's setup store, so a world starts exactly as from the game's own page. In
/// play only the multiplayer rules change, through the game's admin command as the native page does; the rest are
/// fixed once the world exists.
/// </remarks>
internal static class NativeRules
{
    internal const string Prefix = "game.";
    private static readonly List<Native> All = new();
    private static readonly Dictionary<string, Native> ById = new(StringComparer.Ordinal);
    private static bool _registered;

    /// <summary>One native rule. Choices come from the game's own lists; a switch reads and writes a bool.</summary>
    internal sealed record Native(string Id, string Tab, string Section, Func<string> Key, Func<string> Default,
        Func<Il2CppStrings> Choices, Func<bool> SwitchDefault = null, Func<bool> ReadSwitch = null, Action<bool> WriteSwitch = null,
        bool Multiplayer = false, bool Creative = false, bool Live = false)
    {
        internal bool IsSwitch => SwitchDefault != null;
        internal string RuleId => Prefix + Id;
    }

    internal static IReadOnlyList<Native> Rules
    {
        get
        {
            EnsureRegistered();
            return All;
        }
    }

    internal static void EnsureRegistered()
    {
        if (_registered) return;
        _registered = true;
        try
        {
            Add(new("startingSeason", "world", "seasons", () => GameSetupManager.StartingSeasonKey,
                () => GameSetupManager.DefaultStartingSeasonSettingValue, () => GameSetupManager.StartingSeasonSettings));
            Add(new("seasonLength", "world", "seasons", () => GameSetupManager.SeasonLengthKey,
                () => GameSetupManager.DefaultSeasonLengthSettingValue, () => GameSetupManager.SeasonLengthSettings));
            Add(new("dayLength", "world", "seasons", () => GameSetupManager.DayLengthKey,
                () => GameSetupManager.DefaultDayLengthSettingValue, () => GameSetupManager.DayLengthSettings));
            Add(new("precipitation", "world", "seasons", () => GameSetupManager.PrecipitationFrequencyKey,
                () => GameSetupManager.DefaultPrecipitationFrequencySettingValue, () => GameSetupManager.PrecipitationFrequencySettings));
            Add(new("statsDamage", "survival", "player", () => GameSetupManager.PlayerStatsDamageKey,
                () => GameSetupManager.DefaultPlayerStatsDamageSettingValue, () => GameSetupManager.PlayerStatsDamageSettings));
            Add(new("consumables", "survival", "player", () => GameSetupManager.ConsumableEffectsKey,
                () => GameSetupManager.DefaultConsumableEffectsSettingValue, () => GameSetupManager.ConsumableEffectsSettings));
            Add(new("sleepingDelay", "survival", "player", () => GameSetupManager.SleepingDelayKey,
                () => GameSetupManager.DefaultSleepingDelaySettingValue, () => GameSetupManager.SleepingDelaySettings));
            Add(new("coldPenalties", "survival", "player", () => GameSetupManager.ColdPenaltiesKey,
                () => GameSetupManager.DefaultColdPenaltiesSettingValue, () => GameSetupManager.ColdPenaltiesSettings));
            Add(new("recovery", "survival", "player", () => GameSetupManager.StatRegenerationPenaltyKey,
                () => GameSetupManager.DefaultStatRegenerationPenaltySettingValue, () => GameSetupManager.StatRegenerationPenaltySettings));
            Add(Switch("pausedInInventory", "survival", "player", () => GameSetupManager.PausedInInventoryKey,
                () => GameSetupManager.DefaultPausedInInventorySettingValue));
            Add(Switch("lessFood", "survival", "supplies", () => GameSetupManager.ReducedFoodInContainersKey,
                () => GameSetupManager.DefaultReducedFoodInContainersSettingValue));
            Add(Switch("lessAmmo", "survival", "supplies", () => GameSetupManager.ReducedAmmoInContainersKey,
                () => GameSetupManager.DefaultReducedAmmoInContainersSettingValue));
            Add(Switch("noRefill", "survival", "supplies", () => GameSetupManager.SingleUseContainersKey,
                () => GameSetupManager.DefaultSingleUseContainersSettingValue));
            Add(new("buildingStrength", "survival", "building", () => GameSetupManager.BuildingResistanceKey,
                () => GameSetupManager.DefaultBuildingResistanceSettingValue, () => GameSetupManager.BuildingResistanceSettings));
            Add(Switch("ownTraps", "survival", "building", () => GameSetupManager.PlayersTriggerTrapsKey,
                () => GameSetupManager.DefaultPlayersTriggerTrapsSettingValue));
            Add(Switch("enemies", "enemies", "enemies", () => GameSetupManager.VailEnemySpawnKey,
                () => GameSetupManager.DefaultEnemySpawnSettingValue));
            Add(new("enemyHealth", "enemies", "enemies", () => GameSetupManager.VailEnemyHealthKey,
                () => GameSetupManager.DefaultVailEnemyHealthSettingValue, () => GameSetupManager.VailEnemyHealthSettings));
            Add(new("enemyDamage", "enemies", "enemies", () => GameSetupManager.VailEnemyDamageKey,
                () => GameSetupManager.DefaultVailEnemyDamageSettingValue, () => GameSetupManager.VailEnemyDamageSettings));
            Add(new("enemyArmor", "enemies", "enemies", () => GameSetupManager.VailEnemyArmourKey,
                () => GameSetupManager.DefaultVailEnemyArmourSettingValue, () => GameSetupManager.VailEnemyArmourSettings));
            Add(new("enemyAggression", "enemies", "enemies", () => GameSetupManager.VailEnemyAggressionKey,
                () => GameSetupManager.DefaultVailEnemyAggressionSettingValue, () => GameSetupManager.VailEnemyAggressionSettings));
            Add(new("searchParties", "enemies", "enemies", () => GameSetupManager.VailEnemySearchPartiesKey,
                () => GameSetupManager.DefaultVailEnemySearchPartiesValue, () => GameSetupManager.VailEnemySearchPartiesSettings));
            Add(new("animals", "enemies", "animals", () => GameSetupManager.VailAnimalSpawnRateKey,
                () => GameSetupManager.DefaultVailAnimalSpawnRateSettingValue, () => GameSetupManager.VailAnimalSpawnRateSettings));
            Add(Switch("cheats", "rules", "multiplayer", () => GameSetupManager.MultiplayerCheatsKey,
                () => GameSetupManager.DefaultMultiplayerCheatsSettingValue) with { Multiplayer = true, Live = true });
            Add(new Native("pvpDamage", "rules", "multiplayer", () => GameSetupManager.PvpDamageKey,
                () => GameSetupManager.DefaultPvpDamageSettingValue, () => GameSetupManager.PvpDamageSettings) { Multiplayer = true, Live = true });
            Add(Switch("creative", "rules", "creative", () => GameSetupManager.CreativeModeKey,
                () => GameSetupManager.DefaultCreativeModeSettingValue) with { Creative = true });
            Add(Switch("immortal", "rules", "creative", () => GameSetupManager.PlayersGodModeKey,
                () => GameSetupManager.DefaultPlayersGodModeSettingValue) with { Creative = true });
            Add(new Native("placeFullLoad", "rules", "creative", null, null, null,
                () => GameSetupManager.DefaultFreeFormForcePlaceFullLoadSettingValue,
                GameSetupManager.GetFreeFormForcePlaceFullLoadSetting, GameSetupManager.SetFreeFormForcePlaceFullLoadSetting) { Creative = true });
            Add(new Native("noCuttings", "rules", "creative", null, null, null,
                () => GameSetupManager.DefaultConstructionSkipCuttingsSpawnSettingValue,
                GameSetupManager.GetConstructionSkipCuttingsSpawnSetting, GameSetupManager.SetConstructionSkipCuttingsSpawnSetting) { Creative = true });
            Add(Switch("oneHitTrees", "rules", "creative", () => GameSetupManager.OneHitToCutTreesKey,
                () => GameSetupManager.DefaultOneHitToCutTreesSettingValue) with { Creative = true });
        }
        catch (Exception error)
        {
            RuntimeEntryPoint.LogSource?.LogWarning("Rules: the game's own rules could not all be read (" + error.GetType().Name + ").");
        }
    }

    internal static bool TryFind(string ruleId, out Native native) => ById.TryGetValue(ruleId ?? "", out native);

    internal static bool TryGet(string ruleId, out string value)
    {
        value = null;
        if (ruleId == null || !ruleId.StartsWith(Prefix, StringComparison.Ordinal)) return false;
        EnsureRegistered();
        if (!ById.TryGetValue(ruleId, out var native)) return false;
        value = native.IsSwitch ? ReadSwitch(native) ? "on" : "off" : GameSetupManager.GetSetting(native.Key(), native.Default());
        return true;
    }

    internal static bool ReadSwitch(Native native) =>
        native.ReadSwitch?.Invoke() ?? GameSetupManager.GetSetting(native.Key(), native.SwitchDefault());

    internal static void WriteSwitch(Native native, bool on)
    {
        if (native.WriteSwitch != null) native.WriteSwitch(on);
        else GameSetupManager.SetSetting(native.Key(), on);
    }

    internal static RuleSetResult TrySet(string ruleId, string value, RuleActor actor)
    {
        EnsureRegistered();
        if (!ById.TryGetValue(ruleId, out var native) || !WorldRules.TryFind(ruleId, out var def))
            return new RuleSetResult(RuleSetStatus.UnknownRule, "There is no rule called " + ruleId + ".");
        if (!def.Allows(value))
            return new RuleSetResult(RuleSetStatus.InvalidValue, value + " is not one of " + string.Join(", ", def.Choices) + ".");
        // A player's own game sends its admin command itself, and the server checks the role there. A request that
        // arrives as a player intent instead would run the command with the host's authority, so it is refused.
        if (actor.Kind == RuleActorKind.Player)
            return new RuleSetResult(RuleSetStatus.NotAllowed, LocalizationStartup.Text.Get("rules.refusedAdmin",
                ("rule", LocalizationStartup.Text[def.NameKey])));
        if (GameRuntime.IsWorldLoaded)
        {
            if (!native.Live)
                return new RuleSetResult(RuleSetStatus.CreationOnly, "This rule is chosen when the world is created.");
            // Live native rules go through the game's admin command, which checks the sender's role itself.
            if (native.Id == "cheats") global::Modstoke.Loader.PlayersHost.SetCheats(value == "on");
            else global::Modstoke.Loader.PlayersHost.SetPvpDamage(value);
            return new RuleSetResult(RuleSetStatus.Sent, null);
        }
        if (native.IsSwitch) WriteSwitch(native, value == "on");
        else GameSetupManager.SetSetting(native.Key(), value);
        return new RuleSetResult(RuleSetStatus.Applied, null);
    }

    private static Native Switch(string id, string tab, string section, Func<string> key, Func<bool> @default)
        => new(id, tab, section, key, null, null, @default);

    private static void Add(Native native)
    {
        string[] choices;
        if (native.IsSwitch) choices = RuleDef.SwitchChoices;
        else
        {
            var list = native.Choices();
            var values = new List<string>();
            for (var i = 0; list != null && i < list.Count; i++)
                if (!string.IsNullOrEmpty(list[i])) values.Add(list[i]);
            if (values.Count == 0) return;
            choices = values.ToArray();
        }
        All.Add(native);
        ById[native.RuleId] = native;
        WorldRules.Add(new RuleDef(native.RuleId, "game", "custom.item." + native.Id + ".name", "custom.item." + native.Id + ".about",
            native.IsSwitch ? RuleKind.Switch : RuleKind.Choice, choices, null,
            native.Live ? RuleChange.LiveAdminOnly : RuleChange.CreationOnly, false, Section: native.Section));
    }
}
