// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Globalization;
using Il2CppInterop.Runtime;
using Modstoke.Loader;
using Modstoke.Sons.Gameplay;
using global::Sons.Ai;
using global::Sons.Ai.Vail;
using global::Sons.Ai.Vail.StimuliTypes;
using UnityEngine;
using Vector3 = System.Numerics.Vector3;

namespace Modstoke.Sons.Npc;

/// <summary>Work at a tree or a bush.</summary>
public enum NpcWorkKind : byte
{
    /// <summary>Strikes at a tree until it falls the game's way.</summary>
    Chop,
    /// <summary>Crouches at a place for one of the game's bush searches: picking at a bush, laying something down.</summary>
    Pick
}

/// <summary>One NPC's work now.</summary>
/// <param name="Working">At the place and at it, not still on the way.</param>
/// <param name="Blows">Blows struck at the tree so far, by the swing's beat.</param>
public readonly record struct NpcWork(int NpcId, NpcWorkKind Kind, Vector3 Place, bool Working, int Blows, float Seconds);

/// <summary>Work that ended.</summary>
/// <param name="Done">The tree fell, or the crouch was held to its end; false when something stopped it first.</param>
/// <param name="Player">The player whose noticing or blow stopped it, when it was one.</param>
/// <param name="Waits">Felled out of every player's sight: the tree stands, with no logs, until <see cref="WorldTrees.Felled"/>
/// tells it a stump (<see cref="TreeFellResult.Waits"/>).</param>
public readonly record struct NpcWorkEnded(int NpcId, NpcWorkKind Kind, Guid Tree, Vector3 Place, bool Done, int Blows, float Seconds, string Why,
    PlayerKey Player, bool Waits = false);

/// <summary>A berry bush near players, with the berries the game gives from it (its item type, such as Blueberries).</summary>
public readonly record struct BushInfo(Vector3 Position, string Kind);

/// <summary>NPCs at work at trees and bushes: a man felling a tree, someone crouched picking at a bush.</summary>
/// <remarks>
/// Authority only, game thread. The walk there is the game's own bush search (<c>InvestigateBush</c>: walk up, align to the
/// spot, crouch), aimed at a spot of ours on the bush or the trunk that is kept facing it from where he is, since the walk
/// turns him the spot's way. The walk often leaves a felling man facing away from the trunk, so he is turned to it with
/// the game's own turn as the knock starts, and again whenever he is off it while he swings. A vanilla client sees a
/// cannibal walk up and crouch, or knock at the trunk: a man who stands at his tree
/// is put in the door knock's slot (<c>DoorKnock</c>) by its parameter,
/// which the game sends on to every client, and kept from the crouch. The door knock's own group is a fight's, which the
/// game drops for a man going about his day. A felling is counted by the slot's beat, the first blow 1.55 s into it and
/// one every 1.65 s, six to an entry, and at <see cref="BlowsToFell"/> the tree is felled with <see cref="WorldTrees.Fell"/>.
/// Where the walk brings the NPC to a bush and the crouch does not start within a few seconds, it is started by its
/// parameter too. While at work the game's own wanders are held for it. The work ends, raising <see cref="Ended"/>, when
/// it is done, and when the NPC dies, leaves the full simulation, is alerted to a player, fights, is hurt or never gets
/// there. Who works where, the clips it wears (<see cref="NpcClips.TryWear"/>) and what it holds
/// (<see cref="NpcWeapons.TryHold"/>) are the mod's.
/// </remarks>
public static class NpcTrees
{
    /// <summary>Blows a tree takes to fall: one entry of the knock's slot, whose end turns him away from the trunk.</summary>
    public const int BlowsToFell = 6;
    public const int MaximumWorkers = 16;
    private const float StepSeconds = 0.25f, StandMetres = 1.2f, CloseMetres = 1.2f, AtMetres = 3f, AskSeconds = 4f, StartSeconds = 3f,
        LateSeconds = 150f, FirstBlow = 1.55f, BlowEvery = 1.65f, SlotSeconds = 13.54f, PickSeconds = 8f, GroundMetres = 4f, FacingDegrees = 12f,
        DriftDegrees = 15f, TurnSeconds = 0.3f;
    private const int BlowsPerEntry = 6;
    private const string WalkGroup = "InvestigateBush", WorldState = "World";
    private static readonly int ChopSlot = Animator.StringToHash("Base Layer.CustomInteractions.DoorKnock"),
        PickSlotA = Animator.StringToHash("Base Layer.CustomInteractions.InvestigateBush.InvestigateBushA"),
        PickSlotB = Animator.StringToHash("Base Layer.CustomInteractions.InvestigateBush.InvestigateBushB"),
        ChopParameter = Animator.StringToHash("DoorKnock"), PickParameter = Animator.StringToHash("InvestigateBush");
    // The game's own choices that would walk a worker off, or call it home.
    private static readonly string[] Wanders =
    {
        "WorldExplore", "FemaleCannibalWorldExplore", "WorldGoToScenicZone", "LookAtView", "WorldPray", "TauntBoundEnemy", "HomeSitAtHut",
        "WorldSitByFire", "WorldMoveHome"
    };
    // Between things: a worker at one of these may be asked again.
    private static readonly HashSet<string> Idles = new(StringComparer.Ordinal) { "IdleFidget", "CannibalDistantYell", "FollowLeader", "InvestigateFire" };
    private static readonly List<Job> Jobs = new();
    private static readonly List<NpcWorkEnded> Pending = new();
    private static readonly List<(float Metres, Vector3 At, MonoBehaviourStimuli Bush)> Sorted = new();
    private static readonly List<IDisposable> Subscriptions = new();
    private static Il2CppSystem.Collections.Generic.List<Il2CppSystem.Type> _bushTypes;
    private static float _next;
    private static long _felled, _picked, _stopped, _pushed;

