// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Modstoke.Loader;
using TheForest.Utils;
using TheForest.Utils.Settings;
using UnityEngine;

namespace Modstoke.Sons.Gameplay;

/// <summary>What the authority does when a player's drowning struggle runs out.</summary>
public enum DrowningVerdict : byte
{
    /// <summary>The game's drowning death.</summary>
    Drown,
    /// <summary>The player lives: the struggle ends with a breath of <see cref="BreathingProfile.RescueAir"/>.</summary>
    Spare
}

/// <summary>A struggle that ran out, as the authority's drowning rules see it.</summary>
/// <param name="Joined">A joined player on the server's clock; false for the authority's own player.</param>
public readonly record struct DrowningCase(PlayerKey Player, bool Joined, WaterReading Water);

/// <summary>Judges a struggle that ran out. Rules run in the order they were added, and any Spare spares.</summary>
public delegate DrowningVerdict DrowningRule(in DrowningCase drowning);

/// <summary>A joined player's breathing request the server refused, of a kind an honest game never sends.</summary>
public readonly record struct BreathingBlock(PlayerKey Player, string What, string Detail);

// The server's breathing clock for joined players under the struggle rule. The server calls the head under from its own
// copy of the player and its own water queries, runs the lungs, the tank and the struggle, and sends each Modstoke player
// its clock (an Owner key). The player's game follows it and answers with receipts: the revision it applied and its own
// lungs and tank. A receipt with more air under water than the clock allows is corrected and logged, a tank refilled under
// water is refused, and the death is the server's verdict. A player whose game never answers (vanilla, or a Loader from
// before the clock) keeps the game's own instant death; the server only times it and logs staying under well past it.
// Under the diver's levels the clock steps each following player's Diving body too: the air it sends is the urge, the
// struggle starts from the oxygen or a blackout, and the ears' damage is the server's. Equalizing is a request.
public static partial class Breathing
{
    // The game's tank holds 300, its lungs 20 at the default lung setting.
    private const float TankCapacity = 300f, GameLungs = 20f;
    private const float ClockSeconds = 0.1f, SendSeconds = 1f, StrugglersSeconds = 0.5f;
    // A receipt may claim this much more air than the clock (game units) on top of a second's drain for the trip.
    private const float AirSlack = 1f;
    // A drowning verdict is sent again when no death shows within this, up to this many times.
    private const float VerdictSeconds = 5f;
    private const int VerdictTries = 3;
    // Seen under this long past empty lungs, a player the server doesn't time is logged, once a dive.
    private const float OverstaySeconds = 5f;
    // The clock holds while a player's game says he is down or dead, for the death screen and respawn: at most this long
    // between two surfacings the server sees, since only the player's game says so.
    private const float DeadSeconds = 30f;
    // A rescuer reaches this far; the slack covers the copies' lag, and twice the whole is no honest request.
    private const float RescueReach = 3f, RescueSlack = 1.5f;
    private const int MostStrugglers = 16, NameLength = 32;
    // A diver's equalize may come this far past the clock's lock: the server's view of the depth runs a moment behind.
    private const float EqualizeSlack = 1f;
    private const string ClockKey = "water.breath", ReceiptIntent = "water.breath", StrugglersKey = "water.struggling",
        RescueIntent = "water.rescue", EqualizeIntent = "water.equalize";

    private static readonly Dictionary<PlayerKey, Clock> Clocks = new();
    private static readonly List<Judge> Judges = new();
    private static readonly List<PlayerKey> Present = new();
    private static readonly List<Struggler> Listing = new();
    private static readonly List<int> Worn = new(), WornArmour = new();
    private static NetStateKey<ClockView> _clockKey;
    private static NetStateKey<Struggler[]> _strugglersKey;
    private static float _nextClock, _lastClock, _nextStrugglers;
    private static bool _listed;
    // The highest revision sent before the clocks last stopped: a new clock starts above it, so a game that still holds the
    // old clock's revision never acknowledges one the server hasn't sent.
    private static uint _revisionFloor;
    private static long _verdicts, _corrections, _rescues, _blocks;

    [Flags]
    internal enum ClockFlags : byte
    {
        None = 0,
        /// <summary>The struggle ran out: the player's game applies the drowning death.</summary>
        Drowned = 1,
        /// <summary>The player's game claimed more than the clock allows and takes the clock's values.</summary>
        Corrected = 2,
        /// <summary>A rescuer or a drowning rule ended the struggle.</summary>
        Rescued = 4,
        /// <summary>The tank is the server's: the player wears a rebreather and reported it.</summary>
        Tank = 8,
        /// <summary>The struggle is a blackout: the player can't swim.</summary>
        Blackout = 16,
        /// <summary>The diver's body is on the clock.</summary>
        Diver = 32
    }

    /// <summary>One joined player's clock as the server sends it to that player.</summary>
    internal readonly record struct ClockView(uint Revision, BreathPhase Phase, ClockFlags Flags, float Air, float Capacity, float Tank,
        float StruggleLeft, DiverView Diver);

    /// <summary>The diver's body on the clock: the oxygen, the brain's (bar), the ears, the water and the cold; Ruptures
    /// counts the drums burst this life, each one's health taken once by the player's game.</summary>
    internal readonly record struct DiverView(float Oxygen, float Brain, float Squeeze, float Hurt, float Water, float Shock, float Chill,
        byte Ruptures);

