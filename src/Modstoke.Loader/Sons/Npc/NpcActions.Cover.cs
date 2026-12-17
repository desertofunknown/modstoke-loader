// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Diagnostics;
using Construction.Utils;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using Modstoke.Loader;
using Modstoke.Sons.Gameplay;
using global::Sons.Ai.Vail;
using global::Sons.Ai.Vail.StimuliTypes;
using global::Sons.Animation.Mae;
using global::Sons.TerrainDetail;
using UnityEngine;

namespace Modstoke.Sons.Npc;

/// <summary>How much of an NPC a player's eyes reach.</summary>
/// <param name="Blocked">How many of the lines from the player's eyes to the NPC (knee, chest and head height) something
/// solid cuts: terrain, a tree, a rock or a built piece.</param>
/// <param name="Blocker">What cut the first line it cut, as layer and object name; empty when nothing did.</param>
public readonly record struct NpcSight(int Blocked, int Lines, float Metres, string Blocker)
{
    /// <summary>Nothing stands between them.</summary>
    public bool Clear => Blocked == 0;
    /// <summary>Every line is cut: the player cannot see the NPC at all.</summary>
    public bool Hidden => Blocked == Lines;
}

// Cover from a player who shoots from further than they can throw: the nearest place his eyes do not reach.
public static partial class NpcActions
{
    /// <summary>How far cover is looked for around the NPC, in metres.</summary>
    public const float CoverMetres = 12f;
    // The women's run behind a friend: a move aligned behind its target away from the enemy, a hold and a crouch. The copy
    // aligns away from the nearest player instead, since the game looks for an enemy only within 40 m; muddies have their own
    // hide behind a tree, which peeks.
    private const string CoverSource = "RunBehindFriend", MuddyCover = "HideBehindTree", CoverNeed = "Crouch";
    // The game ends the run a random 1 to 1.2 m past the mark, away from the player, so the mark stands that far short of
    // the place; a place behind a tree is 0.7 m behind its trunk, where its shadow is widest. A search stops at a
    // millisecond (a loaded server's first took 2), and tries two places past the first that hides the body for one that
    // hides the shoulders too.
    private const float CoverHoldSeconds = 30f, BehindMin = 1f, BehindMax = 1.2f, TreeMetres = 0.7f, EyeMetres = 1.6f, SightShort = 0.35f,
        ShoulderMetres = 0.2f, CoverTakenSeconds = 12f, CoverTakenMetres = 1.5f, TowardShooterMetres = 6f, CoverSearchMs = 1f;
    private const int CoverChecks = 16, WholeChecks = 2, CoverRings = 3, CoverBearings = 10;
    private static readonly float[] SightHeights = { 0.6f, 1.0f, 1.5f };
    private static readonly List<(Vector3 At, float Until)> TakenPlaces = new();
    private static readonly List<(float Metres, Vector3 At, bool Tree)> CoverPlaces = new();
    private static readonly List<(int Npc, Group Group, Vector3 Mark)> CoverRuns = new();
    private static Il2CppSystem.Collections.Generic.List<WorldObjectLocator> _treesFound;
    private static Il2CppStructArray<RaycastHit> _sightHits;
    private static Group _cover;
    private static string _coverNote;
    private static bool _coverFailed;
    private static int _sightMask;

    /// <summary>What the cover copy is: the sequence it was made from and what was changed, or why none could be made.</summary>
    public static string CoverNote => _coverNote ?? "not made yet";

