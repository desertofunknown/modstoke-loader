// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using Modstoke.Loader;
using UnityEngine;

namespace Modstoke.Sons.Gameplay;

/// <summary>The numbers of a breathing model. Air is in the game's units: its lungs hold 20, its tank 300.</summary>
public sealed record BreathingProfile
{
    /// <summary>Seconds of breath in full lungs; 0 keeps the game's 20, scaled by its custom-game lung setting.</summary>
    public float LungSeconds { get; init; }
    /// <summary>Seconds for the missing air to halve after surfacing; 0 fills the lungs at once, as the game does.</summary>
    public float RefillHalfLife { get; init; }
    /// <summary>Tank air the rebreather uses a second (the game's 2.5: 120 s a tank).</summary>
    public float TankUse { get; init; } = 2.5f;
    /// <summary>Tank air a second while an air canister refills it (the game's 300).</summary>
    public float CanisterRefill { get; init; } = 300f;
    /// <summary>Seconds of struggle at empty lungs before the game's drowning death; 0 drowns at once, as the game does.</summary>
    public float StruggleSeconds { get; init; }
    /// <summary>Health a second the struggle takes.</summary>
    public float StruggleDamage { get; init; }
    /// <summary>The share of full lungs a rescue gives, such as a buddy's spare regulator.</summary>
    public float RescueAir { get; init; } = 0.25f;
    /// <summary>Among the profiles mods define, the highest is used.</summary>
    public int Priority { get; init; }

    /// <summary>The game's own breathing.</summary>
    public static BreathingProfile Vanilla { get; } = new();

    /// <summary>The game's numbers with a drowning struggle instead of instant death.</summary>
    public static BreathingProfile Struggle { get; } = new() { StruggleSeconds = 8f, StruggleDamage = 5f };
}

public enum BreathPhase : byte
{
    /// <summary>Head out of the water, or lungs refilling after surfacing.</summary>
    Breathing,
    /// <summary>Under water on the lungs.</summary>
    Holding,
    /// <summary>Under water on the rebreather's tank.</summary>
    Tank,
    /// <summary>Lungs empty: the drowning struggle, until surfacing, a rescue or death.</summary>
    Struggling
}

/// <summary>A player's breathing as the model or the server's clock last stepped it.</summary>
/// <param name="Tank">The rebreather's tank air; NaN where it isn't read.</param>
public readonly record struct BreathState(BreathPhase Phase, float Air, float Capacity, float Drain, float StruggleLeft, float Tank = float.NaN);

/// <summary>Multiplies lung drain (and the rebreather's tank use) for this machine's player; 1 leaves it.</summary>
public delegate float BreathingDrain(in WaterReading water);

/// <summary>The breathing model: lungs, the rebreather's tank, the refill after surfacing and the drowning struggle.</summary>
/// <remarks>
/// Game thread only. The game's own breathing runs untouched until the world rule <see cref="Rule"/> is other than
/// "vanilla" or a mod multiplies the drain; then the model steps the lungs in the game's place each frame, with the game's
/// own numbers unless a profile says otherwise, and the game's own death, gasp and warnings. Under "story", "survival" and
/// "real" the lungs are the <see cref="Diving"/> body's: the game's air ring shows the urge to breathe and the struggle
/// starts from the oxygen behind it. Under any rule but vanilla a server runs its own clock for each joined Modstoke
/// player: the head under as the server sees it, the lungs (and the diver's body), the tank and the struggle, and the
/// drowning verdict. The player's machine follows that clock; a vanilla player keeps the game's instant death.
/// </remarks>
public static partial class Breathing
{
    /// <summary>The world rule: "vanilla" (the game's instant death at empty lungs), "struggle", or the diver's levels
    /// "story", "survival" and "real".</summary>
    public const string Rule = "water.breathing";
    /// <summary>The definition kind mods ship profiles in (<c>defs</c>, schema 1); the highest priority is used under the rule.</summary>
    public const string Kind = "water.breathing";

    private static readonly string[] Choices = { "vanilla", "struggle", "story", "survival", "real" };
    private static readonly List<Drain> Drains = new();
    private static BreathingProfile _profile = BreathingProfile.Vanilla;
    private static bool _struggles;
    private static float _nextRule, _spend;

    private sealed class Drain(string source, BreathingDrain multiply) : IDisposable
    {
        internal readonly string Source = source;
        internal readonly BreathingDrain Multiply = multiply;

        public void Dispose()
        {
            if (Drains.Remove(this)) Refresh();
        }
    }

    /// <summary>Raised on the game thread when this machine's player's phase changes (previous, current).</summary>
    public static event Action<BreathPhase, BreathPhase> PhaseChanged;

    /// <summary>The world's rule has the drowning struggle: any but "vanilla".</summary>
    public static bool Struggles => _struggles;