    /// <summary>A joined player's answer: the revision its game applied, and its own lungs, tank (NaN without one) and life.</summary>
    internal readonly record struct Receipt(uint Revision, BreathPhase Phase, float Air, float Tank, ReceiptLife Life);

    internal enum ReceiptLife : byte
    {
        Alive,
        Dead,
        /// <summary>Alive after a drowning verdict because survival is off on that machine (the game's no-survival cheat).</summary>
        NoSurvival
    }

    /// <summary>A player struggling now, for rescuers.</summary>
    internal readonly record struct Struggler(ulong SteamId, string Name, float X, float Y, float Z);

    private sealed class Judge(string source, DrowningRule rule) : IDisposable
    {
        internal readonly string Source = source;
        internal readonly DrowningRule Rule = rule;

        public void Dispose() => Judges.Remove(this);
    }

    private sealed class Clock
    {
        internal BreathPhase Phase, SentPhase;
        internal ClockFlags Pending;
        internal float Air = float.NaN, Capacity = GameLungs, Tank = TankCapacity, StruggleLeft, Drain, OutOfAir;
        internal float NextSend, ReceiptAt = float.NegativeInfinity, VerdictAt, SentAir = float.NaN, SentTank = float.NaN, NextLog, Held;
        internal uint Revision, Acked;
        internal bool Here, Offered, Follows, Drowned, Dead, Under, Rebreather, TankReported, Overstay;
        internal int VerdictsSent, Corrections, Ignored;
        internal string Name;
        internal System.Numerics.Vector3 Position;
        internal WaterReading Water;
        internal DiverBody Body;
        internal float Speed, Suit, NextSuit;
        internal bool Seen;
    }

    /// <summary>Raised on the authority when it refuses a joined player's breathing request of a kind an honest game never
    /// sends: a rescue from far out of reach or of themselves, or a receipt for a revision never sent. It
    /// is the one breathing report an anti-cheat may count as a strike; corrections are evidence and never raise it.</summary>
    public static event Action<BreathingBlock> Blocked;

    /// <summary>Judges every struggle that runs out on the authority, joined players' and its own, until disposed.</summary>
    /// <param name="source">Who judges, as the console names it ("author.mymod:lifeguard").</param>
    /// <remarks>A rule that throws is dropped and logged.</remarks>
    public static IDisposable JudgeDrowning(string source, DrowningRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        var judge = new Judge(source ?? "unknown", rule);
        Judges.Add(judge);
        return judge;
    }

    /// <summary>A player's breathing on the authority: its own player as the model steps it, a joined one as the server's
    /// clock runs it (with the tank, NaN when unknown); false for a joined player the server doesn't time.</summary>
    public static bool TryRead(PlayerKey player, out BreathState state)
    {
        state = default;
        if (GameplayAuthority.TryGetLocalKey(out var local) && local == player) return TryReadLocal(out state);
        if (!GameplayAuthority.IsAuthority || !Clocks.TryGetValue(player, out var c) || !c.Here || float.IsNaN(c.Air)) return false;
        state = new BreathState(c.Phase, c.Air, c.Capacity, c.Drain, c.Phase == BreathPhase.Struggling ? c.StruggleLeft : 0f,
            c.Rebreather ? c.Tank : float.NaN);
        return true;
    }

    private static void InstallServer()
    {
        _clockKey = NetState.Register(GameplayNet.LoaderModule, ClockKey, NetScope.Owner, new ClockCodec());
        _clockKey.Changed += Received;
        _strugglersKey = NetState.Register(GameplayNet.LoaderModule, StrugglersKey, NetScope.World, new StrugglersCodec());
        _strugglersKey.Changed += list => _strugglers = list ?? Array.Empty<Struggler>();
        NetIntents.Handle(GameplayNet.LoaderModule, ReceiptIntent, new ReceiptCodec(), OnReceipt);
        NetIntents.Handle(GameplayNet.LoaderModule, RescueIntent, new SteamIdCodec(), OnRescue);
        NetIntents.Handle(GameplayNet.LoaderModule, EqualizeIntent, NetCodecs.Int32, OnEqualize);
    }

    // At ten steps a second on a server's game thread, under the struggle rule.
    private static void ServerTick(float now)
    {
        if (now < _nextClock) return;
        var dt = Math.Clamp(now - _lastClock, 0f, 0.5f);
        _lastClock = now;
        _nextClock = now + ClockSeconds;
        if (!_struggles || !GameplayAuthority.IsAuthority || !BoltNetwork.isRunning || !BoltNetwork.isServer)
        {
            if (Clocks.Count > 0) StopClocks();
            return;
        }
        Present.Clear();
        foreach (var joined in ServerSessions.Players)
            if (GameplayAuthority.TryGetKey(joined.Session, out var key)) Present.Add(key);
        // A player who leaves keeps the tank the server has for him, so leaving and joining again refills nothing.
        foreach (var (player, c) in Clocks)
            if (c.Here && !Present.Contains(player)) c.Here = false;
        foreach (var player in Present) Step(player, dt, now);
        PublishStrugglers(now);
    }