    /// <summary>Sends an NPC to the nearest place that hides it from a player, crouched, for the game's own hold.</summary>
    /// <param name="from">The player it hides from.</param>
    /// <param name="metres">How far around the NPC a place is looked for.</param>
    /// <remarks>
    /// The women's own cover run (<c>RunBehindFriend</c>: run to a place behind the target away from the enemy, hold,
    /// crouch), copied once with the move aligned away from the nearest player, since the game's own looks for an enemy
    /// within 40 m only. Men borrow the copy, which their rig plays (it sets only <c>Crouch</c>, which their animator has);
    /// muddies hide with their own <c>HideBehindTree</c>, which peeks round. The place is the nearest within reach, behind a
    /// tree or anywhere round the NPC (a hut, a rock, a fold of the ground), where the player's eyes reach neither chest nor
    /// head and the NPC can stand, among up to sixteen checked in at most a millisecond, and not one another NPC went to in
    /// the last seconds. Where it stands the lines to a body's knee, chest and head are cut; one of the next two that hides
    /// the chest a shoulder's width either side too is taken before it. A NoTarget says how the places checked failed. A
    /// rig without the crouch, or a run with no thoughts, answers NoBehaviour, and so does every man until the copy is made
    /// (<see cref="CoverNote"/>): while the world comes up, from the women's rig in the game's actor pools, or else in a
    /// frame of its own once a rig that lists the women's run has been read. Done means the run is queued: it starts in
    /// the next frame, so the search and the game's own move and path are never paid in one, and an NPC that dies or goes
    /// before then never starts it. The game may break the run off for something it rates higher (a hit, a startle);
    /// <see cref="InCover"/> says whether it is on it.
    /// </remarks>
    public static NpcActionResult TakeCover(int npcId, PlayerKey from, float metres = CoverMetres)
    {
        const string action = "cover";
        var scope = NpcScope.Npc(npcId);
        if (!Ready(scope, out var early)) return Note(action, scope, early);
        try
        {
            using var measure = AiTelemetry.Measure(AiScope.Actions);
            using var capture = Timings.MeasureCapture("Npc.Actions");
            var actor = NpcDirectory.FindActor(npcId);
            if (actor == null) return Note(action, scope, Result(NpcActionStatus.NotActive, "no full actor has that id now"));
            if (actor.IsDead() || actor.IsDying()) return Note(action, scope, Result(NpcActionStatus.Dead, null));
            var player = Player(from);
            if (player == null) return Note(action, scope, Result(NpcActionStatus.OutOfReach, "the player is not known here"));
            var rig = RigOf(actor.TypeId);
            Group group;
            var own = rig == NpcRig.Muddy;
            if (own)
            {
                if (!NpcBehaviours.TryFind(actor, MuddyCover, out group)) return Note(action, scope, Result(NpcActionStatus.NoBehaviour, "its type has no " + MuddyCover));
            }
            else
            {
                // Never made here: the copy costs a few milliseconds and has a frame of its own.
                group = Live(_cover) ? _cover : null;
                if (group == null)
                    return Note(action, scope, Result(NpcActionStatus.NoBehaviour, _coverNote ?? "the cover run is not made yet: no rig near a player lists " + CoverSource));
                var have = NpcBehaviours.Parameters(actor);
                if (have == null || !have.Contains(CoverNeed)) return Note(action, scope, Result(NpcActionStatus.NoBehaviour, "its rig lacks " + CoverNeed));
                own = NpcBehaviours.TryFind(actor, CoverSource, out _);
            }
            // What the run's aim in the next frame needs, so a Done here starts.
            if (group._thoughts is not { WasCollected: false, Count: > 0 }) return Note(action, scope, Result(NpcActionStatus.NoBehaviour, group.name + " has no thoughts"));
            if (!Spend()) return Note(action, scope, Result(NpcActionStatus.Budget, null));
            metres = Math.Clamp(metres, 3f, 25f);
            bool found;
            Vector3 at;
            string what;
            using (Timings.MeasureCapture("Npc.Actions.Hide")) found = CoverPlace(actor, player.Position, metres, out at, out what);
            if (!found) return Note(action, scope, Result(NpcActionStatus.NoTarget, "nothing within " + F(metres) + " m hides it from the player (" + what + ")"));
            CoverRuns.RemoveAll(run => run.Npc == npcId);
            CoverRuns.Add((npcId, group, at));
            return Note(action, scope, new NpcActionResult(NpcActionStatus.Done, 1, group.name + (own ? "" : " (borrowed)") + " behind " + what + ", "
                + F(Vector3.Distance(actor.transform.position, at)) + " m off, " + F(Vector3.Distance(at, player.Position)) + " m from the player"));
        }
        catch (Exception error) { return Note(action, scope, Fault(error)); }
    }