    private sealed class Job
    {
        internal int Npc;
        internal NpcWorkKind Kind;
        internal Guid Tree;
        internal TreeFeller By;
        internal Vector3 Place, Toward, Reached;
        internal float Started, AskAt, AtSince = float.NaN, WorkedFrom = float.NaN, Seconds, Metres = float.MaxValue, Struck = float.NaN, Facing = float.NaN,
            Worst = float.NaN, AtBlows = float.NaN, Round = float.NaN;
        internal int Blows, EntryBlows, Asks, TurnedBack;
        internal bool InSlot, Pushed;
        internal IntPtr Group;
        internal int Parameter;
        internal GameObject Spot;
        internal MonoBehaviourStimuli Stimulus;
        // The first time he was found turned off the trunk after a blow, and what the game had him doing.
        internal string Drift;
        internal string StopWhy;
        internal PlayerKey StopPlayer;
        internal readonly List<IDisposable> Holds = new();
    }

    /// <summary>Work that ended: a tree felled, a crouch done, or either stopped.</summary>
    public static event Action<NpcWorkEnded> Ended;

    /// <summary>NPCs at work now.</summary>
    public static int Count => Jobs.Count;

    // Anyone at work here or dragging a log, or the listeners still to be let go.
    internal static bool Busy => Jobs.Count > 0 || NpcLogs.Count > 0 || Subscriptions.Count > 0;

    /// <summary>Sends a man to fell a tree: he walks up to it, strikes it <see cref="BlowsToFell"/> times and it falls.</summary>
    /// <param name="fallToward">Which way it falls; away from him when zero.</param>
    /// <remarks>Regular males, Frank, Henry, Igor and Eddy have the slot; another rig answers NoBehaviour. The tree should be
    /// reserved by the caller (<see cref="WorldTrees.Reserve"/>) so no one else goes for it; it is let go when the work ends.</remarks>
    public static NpcActionResult Chop(int npcId, TreeInfo tree, TreeFeller by, Vector3 fallToward = default)
        => Begin(npcId, NpcWorkKind.Chop, tree.Position, tree.Locator, by, fallToward, 0);