    private static void Step(PlayerKey player, float dt, float now)
    {
        if (!Clocks.TryGetValue(player, out var c)) Clocks[player] = c = new Clock { Revision = _revisionFloor, Acked = _revisionFloor };
        if (!c.Here)
        {
            c.Here = true;
            c.Air = float.NaN;
            c.Offered = c.Follows = c.Drowned = false;
        }
        if (!PlayerWater.TryReadView(player, out var view)) return;
        c.Name = view.Name;
        var moved = c.Seen ? System.Numerics.Vector3.Distance(view.Position, c.Position) : 0f;
        c.Seen = true;
        // Faster than 20 m/s is a teleport, not swimming.
        var speed = moved / Math.Max(dt, 0.02f);
        if (speed <= 20f) c.Speed += (speed - c.Speed) * (1f - MathF.Exp(-dt / 0.5f));
        c.Position = view.Position;
        c.Water = view.Water;
        c.Under = view.HeadUnder;
        c.Rebreather = view.Rebreather;
        var capacity = c.Capacity = LungCapacity();
        if (float.IsNaN(c.Air)) NewLife(c);
        if (view.Dying && c.Drowned) Applied(player, c);
        // Down or dead the clock holds, and gives nothing back; a respawn above water refills the lungs in the usual way.
        if ((view.Dying || c.Dead) && c.Held < DeadSeconds)
        {
            c.Held += dt;
            Send(player, c, now);
            return;
        }
        if (c.Drowned)
        {
            ChaseVerdict(player, c, now);
            Send(player, c, now);
            return;
        }
        if (c.Follows && Diving.On)
        {
            StepDiver(player, c, view, dt, now);
            Send(player, c, now);
            return;
        }
        // A game the server doesn't time breathes with the game's own numbers and no mod's multipliers.
        var p = c.Follows ? _profile : BreathingProfile.Vanilla;
        if (!view.HeadUnder)
        {
            c.Air = p.RefillHalfLife <= 0f ? capacity : capacity - (capacity - c.Air) * MathF.Pow(2f, -dt / p.RefillHalfLife);
            if (capacity - c.Air < 0.001f) c.Air = capacity;
            c.Drain = c.StruggleLeft = c.OutOfAir = c.Held = 0f;
            c.Overstay = false;
            // The canisters of a game the server doesn't time can't be seen: its tank counts as full above water.
            if (!c.Follows && c.Rebreather) c.Tank = TankCapacity;
            c.Phase = BreathPhase.Breathing;
        }
        else if (c.Phase == BreathPhase.Struggling)
        {
            c.StruggleLeft -= dt;
            if (c.StruggleLeft <= 0f) RunOut(player, c, now);
        }
        else
        {
            var scale = c.Follows && Drains.Count > 0 ? DrainMultiplier(view.Water) : 1f;
            if (c.Rebreather && c.Tank > 0f)
            {
                c.Tank = Math.Max(0f, c.Tank - p.TankUse * scale * dt);
                c.Drain = 0f;
                c.Phase = BreathPhase.Tank;
            }
            else
            {
                c.Drain = (p.LungSeconds > 0f ? capacity / p.LungSeconds : 1f) * scale;
                c.Air = Math.Max(0f, c.Air - c.Drain * dt);
                c.Phase = BreathPhase.Holding;
                if (c.Air <= 0f) OutOfAir(player, c, dt, now);
            }
        }
        Send(player, c, now);
    }

    // The diver's body on the server's clock: the same arithmetic as on the player's machine, from what the server sees of
    // him. The air sent is the urge; the struggle starts from the oxygen, or as a blackout under Real.
    private static void StepDiver(PlayerKey player, Clock c, in PlayerWater.JoinedView view, float dt, float now)
    {
        var d = Diving.Profile;
        var body = c.Body ??= new DiverBody();
        if (now >= c.NextSuit)
        {
            c.NextSuit = now + 2f;
            c.Suit = ServerPlayerEnvironment.TryCopyWorn(player, Worn, WornArmour)
                ? Math.Max(Diving.SuitMillimetres(Worn), Diving.SuitMillimetres(WornArmour)) : 0f;
        }
        var water = view.Water;
        var tank = c.Rebreather && c.Tank > 0f && c.Phase != BreathPhase.Struggling;
        var inputs = new DiverInputs(water.InWater || view.HeadUnder, view.HeadUnder, view.HeadUnder && float.IsFinite(water.Depth) ? water.Depth : 0f,
            Diving.WaterTemperature(water), c.Suit, Diving.EffortSpeed(player, c.Speed), !view.HeadUnder || tank, GameClock.GameHours);
        if (body.Step(dt, inputs, d))
            RuntimeEntryPoint.LogSource?.LogInfo("Breathing: " + player + " (" + c.Name + ") burst an eardrum at " + N(body.Depth)
                + " m on the server's clock; his game takes " + N(d.RuptureDamage) + " health.");
        var shown = (1f - body.Urge) * c.Capacity;
        if (!view.HeadUnder)
        {
            c.Air = shown;
            c.Drain = c.StruggleLeft = c.OutOfAir = c.Held = 0f;
            c.Overstay = body.Blackout = false;
            c.Phase = BreathPhase.Breathing;
            return;
        }
        if (c.Phase == BreathPhase.Struggling)
        {
            c.Air = 0f;
            c.StruggleLeft -= dt;
            if (c.StruggleLeft <= 0f) RunOut(player, c, now);
            return;
        }
        c.Air = shown;
        if (tank)
        {
            c.Tank = Math.Max(0f, c.Tank - _profile.TankUse * (Drains.Count > 0 ? DrainMultiplier(water) : 1f) * dt);
            c.Drain = 0f;
            c.Phase = BreathPhase.Tank;
            return;
        }
        c.Drain = body.UrgeRate(d) * c.Capacity;
        c.Phase = BreathPhase.Holding;
        if (!body.OutOfOxygen(d)) return;
        body.Blackout = d.Blackout;
        RuntimeEntryPoint.LogSource?.LogInfo("Breathing: " + player + " (" + c.Name + ") " + (body.Blackout ? "blacked out" : "ran out of oxygen")
            + " at " + N(body.Depth) + " m on the server's clock.");
        if (_profile.StruggleSeconds <= 0f)
        {
            RunOut(player, c, now);
            return;
        }
        c.Air = 0f;
        c.StruggleLeft = _profile.StruggleSeconds;
        c.Phase = BreathPhase.Struggling;
    }