    // One run a frame, the frame after its search: the mark with its stimulus, and the group aimed at it.
    private static void RunCover()
    {
        var (npcId, group, at) = CoverRuns[0];
        CoverRuns.RemoveAt(0);
        try
        {
            using var capture = Timings.MeasureCapture("Npc.Actions.Cover.Run");
            var actor = NpcDirectory.FindActor(npcId);
            if (actor == null || actor.IsDead() || actor.IsDying() || !Live(group)) return;
            var mark = new GameObject("Modstoke cover " + npcId);
            mark.transform.position = at;
            var stimulus = mark.AddComponent<TreeCutStimuli>();
            Keep(mark, CoverHoldSeconds);
            if (!Live(stimulus) || !Aim(actor, group, stimulus))
                RuntimeEntryPoint.LogSource?.LogWarning("[Npc] npc " + npcId + "'s cover run did not start: " + (Live(stimulus) ? group.name + " has no thoughts" : "the mark has no stimulus"));
        }
        catch (Exception error) { GameplayRuntime.ReportHandler("npc cover run", error); }
    }

    /// <summary>Whether an NPC is on its way to cover, or hiding there (<see cref="TakeCover"/>).</summary>
    public static bool InCover(int npcId)
    {
        if (!GameplayAuthority.IsAuthority || !GameRuntime.IsWorldLoaded) return false;
        var actor = NpcDirectory.FindActor(npcId);
        var group = actor == null ? null : actor._activeGroup;
        return group is not null && !group.WasCollected && group && (Live(_cover) && group.Pointer == _cover.Pointer || group.name == MuddyCover);
    }

    /// <summary>How much of an NPC a player's eyes reach now.</summary>
    public static bool TryReadSight(int npcId, PlayerKey from, out NpcSight sight)
    {
        sight = default;
        if (!GameplayAuthority.IsAuthority || !GameRuntime.IsWorldLoaded) return false;
        try
        {
            using var capture = Timings.MeasureCapture("Npc.Sight");
            var actor = NpcDirectory.FindActor(npcId);
            var player = Player(from);
            if (actor == null || player == null) return false;
            var eye = player.Position + Vector3.up * EyeMetres;
            var at = actor.transform.position;
            var blocked = 0;
            string blocker = "";
            foreach (var height in SightHeights)
            {
                if (!Cut(eye, at + Vector3.up * height, actor.transform, out var what)) continue;
                blocked++;
                if (blocker.Length == 0) blocker = what;
            }
            sight = new NpcSight(blocked, SightHeights.Length, Vector3.Distance(eye, at), blocker);
            return true;
        }
        catch (Exception error)
        {
            GameplayRuntime.ReportHandler("npc sight", error);
            return false;
        }
    }

    /// <summary>Whether a place is before an NPC's eyes: within <paramref name="degrees"/> of where it faces, with nothing
    /// solid on the line from its eyes to it.</summary>
    public static bool CanSee(int npcId, System.Numerics.Vector3 place, float degrees = 60f)
    {
        if (!GameplayAuthority.IsAuthority || !GameRuntime.IsWorldLoaded) return false;
        try
        {
            using var capture = Timings.MeasureCapture("Npc.Sight");
            var actor = NpcDirectory.FindActor(npcId);
            if (actor == null) return false;
            var body = actor.transform;
            var eye = body.position + Vector3.up * EyeMetres;
            var at = new Vector3(place.X, place.Y, place.Z);
            var toward = Flat(at - eye);
            var facing = Flat(body.forward);
            var lengths = toward.magnitude * facing.magnitude;
            if (lengths > 0.01f && (toward.x * facing.x + toward.z * facing.z) / lengths < MathF.Cos(degrees * MathF.PI / 180f)) return false;
            return !Cut(eye, at, body, out _);
        }
        catch (Exception error)
        {
            GameplayRuntime.ReportHandler("npc sight", error);
            return false;
        }
    }

    // When the world came up without it: made in a frame of its own as soon as a rig that lists the women's run has been
    // read, so the first cover asked in a fight does not pay for the copy. A copy the game's data will not allow is not
    // tried again this session.
    private static void PrepareCover()
    {
        if (CoverRuns.Count > 0) RunCover();
        if (_coverFailed || Live(_cover) || !NpcBehaviours.TryIndex(CoverSource, out var source)) return;
        using var capture = Timings.MeasureCapture("Npc.Actions.Cover");
        CoverGroup(source);
    }

    // While the world loads: the calls a cover search makes, run once where they find nothing.
    internal static void WarmCover()
    {
        Warmup.Touch(typeof(TreeCutStimuli), typeof(SurroundTargetStimuli), typeof(MaeSequence), typeof(MoveAligned), typeof(Layers));
        var high = new Vector3(0, 5000f, 0);
        Cut(high, high + Vector3.up, null, out _);
        Physics.Raycast(high, Vector3.up, out _, 1f, SightMask);
    }

