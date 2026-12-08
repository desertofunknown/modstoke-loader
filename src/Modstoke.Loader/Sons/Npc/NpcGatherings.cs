// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Globalization;
using Modstoke.Loader;
using Modstoke.Sons.Gameplay;
using global::Sons.Ai.Vail;

namespace Modstoke.Sons.Npc;

/// <summary>Where a part of a gathering is aimed.</summary>
public enum NpcGatheringTarget : byte
{
    /// <summary>Whatever the group's own thought finds: a friend to clap for, a bed, a place of its own.</summary>
    OwnChoice,
    /// <summary>The camp fire of the family's village (<see cref="NpcActions.AtFire"/>).</summary>
    Fire,
    /// <summary>The fight ring by the family's village (<see cref="NpcActions.AtRing"/>).</summary>
    Ring,
    /// <summary>Another member of the gathering (<see cref="NpcActions.AtNpc"/>), such as a dancer to clap for.</summary>
    Npc
}

/// <summary>Why a gathering ended.</summary>
public enum NpcGatheringEnd : byte
{
    /// <summary>The mod that began it ended it.</summary>
    Ended,
    /// <summary>A member was alerted to a player.</summary>
    Alerted,
    /// <summary>A member went into a fight, with a player, a mutant or anything else.</summary>
    Fighting,
    /// <summary>A member was hurt.</summary>
    Hurt,
    /// <summary>The world closed, or this machine stopped running the AI.</summary>
    World
}

/// <summary>A gathering that ended.</summary>
/// <param name="NpcId">The member whose alert, fight or wound broke it up; 0 when it was ended.</param>
/// <param name="Player">The player that member was alerted to or hurt by, when it was one.</param>
/// <param name="Seconds">How long it had lasted.</param>
public readonly record struct NpcGatheringEnded(int Id, int FamilyId, string Name, NpcGatheringEnd Reason, int NpcId, PlayerKey Player, float Seconds, string Detail);

/// <summary>A member's part in a gathering now.</summary>
/// <param name="Running">The member is acting on the part's group now.</param>
/// <param name="SecondsLeft">Until the part is over and the member's time is its own again.</param>
/// <param name="Asks">How often the part was asked of the member.</param>
/// <param name="Last">The answer to the last ask.</param>
public readonly record struct NpcGatheringPart(int NpcId, string Group, NpcGatheringTarget Target, bool Running, float SecondsLeft, int Asks, NpcActionResult Last);

/// <summary>
/// Gatherings of a family at home: members given parts (sit by the fire, dance by it, fight in the ring, clap), each for
/// a while, kept at them, and the whole of it broken up at the first alarm.
/// </summary>
/// <remarks>
/// Authority only, game thread. A part is one of the game's own groups for one member, aimed at the village fire, the
/// ring, another member or the group's own target, so a vanilla client sees what the game would play. While a gathering
/// is open the family's wanders (a walk about, time alone, a look at the view, a prayer at its own spot, taunting a
/// captive), or one member's for a gathering of his own, are held, since the game's own choice of one takes a man from
/// his sit or from the ring within seconds, and a member at one of them may be taken from it to its part. The runner
/// looks at its members four times a second: one on its part is left to it; one that drifted off to an idle (a fidget,
/// a wander, a crouch at its hut, a prayer) is asked again a few seconds later; one the game has busy with something of
/// its own (sleep, food, water, shelter from rain, a hunt, mourning) is let be until it is idle again. At most two asks
/// are made a step. The gathering ends, raising <see cref="Ended"/>, as soon as a member is alerted to a player, goes
/// into a fight or is hurt: the game's own alarms then run as they would. Nothing here is saved.
/// </remarks>
public static class NpcGatherings
{
    public const int MaximumGatherings = 8, MaximumParts = 24;
    private const float StepSeconds = 0.25f, RetrySeconds = 4f, BusySeconds = 1f;
    private const int AsksPerStep = 2, MaximumEndings = 8;
    private const string WorldState = "World";
    // The game's own choices that take a member away from where the gathering keeps it.
    private static readonly string[] Wanders =
        { "WorldExplore", "FemaleCannibalWorldExplore", "WorldGoToScenicZone", "LookAtView", "WorldPray", "TauntBoundEnemy" };
    // What a member does between things: the runner may take it back to its part from any of these.
    private static readonly HashSet<string> Idles = new(StringComparer.Ordinal)
    {
        "IdleFidget", "WorldExplore", "FemaleCannibalWorldExplore", "LookAtView", "HomeSitAtHut", "WorldMoveHome", "WorldGoToScenicZone",
        "WorldSitByFire", "CannibalDistantYell", "InvestigateFire", "FollowLeader", "DanceInVillage", "ClapForFriend", "FightClub", "FightClubJoin",
        "WorldPray", "TauntBoundEnemy"
    };
    private static readonly List<Gathering> Open = new();
    private static readonly List<NpcGatheringEnded> Pending = new();
    private static readonly NpcGatheringEnded[] Last = new NpcGatheringEnded[MaximumEndings];
    private static readonly List<IDisposable> Subscriptions = new();
    private static float _next;
    private static int _lastId, _endings;
    private static long _asks, _done, _broken;
    private static bool _ticking;