    private static IntentVerdict OnEqualize(IntentContext<int> context)
    {
        if (context.IsLocal || !Diving.On || !Clocks.TryGetValue(context.Sender, out var c) || !c.Here || c.Body == null)
            return IntentVerdict.Reject("The server isn't timing your dive.");
        var result = c.Body.Equalize(Diving.Profile, EqualizeSlack);
        return result is EqualizeResult.Cleared or EqualizeResult.Nothing ? IntentVerdict.Accept() : IntentVerdict.Reject(result.ToString());
    }

    /// <summary>A joined player's diver's body on the server's clock.</summary>
    internal static bool TryReadDiver(PlayerKey player, out DiverBody body)
    {
        body = null;
        return GameplayAuthority.IsAuthority && Clocks.TryGetValue(player, out var c) && c.Here && (body = c.Body) != null;
    }

    internal static IEnumerable<string> DiverLines()
    {
        if (!GameplayAuthority.IsAuthority) yield break;
        foreach (var (player, c) in Clocks)
            if (c.Here && c.Body != null)
                yield return "  " + player + " (" + c.Name + ") on the clock: " + Diving.Describe(c.Body.State(Diving.Profile)) + ", "
                    + N(c.Speed) + " m/s, suit " + N(c.Suit) + " mm";
    }

    private static void OutOfAir(PlayerKey player, Clock c, float dt, float now)
    {
        if (c.Follows)
        {
            if (_profile.StruggleSeconds <= 0f)
            {
                RunOut(player, c, now);
                return;
            }
            c.StruggleLeft = _profile.StruggleSeconds;
            c.Phase = BreathPhase.Struggling;
            return;
        }
        // The player's own game drowns him here, at once. Still seen under well after it is logged, once a dive.
        c.OutOfAir += dt;
        if (c.Overstay || c.OutOfAir < OverstaySeconds) return;
        c.Overstay = true;
        RuntimeEntryPoint.LogSource?.LogWarning(string.Format(CultureInfo.InvariantCulture,
            "Breathing: {0} ({1}) is still under water {2:0} s after the server's count of his lungs ran out{3}. His game has no "
            + "struggle and breathes for itself, so this is evidence only.", player, c.Name, c.OutOfAir,
            c.Rebreather ? ", tank included" : ""));
    }

    private static void RunOut(PlayerKey player, Clock c, float now)
    {
        if (Spared(new DrowningCase(player, true, c.Water)))
        {
            if (c.Body != null && Diving.On) Diving.Rescue(c.Body, _profile.RescueAir);
            c.Air = Math.Clamp(_profile.RescueAir, 0f, 1f) * c.Capacity;
            c.StruggleLeft = 0f;
            c.Pending |= ClockFlags.Rescued;
            c.Phase = BreathPhase.Holding;
            RuntimeEntryPoint.LogSource?.LogInfo("Breathing: a drowning rule spared " + player + " (" + c.Name + ").");
            return;
        }
        c.Drowned = true;
        c.VerdictAt = now;
        c.VerdictsSent = 1;
        c.Pending |= ClockFlags.Drowned;
        c.StruggleLeft = 0f;
        _verdicts++;
        RuntimeEntryPoint.LogSource?.LogInfo("Breathing: " + player + " (" + c.Name + ") drowned on the server's clock after a "
            + N(_profile.StruggleSeconds) + " s struggle; his game applies the death.");
    }

    // The verdict stands until the death shows (a dead receipt, or the game's dying flag). Unanswered, it is sent again; a
    // game that still ignores it is logged as evidence, and the clock goes on from empty lungs, so staying under drowns again.
    private static void ChaseVerdict(PlayerKey player, Clock c, float now)
    {
        if (now - c.VerdictAt < VerdictSeconds) return;
        if (c.VerdictsSent < VerdictTries)
        {
            c.VerdictsSent++;
            c.VerdictAt = now;
            c.Pending |= ClockFlags.Drowned | ClockFlags.Corrected;
            return;
        }
        c.Ignored++;
        Evidence(player, c, "didn't apply the server's drowning after " + VerdictTries + " sends");
        c.Drowned = false;
        c.Air = 0f;
        c.Phase = c.Under ? BreathPhase.Holding : BreathPhase.Breathing;
    }