    /// <summary>Sends an NPC to crouch at a place for one bush search: picking at a bush, laying something down at a fire.</summary>
    /// <param name="seconds">How long it stays down, at most one of the game's searches (10 s).</param>
    /// <remarks>Regular males, Frank, Henry, Igor and Eddy; another rig answers NoBehaviour.</remarks>
    public static NpcActionResult Pick(int npcId, Vector3 place, float seconds = PickSeconds)
        => Begin(npcId, NpcWorkKind.Pick, place, Guid.Empty, default, default, Math.Clamp(seconds, 1f, 9f));

    /// <summary>Stops an NPC's work; it goes back to its own day.</summary>
    public static bool Stop(int npcId, string why = null) => Mark(npcId, why ?? "stopped", default);

    public static bool TryRead(int npcId, out NpcWork work)
    {
        foreach (var job in Jobs)
            if (job.Npc == npcId)
            {
                work = Read(job);
                return true;
            }
        work = default;
        return false;
    }

    public static int CopyWork(Span<NpcWork> into)
    {
        var written = 0;
        foreach (var job in Jobs)
        {
            if (written == into.Length) break;
            into[written++] = Read(job);
        }
        return written;
    }

    /// <summary>Berry bushes near a place, nearest first, from those the game has spawned near players.</summary>
    public static int FindBushes(Vector3 centre, float radius, Span<BushInfo> into)
    {
        if (!GameplayAuthority.IsAuthority || !GameRuntime.IsWorldLoaded) return 0;
        try
        {
            using var capture = Timings.MeasureCapture("Npc.Trees.Find");
            _bushTypes ??= Types(Il2CppType.Of<BerryBushStimuli>());
            var query = Timings.MeasureCapture("Npc.Trees.Find.Query");
            var found = Stimuli.GetStimuliInRadius(U(centre), Math.Clamp(radius, 1f, 100f), _bushTypes);
            query.Dispose();
            Sorted.Clear();
            for (var i = 0; found != null && i < found.Count; i++)
            {
                // Every one found is a bush, asked for by its type: read as a stimulus, its place as the game's searches read
                // it, and wrapped as a bush only once given.
                var bush = found[i];
                if (bush is null || bush.WasCollected || !bush || !bush.isActiveAndEnabled || !bush._isValid) continue;
                var at = N(bush.Position());
                Sorted.Add((Vector3.DistanceSquared(at, centre), at, bush));
            }
            Sorted.Sort((a, b) => a.Metres.CompareTo(b.Metres));
            // The berries' name is read for those given only: each read makes a string.
            var written = 0;
            foreach (var (_, at, bush) in Sorted)
            {
                if (written == into.Length) break;
                into[written++] = new BushInfo(at, bush.TryCast<BerryBushStimuli>()?._itemType ?? "");
            }
            Sorted.Clear();
            return written;
        }
        catch (Exception error)
        {
            GameplayRuntime.ReportHandler("bush find", error);
            return 0;
        }
    }

    // Every frame from the NPC runtime while anyone works; the work is four times a second.
    internal static void Tick(float now)
    {
        NpcLogs.Tick(now);
        if (now < _next && now >= _next - StepSeconds) return;
        _next = now + StepSeconds;
        if (!GameplayAuthority.IsAuthority || !GameRuntime.IsWorldLoaded)
        {
            Reset();
            return;
        }
        // The work keeps the AI's own clock, which stands still while the game is paused.
        var time = Time.time;
        using (Timings.MeasureCapture("Npc.Trees"))
            for (var i = Jobs.Count - 1; i >= 0; i--)
                Step(Jobs[i], time);
        Flush();
        Listen(Jobs.Count > 0 || NpcLogs.Count > 0);
    }