    private sealed class Gathering
    {
        internal int Id, Family;
        internal string Name;
        internal float Started;
        internal bool Closed;
        internal readonly List<Part> Parts = new();
        internal readonly List<IDisposable> Holds = new();
    }

    private sealed class Part
    {
        internal int Npc, TargetNpc;
        internal string Group, Thought;
        internal NpcGatheringTarget Target;
        // The fire's seat held for him before each ask, if one is.
        internal System.Numerics.Vector3? Seat;
        internal bool Force, Running;
        internal float Until, RetryAt;
        internal int Asks;
        internal IntPtr Run;
        internal NpcActionResult Last;
    }

    /// <summary>A gathering ended: by the mod that began it, or broken up by an alert, a fight or a wound.</summary>
    public static event Action<NpcGatheringEnded> Ended;

    /// <summary>Gatherings open now.</summary>
    public static int Count => Open.Count;

    /// <summary>Opens a gathering for a family that lives in a village; returns its id, or 0 when it can't.</summary>
    /// <param name="name">What it is, for logs and <c>ai.inspect</c>.</param>
    public static int Begin(int familyId, string name) => Begin(familyId, name, NpcScope.Family(familyId));

    /// <summary>Opens a gathering whose wanders are held for <paramref name="holds"/>: the family, or one member
    /// (<see cref="NpcScope.Npc"/>) for a gathering of his own while the rest of the family goes about its day.</summary>
    public static int Begin(int familyId, string name, NpcScope holds)
    {
        if (!GameplayAuthority.IsAuthority || !GameRuntime.IsWorldLoaded || familyId <= 0 || Open.Count >= MaximumGatherings
            || !(holds.IsNpc || holds.IsFamily && holds.Id == familyId) || !NpcVillages.TryGet(familyId, out _)) return 0;
        if (Open.Count == 0) Listen(true);
        var gathering = new Gathering { Id = ++_lastId, Family = familyId, Name = name ?? "gathering", Started = UnityEngine.Time.time };
        foreach (var wander in Wanders) gathering.Holds.Add(NpcThoughtPolicy.Hold(wander, holds));
        Open.Add(gathering);
        return gathering.Id;
    }

    /// <summary>Gives a member of the gathering's family a part, replacing any it had in it.</summary>
    /// <param name="seconds">How long the member is kept at it, from now.</param>
    /// <param name="thought">The group's thought to run, by its own message; any of them when null.</param>
    /// <param name="force">For a part with the group's own target: past the group's own conditions.</param>
    /// <param name="targetNpcId">For <see cref="NpcGatheringTarget.Npc"/>: the member it is aimed at.</param>
    /// <remarks>The first ask is made on the runner's next step. A rig without the group, or a fire or ring the village
    /// lacks, drops the part at its first answer; a refusal (the game's own conditions, a resting ring) or nothing to act
    /// on yet is asked again a few seconds later.</remarks>
    public static bool Give(int gathering, int npcId, string group, float seconds, NpcGatheringTarget target = NpcGatheringTarget.OwnChoice,
        string thought = null, bool force = false, int targetNpcId = 0)
        => Give(gathering, npcId, group, seconds, target, thought, force, targetNpcId, null);

    /// <summary>Gives a member a part at one seat of the village fire, held for him before each ask
    /// (<see cref="NpcActions.HoldSeat"/>), replacing any part he had in it.</summary>
    /// <param name="seat">The seat's place (<see cref="NpcVillages.CopyFireSeats"/>).</param>
    /// <remarks>One sitting by the fire of his own accord at another seat is stood up first. While someone else sits at
    /// his he is asked again a few seconds later; a fire with no seat by that place drops the part.</remarks>
    public static bool GiveSeat(int gathering, int npcId, string group, float seconds, System.Numerics.Vector3 seat, string thought = null)
        => Give(gathering, npcId, group, seconds, NpcGatheringTarget.Fire, thought, false, 0, seat);