    /// <summary>The numbers in use: the game's own under the vanilla rule, the diver level's struggle under its rules.</summary>
    public static BreathingProfile Profile => _profile;

    /// <summary>The model is stepping the lungs in the game's place.</summary>
    public static bool Active => _struggles || Drains.Count > 0;

    /// <summary>This machine's player's breathing as the model last stepped it; false while the game's own runs.</summary>
    public static bool TryReadLocal(out BreathState state)
    {
        state = new BreathState(_phase, _air, _capacity, _drain, _phase == BreathPhase.Struggling ? _struggleLeft : 0f);
        return Active && _stepped;
    }

    /// <summary>Multiplies the drain until the handle is disposed; every multiplier counts (depth, cold, effort).</summary>
    /// <param name="source">Who multiplies, as the console names it ("author.mymod:cold").</param>
    /// <remarks>Asked once a frame while the player is under water. A multiplier that throws is dropped and logged.</remarks>
    public static IDisposable MultiplyDrain(string source, BreathingDrain drain)
    {
        ArgumentNullException.ThrowIfNull(drain);
        var handle = new Drain(source ?? "unknown", drain);
        Drains.Add(handle);
        Refresh();
        return handle;
    }

    /// <summary>The drain multipliers composed for a reading.</summary>
    public static float DrainMultiplier(in WaterReading water)
    {
        var scale = 1f;
        for (var i = 0; i < Drains.Count; i++)
        {
            float factor;
            try { factor = Drains[i].Multiply(water); }
            catch (Exception error)
            {
                GameplayRuntime.ReportHandler("breathing drain " + Drains[i].Source, error);
                Drains.RemoveAt(i--);
                continue;
            }
            if (float.IsFinite(factor) && factor >= 0f) scale *= factor;
        }
        return scale;
    }

    /// <summary>Ends this machine's player's struggle with a breath of <see cref="BreathingProfile.RescueAir"/>, as a
    /// buddy's spare regulator would; false when the player isn't struggling.</summary>
    /// <remarks>On a joined player's machine it lasts only until the server's next clock: there a rescue is the server's, which
    /// players ask for with the rescue keybind.</remarks>
    public static bool TryRescue(string source)
    {
        if (_phase != BreathPhase.Struggling || !Live(_breathing)) return false;
        if (Diving.On) Diving.Rescue(Diving.Local, _profile.RescueAir);
        _air = _breathing.CurrentLungAir = Math.Clamp(_profile.RescueAir, 0f, 1f) * _capacity;
        _endedAt = float.NaN;
        SetPhase(BreathPhase.Holding);
        RuntimeEntryPoint.LogSource?.LogInfo("Breathing: " + (source ?? "unknown") + " ended the struggle with a breath.");
        return true;
    }

    // A share of a full breath blown out under water (a mask cleared): from the diver's body under its levels, else off the
    // lungs the game drains, in its next step (BeforeAirDrain). Nothing while a tank feeds the lungs.
    internal static void SpendAir(float share)
    {
        if (!(share > 0f) || _phase == BreathPhase.Tank) return;
        if (Diving.On) Diving.Local.Spend(share);
        else _spend = Math.Min(1f, _spend + share);
    }

    internal static void Install()
    {
        // New worlds dive at their preset's level; a world saved before the levels keeps vanilla (Diving.CheckWorld).
        var byPreset = new Dictionary<Preset, string>
        {
            [Preset.Vanilla] = "vanilla", [Preset.Story] = "story", [Preset.Standard] = "survival", [Preset.Hard] = "survival",
            [Preset.Hardcore] = "real"
        };
        WorldRules.TryRegister(new RuleDef(Rule, GameplayNet.LoaderModule, "water.rule.name", "water.rule.about", RuleKind.Choice,
            Choices, byPreset, RuleChange.LiveAdminOnly, true, Choices.Select(choice => "water.rule." + choice).ToArray(), "water.rule.section"));
        Definitions.TryRegisterKind<BreathingProfile>(Kind, 1, TryParse, networked: true);
        InstallServer();
        WorldRules.Changed += change =>
        {
            if (change.RuleId == Rule) ReadRule();
        };
        Definitions.Reloaded += _ => Refresh();
    }

    internal static void Tick(float now)
    {
        // A world's saved rules are put in place without a change event, so the rule is also read once a second.
        if (now >= _nextRule)
        {
            _nextRule = now + 1f;
            ReadRule();
            Diving.CheckWorld();
        }
        if (Active) Frame();
        else if (_tankWritten) RestoreTank();
        FollowTick(now);
        RescueTick();
        ServerTick(now);
    }