    private static void Step(Job job, float now)
    {
        if (job.StopWhy != null)
        {
            End(job, false, job.StopWhy, job.StopPlayer);
            return;
        }
        var actor = NpcDirectory.FindActor(job.Npc);
        if (actor == null)
        {
            End(job, false, "it left the full simulation", default);
            return;
        }
        if (actor.IsDead() || actor.IsDying())
        {
            End(job, false, "it died", default);
            return;
        }
        if (actor._isCombatAware)
        {
            End(job, false, "it went into a fight (" + Fighting(actor) + ")", default);
            return;
        }
        var animator = actor._animator;
        if (animator is not { WasCollected: false } || !animator) return;
        var at = actor.transform.position;
        var spot = job.Spot.transform.position;
        var metres = new Vector2(at.x - spot.x, at.z - spot.z).magnitude;
        var there = metres <= AtMetres;
        // At a tree the walk's own crouch is kept off: he knocks instead.
        if (job.Kind == NpcWorkKind.Chop && (job.Pushed || there)) animator.SetBool(PickParameter, false);
        // Still walking up while the spot draws nearer.
        var coming = metres < job.Metres - 0.05f && metres > CloseMetres;
        job.Metres = metres;
        // Where he comes to stand is the walk's choice, and the walk turns him the way the spot faces: within reach the spot
        // is turned at each step to face the place from where he is, wherever the path brings him.
        var toPlace = new UnityEngine.Vector3(job.Place.X - at.x, 0, job.Place.Z - at.z);
        if (there)
        {
            if (toPlace.sqrMagnitude > 0.01f) job.Spot.transform.rotation = Quaternion.LookRotation(toPlace);
            if (job.Reached.LengthSquared() == 0) job.Reached = N(at) - job.Place;
        }
        var facing = NpcLogs.Off(N(actor.transform.forward), job.Place - N(at));
        // Only the slot played there counts: one sent on from a bush is still at the end of its crouch there.
        var slot = animator.GetCurrentAnimatorStateInfo(0);
        var inSlot = there && (job.Kind == NpcWorkKind.Chop ? slot.fullPathHash == ChopSlot : slot.fullPathHash == PickSlotA || slot.fullPathHash == PickSlotB);
        if (inSlot)
        {
            if (float.IsNaN(job.WorkedFrom)) job.WorkedFrom = now;
            job.InSlot = true;
            if (job.Kind == NpcWorkKind.Chop)
            {
                // How he faced the trunk as each blow landed, read at the step after it.
                var blows = BlowsIn(slot.normalizedTime * SlotSeconds);
                if (blows > job.EntryBlows) job.AtBlows = float.IsNaN(job.AtBlows) ? facing : Math.Max(job.AtBlows, facing);
                job.EntryBlows = blows;
                // Turned back to the trunk should anything still turn him off it while he swings.
                if (facing > DriftDegrees)
                {
                    if (Face(actor, toPlace)) job.TurnedBack++;
                    if (job.Blows + blows > 0)
                        job.Drift ??= F(facing) + " degrees after blow " + (job.Blows + blows) + ", " + F(toPlace.magnitude) + " m from the trunk, in " + GroupOf(actor);
                }
            }
            // A crouch started by its parameter would start again at its end while the parameter stayed set.
            else if (job.Pushed) Release(job, animator);
            // How it faced the place from the first blow, or the crouch, on.
            if (job.Kind == NpcWorkKind.Pick || job.Blows + job.EntryBlows > 0)
            {
                if (float.IsNaN(job.Facing))
                {
                    job.Facing = facing;
                    job.Round = NpcLogs.Off(N(at) - job.Place, job.Reached);
                }
                job.Worst = float.IsNaN(job.Worst) ? facing : Math.Max(job.Worst, facing);
            }
        }
        else if (job.InSlot)
        {
            job.InSlot = false;
            job.Blows += job.EntryBlows;
            job.EntryBlows = 0;
            if (job.Kind == NpcWorkKind.Pick)
            {
                End(job, true, "picked", default);
                return;
            }
        }
        if (job.Kind == NpcWorkKind.Chop && job.Blows + job.EntryBlows >= BlowsToFell)
        {
            var toward = job.Toward.LengthSquared() > 0.01f ? job.Toward : job.Place - N(actor.transform.position);
            var fell = WorldTrees.Fell(job.Tree, toward, job.By);
            // One fall at a time for each family: he swings on until his turn.
            if (fell.Status == NpcActionStatus.Budget) return;
            End(job, fell.Ok, !fell.Ok ? "the tree: " + fell : fell.Waits ? "felled out of every player's sight: a stump once its place unloads"
                : fell.StumpOnly ? "felled (a stump: its place is not loaded)" : "felled", default, fell.Waits);
            return;
        }
        if (job.Kind == NpcWorkKind.Pick && !float.IsNaN(job.WorkedFrom) && now - job.WorkedFrom >= job.Seconds)
        {
            End(job, true, "picked", default);
            return;
        }
        if (float.IsNaN(job.WorkedFrom) && now - job.Started > LateSeconds)
        {
            End(job, false, "it never got there (asked " + job.Asks + " times)", default);
            return;
        }
        var group = actor._activeGroup;
        var running = group is { WasCollected: false } && group && group.Pointer == job.Group;
        if (!running && !inSlot && !job.Pushed && now >= job.AskAt && Free(actor, group)) Ask(job, actor, now);
        // Set by us, it would start the slot again wherever the game walks it.
        if (job.Pushed && !there) Release(job, animator);
        if (!there) job.AtSince = float.NaN;
        if (inSlot || job.Pushed || !there) return;
        // At a tree the knock starts once he stands there and the walk has turned him to the trunk; at a bush the crouch is
        // the walk's own, started by its parameter only where it never came.
        if (float.IsNaN(job.AtSince)) job.AtSince = now;
        var turning = now - job.AtSince < StartSeconds;
        if (job.Kind == NpcWorkKind.Pick ? turning : coming || turning && facing > FacingDegrees) return;
        if (job.Kind == NpcWorkKind.Chop)
        {
            job.Struck = new Vector2(job.Place.X - at.x, job.Place.Z - at.z).magnitude;
            // The walk's turn doesn't always come: he is turned to the trunk as the knock starts, before its first blow.
            if (facing > FacingDegrees && job.Struck > 0.1f) Face(actor, toPlace);
        }
        animator.SetBool(job.Parameter, true);
        job.Pushed = true;
        _pushed++;
    }

