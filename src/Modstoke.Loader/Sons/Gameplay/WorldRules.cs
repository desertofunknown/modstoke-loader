// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Linq;

namespace Modstoke.Sons.Gameplay;

/// <summary>The one preset ladder. Hardcore and Custom are only ever chosen, never inferred.</summary>
public enum Preset : byte { Vanilla, Story, Standard, Hard, Hardcore, Custom }

/// <summary>When a rule may change.</summary>
public enum RuleChange : byte
{
    /// <summary>Only while the world is being created (custom game, or a dedicated server's config before its first start).</summary>
    CreationOnly,
    /// <summary>In play, by the host: the single player, the listen host, or a dedicated server's console and config.</summary>
    Live,
    /// <summary>In play, by the host and by players with the Admin or Owner role.</summary>
    LiveAdminOnly
}

public enum RuleKind : byte { Choice, Switch }

/// <summary>A world rule. Values are strings from <see cref="Choices"/>; a Switch's choices are "off" and "on".</summary>
/// <param name="Id">Unique, such as "progression.learning".</param>
/// <param name="Module">The owning module, shown as the section unless <paramref name="Section"/> says otherwise.</param>
/// <param name="ByPreset">The value each preset gives; a missing preset gives <see cref="Default"/>.</param>
/// <param name="Advertise">Shown in the server's rules summary for joining players.</param>
/// <param name="ChoiceKeys">Localization keys for the choices, in the same order; null shows "rules.choice.&lt;value&gt;".</param>
public sealed record RuleDef(string Id, string Module, string NameKey, string AboutKey, RuleKind Kind,
    string[] Choices, IReadOnlyDictionary<Preset, string> ByPreset, RuleChange When, bool Advertise,
    string[] ChoiceKeys = null, string Section = null)
{
    public static readonly string[] SwitchChoices = { "off", "on" };

    /// <summary>The Standard preset's value, else the first choice.</summary>
    public string Default => ByPreset != null && ByPreset.TryGetValue(Preset.Standard, out var value) ? value
        : Choices is { Length: > 0 } ? Choices[0] : "";

    public string ValueFor(Preset preset) =>
        ByPreset != null && ByPreset.TryGetValue(preset, out var value) ? value : Default;

    public bool Allows(string value) => value != null && Array.IndexOf(Choices ?? Array.Empty<string>(), value) >= 0;
}

public enum RuleActorKind : byte
{
    /// <summary>The Loader itself: world creation, migrations.</summary>
    System,
    /// <summary>The single player or the listen host.</summary>
    Host,
    /// <summary>A joined player, refused unless their role allows the rule.</summary>
    Player,
    /// <summary>A dedicated server's config file.</summary>
    Config,
    /// <summary>The server or desktop console.</summary>
    Console
}

/// <summary>Who asked for a rule change, for permission and the announcement.</summary>
public readonly record struct RuleActor(RuleActorKind Kind, PlayerKey Player, string Name)
{
    public static RuleActor Host => new(RuleActorKind.Host, default, null);
}

public enum RuleSetStatus : byte
{
    Applied,
    Unchanged,
    /// <summary>A client's request went to the server; the answer arrives through <see cref="WorldRules.Changed"/> or a refusal toast.</summary>
    Sent,
    UnknownRule,
    InvalidValue,
    /// <summary>The rule can only be chosen while creating the world.</summary>
    CreationOnly,
    NotAllowed,
    Unavailable
}

public readonly record struct RuleSetResult(RuleSetStatus Status, string Reason)
{
    public bool Succeeded => Status is RuleSetStatus.Applied or RuleSetStatus.Unchanged or RuleSetStatus.Sent;
}

public readonly record struct RuleChanged(string RuleId, string Before, string After, RuleActor Actor);

/// <summary>Every rule that changes play for others, native and Modstoke, with one preset ladder.</summary>
/// <remarks>
/// Game thread only. Native rules stay in the game's own setup store with its own replication; Modstoke rules live in
/// the world save (<c>modstoke:rules</c>) and reach Modstoke players through NetState. Per-player preferences belong
/// in ModOptions, never here. Before a world exists (the custom game page) changes are held and written when the
/// world starts.
/// </remarks>
public static partial class WorldRules
{
    private static readonly Dictionary<string, RuleDef> Defs = new(StringComparer.Ordinal);
    private static readonly List<RuleDef> Ordered = new();