    internal static void Reset()
    {
        RestoreTank();
        _phase = BreathPhase.Breathing;
        _stepped = _wasUnder = false;
        _nextRule = _spend = 0f;
        ResetFollow();
        ResetServer();
    }

    internal static IEnumerable<string> Lines()
    {
        yield return "rule " + Rule + " = " + (WorldRules.Get(Rule) ?? "vanilla") + ", model " + (Active ? "on" : "off (the game's own)")
            + ", hook " + HookState;
        var p = _profile;
        yield return "profile: lungs " + (p.LungSeconds > 0 ? N(p.LungSeconds) + " s" : "the game's") + ", refill half-life "
            + (p.RefillHalfLife > 0 ? N(p.RefillHalfLife) + " s" : "instant") + ", tank " + N(p.TankUse) + "/s, canister " + N(p.CanisterRefill)
            + "/s, struggle " + (p.StruggleSeconds > 0 ? N(p.StruggleSeconds) + " s at " + N(p.StruggleDamage) + " health/s" : "none (instant death)");
        if (Drains.Count > 0) yield return "drain multipliers: " + string.Join(", ", Drains.Select(d => d.Source));
        if (TryReadLocal(out var s))
            yield return "local: " + s.Phase.ToString().ToLowerInvariant() + ", air " + N(s.Air) + " / " + N(s.Capacity) + ", drain "
                + N(s.Drain) + "/s" + (s.Phase == BreathPhase.Struggling ? ", " + N(s.StruggleLeft) + " s left" : "") + TankLine();
        if (Following)
            yield return "following the server's clock: revision " + _applied + (_viewed ? ", its " + _view.Phase.ToString().ToLowerInvariant()
                + " with air " + N(_view.Air) + ((_view.Flags & ClockFlags.Tank) != 0 ? ", tank " + N(_view.Tank) : "") : "")
                + (_strugglers.Length > 0 ? "; " + _strugglers.Length + " player(s) struggling" : "");
        foreach (var line in ServerLines()) yield return line;
    }

    private static void ReadRule()
    {
        var rule = WorldRules.Get(Rule) ?? "vanilla";
        var struggles = rule != "vanilla";
        if (struggles != _struggles)
        {
            _struggles = struggles;
            RuntimeEntryPoint.LogSource?.LogInfo("Breathing: the world's rule is now " + rule + ".");
            Refresh();
        }
        Diving.SetLevel(rule);
    }

    internal static void DiverChanged() => Refresh();

    private static void Refresh()
    {
        _profile = Diving.On ? Diving.Breath(Diving.Profile)
            : _struggles ? Definitions.All<BreathingProfile>().OrderByDescending(p => p.Priority).FirstOrDefault() ?? BreathingProfile.Struggle
            : BreathingProfile.Vanilla;
        if (Active) EnsureHook();
    }

    /// <summary>This machine's player's phase as the model last set it.</summary>
    internal static BreathPhase LocalPhase => _phase;

    private static void SetPhase(BreathPhase phase)
    {
        if (phase == _phase) return;
        var previous = _phase;
        _phase = phase;
        var handlers = PhaseChanged;
        if (handlers == null) return;
        foreach (Action<BreathPhase, BreathPhase> handler in handlers.GetInvocationList())
        {
            try { handler(previous, phase); }
            catch (Exception error) { GameplayRuntime.ReportHandler("breathing phase", error); }
        }
    }

    private static bool TryParse(DefId id, JsonElement json, out BreathingProfile profile, out string error)
    {
        profile = null;
        string problem = null;
        float Read(string name, float fallback, float most)
        {
            if (!json.TryGetProperty(name, out var value)) return fallback;
            if (value.TryGetSingle(out var number) && float.IsFinite(number) && number >= 0 && number <= most) return number;
            problem ??= "\"" + name + "\" runs from 0 to " + most.ToString(CultureInfo.InvariantCulture);
            return fallback;
        }
        var defaults = BreathingProfile.Vanilla;
        var read = new BreathingProfile
        {
            LungSeconds = Read("lungSeconds", 0f, 3600f),
            RefillHalfLife = Read("refillHalfLife", 0f, 60f),
            TankUse = Read("tankUse", defaults.TankUse, 300f),
            CanisterRefill = Read("canisterRefill", defaults.CanisterRefill, 10000f),
            StruggleSeconds = Read("struggleSeconds", 0f, 120f),
            StruggleDamage = Read("struggleDamage", 0f, 1000f),
            RescueAir = Read("rescueAir", defaults.RescueAir, 1f),
            Priority = json.TryGetProperty("priority", out var priority) && priority.TryGetInt32(out var rank) ? rank : 0
        };
        error = problem;
        if (error != null) return false;
        profile = read;
        return true;
    }

    private static string N(float value) => value.ToString("0.##", CultureInfo.InvariantCulture);
}
