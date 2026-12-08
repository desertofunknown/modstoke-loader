// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using Il2CppInterop.Runtime;
using Modstoke.Sons.Gameplay;
using global::Sons.Ai.Vail;
using global::Sons.Ai.Vail.StimuliTypes;
using UnityEngine;

namespace Modstoke.Sons.Npc;

public static partial class NpcAwareness
{
    // Blind creepies fight a sound or a smell rather than the player's own stimuli, so an actor in combat whose stimulus
    // lies on a player is taken to be fighting them.
    private const float Range = 60f, RangeSquared = Range * Range, HeardSquared = 10f * 10f, OnPlayerSquared = 4f * 4f;
    // Seconds since the actor last saw the player, as its own sight memory keeps it (CanSeeCached stamps Time.time).
    private const float EngagedSeen = 3f, AlertedSeen = 5f, CuriousSeen = 10f, StalkingSeen = 30f;
    // How long an alerted actor still counts as hunting a player it lost, and how long each level holds before it cools,
    // in game seconds (Time.time, the AI's own clock), so a paused game holds them.
    private const float SearchSeconds = 45f, StepDownSeconds = 1.5f;
    internal static readonly Dictionary<(int Npc, PlayerKey Player), Pair> Pairs = new();
    internal static readonly Dictionary<PlayerKey, int> Sent = new();
    private static readonly Dictionary<PlayerKey, AwarenessMark[]> Views = new();
    private static readonly List<(int, PlayerKey)> Dropped = new();
    private static readonly List<PlayerKey> Gone = new(), Publishing = new();
    private static readonly List<AwarenessMark> Building = new();
    private static readonly Comparison<AwarenessMark> Highest = (a, b) => a.Level != b.Level ? b.Level.CompareTo(a.Level) : a.NpcId.CompareTo(b.NpcId);
    private static float[] _seen = new float[8];
    private static int _stalkingState = int.MinValue;
    private static long _views;

    internal static long ViewsSent => _views;

    internal sealed class Pair
    {
        internal NpcDirectory.Tracked Npc;
        internal PlayerKey Player;
        internal AwarenessLevel Level, Shown;
        internal float HoldUntil, AlertedAt = float.NegativeInfinity, SeenAge = float.PositiveInfinity;
        internal byte Bearing;
        internal bool InRange;
        internal int Pass;
    }

    private struct Sight
    {
        internal bool Combat, Alerted, Stalking, Noise, HasStimulus;
        internal IntPtr Target;
        internal Vector3 StimulusAt;
    }

    internal static void Visit(NpcDirectory.Tracked npc, float time, int pass)
    {
        var players = AiPlayers.All;
        var near = false;
        foreach (var player in players)
            if ((player.Position - npc.Position).sqrMagnitude <= RangeSquared) { near = true; break; }
        if (!near && npc.Pairs == 0) return;
        var sight = near ? Look(npc.Actor) : default;
        if (near) ReadSeen(npc.Actor, players, time);
        var family = near && NpcTruce.Count > 0 ? npc.Actor.FamilyId : 0;
        for (var i = 0; i < players.Count; i++)
        {
            var player = players[i];
            var offset = npc.Position - player.Position;
            var inRange = offset.sqrMagnitude <= RangeSquared;
            if (!Pairs.TryGetValue((npc.Id, player.Key), out var pair))
            {
                if (!inRange) continue;
                Pairs[(npc.Id, player.Key)] = pair = new Pair { Npc = npc, Player = player.Key };
                npc.Pairs++;
            }
            pair.Pass = pass;
            pair.InRange = inRange;
            pair.SeenAge = inRange ? _seen[i] : float.PositiveInfinity;
            pair.Bearing = BearingOf(offset);
            var passes = family != 0 && NpcTruce.PassesOver(npc.Id, family, player.Key);
            Step(pair, inRange ? Judge(sight, player, pair, time, passes) : AwarenessLevel.Unaware, time);
        }
    }