    private static void NewLife(Clock c)
    {
        c.Body?.Revive();
        c.Air = c.Capacity;
        c.Drowned = c.Dead = c.Overstay = false;
        c.VerdictsSent = 0;
        c.StruggleLeft = c.OutOfAir = c.Drain = 0f;
        c.Phase = BreathPhase.Breathing;
    }

    // The death showed, or the player's game carried the verdict out with its survival off: the clock goes on from empty
    // lungs, so a game that only claims it is drowned again under water.
    private static void Applied(PlayerKey player, Clock c)
    {
        c.Drowned = false;
        c.VerdictsSent = 0;
        c.Air = c.StruggleLeft = 0f;
        c.Phase = c.Under ? BreathPhase.Holding : BreathPhase.Breathing;
        RuntimeEntryPoint.LogSource?.LogInfo("Breathing: " + player + "'s game applied the drowning.");
    }

    // Sent on every change of phase or flag, on the first sight, each second while under water or short of breath, and when
    // the tank moved; nothing goes to a player whose game doesn't take the Loader's keys.
    private static void Send(PlayerKey player, Clock c, float now)
    {
        var tankMoved = c.TankReported && Math.Abs(c.Tank - c.SentTank) >= 1f;
        var body = Diving.On ? c.Body : null;
        var diving = body != null && (body.Under || body.Shock > 0.005f || body.Chill > 0.005f || body.Hurt > 0f || body.Ruptured
            || body.Oxygen < 0.999f);
        var due = !c.Offered || c.Pending != ClockFlags.None || c.Phase != c.SentPhase
            || now >= c.NextSend && (c.Phase != BreathPhase.Breathing || c.Air < c.Capacity || tankMoved || diving);
        if (!due || !GameplayNet.Hears(player, GameplayNet.LoaderModule)) return;
        var flags = c.Pending;
        if (c.Drowned) flags |= ClockFlags.Drowned;
        if (c.Rebreather && c.TankReported) flags |= ClockFlags.Tank;
        var diver = default(DiverView);
        if (body != null)
        {
            flags |= ClockFlags.Diver;
            if (body.Blackout && c.Phase == BreathPhase.Struggling) flags |= ClockFlags.Blackout;
            diver = new DiverView(body.Oxygen, body.Brain, body.Squeeze, body.Hurt, body.Water, body.Shock, body.Chill,
                (byte)Math.Min(body.Ruptures, 255));
        }
        c.Revision++;
        if (!_clockKey.TrySet(player, new ClockView(c.Revision, c.Phase, flags, c.Air, c.Capacity, c.Tank, c.StruggleLeft, diver))) return;
        c.Pending = ClockFlags.None;
        c.Offered = true;
        c.SentPhase = c.Phase;
        c.SentAir = c.Air;
        c.SentTank = c.Tank;
        c.NextSend = now + SendSeconds;
    }

    private static IntentVerdict OnReceipt(IntentContext<Receipt> context)
    {
        var player = context.Sender;
        if (context.IsLocal || !_struggles || !Clocks.TryGetValue(player, out var c) || !c.Here)
            return IntentVerdict.Reject("The server isn't timing your breath.");
        var r = context.Request;
        if (r.Revision > c.Revision)
        {
            Block(player, "receipt", "acknowledged clock revision " + r.Revision + ", but the server has sent only " + c.Revision);
            return IntentVerdict.Reject("No such clock was sent.");
        }
        var now = Time.unscaledTime;
        var since = now - c.ReceiptAt;
        c.ReceiptAt = now;
        c.Acked = Math.Max(c.Acked, r.Revision);
        if (!c.Follows)
        {
            c.Follows = true;
            RuntimeEntryPoint.LogSource?.LogInfo("Breathing: " + player + " (" + c.Name + ") follows the server's clock.");
        }
        if (r.Life == ReceiptLife.Dead)
        {
            if (c.Drowned) Applied(player, c);
            c.Dead = true;
            return IntentVerdict.Accept();
        }
        var revived = c.Dead;
        c.Dead = false;
        if (c.Drowned)
        {
            if (r.Life != ReceiptLife.NoSurvival) return IntentVerdict.Reject("You drowned on the server's clock.");
            Applied(player, c);
            return IntentVerdict.Accept();
        }
        if (!float.IsNaN(r.Tank) && c.Rebreather) TakeTank(player, c, Math.Clamp(r.Tank, 0f, TankCapacity), since);
        // Under water a game claims no more air than the clock's. A game above water may run ahead of the server's view of
        // its surfacing, so that is left to the next clock it gets, and so is the first receipt after a death: the game
        // revives with full lungs where the server may still see the water it died in. The clock itself stays held.
        if (!revived && r.Phase != BreathPhase.Breathing && r.Air > c.Air + AirSlack + c.Drain)
        {
            Correct(player, c, "claimed " + N(r.Air) + " air under water against the clock's " + N(c.Air));
            return IntentVerdict.Reject("The server's clock has less air.");
        }
        return IntentVerdict.Accept();
    }