    /// <summary>Every registered rule, native ones first, in registration order.</summary>
    public static IReadOnlyList<RuleDef> Rules
    {
        get
        {
            NativeRules.EnsureRegistered();
            return Ordered;
        }
    }

    public static event Action<RuleChanged> Changed;

    /// <summary>The world's preset: Custom once any Modstoke rule differs from the preset it started from.</summary>
    public static Preset Preset => RuleValues.Current.Preset;

    /// <summary>The preset the world started from, which Custom rules are compared against.</summary>
    public static Preset BasePreset => RuleValues.Current.Base;

    /// <summary>Registers a Modstoke rule. False for a duplicate id, no choices, or presets naming values outside them.</summary>
    public static bool TryRegister(RuleDef def)
    {
        if (def == null || string.IsNullOrWhiteSpace(def.Id) || string.IsNullOrWhiteSpace(def.Module)
            || def.Id.StartsWith(NativeRules.Prefix, StringComparison.Ordinal) || Defs.ContainsKey(def.Id)) return false;
        if (def.Kind == RuleKind.Switch && def.Choices == null) def = def with { Choices = RuleDef.SwitchChoices };
        if (def.Choices is not { Length: > 0 } || def.ChoiceKeys != null && def.ChoiceKeys.Length != def.Choices.Length) return false;
        if (def.ByPreset != null && def.ByPreset.Values.Any(value => !def.Allows(value))) return false;
        Add(def);
        return true;
    }

    /// <summary>The rule's value on any side: the saved value on an authority, the replicated one on a client.</summary>
    public static string Get(string ruleId) => TryGet(ruleId, out var value) ? value : null;

    public static bool TryGet(string ruleId, out string value)
    {
        value = null;
        if (ruleId == null) return false;
        if (NativeRules.TryGet(ruleId, out value)) return true;
        if (!Defs.TryGetValue(ruleId, out var def)) return false;
        value = RuleValues.Current.Value(def);
        return true;
    }

    public static bool IsOn(string ruleId) => Get(ruleId) == "on";

    /// <summary>Changes a rule. On a client this asks the server, which checks the player's role.</summary>
    public static RuleSetResult TrySet(string ruleId, string value, RuleActor actor)
    {
        if (ruleId != null && ruleId.StartsWith(NativeRules.Prefix, StringComparison.Ordinal))
            return NativeRules.TrySet(ruleId, value, actor);
        if (ruleId == null || !Defs.TryGetValue(ruleId, out var def))
            return new RuleSetResult(RuleSetStatus.UnknownRule, "There is no rule called " + ruleId + ".");
        if (!def.Allows(value))
            return new RuleSetResult(RuleSetStatus.InvalidValue, value + " is not one of " + string.Join(", ", def.Choices) + ".");
        return RuleValues.TrySet(def, value, actor);
    }

    /// <summary>Applies a preset to every Modstoke rule. Custom can't be applied; it is what changing a rule gives.</summary>
    public static RuleSetResult TryApplyPreset(Preset preset, RuleActor actor) => RuleValues.TryApplyPreset(preset, actor);

    /// <summary>The value a preset gives a rule, for previews.</summary>
    public static string ValueFor(string ruleId, Preset preset) => Defs.TryGetValue(ruleId, out var def) ? def.ValueFor(preset) : null;

    internal static bool TryFind(string ruleId, out RuleDef def)
    {
        NativeRules.EnsureRegistered();
        return Defs.TryGetValue(ruleId ?? "", out def);
    }

    internal static IEnumerable<RuleDef> Modstoke => Ordered.Where(def => !def.Id.StartsWith(NativeRules.Prefix, StringComparison.Ordinal));

    internal static void Add(RuleDef def)
    {
        Defs[def.Id] = def;
        Ordered.Add(def);
    }

    internal static void Raise(RuleChanged change)
    {
        var handlers = Changed;
        if (handlers == null) return;
        foreach (var handler in Delegate.EnumerateInvocationList(handlers))
        {
            try { handler(change); }
            catch (Exception error) { GameplayRuntime.ReportHandler("rules", error); }
        }
    }

    /// <summary>The preset a native game mode starts a world on. Creative holds every gameplay mod through the gate instead.</summary>
    public static Preset FromNativeMode(string mode) => mode switch
    {
        "Peaceful" => Preset.Story,
        "Hard" or "HardSurvival" => Preset.Hard,
        _ => Preset.Standard
    };
}