    private static bool Give(int gathering, int npcId, string group, float seconds, NpcGatheringTarget target, string thought, bool force, int targetNpcId,
        System.Numerics.Vector3? seat)
    {
        var open = Find(gathering);
        if (open == null || string.IsNullOrEmpty(group) || seconds <= 0 || !NpcDirectory.TryGet(npcId, out var npc) || npc.IsDead
            || npc.FamilyId != open.Family) return false;
        var now = UnityEngine.Time.time;
        var part = PartOf(open, npcId);
        if (part == null)
        {
            if (open.Parts.Count >= MaximumParts) return false;
            open.Parts.Add(part = new Part { Npc = npcId });
        }
        if (part.Group != group || part.Target != target || part.Thought != thought || part.TargetNpc != targetNpcId || part.Seat != seat)
        {
            part.Run = IntPtr.Zero;
            part.Running = false;
            part.RetryAt = now;
            part.Asks = 0;
        }
        part.Group = group;
        part.Thought = thought;
        part.Target = target;
        part.TargetNpc = targetNpcId;
        part.Seat = seat;
        part.Force = force;
        part.Until = now + Math.Min(seconds, 3600f);
        return true;
    }

    /// <summary>Takes a member's part away; its time is its own again.</summary>
    public static bool Release(int gathering, int npcId)
    {
        var open = Find(gathering);
        var part = open == null ? null : PartOf(open, npcId);
        return part != null && open.Parts.Remove(part);
    }

    /// <summary>Ends a gathering; members finish what they are doing and go back to their own day.</summary>
    public static bool End(int gathering, string why = null)
    {
        var open = Find(gathering);
        if (open == null) return false;
        Close(open, NpcGatheringEnd.Ended, 0, default, why);
        Flush();
        return true;
    }

    public static bool IsOpen(int gathering) => Find(gathering) != null;

    /// <summary>The gathering an NPC has a part in, or 0.</summary>
    public static int GatheringOf(int npcId)
    {
        foreach (var open in Open)
            if (!open.Closed && PartOf(open, npcId) != null) return open.Id;
        return 0;
    }

    /// <summary>Copies a gathering's parts; returns how many were written.</summary>
    public static int CopyParts(int gathering, Span<NpcGatheringPart> into)
    {
        var open = Find(gathering);
        if (open == null) return 0;
        var now = UnityEngine.Time.time;
        var written = 0;
        foreach (var part in open.Parts)
        {
            if (written == into.Length) break;
            into[written++] = new NpcGatheringPart(part.Npc, part.Group, part.Target, part.Running, Math.Max(0, part.Until - now), part.Asks, part.Last);
        }
        return written;
    }

    // Every frame from the NPC runtime while a gathering is open; the work is four times a second.
    internal static void Tick()
    {
        var now = UnityEngine.Time.time;
        if (now < _next && now >= _next - StepSeconds) return;
        _next = now + StepSeconds;
        if (!GameplayAuthority.IsAuthority || !GameRuntime.IsWorldLoaded)
        {
            foreach (var open in Open) Close(open, NpcGatheringEnd.World, 0, default, null);
            Flush();
            return;
        }
        using var capture = Timings.MeasureCapture("Npc.Gatherings");
        _ticking = true;
        try
        {
            var asked = 0;
            foreach (var open in Open)
                if (!open.Closed) Step(open, now, ref asked);
        }
        finally { _ticking = false; }
        Flush();
    }