    // The first report only lowers the tank the server took as full. After it the tank rises only with the head above water
    // as the server sees it, at the canister's rate: that is a canister the server can't see, taken as the player's claim.
    private static void TakeTank(PlayerKey player, Clock c, float tank, float since)
    {
        if (tank < c.Tank) c.Tank = tank;
        else if (tank > c.Tank + 1f && c.TankReported)
        {
            if (c.Under) Correct(player, c, "raised his tank from " + N(c.Tank) + " to " + N(tank) + " under water");
            else c.Tank = Math.Min(tank, c.Tank + _profile.CanisterRefill * Math.Clamp(since, 1f, 10f));
        }
        c.TankReported = true;
    }

    // Prevention first: the clock's values go back to the player's game at once. The first correction for a player is
    // logged in full, then a summary at most once a minute; nothing here counts toward any strike.
    private static void Correct(PlayerKey player, Clock c, string detail)
    {
        c.Pending |= ClockFlags.Corrected;
        c.Corrections++;
        _corrections++;
        Evidence(player, c, detail);
        Send(player, c, Time.unscaledTime);
    }

    private static void Evidence(PlayerKey player, Clock c, string detail)
    {
        var now = Time.unscaledTime;
        var first = c.NextLog == 0f;
        if (!first && now < c.NextLog) return;
        c.NextLog = now + 60f;
        RuntimeEntryPoint.LogSource?.LogWarning(first
            ? "Breathing: " + player + " (" + c.Name + ") " + detail + "; the server's clock stands. Evidence only."
            : "Breathing: " + player + " has had " + c.Corrections + " breathing claim(s) corrected and ignored " + c.Ignored
                + " drowning(s); the latest " + detail + ".");
    }

    private static void Block(PlayerKey player, string what, string detail)
    {
        _blocks++;
        RuntimeEntryPoint.LogSource?.LogWarning("Breathing: refused " + player + "'s " + what + ": " + detail + ".");
        var handlers = Blocked;
        if (handlers == null) return;
        var block = new BreathingBlock(player, what, detail);
        foreach (Action<BreathingBlock> handler in handlers.GetInvocationList())
        {
            try { handler(block); }
            catch (Exception error) { GameplayRuntime.ReportHandler("breathing blocked", error); }
        }
    }

    private static IntentVerdict OnRescue(IntentContext<ulong> context)
    {
        if (!_struggles) return IntentVerdict.Reject("Drowning has no struggle in this world.");
        var rescuer = context.Sender;
        var target = new PlayerKey(context.Request);
        if (!target.IsValid || target == rescuer)
        {
            Block(rescuer, "rescue", target.IsValid ? "named himself" : "named no player");
            return IntentVerdict.Reject("No one to pull up.");
        }
        if (!TryReadRescuer(rescuer, context.IsLocal, out var from, out var drowning)) return IntentVerdict.Reject("You can't reach anyone now.");
        // Not a block: the rescuer's game may not have its own struggle from the clock yet when the request leaves.
        if (drowning) return IntentVerdict.Reject("You are drowning yourself.");
        var refused = PullUp(target, from, "player " + rescuer, out var distance);
        if (refused == null) return IntentVerdict.Accept();
        if (distance > 2f * (RescueReach + RescueSlack)) Block(rescuer, "rescue", "reached for a player " + N(distance) + " m away");
        return IntentVerdict.Reject(refused);
    }

    /// <summary>The server console's rescue: pulls a struggling player up as a rescuer that far above him would, through the
    /// same checks as a player's. Null when he was pulled up, or why not.</summary>
    internal static string RescueFromConsole(PlayerKey target, float metres)
    {
        if (!_struggles) return "Drowning has no struggle in this world.";
        var host = GameplayAuthority.TryGetLocalKey(out var local) && local == target;
        if (!(host ? TryReadLocalPosition(out var at) : PlayerWater.TryReadPosition(target, out at))) return "That player isn't in the world.";
        return PullUp(target, at + new System.Numerics.Vector3(0f, metres, 0f), "the server console", out _);
    }

    private static string PullUp(PlayerKey target, System.Numerics.Vector3 from, string by, out float distance)
    {
        distance = 0f;
        var host = GameplayAuthority.TryGetLocalKey(out var local) && local == target;
        Clock c = null;
        System.Numerics.Vector3 at;
        if (host)
        {
            if (_phase != BreathPhase.Struggling || !TryReadLocalPosition(out at)) return "They aren't drowning any more.";
        }
        else if (!Clocks.TryGetValue(target, out c) || !c.Here || c.Drowned || c.Phase != BreathPhase.Struggling
                 || !PlayerWater.TryReadPosition(target, out at))
            return "They aren't drowning any more.";
        distance = System.Numerics.Vector3.Distance(from, at);
        if (distance > RescueReach + RescueSlack) return "Too far away to reach them.";
        if (host) TryRescue(by);
        else
        {
            if (c.Body != null && Diving.On) Diving.Rescue(c.Body, _profile.RescueAir);
            c.Air = Math.Clamp(_profile.RescueAir, 0f, 1f) * c.Capacity;
            c.StruggleLeft = 0f;
            c.Phase = BreathPhase.Holding;
            c.Pending |= ClockFlags.Rescued;
            Send(target, c, Time.unscaledTime);
        }
        _rescues++;
        RuntimeEntryPoint.LogSource?.LogInfo("Breathing: " + by + " pulled " + target + " up for a breath from " + N(distance) + " m.");
        return null;
    }

