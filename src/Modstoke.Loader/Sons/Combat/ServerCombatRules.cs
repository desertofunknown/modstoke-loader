// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using Modstoke.Loader;
using Modstoke.Sons.Gameplay;

namespace Modstoke.Sons.Combat;

/// <summary>One step of the authority's judgement of a player's hit on an NPC.</summary>
public interface ICombatRule
{
    /// <summary>Reads the hit and sets what it should do. Runs inside the game's impact handling: table lookups only.</summary>
    void Judge(CombatHit hit);
}

/// <summary>A player's hit on an NPC as its authority resolves it. Valid only inside <see cref="ICombatRule.Judge"/>.</summary>
public sealed class CombatHit
{
    private float _damage;

    /// <summary>The attacker: the local player for single player and a listen host's own hits, else the connection's account.</summary>
    public PlayerKey Attacker { get; internal set; }
    /// <summary>The attacker's connection on a server; 0 for a local hit.</summary>
    public uint Session { get; internal set; }
    public bool Remote => Session != 0;
    public Trust Trust => Remote ? Trust.ServerObserved : Trust.LocalAuthority;
    /// <summary>The attacker's held item: exact for local hits, the replicated right hand for remote melee, else 0.</summary>
    public int ItemId { get; internal set; }
    public int ActorTypeId { get; internal set; }
    public DamageZone Zone { get; internal set; }
    /// <summary>The zone's effect; default when no table covers the actor type or names the node.</summary>
    public ZoneEffect Effect { get; internal set; }
    public ImpactType Impact { get; internal set; }
    /// <summary>The game's sub type: an ImpactProjectileType for projectiles, an ImpactMeleeType for melee.</summary>
    public int SubImpact { get; internal set; }
    /// <summary>The damage the game resolved for a local hit, or the damage a remote client sent.</summary>
    public float Claimed { get; internal set; }
    /// <summary><see cref="CombatMath"/>'s damage for this hit; NaN when this kind of hit has no formula yet.</summary>
    public float Expected { get; internal set; }
    /// <summary>The ammunition or weapon damage and the node or zone multiplier <see cref="Expected"/> came from.</summary>
    public float Template { get; internal set; }
    public float Multiplier { get; internal set; }
    public bool Blocked { get; internal set; }
    /// <summary>The hit met an armour plate: the plate's own node, or the body behind it with the plate in the way.</summary>
    public bool Armour { get; internal set; }
    public bool FromBehind { get; internal set; }
    public bool ComboEnder { get; internal set; }
    public float Weight { get; internal set; }
    public float HealthBefore { get; internal set; }

    /// <summary>The damage applied. A remote hit never takes more than its claim allows (<see cref="CombatMath.Allowed"/>).</summary>
    public float Damage
    {
        get => _damage;
        set => _damage = !float.IsFinite(value) ? _damage : Math.Max(0f, Remote ? Math.Min(value, CombatMath.Allowed(Claimed)) : value);
    }

    /// <summary>The game's critical knockdown for this hit (it acts on melee hits).</summary>
    public bool Knockdown { get; set; }
    /// <summary>Scale on the damage the actor's stagger locations count for this hit.</summary>
    public float Stagger { get; set; } = 1f;
    /// <summary>Seconds of the Injured status added once the hit has resolved; 0 for none.</summary>
    public float Limp { get; set; }
    /// <summary>Knocks the actor down with its own fall and getting up, and the KnockDown status once the hit has resolved.</summary>
    public bool KnockDownStatus { get; set; }
    /// <summary>Breaks the armour plate this hit met off at once.</summary>
    public bool PopArmour { get; set; }

    internal void Reset()
    {
        Attacker = default;
        Session = 0;
        ItemId = ActorTypeId = SubImpact = 0;
        Zone = DamageZone.Unknown;
        Effect = default;
        Impact = default;
        Claimed = Template = Multiplier = Weight = HealthBefore = _damage = 0f;
        Expected = float.NaN;
        Blocked = Armour = FromBehind = ComboEnder = Knockdown = KnockDownStatus = PopArmour = false;
        Stagger = 1f;
        Limp = 0f;
    }
}

/// <summary>A judged hit, after the game applied it: what Admin and evidence tools compare.</summary>
/// <param name="Clamped">The remote claim was over <see cref="CombatMath.Allowed"/> and was cut to it.</param>
public readonly record struct CombatJudgement(PlayerKey Attacker, uint Session, Trust Trust, int ActorTypeId, int NpcInstanceId,
    DamageZone Zone, ImpactType Impact, int SubImpact, int ItemId, float Claimed, float Expected, float Applied, bool Clamped,
    float HealthBefore, float HealthAfter, bool Killed);

