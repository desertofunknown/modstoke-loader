// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Linq;
using Modstoke.Localization;
using Modstoke.Sons.Gameplay;
using Sons.Gameplay.GameSetup;

namespace Modstoke.Loader
{
    /// <summary>One Modstoke world rule: its value next to the value its preset gives, which is its default.</summary>
    internal sealed class RuleRow : OptionRow
    {
        private readonly RuleDef _def;
        private readonly bool _readOnly;

        internal RuleRow(RuleDef def, bool readOnly) : base("rule:" + def.Id)
        {
            _def = def;
            _readOnly = readOnly;
            var text = Strings.For(def.Module);
            Name = () => text[def.NameKey];
            About = () => text[def.AboutKey];
            Ready = true;
        }

        private string Current => WorldRules.Get(_def.Id) ?? _def.Default;
        private string Preset => _def.ValueFor(WorldRules.BasePreset);
        internal override bool ReadOnly => _readOnly;
        internal override int Count => _def.Choices.Length;
        internal override int Index => Array.IndexOf(_def.Choices, Current);
        internal override string Value => RuleValues.ChoiceName(_def, Current);
        internal override string DefaultValue => RuleValues.ChoiceName(_def, Preset);
        internal override bool IsDefault => Current == Preset;

        internal override bool Step(int direction, bool wrap)
        {
            var count = _def.Choices.Length;
            var index = Index;
            var next = index < 0 ? 0 : index + direction;
            next = wrap ? (next % count + count) % count : Math.Clamp(next, 0, count - 1);
            return next != index && Set(_def.Choices[next]);
        }

        internal override bool Reset() => !IsDefault && Set(Preset);

        private bool Set(string value)
        {
            var result = WorldRules.TrySet(_def.Id, value, RuleActor.Host);
            if (!result.Succeeded && result.Reason != null) RuleValues.Toast(result.Reason, "rules/refused");
            return result.Status == RuleSetStatus.Applied;
        }
    }

    /// <summary>The preset every Modstoke rule starts from. Changing a rule afterwards shows Custom here.</summary>
    internal sealed class PresetRow : OptionRow
    {
        private static readonly Preset[] Choices = { Preset.Vanilla, Preset.Story, Preset.Standard, Preset.Hard, Preset.Hardcore };
        private readonly bool _readOnly;

        internal PresetRow(bool readOnly) : base("preset")
        {
            _readOnly = readOnly;
            Ready = true;
        }

        internal override bool ReadOnly => _readOnly;
        internal override int Count => Choices.Length;
        internal override int Index => Array.IndexOf(Choices, WorldRules.BasePreset);
        internal override string Value => Text["rules.preset." + WorldRules.Preset.ToString().ToLowerInvariant()];
        internal override string DefaultValue => "";
        internal override bool IsDefault => true;

        internal override bool Step(int direction, bool wrap)
        {
            var index = Index;
            var next = wrap ? ((index + direction) % Choices.Length + Choices.Length) % Choices.Length
                : Math.Clamp(index + direction, 0, Choices.Length - 1);
            if (next == index && WorldRules.Preset != Preset.Custom) return false;
            var result = WorldRules.TryApplyPreset(Choices[next], RuleActor.Host);
            if (!result.Succeeded && result.Reason != null) RuleValues.Toast(result.Reason, "rules/refused");
            return result.Status == RuleSetStatus.Applied;
        }

        internal override bool Reset() => false;
    }

    /// <summary>The Modstoke rules as option sections, for the custom game page and the Rules page.</summary>
    internal static class RulesCatalog
    {
        internal const string ModulePrefix = "module:";

        /// <summary>The preset and every registered rule, a section per module. In play, rules this player can't change read only.</summary>
        internal static List<OptionSection> Sections(bool creating)
        {
            var privileged = creating || Privileged;
            var sections = new List<OptionSection> { new("preset", new OptionRow[] { new PresetRow(!privileged) }) };
            foreach (var module in WorldRules.Modstoke.GroupBy(def => def.Module + "|" + def.Section))
            {
                var rows = module.Select(def => (OptionRow)new RuleRow(def, !creating && !CanChange(def, privileged))).ToArray();
                sections.Add(new OptionSection(ModulePrefix + module.Key, rows));
            }
            return sections;
        }

        internal static string SectionName(string id)
        {
            var parts = id[ModulePrefix.Length..].Split('|');
            return parts.Length > 1 && parts[1].Length > 0 ? Strings.For(parts[0])[parts[1]] : ModNames.ForId(parts[0]);
        }

        // The host and admins change world rules in play: everyone in single player, the listen host, and Admin or Owner roles.
        private static bool Privileged => GameplayAuthority.IsAuthority || PlayersHost.Privileged(PlayersHost.Players());

        private static bool CanChange(RuleDef def, bool privileged) => def.When switch
        {
            RuleChange.CreationOnly => false,
            RuleChange.Live => GameplayAuthority.IsAuthority,
            _ => privileged
        };
    }

    /// <summary>
    /// The world's rules in play, from the pause menu: the preset and every Modstoke rule, and online the game's
    /// multiplayer rules. The host and admins change what they may; everyone else reads them. A change made elsewhere
    /// shows here within a second.
    /// </summary>
    internal sealed class RulesScreen : SettingsScreen
    {
        private static readonly string[] Tabs = { "rules" };
        private readonly bool _online = PauseHost.Multiplayer;

        protected override IReadOnlyList<string> TabIds => Tabs;
        protected override string Heading => Text["rules.heading"];
        protected override string Title => Text["pause.rules"];
        protected override string TabName(string id) => Text["pause.rules"];
        protected override bool CanReset => false;
        protected override string EmptyText => Text["rules.none"];

        protected override string SectionName(string id) => id.StartsWith(RulesCatalog.ModulePrefix, StringComparison.Ordinal)
            ? RulesCatalog.SectionName(id) : Text["rules.section." + id];

        protected override string ItemName(OptionRow row) => row.Name != null ? row.Name() : Text["custom.item." + row.Id + ".name"];

        protected override string ItemAbout(OptionRow row)
        {
            if (row is PresetRow) return Text[RuleValues.NeedsChoice ? "rules.needsChoice" : "rules.presetAbout." + WorldRules.Preset.ToString().ToLowerInvariant()];
            var about = row.About != null ? row.About() : Text["custom.item." + row.Id + ".about"];
            return row.ReadOnly ? about + "\n\n" + Text["rules.readOnly"] : about;
        }

        protected override string Summary => Text[RuleValues.NeedsChoice ? "rules.needsChoice" : "rules.liveNote"];

        protected override OptionTab BuildTab(string id)
        {
            var sections = RulesCatalog.Sections(false);
            if (_online && PlayersHost.Privileged(PlayersHost.Players()))
                sections.Add(OptionsCatalog.Section("multiplayer",
                    OptionsCatalog.Make("cheats", () => new SwitchRow("cheats", () => PlayersHost.Cheats, PlayersHost.SetCheats,
                        GameSetupManager.DefaultMultiplayerCheatsSettingValue)),
                    OptionsCatalog.Make("pvpDamage", PlayersScreen.PvpRow)));
            return new OptionTab(id, sections);
        }
    }
}