    private static bool TryReadRescuer(PlayerKey rescuer, bool local, out System.Numerics.Vector3 at, out bool drowning)
    {
        drowning = false;
        if (local)
        {
            drowning = _phase == BreathPhase.Struggling;
            var stats = LocalPlayer._Stats_k__BackingField;
            return TryReadLocalPosition(out at) && Live(stats) && Live(stats._vitals) && !stats._vitals._hasDied;
        }
        at = default;
        if (!PlayerWater.TryReadView(rescuer, out var view) || view.Dying || !PlayerWater.TryReadPosition(rescuer, out at)) return false;
        drowning = Clocks.TryGetValue(rescuer, out var c) && c.Phase == BreathPhase.Struggling;
        return true;
    }

    private static bool TryReadLocalPosition(out System.Numerics.Vector3 at)
    {
        at = default;
        var transform = LocalPlayer._Transform_k__BackingField;
        if (!Live(transform)) return false;
        var p = transform.position;
        at = new System.Numerics.Vector3(p.x, p.y, p.z);
        return true;
    }

    // Who struggles now, with the server's copies of where: a joined player on the clock, and the host's own player.
    private static void PublishStrugglers(float now)
    {
        Listing.Clear();
        foreach (var (player, c) in Clocks)
            if (c.Here && !c.Drowned && c.Phase == BreathPhase.Struggling && Listing.Count < MostStrugglers)
                Listing.Add(new Struggler(player.SteamId, Clip(c.Name), c.Position.X, c.Position.Y, c.Position.Z));
        if (_phase == BreathPhase.Struggling && GameplayAuthority.TryGetLocalKey(out var local) && TryReadLocalPosition(out var at)
            && Listing.Count < MostStrugglers)
            Listing.Add(new Struggler(local.SteamId, Clip(LocalName()), at.X, at.Y, at.Z));
        if (Listing.Count == 0)
        {
            if (_listed && _strugglersKey.TrySet(Array.Empty<Struggler>())) _listed = false;
            return;
        }
        if (now < _nextStrugglers) return;
        _nextStrugglers = now + StrugglersSeconds;
        _listed = _strugglersKey.TrySet(Listing.ToArray()) || _listed;
    }

    private static string LocalName()
    {
        var entity = LocalPlayer.Entity;
        var state = Live(entity) ? entity.GetState<IPlayerState>() : null;
        return state is { WasCollected: false } ? state.name : "";
    }

    private static string Clip(string name) => string.IsNullOrEmpty(name) ? "" : name.Length <= NameLength ? name : name[..NameLength];

    private static bool Spared(in DrowningCase drowning)
    {
        var spared = false;
        for (var i = 0; i < Judges.Count; i++)
        {
            try { spared |= Judges[i].Rule(drowning) == DrowningVerdict.Spare; }
            catch (Exception error)
            {
                GameplayRuntime.ReportHandler("drowning rule " + Judges[i].Source, error);
                Judges.RemoveAt(i--);
            }
        }
        return spared;
    }

    // The game's lungs at the world's lung setting (custom games), as its MaxLungAirCapacityFinal scales them.
    private static float LungCapacity()
    {
        var survival = GameSettings.Survival;
        var ratio = survival is { WasCollected: false } ? survival.LungMaxCapacityRatio : 1f;
        return GameLungs * (float.IsFinite(ratio) && ratio > 0f ? ratio : 1f);
    }

    private static void StopClocks()
    {
        foreach (var c in Clocks.Values) _revisionFloor = Math.Max(_revisionFloor, c.Revision);
        Clocks.Clear();
        if (_listed && _strugglersKey.TrySet(Array.Empty<Struggler>())) _listed = false;
    }

    private static void ResetServer()
    {
        Clocks.Clear();
        _listed = false;
        _revisionFloor = 0;
        _nextClock = _lastClock = _nextStrugglers = 0f;
    }

    private static IEnumerable<string> ServerLines()
    {
        if (!GameplayAuthority.IsAuthority || !BoltNetwork.isRunning || !BoltNetwork.isServer) yield break;
        if (!_struggles)
        {
            yield return "joined players: the game's own breathing (vanilla rule)";
            yield break;
        }
        yield return "server clock: " + _verdicts + " drowning verdicts, " + _corrections + " corrections, " + _rescues + " rescues, "
            + _blocks + " refused requests" + (Judges.Count > 0 ? "; drowning rules from " + string.Join(", ", Judges.ConvertAll(j => j.Source)) : "");
        var now = Time.unscaledTime;
        foreach (var (player, c) in Clocks)
        {
            if (!c.Here) continue;
            var who = c.Follows ? "follows the clock" : GameplayNet.Hears(player, GameplayNet.LoaderModule) ? "offered the clock, no receipt yet"
                : "vanilla game, timed only";
            yield return "  " + player + " (" + c.Name + "): " + who + "; " + (c.Drowned ? "drowned, waiting for the death"
                    : c.Dead ? "dead, clock held" : c.Phase.ToString().ToLowerInvariant())
                + ", air " + N(float.IsNaN(c.Air) ? 0f : c.Air) + " / " + N(c.Capacity) + (c.Phase == BreathPhase.Struggling ? ", " + N(c.StruggleLeft) + " s left" : "")
                + (c.Rebreather ? ", tank " + N(c.Tank) + (c.TankReported ? "" : " (not reported yet)") : "") + ", head "
                + (c.Under ? "under" : "out") + "; revision " + c.Revision + ", acked " + c.Acked
                + (c.Follows ? ", last receipt " + N(now - c.ReceiptAt) + " s ago" : "") + (c.Corrections > 0 ? ", " + c.Corrections + " corrected" : "")
                + (c.Ignored > 0 ? ", " + c.Ignored + " drownings ignored" : "");
        }
    }