/// <summary>The authority's rules for player hits on NPCs, at <c>VailActor.ServerProcessImpact</c>.</summary>
/// <remarks>
/// Every player hit on an AI actor passes there on its authority: single player, a listen host's own hits and remote
/// clients' VailHitEvents, vanilla clients included. Each gets <see cref="CombatMath"/>'s expected damage, then the
/// rules in order, then the game applies the result. A remote hit always gets a finite expected value, priced at the
/// game's own multipliers unless its sender applies the zones (<see cref="DamageZones.SetRemote"/>), so an honest
/// claim is never cut. Traps, animals hitting each other and hits nobody can be named for pass through unchanged. With
/// <see cref="ClampClaims"/> on, a remote claim over the expected damage is cut to it and logged: the hit still lands,
/// nothing else happens to the player. Off, the expected value is only reported.
/// Hooks go on with the first rule, the first <see cref="Judged"/> handler or <see cref="ClampClaims"/>. Game thread only.
/// </remarks>
public static class ServerCombatRules
{
    private const int TimingWindow = 200;
    private static readonly object Gate = new();
    private static (ICombatRule Rule, int Order)[] _rules = Array.Empty<(ICombatRule, int)>();
    private static Action<CombatJudgement> _judged;
    private static bool _clampClaims;
    private static readonly Dictionary<ulong, ClampLog> Clamps = new();
    private static long _hits, _clamped, _ticks, _worstTicks;
    private static int _timed;
    private static bool _trace;

    private sealed class ClampLog
    {
        internal int Count, Logged;
        internal float Worst;
        internal long NextSummary;
    }

    private sealed class Registration((ICombatRule Rule, int Order) entry) : IDisposable
    {
        public void Dispose()
        {
            lock (Gate) _rules = Array.FindAll(_rules, r => !ReferenceEquals(r.Rule, entry.Rule));
        }
    }

    /// <summary>After each judged hit, once the game applied it, on the authority.</summary>
    public static event Action<CombatJudgement> Judged
    {
        add
        {
            _judged += value;
            CombatHooks.InstallAuthority();
        }
        remove => _judged -= value;
    }

    /// <summary>Cut remote claims over the expected damage. Set by the mod that owns the damage rule.</summary>
    public static bool ClampClaims
    {
        get => _clampClaims;
        set
        {
            _clampClaims = value;
            if (value) CombatHooks.InstallAuthority();
        }
    }

    public static long HitsJudged => _hits;
    public static long ClaimsClamped => _clamped;

    /// <summary>Adds a rule; lower orders run first. Dispose to remove.</summary>
    public static IDisposable Add(ICombatRule rule, int order)
    {
        ArgumentNullException.ThrowIfNull(rule);
        var entry = (rule, order);
        lock (Gate)
        {
            var next = new List<(ICombatRule, int)>(_rules) { entry };
            next.Sort((a, b) => a.Item2.CompareTo(b.Item2));
            _rules = next.ToArray();
        }
        CombatHooks.InstallAuthority();
        return new Registration(entry);
    }

    internal static bool Wanted => _rules.Length > 0 || _judged != null || _clampClaims || _trace;

    internal static bool Tracing => _trace;

    // The claim against the expected damage, then each rule in order.
    internal static void Judge(CombatHit hit)
    {
        hit.Damage = hit.Claimed;
        if (_clampClaims && hit.Remote && float.IsFinite(hit.Expected) && hit.Claimed > CombatMath.Allowed(hit.Expected))
            hit.Damage = CombatMath.Clamp(hit.Claimed, hit.Expected);
        foreach (var (rule, _) in _rules)
        {
            try { rule.Judge(hit); }
            catch (Exception error) { GameplayRuntime.ReportHandler("combat rule " + rule.GetType().Name, error); }
        }
    }

