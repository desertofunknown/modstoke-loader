// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System.Collections.Generic;
using System.Linq;

namespace Modstoke.Sons.Gameplay;

// The two world rules that decide how much help a world gives: Guidance (the tracker, objective toasts, banners and the
// watch's bearing) and the most hints any player may see. Both are Loader rules the host changes in play; the change is
// logged and every player is told, as for any rule. Vanilla sets both off, so the story stays in the Journal.
public static partial class Objectives
{
    internal const string GuidanceRule = "gameplay.guidance", HintsRule = "gameplay.hints";
    private const float RuleSeconds = 1f;
    private static readonly string[] GuidanceChoices = { "off", "leads", "markers" };
    private static readonly string[] HintChoices = { "off", "essentials", "helpful", "all" };
    private static Guidance _guidance = Guidance.Off;
    private static HintLevel _hintCap = HintLevel.Off;
    private static float _nextRules;

    /// <summary>The most hints the world allows, the hint rule's value.</summary>
    internal static HintLevel HintCap => _hintCap;

    private static void InstallRules()
    {
        WorldRules.TryRegister(new RuleDef(GuidanceRule, GameplayNet.LoaderModule, "objectives.rule.name", "objectives.rule.about",
            RuleKind.Choice, GuidanceChoices, Ladder("off", "markers", "leads", "leads", "off"), RuleChange.Live, true,
            GuidanceChoices.Select(choice => "objectives.rule." + choice).ToArray(), "objectives.rule.section"));
        WorldRules.TryRegister(new RuleDef(HintsRule, GameplayNet.LoaderModule, "hints.rule.name", "hints.rule.about",
            RuleKind.Choice, HintChoices, Ladder("off", "all", "helpful", "essentials", "off"), RuleChange.Live, true,
            HintChoices.Select(choice => "hints.level." + choice).ToArray(), "objectives.rule.section"));
        WorldRules.Changed += change =>
        {
            if (change.RuleId is GuidanceRule or HintsRule) RefreshRules(float.MaxValue);
        };
    }

    private static Dictionary<Preset, string> Ladder(string vanilla, string story, string standard, string hard, string hardcore) => new()
    {
        [Preset.Vanilla] = vanilla, [Preset.Story] = story, [Preset.Standard] = standard, [Preset.Hard] = hard, [Preset.Hardcore] = hardcore
    };

    // Read once a second and on every change, so the hot paths read a field. A change of Guidance redraws every view.
    private static void RefreshRules(float now)
    {
        if (now < _nextRules) return;
        _nextRules = now == float.MaxValue ? _nextRules : now + RuleSeconds;
        var guidance = WorldRules.Get(GuidanceRule) switch { "markers" => Guidance.Markers, "leads" => Guidance.Leads, _ => Guidance.Off };
        _hintCap = WorldRules.Get(HintsRule) switch
        {
            "all" => HintLevel.All, "helpful" => HintLevel.Helpful, "essentials" => HintLevel.Essentials, _ => HintLevel.Off
        };
        if (guidance == _guidance) return;
        _guidance = guidance;
        if (_tracked != default) RaiseFor(_tracked, true);
    }
}