    private sealed class ClockCodec : INetCodec<ClockView>
    {
        public void Write(BinaryWriter writer, in ClockView value)
        {
            writer.Write(value.Revision);
            writer.Write((byte)value.Phase);
            writer.Write((byte)value.Flags);
            writer.Write(value.Air);
            writer.Write(value.Capacity);
            writer.Write(value.Tank);
            writer.Write(value.StruggleLeft);
            if ((value.Flags & ClockFlags.Diver) == 0) return;
            var d = value.Diver;
            writer.Write(d.Oxygen);
            writer.Write(d.Brain);
            writer.Write(d.Squeeze);
            writer.Write(d.Hurt);
            writer.Write(d.Water);
            writer.Write(d.Shock);
            writer.Write(d.Chill);
            writer.Write(d.Ruptures);
        }

        public ClockView Read(BinaryReader reader)
        {
            var view = new ClockView(reader.ReadUInt32(), (BreathPhase)reader.ReadByte(), (ClockFlags)reader.ReadByte(), reader.ReadSingle(),
                reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle(), default);
            if (view.Phase > BreathPhase.Struggling || (byte)view.Flags > 63 || !Amount(view.Air) || !Amount(view.Capacity) || !Amount(view.Tank)
                || !Amount(view.StruggleLeft)) throw new InvalidDataException();
            if ((view.Flags & ClockFlags.Diver) == 0) return view;
            var d = new DiverView(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle(),
                reader.ReadSingle(), reader.ReadSingle(), reader.ReadByte());
            if (!(d.Oxygen >= DiverBody.LowestOxygen && d.Oxygen <= 1f) || !(d.Brain is >= 0f and <= 1f) || !Amount(d.Squeeze) || !Unit(d.Hurt)
                || !Unit(d.Shock) || !Unit(d.Chill) || !float.IsNaN(d.Water) && !(d.Water is >= -5f and <= 50f)) throw new InvalidDataException();
            return view with { Diver = d };
        }
    }

    private sealed class ReceiptCodec : INetCodec<Receipt>
    {
        public void Write(BinaryWriter writer, in Receipt value)
        {
            writer.Write(value.Revision);
            writer.Write((byte)value.Phase);
            writer.Write(value.Air);
            writer.Write(value.Tank);
            writer.Write((byte)value.Life);
        }

        public Receipt Read(BinaryReader reader)
        {
            var receipt = new Receipt(reader.ReadUInt32(), (BreathPhase)reader.ReadByte(), reader.ReadSingle(), reader.ReadSingle(),
                (ReceiptLife)reader.ReadByte());
            if (receipt.Phase > BreathPhase.Struggling || receipt.Life > ReceiptLife.NoSurvival || !Amount(receipt.Air)
                || !float.IsNaN(receipt.Tank) && !Amount(receipt.Tank)) throw new InvalidDataException();
            return receipt;
        }
    }

    private sealed class StrugglersCodec : INetCodec<Struggler[]>
    {
        public void Write(BinaryWriter writer, in Struggler[] value)
        {
            var count = Math.Min(value?.Length ?? 0, MostStrugglers);
            writer.Write((byte)count);
            for (var i = 0; i < count; i++)
            {
                var s = value[i];
                writer.Write(s.SteamId);
                writer.Write(s.Name ?? "");
                writer.Write(s.X);
                writer.Write(s.Y);
                writer.Write(s.Z);
            }
        }

        public Struggler[] Read(BinaryReader reader)
        {
            var count = reader.ReadByte();
            if (count > MostStrugglers) throw new InvalidDataException();
            var list = new Struggler[count];
            for (var i = 0; i < count; i++)
            {
                var s = new Struggler(reader.ReadUInt64(), reader.ReadString(), reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
                if (s.Name.Length > NameLength || !float.IsFinite(s.X) || !float.IsFinite(s.Y) || !float.IsFinite(s.Z)) throw new InvalidDataException();
                list[i] = s;
            }
            return list;
        }
    }

    private sealed class SteamIdCodec : INetCodec<ulong>
    {
        public void Write(BinaryWriter writer, in ulong value) => writer.Write(value);
        public ulong Read(BinaryReader reader) => reader.ReadUInt64();
    }

    private static bool Amount(float value) => float.IsFinite(value) && value >= 0f && value <= 100000f;

    private static bool Unit(float value) => value is >= 0f and <= 1f;
}