    private static NpcActionResult Begin(int npcId, NpcWorkKind kind, Vector3 place, Guid tree, TreeFeller by, Vector3 toward, float seconds)
    {
        if (!GameplayAuthority.IsAuthority) return Result(NpcActionStatus.NotAuthority, "only the host or server sets NPCs to work");
        if (!GameRuntime.IsWorldLoaded) return Result(NpcActionStatus.NoWorld, null);
        try
        {
            using var capture = Timings.MeasureCapture("Npc.Trees");
            var actor = NpcDirectory.FindActor(npcId);
            if (actor == null) return Result(NpcActionStatus.NotActive, "no full actor has that id now");
            if (actor.IsDead() || actor.IsDying()) return Result(NpcActionStatus.Dead, null);
            if (Jobs.Count >= MaximumWorkers) return Result(NpcActionStatus.Budget, MaximumWorkers + " are at work already");
            foreach (var other in Jobs)
                if (other.Npc == npcId) return Result(NpcActionStatus.Refused, "it is at work already");
            if (NpcLogs.TryRead(npcId, out _)) return Result(NpcActionStatus.Refused, "it is dragging a log");
            if (!NpcBehaviours.TryFind(actor, WalkGroup, out var group)) return Result(NpcActionStatus.NoBehaviour, "its rig has no " + WalkGroup);
            // The spot is the bush or the trunk itself, which the game's walk stops short of, turned to face it from his
            // side. Where it will stand must be ground it walks on.
            var from = actor.transform.position;
            var target = U(place);
            var side = new UnityEngine.Vector3(from.x - target.x, 0, from.z - target.z);
            if (side.sqrMagnitude < 0.01f) side = -actor.transform.forward;
            AiUtilities.GetClosestNavMeshPoint(target + side.normalized * StandMetres, actor.GetNavGraphMask(), GroundMetres, out var walkable);
            if (!walkable) return Result(NpcActionStatus.NoTarget, "no ground it can stand on within " + F(GroundMetres) + " m of the place");
            var spot = new GameObject("Modstoke work spot " + npcId);
            spot.transform.SetPositionAndRotation(target, Quaternion.LookRotation(-side));
            // A stimulus no group of the game looks for, so only the one sent there comes.
            var stimulus = spot.AddComponent<WallClimbBoostStimuli>();
            var job = new Job
            {
                Npc = npcId, Kind = kind, Tree = tree, By = by, Place = place, Toward = toward, Seconds = seconds, Started = Time.time, Group = group.Pointer,
                Parameter = kind == NpcWorkKind.Chop ? ChopParameter : PickParameter, Spot = spot, Stimulus = stimulus
            };
            Hold(npcId, job.Holds);
            Jobs.Add(job);
            Listen(true);
            Ask(job, actor, job.Started);
            return new NpcActionResult(NpcActionStatus.Done, 1, "walking " + F(UnityEngine.Vector3.Distance(from, target)) + " m to "
                + (kind == NpcWorkKind.Chop ? "the tree" : "the place"));
        }
        catch (Exception error)
        {
            GameplayRuntime.ReportHandler("npc work", error);
            return Result(NpcActionStatus.Failed, error.GetType().Name + ": " + error.Message);
        }
    }