    // Once a world, while it comes up: the copy, made from the women's rig in the game's actor pools rather than from the
    // first woman met in play (3 to 5 ms in one frame), and what a search and a run do for the first time: the places
    // gathered round a spot (0.75 ms cold in play: the trees, and our sort of them), the ground, and a mark with its
    // stimulus.
    internal static void WarmCoverWorld(Vector3 at)
    {
        try
        {
            using var capture = Timings.MeasureCapture("Npc.Actions.Warm");
            var sim = VailWorldSimulation._instance;
            var pools = Live(sim) ? sim._actorPools : null;
            var byType = Live(pools) ? pools._poolsByType : null;
            if (byType is { WasCollected: false })
                for (var i = 0; i < byType.Count && !_coverFailed && !Live(_cover); i++)
                {
                    if (byType[i] is not { WasCollected: false } pool || RigOf(pool.id) != NpcRig.Female || !Live(pool.prefab)) continue;
                    if (NpcBehaviours.TryFind(pool.prefab, CoverSource, out var source)) CoverGroup(source);
                }
            GatherCover(at, at + Vector3.right * 30f, CoverMetres, Time.unscaledTime);
            CoverPlaces.Clear();
            global::Sons.Ai.AiUtilities.GetClosestNavMeshPoint(at, Pathfinding.GraphMask.everything, 1f, out _);
            var actors = VailActorManager._instance is { WasCollected: false } actorManager && actorManager ? actorManager._activeActors : null;
            if (actors is { WasCollected: false, Count: > 0 } && actors[0] is { WasCollected: false } first && first) first.GetNavGraphMask();
            // Switched off first, so the stimulus never wakes and no NPC can take it for a tree being felled.
            var mark = new GameObject("Modstoke cover warm");
            mark.SetActive(false);
            mark.AddComponent<TreeCutStimuli>();
            mark.AddComponent<SurroundTargetStimuli>();
            UnityEngine.Object.Destroy(mark);
        }
        catch (Exception error) { GameplayRuntime.ReportHandler("npc cover warm", error); }
    }

    // The copy of the women's cover run, made once a session from a rig that lists it.
    private static Group CoverGroup(Group source)
    {
        var copy = UnityEngine.Object.Instantiate(source);
        copy.name = source.name + " (cover from player)";
        copy.hideFlags = HideFlags.HideAndDontSave;
        var thoughts = copy._thoughts;
        if (thoughts is null || thoughts.WasCollected || thoughts.Count == 0 || thoughts[0] is not { WasCollected: false } thought)
            return Unmade(copy, null, CoverSource + " has no thoughts");
        var action = thought._action;
        var original = action._sequence;
        if (!Live(original)) return Unmade(copy, null, CoverSource + " has no sequence");
        var sequence = UnityEngine.Object.Instantiate(original);
        sequence.name = original.name + " (cover from player)";
        sequence.hideFlags = HideFlags.HideAndDontSave;
        var moves = sequence._actions;
        var theirs = original._actions;
        if (moves is null || moves.WasCollected || theirs is null || theirs.WasCollected || moves.Count != theirs.Count)
            return Unmade(copy, sequence, original.name + "'s moves could not be read");
        MoveAligned aligned = null;
        var steps = new List<string>();
        for (var i = 0; i < moves.Count; i++)
        {
            var move = moves[i];
            if (move is null || move.WasCollected) continue;
            // A copy that shares its moves with the original would change the women's own run too.
            if (theirs[i] is { WasCollected: false } shared && shared.Pointer == move.Pointer)
                return Unmade(copy, sequence, original.name + "'s copy shares its moves with it");
            steps.Add(move.GetIl2CppType().Name);
            aligned ??= move.TryCast<MoveAligned>();
        }
        if (aligned == null) return Unmade(copy, sequence, original.name + " has no aligned move");
        var was = aligned._alignType;
        var behind = aligned._minMaxDistance;
        aligned._alignType = MoveAligned.AlignType.MoveToCoverFromPlayer;
        aligned._minMaxDistance = new Vector2(BehindMin, BehindMax);
        action._sequence = sequence;
        thought._action = action;
        _cover = copy;
        _coverNote = "copied from " + source.name + "'s " + original.name + " (" + string.Join(", ", steps) + "): aligned " + was + " to "
            + aligned._alignType + ", behind it " + F(behind.x) + "-" + F(behind.y) + " m to " + F(BehindMin) + "-" + F(BehindMax) + " m";
        RuntimeEntryPoint.LogSource?.LogInfo("[Npc] cover run " + _coverNote);
        return copy;
    }