    private static void Step(Gathering open, float now, ref int asked)
    {
        for (var i = open.Parts.Count - 1; i >= 0; i--)
        {
            var part = open.Parts[i];
            var actor = NpcDirectory.FindActor(part.Npc);
            if (actor == null || actor.IsDead() || actor.IsDying())
            {
                open.Parts.RemoveAt(i);
                continue;
            }
            if (actor._isCombatAware)
            {
                Close(open, NpcGatheringEnd.Fighting, part.Npc, default, "in a fight (" + Name(actor._activeGroup) + ")");
                return;
            }
            var group = actor._activeGroup;
            var live = group is { WasCollected: false } && group;
            // A part with a seat is his only at that seat: the same group at another, of his own accord, is not it.
            var seated = part.Seat is not { } seat || NpcActions.HoldsSeat(actor, seat);
            part.Running = part.Run != IntPtr.Zero && live && group.Pointer == part.Run && seated;
            if (now >= part.Until)
            {
                open.Parts.RemoveAt(i);
                continue;
            }
            if (part.Running || now < part.RetryAt || asked >= AsksPerStep) continue;
            // One already at the part's group (of its own accord, or the game took a moment to start ours) is at its part;
            // one sat at another seat is stood up, and asked once he is.
            if (live && string.Equals(group.name, part.Group, StringComparison.Ordinal))
            {
                if (!seated)
                {
                    actor.InterruptCurrentAction(InterruptReason.Priority);
                    part.RetryAt = now + BusySeconds;
                    continue;
                }
                part.Run = group.Pointer;
                part.Running = true;
                continue;
            }
            // One the game has busy is looked at again in a second.
            if (!Idle(actor, live ? group : null))
            {
                part.RetryAt = now + BusySeconds;
                continue;
            }
            asked++;
            Ask(part, actor, now);
            if (part.Last.Status is NpcActionStatus.NoBehaviour or NpcActionStatus.NotActive or NpcActionStatus.Dead
                || part.Last.Status == NpcActionStatus.NoTarget && part.Target != NpcGatheringTarget.OwnChoice) open.Parts.RemoveAt(i);
        }
    }

    private static void Ask(Part part, VailActor actor, float now)
    {
        var scope = NpcScope.Npc(part.Npc);
        part.Last = part.Target switch
        {
            NpcGatheringTarget.Fire => part.Seat is { } seat && NpcActions.HoldSeat(part.Npc, seat) is { Ok: false } held ? held
                : NpcActions.AtFire(scope, part.Group, part.Thought),
            NpcGatheringTarget.Ring => NpcActions.AtRing(scope, part.Group),
            NpcGatheringTarget.Npc => NpcActions.AtNpc(scope, part.Group, part.TargetNpc, part.Thought),
            _ => part.Thought != null ? NpcActions.Run(scope, part.Group, part.Thought, part.Force) : NpcActions.Run(scope, part.Group, part.Force)
        };
        if (part.Last.Status == NpcActionStatus.Budget) return;
        part.Asks++;
        part.RetryAt = now + RetrySeconds;
        _asks++;
        if (!part.Last.Ok) return;
        _done++;
        var group = actor._activeGroup;
        part.Run = group is { WasCollected: false } && group && string.Equals(group.name, part.Group, StringComparison.Ordinal) ? group.Pointer : IntPtr.Zero;
        part.Running = part.Run != IntPtr.Zero;
    }

    // Free for its part: in the world state, between thoughts or at an idle.
    private static bool Idle(VailActor actor, Group group)
    {
        var state = actor._currentState;
        if (state is null || state.WasCollected || !string.Equals(state._name, WorldState, StringComparison.Ordinal)) return false;
        return group == null || Idles.Contains(group.name);
    }

    private static void OnAwareness(AwarenessChange change)
    {
        if (change.After < AwarenessLevel.Searching || Open.Count == 0) return;
        Broke(change.NpcId, NpcGatheringEnd.Alerted, change.Player, change.After == AwarenessLevel.Alerted ? "alerted" : "searching");
    }

    private static void OnHit(NpcHit hit)
    {
        if (Open.Count == 0 || hit.VictimKind != NpcKind.Cannibal) return;
        // Two of one family slapping each other in the ring is the gathering itself.
        if (hit.AttackerFamily == hit.VictimFamily && hit.AttackerFamily != 0 && GatheringOf(hit.AttackerId) != 0) return;
        Broke(hit.VictimId, NpcGatheringEnd.Hurt, default, "hit by npc " + hit.AttackerId + " (" + NpcDirectory.TypeName(hit.AttackerType) + ")");
    }

    private static void OnPlayerHit(in GameplayEvent e)
    {
        if (Open.Count == 0 || !NpcDirectory.TryGetId(e.NodeId, out var id)) return;
        Broke(id, NpcGatheringEnd.Hurt, e.Actor, "hit by a player");
    }

    private static void Broke(int npcId, NpcGatheringEnd reason, PlayerKey player, string detail)
    {
        foreach (var open in Open)
            if (!open.Closed && PartOf(open, npcId) != null) Close(open, reason, npcId, player, detail);
        if (!_ticking) Flush();
    }