    // The game's own turn over a moment: an actor's move state carries his heading and sets his transform from it every
    // frame, so a transform turned directly was turned straight back (39 times in one fell).
    private static bool Face(VailActor actor, UnityEngine.Vector3 toward)
    {
        var move = actor._moveState;
        if (move is null || move.WasCollected || toward.sqrMagnitude < 0.01f) return false;
        move.SnapToFaceDirection(toward, TurnSeconds);
        return true;
    }

    private static void Ask(Job job, VailActor actor, float now)
    {
        job.AskAt = now + AskSeconds;
        job.Asks++;
        NpcActions.AimAt(actor, WalkGroup, null, job.Stimulus);
    }

    // Free to be asked: in the world state, between thoughts or at an idle.
    private static bool Free(VailActor actor, Group group)
    {
        var state = actor._currentState;
        if (state is null || state.WasCollected || !string.Equals(state._name, WorldState, StringComparison.Ordinal)) return false;
        return group is not { WasCollected: false } || !group || Idles.Contains(group.name);
    }

    // What one at work fights, for the line that ends the work: the game's group and the target it acts on, a player
    // (and whether the family holds them to a truce) or another stimulus by its type and name.
    internal static string Fighting(VailActor actor)
    {
        var active = actor._activeStimuli;
        var source = active is { WasCollected: false } && active._active ? active._stimuliSource : null;
        if (source is null || source.WasCollected || !source) return GroupOf(actor) + ", no target";
        foreach (var player in AiPlayers.All)
            if (player.StimuliPointer == source.Pointer)
                return GroupOf(actor) + ", at player " + player.Key + (NpcTruce.IsHeld(actor.FamilyId, player.Key) ? ", whom the family holds to a truce" : "");
        return GroupOf(actor) + ", at " + source.GetIl2CppType().Name + " " + source.name;
    }

    private static string GroupOf(VailActor actor)
    {
        var group = actor._activeGroup;
        return group is { WasCollected: false } && group ? group.name : "no group";
    }

    // Blows struck in an entry of the slot so far, from the time into it.
    private static int BlowsIn(float seconds) => seconds < FirstBlow ? 0 : Math.Min(BlowsPerEntry, 1 + (int)((seconds - FirstBlow) / BlowEvery));