    // After a pass: pairs nobody visited (the player left) or cooled out of range go. The views follow, a player a frame.
    internal static void BeginPublish(int pass)
    {
        Dropped.Clear();
        foreach (var (key, pair) in Pairs)
            if (pair.Pass != pass || pair.Shown == AwarenessLevel.Unaware && !pair.InRange) Dropped.Add(key);
        foreach (var key in Dropped) Drop(Pairs[key]);
        Publishing.Clear();
        foreach (var player in AiPlayers.All) Publishing.Add(player.Key);
        // A player who left is sent an empty view, so a rejoin doesn't start from marks of the last visit.
        Gone.Clear();
        foreach (var player in Views.Keys)
            if (!Present(player)) Gone.Add(player);
        foreach (var player in Gone)
        {
            if (Views[player].Length > 0) _key.TrySet(player, Array.Empty<AwarenessMark>());
            Views.Remove(player);
        }
    }

    // Sends one player their view; true while more players wait.
    internal static bool PublishNext()
    {
        if (Publishing.Count == 0) return false;
        var player = Publishing[^1];
        Publishing.RemoveAt(Publishing.Count - 1);
        if (Present(player)) Send(player);
        return Publishing.Count > 0;
    }

    private static bool Present(PlayerKey player)
    {
        foreach (var present in AiPlayers.All)
            if (present.Key == player) return true;
        return false;
    }

    internal static void Forget(NpcDirectory.Tracked npc)
    {
        if (npc.Pairs == 0) return;
        Dropped.Clear();
        foreach (var (key, pair) in Pairs)
            if (pair.Npc == npc) Dropped.Add(key);
        foreach (var key in Dropped) Drop(Pairs[key]);
    }

    // The NPC work stopped: every player's marks are taken back, as if no NPC were aware of anyone.
    internal static void Withdraw()
    {
        if (_key == null) return;
        foreach (var pair in new List<Pair>(Pairs.Values)) Drop(pair);
        foreach (var (player, marks) in Views)
            if (marks.Length > 0) _key.TrySet(player, Array.Empty<AwarenessMark>());
        Views.Clear();
        ClearLocal();
    }

    internal static void Reset()
    {
        Pairs.Clear();
        Views.Clear();
        Sent.Clear();
        Publishing.Clear();
        _stalkingState = int.MinValue;
        ClearLocal();
    }

    // The first actor a pass meets used to pay for all of this at once, in the frame a fight began: the game's classes
    // the pass compares against, and the first run of its own code and of each listener's entry.
    internal static void Warm()
    {
        try
        {
            _stalkingState = State.Stalking._id;
            IsNoise(IntPtr.Zero);
            // With what it reads of an actor: each of the game's lists and stimuli is a wrapper type bound on first use.
            Warmup.Prepare(typeof(NpcAwareness), typeof(NetStateKey<AwarenessMark[]>));
            // The registry of actors a pass copies: on a dedicated server it is first read when the first player arrives.
            Warmup.Touch(typeof(Il2CppSystem.Collections.Generic.List<VailActor>));
            // A joined player's state is read through the game's generic GetState, whose method the interop looks up on
            // its first call: 2.6 ms in the frame a server first bound a player.
            var state = typeof(BoltEntity).GetNestedType("MethodInfoStoreGeneric_GetState_Public_TState_0`1", BindingFlags.NonPublic);
            if (state != null) RuntimeHelpers.RunClassConstructor(state.MakeGenericType(typeof(IPlayerState)).TypeHandle);
            // The whole class of each listener, not its entry alone: what the entry calls is as cold as it is.
            Warmup.Listeners(Changed);
            Warmup.Listeners(LocalChanged);
        }
        catch (Exception error) { GameplayRuntime.ReportHandler("awareness warm", error); }
    }

    // Once a world, while it comes up: the first visit of a session read an actor's state and sight memory cold, 1.4 ms in
    // game (the game's lists and stimuli each bound on first use). Read once here from any actor the world has.
    internal static void WarmVisit(VailActor actor)
    {
        try
        {
            Look(actor);
            ReadSeen(actor, AiPlayers.All, UnityEngine.Time.time);
        }
        catch (Exception error) { GameplayRuntime.ReportHandler("awareness warm", error); }
    }