    private static void Close(Gathering open, NpcGatheringEnd reason, int npcId, PlayerKey player, string detail)
    {
        if (open.Closed) return;
        open.Closed = true;
        foreach (var hold in open.Holds) hold.Dispose();
        open.Holds.Clear();
        if (reason is not (NpcGatheringEnd.Ended or NpcGatheringEnd.World)) _broken++;
        var ended = new NpcGatheringEnded(open.Id, open.Family, open.Name, reason, npcId, player, UnityEngine.Time.time - open.Started, detail);
        Last[_endings++ % MaximumEndings] = ended;
        Pending.Add(ended);
    }

    // Closed gatherings go, and their endings are told, outside the step and the game's own callbacks.
    private static void Flush()
    {
        Open.RemoveAll(open => open.Closed);
        if (Open.Count == 0) Listen(false);
        if (Pending.Count == 0) return;
        var told = Pending.ToArray();
        Pending.Clear();
        foreach (var ended in told)
        {
            if (Ended == null) break;
            foreach (var handler in Ended.GetInvocationList())
            {
                try { ((Action<NpcGatheringEnded>)handler)(ended); }
                catch (Exception error) { GameplayRuntime.ReportHandler("npc gathering", error); }
            }
        }
    }

    // The alarms are listened to only while a gathering is open.
    private static void Listen(bool on)
    {
        if (on == Subscriptions.Count > 0) return;
        if (!on)
        {
            NpcAwareness.Changed -= OnAwareness;
            NpcFights.HurtByNpc -= OnHit;
            foreach (var subscription in Subscriptions) subscription.Dispose();
            Subscriptions.Clear();
            return;
        }
        NpcAwareness.Changed += OnAwareness;
        NpcFights.HurtByNpc += OnHit;
        Subscriptions.Add(GameplayEvents.Subscribe(GameplayEventKind.NpcHurt, OnPlayerHit));
    }

    internal static void Reset()
    {
        foreach (var open in Open) Close(open, NpcGatheringEnd.World, 0, default, null);
        Flush();
        _next = 0;
    }

    internal static void Describe(List<string> lines)
    {
        lines.Add("gatherings: " + Open.Count + " open, " + _asks + " part(s) asked, " + _done + " taken up, " + _broken + " broken up");
        var now = UnityEngine.Time.time;
        foreach (var open in Open)
        {
            var running = 0;
            foreach (var part in open.Parts)
                if (part.Running) running++;
            lines.Add("  " + open.Id + " " + open.Name + " of family " + open.Family + ", " + F(now - open.Started) + " s: " + open.Parts.Count + " part(s), "
                + running + " at them");
            foreach (var part in open.Parts)
                lines.Add("    npc " + part.Npc + " " + part.Group + (part.Target == NpcGatheringTarget.OwnChoice ? "" : " at the " + part.Target.ToString().ToLowerInvariant())
                    + (part.Seat is { } seat ? ", his seat by (" + F(seat.X) + ", " + F(seat.Z) + ")" : "")
                    + (part.Running ? ", at it" : ", not at it") + ", " + F(part.Until - now) + " s left, asked " + part.Asks + (part.Asks > 0 ? " -> " + part.Last : ""));
        }
        var count = Math.Min(_endings, MaximumEndings);
        for (var i = 0; i < count; i++)
        {
            var ended = Last[(_endings - count + i) % MaximumEndings];
            lines.Add("  ended " + ended.Id + " " + ended.Name + " of family " + ended.FamilyId + " after " + F(ended.Seconds) + " s: " + ended.Reason
                + (ended.NpcId != 0 ? ", npc " + ended.NpcId : "") + (string.IsNullOrEmpty(ended.Detail) ? "" : ", " + ended.Detail));
        }
    }

    internal static void WarmListeners() => Warmup.Listeners(Ended);

    private static Gathering Find(int id)
    {
        foreach (var open in Open)
            if (open.Id == id && !open.Closed) return open;
        return null;
    }

    private static Part PartOf(Gathering open, int npcId)
    {
        foreach (var part in open.Parts)
            if (part.Npc == npcId) return part;
        return null;
    }

    private static string Name(Group group) => group is { WasCollected: false } && group ? group.name : "between thoughts";

    private static string F(float value) => value.ToString("0.#", CultureInfo.InvariantCulture);
}