    private static void End(Job job, bool done, string why, PlayerKey player, bool waits = false)
    {
        Jobs.Remove(job);
        var actor = NpcDirectory.FindActor(job.Npc);
        if (job.Pushed && actor != null) Release(job, actor._animator);
        foreach (var hold in job.Holds) hold.Dispose();
        job.Holds.Clear();
        if (job.Spot is { WasCollected: false } spot && spot) UnityEngine.Object.Destroy(spot);
        if (job.Tree != Guid.Empty && !done) WorldTrees.Release(job.Tree);
        if (done && job.Kind == NpcWorkKind.Chop) _felled++;
        else if (done) _picked++;
        else _stopped++;
        var seconds = Time.time - job.Started;
        // Which way it faced the place at its first blow or crouch, at most while at it and as it ended, and how far round the
        // place it stood from where it came within reach.
        var facing = float.IsNaN(job.Facing) ? "" : ", facing " + F(job.Facing) + " degrees off it at first, at most " + F(job.Worst)
            + (float.IsNaN(job.AtBlows) ? "" : " (" + F(job.AtBlows) + " as a blow landed)")
            + (actor != null ? ", " + F(NpcLogs.Off(N(actor.transform.forward), job.Place - N(actor.transform.position))) + " at the end" : "")
            + (job.TurnedBack > 0 ? ", turned back to it " + job.TurnedBack + " time(s)" : "") + (job.Drift != null ? ", turned off it " + job.Drift : "")
            + ", standing " + F(job.Round) + " degrees round from where it came within reach";
        RuntimeEntryPoint.LogSource?.LogInfo("[Work] npc " + job.Npc + " " + (job.Kind == NpcWorkKind.Chop ? "felling" : "picking") + " at " + At(job.Place)
            + " ended after " + F(seconds) + " s, " + (job.Blows + job.EntryBlows) + " blow(s)" + (job.Pushed ? ", its slot started by its parameter" : "")
            + (float.IsNaN(job.Struck) ? "" : ", struck from " + F(job.Struck) + " m") + facing + ": " + why);
        Pending.Add(new NpcWorkEnded(job.Npc, job.Kind, job.Tree, job.Place, done, job.Blows + job.EntryBlows, seconds, why, player, waits));
    }

    private static void Release(Job job, Animator animator)
    {
        job.Pushed = false;
        if (animator is { WasCollected: false } && animator) animator.SetBool(job.Parameter, false);
    }

    private static NpcWork Read(Job job)
        => new(job.Npc, job.Kind, job.Place, !float.IsNaN(job.WorkedFrom), job.Blows + job.EntryBlows, Time.time - job.Started);

    private static bool Mark(int npcId, string why, PlayerKey player)
    {
        foreach (var job in Jobs)
            if (job.Npc == npcId)
            {
                job.StopWhy ??= why;
                job.StopPlayer = player;
                return true;
            }
        return false;
    }

    // Endings are told outside the step and the game's own callbacks.
    private static void Flush()
    {
        if (Pending.Count == 0) return;
        var told = Pending.ToArray();
        Pending.Clear();
        foreach (var ended in told)
        {
            if (Ended == null) break;
            foreach (var handler in Ended.GetInvocationList())
            {
                try { ((Action<NpcWorkEnded>)handler)(ended); }
                catch (Exception error) { GameplayRuntime.ReportHandler("npc work ended", error); }
            }
        }
    }

    // The game's own wanders held for one at work, for its trees, bushes and logs alike.
    internal static void Hold(int npcId, List<IDisposable> into)
    {
        foreach (var wander in Wanders) into.Add(NpcThoughtPolicy.Hold(wander, NpcScope.Npc(npcId)));
    }

    // What stops work, listened to only while anyone works here or drags a log.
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

    internal static void Listen() => Listen(true);

    // Noticing a player and going for him stops it; watching one does not.
    private static void OnAwareness(AwarenessChange change)
    {
        if (change.After < AwarenessLevel.Alerted) return;
        Stopped(change.NpcId, "alerted to player " + change.Player, change.Player);
    }