    private static Group Unmade(Group copy, MaeSequence sequence, string why)
    {
        if (Live(sequence)) UnityEngine.Object.Destroy(sequence);
        if (Live(copy)) UnityEngine.Object.Destroy(copy);
        _coverFailed = true;
        _coverNote = why;
        RuntimeEntryPoint.LogSource?.LogWarning("[Npc] no cover run: " + why);
        return null;
    }

    // The nearest place within reach where the NPC can stand and the player's eyes reach none of the lines to a body
    // there: behind a tree, or anywhere round it (a hut, a rock, a fold of the ground), nearest first among a few checked.
    // One of the next two that hides his shoulders too is taken before the nearest that hides the middle of him. The mark
    // the run aims at stands a step short of the place on the player's side, since the run goes that far past its target
    // away from him. Without one, what says why the places checked failed.
    private static bool CoverPlace(VailActor actor, Vector3 shooter, float metres, out Vector3 mark, out string what)
    {
        mark = default;
        what = null;
        var started = Stopwatch.GetTimestamp();
        var at = actor.transform.position;
        var behind = (BehindMin + BehindMax) * 0.5f;
        var now = Time.unscaledTime;
        using (Timings.MeasureCapture("Npc.Actions.Hide.Places")) GatherCover(at, shooter, metres, now);
        var eye = shooter + Vector3.up * EyeMetres;
        var mask = actor.GetNavGraphMask();
        int checks = 0, open = 0, off = 0, seen = 0, chosen = -1;
        bool whole = false, late = false;
        var stand = Vector3.zero;
        string blocker = null;
        for (var i = 0; i < CoverPlaces.Count && checks < CoverChecks && !whole && (chosen < 0 || i - chosen <= WholeChecks); i++)
        {
            // The millisecond counts from the start of the search, the places gathered included; one is always checked.
            if (checks > 0 && Stopwatch.GetElapsedTime(started).TotalMilliseconds >= CoverSearchMs)
            {
                late = true;
                break;
            }
            checks++;
            var place = CoverPlaces[i].At;
            if (!Physics.Raycast(new Vector3(place.x, at.y + 3f, place.z), Vector3.down, out var ground, 8f, SightMask))
            {
                off++;
                continue;
            }
            place = ground.point;
            // The chest line first, where most places fail; then the ground the NPC can stand on there, which must hide him.
            if (!Cut(eye, place + Vector3.up * SightHeights[1], null, out var cut))
            {
                open++;
                continue;
            }
            var standing = global::Sons.Ai.AiUtilities.GetClosestNavMeshPoint(place, mask, 1.5f, out var walkable);
            if (!walkable)
            {
                off++;
                continue;
            }
            if (!Hides(eye, standing, out var all))
            {
                seen++;
                continue;
            }
            if (chosen < 0 || all) (chosen, stand, blocker, whole) = (i, standing, cut, all);
        }
        if (chosen < 0)
        {
            what = CoverPlaces.Count + " place(s), " + checks + " checked" + (late ? " in the search's " + F(CoverSearchMs) + " ms" : "") + ": " + open
                + " in his sight, " + off + " off the ground or the nav mesh, " + seen + " seen where it would stand";
            return false;
        }
        mark = stand - Flat(stand - shooter).normalized * behind;
        what = (CoverPlaces[chosen].Tree ? "a tree" : blocker) + (whole ? "" : " (his shoulders show)");
        TakenPlaces.Add((stand, now + CoverTakenSeconds));
        return true;
    }

