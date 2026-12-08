// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Linq;
using Modstoke.Sons.Gameplay;

namespace Modstoke.Loader
{
    /// <summary>
    /// The rules of a custom game, from the world rules registry: the game's own rules as its custom game page offers
    /// them, read and written in its setup store so the game starts exactly as it would from that page, and a Modstoke
    /// tab with the preset and every rule mods registered, held until the world starts.
    /// </summary>
    internal static class CustomGameCatalog
    {
        /// <summary>The rules that only apply with creative building on, and are switched off with it.</summary>
        internal static readonly string[] CreativeRules = { "immortal", "placeFullLoad", "noCuttings", "oneHitTrees" };

        /// <summary>
        /// The rules on tabs. Multiplayer rules are only for a hosted game, and creative ones only once the
        /// game has unlocked Creative, as on the game's own page.
        /// </summary>
        internal static List<OptionTab> Tabs(bool multiplayer, bool creative)
        {
            var tabs = new List<OptionTab>();
            OptionRow building = null;
            foreach (var tab in NativeRules.Rules.Where(rule => (multiplayer || !rule.Multiplayer) && (creative || !rule.Creative))
                         .GroupBy(rule => rule.Tab))
            {
                var sections = new List<OptionSection>();
                foreach (var section in tab.GroupBy(rule => rule.Section))
                {
                    var rows = new List<OptionRow>();
                    foreach (var rule in section)
                    {
                        var row = Row(rule);
                        if (rule.Id == "creative") building = row;
                        else if (rule.Creative && building != null) Under(building, row);
                        rows.Add(row);
                    }
                    sections.Add(OptionsCatalog.Section(section.Key, rows.ToArray()));
                }
                tabs.Add(new OptionTab(tab.Key, sections));
            }
            tabs.Add(new OptionTab("modstoke", RulesCatalog.Sections(true)));
            return tabs.Where(tab => tab.Sections.Any(section => section.Rows.Count > 0)).ToList();
        }

        // A rule that can only be changed while creative building is on.
        private static void Under(OptionRow creative, OptionRow row)
        {
            if (row != null && creative != null) row.When = () => creative.Index == 1;
        }

        private static OptionRow Row(NativeRules.Native rule) => OptionsCatalog.Make(rule.Id, () =>
        {
            if (rule.IsSwitch)
                return new SwitchRow(rule.Id, () => NativeRules.ReadSwitch(rule), on => NativeRules.WriteSwitch(rule, on), rule.SwitchDefault());
            WorldRules.TryFind(rule.RuleId, out var def);
            return new ChoiceRow(rule.Id, () => WorldRules.Get(rule.RuleId), value => WorldRules.TrySet(rule.RuleId, value, RuleActor.Host).Succeeded,
                rule.Default(), (def?.Choices ?? Array.Empty<string>()).Select(value => (value, (Func<string>)(() => OptionText.Describe(value)))).ToArray());
        });
    }
}