    private static void OnHit(NpcHit hit) => Stopped(hit.VictimId, "hit by npc " + hit.AttackerId + " (" + NpcDirectory.TypeName(hit.AttackerType) + ")", default);

    private static void OnPlayerHit(in GameplayEvent e)
    {
        if (NpcDirectory.TryGetId(e.NodeId, out var id)) Stopped(id, "hit by player " + e.Actor, e.Actor);
    }

    private static void Stopped(int npcId, string why, PlayerKey player)
    {
        Mark(npcId, why, player);
        NpcLogs.Stop(npcId, why, player);
    }

    // Once a world, while it comes up: this code, the first search for trees, bushes and logs, the reads a log is checked
    // with, the hauls' drag and the first spot of a session. The rig server's first tree search took 4.1 ms in play.
    internal static void Warm(UnityEngine.Vector3 at)
    {
        try
        {
            using var capture = Timings.MeasureCapture("Npc.Trees.Warm");
            Warmup.Prepare(typeof(NpcTrees), typeof(NpcLogs));
            WorldTrees.Find(N(at), 30f, new TreeInfo[1]);
            FindBushes(N(at), 30f, new BushInfo[1]);
            NpcLogs.Find(N(at), 30f, stackalloc LogInfo[1]);
            NpcLogs.WarmDrags();
            var spot = new GameObject("Modstoke work spot");
            spot.AddComponent<WallClimbBoostStimuli>();
            spot.GetComponentInParent<Rigidbody>();
            spot.GetComponentInParent<global::Sons.Gameplay.TreeCutting.FallingTreeTrunkNetworkProxy>();
            UnityEngine.Object.Destroy(spot);
            Warmup.Listeners(Ended);
        }
        catch (Exception error) { GameplayRuntime.ReportHandler("npc work warm", error); }
    }

    internal static void Reset()
    {
        for (var i = Jobs.Count - 1; i >= 0; i--) End(Jobs[i], false, "the world closed", default);
        Flush();
        NpcLogs.Reset();
        Listen(false);
        _next = 0;
    }

    internal static void Describe(List<string> lines)
    {
        lines.Add("work: " + Jobs.Count + " at it, " + _felled + " tree(s) felled, " + _picked + " crouch(es) done, " + _stopped + " stopped, " + _pushed
            + " slot(s) started by parameter");
        var now = Time.time;
        foreach (var job in Jobs)
            lines.Add("  npc " + job.Npc + " " + (job.Kind == NpcWorkKind.Chop ? "felling" : "picking") + " at " + At(job.Place) + ", " + F(now - job.Started) + " s, "
                + (float.IsNaN(job.WorkedFrom) ? "on the way" : "at it") + ", " + (job.Blows + job.EntryBlows) + " blow(s), asked " + job.Asks
                + (job.Pushed ? ", slot by parameter" : "") + (!float.IsNaN(job.WorkedFrom) && NpcDirectory.FindActor(job.Npc) is { } actor
                    ? ", facing " + F(NpcLogs.Off(N(actor.transform.forward), job.Place - N(actor.transform.position))) + " degrees off it" : ""));
        NpcLogs.Describe(lines);
    }

    internal static Il2CppSystem.Collections.Generic.List<Il2CppSystem.Type> Types(Il2CppSystem.Type type)
    {
        var list = new Il2CppSystem.Collections.Generic.List<Il2CppSystem.Type>();
        list.Add(type);
        return list;
    }

    private static NpcActionResult Result(NpcActionStatus status, string detail) => new(status, 0, detail);

    internal static UnityEngine.Vector3 U(Vector3 value) => new(value.X, value.Y, value.Z);

    internal static Vector3 N(UnityEngine.Vector3 value) => new(value.x, value.y, value.z);

    internal static string At(Vector3 place) => "(" + F(place.X) + ", " + F(place.Y) + ", " + F(place.Z) + ")";

    internal static string F(float value) => value.ToString("0.#", CultureInfo.InvariantCulture);
}