    // passes: the actor's family passes over this player (NpcTruce). It still sees them, and what rouses it beside them
    // is something else, so it is curious about them at most unless they really are what it is going for.
    private static AwarenessLevel Judge(in Sight sight, AiPlayer player, Pair pair, float now, bool passes)
    {
        var seen = pair.SeenAge;
        var targeted = sight.Target != IntPtr.Zero && sight.Target == player.StimuliPointer
            || !passes && sight.Combat && sight.HasStimulus && (sight.StimulusAt - player.Position).sqrMagnitude <= OnPlayerSquared;
        AwarenessLevel level;
        if (sight.Combat && targeted && seen <= EngagedSeen) level = AwarenessLevel.Engaged;
        else if (sight.Alerted && (targeted || seen <= AlertedSeen)) level = AwarenessLevel.Alerted;
        // Still worked up over a player it lost, unless it has moved on to another.
        else if (sight.Alerted && now - pair.AlertedAt <= SearchSeconds && AiPlayers.FindByStimuli(sight.Target) == null)
            level = AwarenessLevel.Searching;
        else if (seen <= CuriousSeen || sight.Stalking && seen <= StalkingSeen
            || sight.Noise && (sight.StimulusAt - player.Position).sqrMagnitude <= HeardSquared) level = AwarenessLevel.Curious;
        else level = AwarenessLevel.Unaware;
        if (passes && !targeted && level > AwarenessLevel.Curious) level = AwarenessLevel.Curious;
        if (level >= AwarenessLevel.Alerted) pair.AlertedAt = now;
        return level;
    }

    // Up at once; down one level per hold, so the arc cools instead of vanishing when the actor glances away.
    private static void Step(Pair pair, AwarenessLevel level, float now)
    {
        pair.Level = level;
        var before = pair.Shown;
        if (level >= before) pair.HoldUntil = now + StepDownSeconds;
        if (level > before) pair.Shown = level;
        else if (level < before && now >= pair.HoldUntil)
        {
            pair.Shown = before - 1;
            pair.HoldUntil = now + StepDownSeconds;
        }
        if (pair.Shown != before) Raise(new AwarenessChange(pair.Npc.Id, pair.Player, before, pair.Shown));
    }

    private static Sight Look(VailActor actor)
    {
        var sight = new Sight { Combat = actor._isCombatAware };
        sight.Alerted = sight.Combat || actor.IsAlerted();
        if (!sight.Alerted)
        {
            if (_stalkingState == int.MinValue) _stalkingState = State.Stalking._id;
            sight.Stalking = actor._currentState._id == _stalkingState;
        }
        var active = actor._activeStimuli;
        if (active is null || active.WasCollected || !active._active) return sight;
        sight.HasStimulus = true;
        sight.StimulusAt = active._position;
        var source = active._stimuliSource;
        if (source is not null && !source.WasCollected) sight.Target = source.Pointer;
        var stimuli = active._stimuli;
        sight.Noise = stimuli is not null && !stimuli.WasCollected && IsNoise(stimuli.Pointer);
        return sight;
    }

    private static void ReadSeen(VailActor actor, List<AiPlayer> players, float time)
    {
        if (_seen.Length < players.Count) _seen = new float[players.Count * 2];
        Array.Fill(_seen, float.PositiveInfinity);
        var seen = actor._recentlySeenStimuli;
        var times = actor._recentlySeenTimes;
        if (seen is null || times is null || seen.WasCollected || times.WasCollected) return;
        // The lists' own fields rather than Count and the indexer: a call into the game boxes what it returns, and every
        // allocation on the game's heap may be the one its collector takes a slice in.
        var stimuli = seen._items;
        var stamps = times._items;
        if (stimuli is null || stamps is null) return;
        var count = Math.Min(Math.Min(seen._size, times._size), Math.Min(stimuli.Length, stamps.Length));
        for (var i = 0; i < count; i++)
        {
            var stimulus = stimuli[i];
            if (stimulus is null) continue;
            for (var p = 0; p < players.Count; p++)
            {
                if (players[p].StimuliPointer != stimulus.Pointer) continue;
                _seen[p] = Math.Max(0f, time - stamps[i]);
                break;
            }
        }
    }