    // The places round an NPC to try, nearest first: behind each standing tree within reach, and three rings round it.
    private static void GatherCover(Vector3 at, Vector3 shooter, float metres, float now)
    {
        var fromShooter = Flat(at - shooter).magnitude;
        TakenPlaces.RemoveAll(taken => now >= taken.Until);
        CoverPlaces.Clear();
        var manager = TreeManager._instance;
        if (Live(manager))
        {
            _treesFound ??= new Il2CppSystem.Collections.Generic.List<WorldObjectLocator>();
            _treesFound.Clear();
            manager.GetTreesInSphere(_treesFound, at, metres);
            for (var i = 0; i < _treesFound.Count; i++)
            {
                if (_treesFound[i] is not { WasCollected: false } found || !found.IsTree || found.GetState() != WorldObjectState.Default) continue;
                var trunk = found.Position;
                var away = Flat(trunk - shooter);
                if (away.sqrMagnitude >= 1f) Consider(trunk + away.normalized * TreeMetres, at, shooter, fromShooter, metres, true);
            }
            _treesFound.Clear();
        }
        for (var ring = 1; ring <= CoverRings; ring++)
            for (var bearing = 0; bearing < CoverBearings; bearing++)
            {
                var angle = (bearing + 0.5f * (ring & 1)) * (2f * Mathf.PI / CoverBearings);
                Consider(at + new Vector3(Mathf.Cos(angle), 0, Mathf.Sin(angle)) * (metres * ring / CoverRings), at, shooter, fromShooter, metres, false);
            }
        CoverPlaces.Sort((a, b) => a.Metres.CompareTo(b.Metres));
    }

    // Whether the lines from the eye to a body standing there (knee, chest and head) are all cut; whole when the chest
    // a shoulder's width either side is hidden too, so a post or a sapling that covers the middle of him alone falls short.
    private static bool Hides(Vector3 eye, Vector3 stand, out bool whole)
    {
        whole = false;
        foreach (var height in SightHeights)
            if (!Cut(eye, stand + Vector3.up * height, null, out _)) return false;
        var side = Vector3.Cross(Vector3.up, Flat(stand - eye)).normalized * ShoulderMetres;
        var chest = stand + Vector3.up * SightHeights[1];
        whole = Cut(eye, chest + side, null, out _) && Cut(eye, chest - side, null, out _);
        return true;
    }

    // A place to hide, unless it is further than the NPC may go, a good way toward the player, or taken.
    private static void Consider(Vector3 place, Vector3 at, Vector3 shooter, float fromShooter, float metres, bool tree)
    {
        var travel = Vector3.Distance(Flat(place), Flat(at));
        if (travel > metres || Flat(place - shooter).magnitude < fromShooter - TowardShooterMetres) return;
        foreach (var taken in TakenPlaces)
            if (Flat(taken.At - place).sqrMagnitude < CoverTakenMetres * CoverTakenMetres) return;
        CoverPlaces.Add((travel, place, tree));
    }

    // Whether something solid stands on the line, short of its end; what it is when it does. The NPC's own colliders don't count.
    private static bool Cut(Vector3 from, Vector3 to, Transform self, out string what)
    {
        what = null;
        var line = to - from;
        var length = line.magnitude - SightShort;
        if (length <= 0) return false;
        _sightHits ??= new Il2CppStructArray<RaycastHit>(8);
        var count = Physics.RaycastNonAlloc(from, line / line.magnitude, _sightHits, length, SightMask, QueryTriggerInteraction.Ignore);
        var nearest = float.MaxValue;
        Collider blocker = null;
        for (var i = 0; i < count; i++)
        {
            var hit = _sightHits[i];
            if (hit.distance >= nearest) continue;
            var collider = hit.collider;
            if (!Live(collider) || self is not null && collider.transform.root.Pointer == self.root.Pointer) continue;
            nearest = hit.distance;
            blocker = collider;
        }
        if (blocker is null) return false;
        var body = blocker.gameObject;
        what = LayerMask.LayerToName(body.layer) + " " + body.name;
        return true;
    }

    private static int SightMask => _sightMask != 0 ? _sightMask
        : _sightMask = Layers.TerrainMask | Layers.ObjectsAndSceneryMask | 1 << Layers.TreeWS | VailActor.StructureLayerMask.value;

    // What muffles a sound: the ground and built walls, not trees.
    private static int WallMask => Layers.TerrainMask | VailActor.StructureLayerMask.value;

    private static Vector3 Flat(Vector3 value) => new(value.x, 0, value.z);

    private static void ResetCover()
    {
        TakenPlaces.Clear();
        CoverRuns.Clear();
    }
}