    // ownTicks is the prefix's share less the stopwatch reading when the postfix began, so only our own work is timed,
    // never the game's handling of the hit between them.
    internal static void Report(CombatHit hit, int npcInstanceId, float healthAfter, bool killed, string nodeName, long ownTicks)
    {
        _hits++;
        var clamped = _clampClaims && hit.Remote && hit.Damage < hit.Claimed && float.IsFinite(hit.Expected)
            && hit.Claimed > CombatMath.Allowed(hit.Expected);
        if (clamped) LogClamp(hit);
        if (_trace)
            RuntimeEntryPoint.LogSource?.LogInfo(string.Format(CultureInfo.InvariantCulture,
                "Combat: {0} hit on {1} {2} ({3}): claimed {4:0.##}, expected {5:0.##} = {6:0.##} x {7:0.###}{8}, applied {9:0.##}, health {10:0.#} -> {11:0.#}{12}{13}",
                hit.Remote ? "remote " + hit.Attacker : "local", (global::Sons.Ai.Vail.VailActorTypeId)hit.ActorTypeId, nodeName, hit.Zone, hit.Claimed,
                hit.Expected, hit.Template, hit.Multiplier, CombatMath.Agrees(hit.Claimed, hit.Expected) ? " (agrees)" : " (differs)", hit.Damage,
                hit.HealthBefore, healthAfter, killed ? ", killed" : "", hit.Armour ? ", armour" : ""));
        var handlers = _judged;
        if (handlers != null)
        {
            var judgement = new CombatJudgement(hit.Attacker, hit.Session, hit.Trust, hit.ActorTypeId, npcInstanceId, hit.Zone, hit.Impact,
                hit.SubImpact, hit.ItemId, hit.Claimed, hit.Expected, hit.Damage, clamped, hit.HealthBefore, healthAfter, killed);
            foreach (var handler in Delegate.EnumerateInvocationList(handlers))
            {
                try { handler(judgement); }
                catch (Exception error) { GameplayRuntime.ReportHandler("combat judged", error); }
            }
        }
        var ticks = Stopwatch.GetTimestamp() + ownTicks;
        if (_timed >= TimingWindow)
        {
            _timed = 0;
            _ticks = _worstTicks = 0;
        }
        _timed++;
        _ticks += ticks;
        if (ticks > _worstTicks) _worstTicks = ticks;
    }

    // Prevention first: the claim is cut and the hit still lands. The first cut per player is logged in full, then a
    // summary at most once a minute; nothing here counts toward any strike.
    private static void LogClamp(CombatHit hit)
    {
        _clamped++;
        var key = hit.Attacker.IsValid ? hit.Attacker.SteamId : hit.Session;
        if (!Clamps.TryGetValue(key, out var log)) Clamps[key] = log = new ClampLog();
        log.Count++;
        var ratio = hit.Expected > 0 ? hit.Claimed / hit.Expected : float.PositiveInfinity;
        if (ratio > log.Worst) log.Worst = ratio;
        var now = Environment.TickCount64;
        if (log.Logged > 0 && now < log.NextSummary) return;
        log.NextSummary = now + 60_000;
        RuntimeEntryPoint.LogSource?.LogWarning(log.Logged++ == 0
            ? string.Format(CultureInfo.InvariantCulture,
                "Combat: player {0} (connection {1}) claimed {2:0.##} damage on {3} {4}; the server allows {5:0.##} ({6:0.##} x {7:0.###}), so the hit dealt that.",
                hit.Attacker, hit.Session, hit.Claimed, (global::Sons.Ai.Vail.VailActorTypeId)hit.ActorTypeId, hit.Zone,
                CombatMath.Allowed(hit.Expected), hit.Template, hit.Multiplier)
            : string.Format(CultureInfo.InvariantCulture, "Combat: player {0} has had {1} damage claims cut, the highest {2:0.##}x the allowed damage.",
                hit.Attacker, log.Count, log.Worst));
    }

    internal static void Reset() => Clamps.Clear();

    internal static ServerHostReply Command(string[] args)
    {
        switch (args.Length > 0 ? args[0] : "status")
        {
            case "status":
                var average = _timed > 0 ? _ticks * 1e6 / Stopwatch.Frequency / _timed : 0;
                var worst = _worstTicks * 1e6 / Stopwatch.Frequency;
                return ServerHostReply.Ok(null, string.Format(CultureInfo.InvariantCulture,
                    "combat rules: {0} rule(s), clamp {1}, {2} hits judged, {3} claims cut; {4:0.0} us per hit on average over the last {5} hits, "
                    + "worst {6:0.0} us; zones {7} ({8} actor types); melee factors: {9}; confirms to {10} player(s)",
                    _rules.Length, _clampClaims ? "on" : "off", _hits, _clamped, average, _timed, worst, DamageZones.Enabled ? "on" : "off",
                    DamageZones.TableCount, CombatMath.SourceCount == 0 ? "none" : CombatMath.SourceNames, CombatFeedback.ListenerCount));
            case "trace" when args.Length == 2 && args[1] is "on" or "off":
                _trace = args[1] == "on";
                if (_trace) CombatHooks.InstallAuthority();
                return ServerHostReply.Ok(null, "Combat trace " + args[1] + ": each judged hit goes to the log with claimed, expected and applied damage.");
            case "forge":
                return CombatHooks.Forge(args);
            default:
                return ServerHostReply.Fail("invalid-arguments", "combat.rules [status | trace on|off | forge allow on|off | forge <factor> [hits]]");
        }
    }
}