    private static bool IsNoise(IntPtr stimuli)
    {
        var type = stimuli == IntPtr.Zero ? IntPtr.Zero : IL2CPP.il2cpp_object_get_class(stimuli);
        return type == Il2CppClassPointerStore<SoftNoiseStimuli>.NativeClassPtr
            || type == Il2CppClassPointerStore<MediumNoiseStimuli>.NativeClassPtr
            || type == Il2CppClassPointerStore<LoudNoiseStimuli>.NativeClassPtr
            || type == Il2CppClassPointerStore<VeryLoudNoiseStimuli>.NativeClassPtr;
    }

    private static byte BearingOf(Vector3 offset)
    {
        var degrees = Mathf.Atan2(offset.x, offset.z) * Mathf.Rad2Deg;
        if (degrees < 0) degrees += 360f;
        return (byte)(Mathf.RoundToInt(degrees / BearingStep) % (360 / BearingStep));
    }

    private static void Drop(Pair pair)
    {
        Pairs.Remove((pair.Npc.Id, pair.Player));
        pair.Npc.Pairs--;
        if (pair.Shown != AwarenessLevel.Unaware) Raise(new AwarenessChange(pair.Npc.Id, pair.Player, pair.Shown, AwarenessLevel.Unaware));
    }

    // A player is sent a value only when what they should see changed, so one nobody notices is never sent anything.
    private static void Send(PlayerKey player)
    {
        Building.Clear();
        foreach (var pair in Pairs.Values)
            if (pair.Player == player && pair.Shown != AwarenessLevel.Unaware)
                Building.Add(new AwarenessMark(pair.Npc.Id, pair.Npc.TypeId, pair.Shown, pair.Bearing));
        Building.Sort(Highest);
        if (Building.Count > MaximumMarks) Building.RemoveRange(MaximumMarks, Building.Count - MaximumMarks);
        var before = Views.GetValueOrDefault(player);
        if (before == null ? Building.Count == 0 : Same(before, Building)) return;
        var marks = Building.ToArray();
        using var timing = global::Modstoke.Loader.Timings.MeasureCapture("Npc.Awareness.Set");
        if (!_key.TrySet(player, marks)) return;
        Views[player] = marks;
        Sent[player] = Sent.GetValueOrDefault(player) + 1;
        _views++;
    }

    private static bool Same(AwarenessMark[] sent, List<AwarenessMark> now)
    {
        if (sent.Length != now.Count) return false;
        for (var i = 0; i < sent.Length; i++)
            if (sent[i] != now[i]) return false;
        return true;
    }

    private static void Raise(AwarenessChange change)
    {
        var handlers = Changed;
        if (handlers == null) return;
        using var timing = global::Modstoke.Loader.Timings.MeasureCapture("Npc.Awareness.Changed");
        foreach (var handler in handlers.GetInvocationList())
        {
            using var part = global::Modstoke.Loader.Timings.MeasureCapture(ListenerScope(handler));
            try { ((Action<AwarenessChange>)handler)(change); }
            catch (Exception error) { GameplayRuntime.ReportHandler("awareness", error); }
        }
    }

    // Each listener's part of a change by its class, for captures: the first changes cost 2-3 ms with no listener named.
    private static readonly Dictionary<MethodInfo, string> ListenerScopes = new();

    private static string ListenerScope(Delegate handler)
    {
        var method = handler.Method;
        if (!ListenerScopes.TryGetValue(method, out var scope))
            ListenerScopes[method] = scope = "Npc.Awareness.Changed." + method.DeclaringType?.Name;
        return scope;
    }
}
