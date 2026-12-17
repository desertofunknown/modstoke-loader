// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Diagnostics;
using Modstoke.Loader;
using Modstoke.Sons.Gameplay;
using global::Sons.Ai.Vail;
using global::Sons.Ai.Vail.StimuliTypes;
using global::Sons.TerrainDetail;
using TheForest.Utils;
using UnityEngine;

namespace Modstoke.Sons.Npc;

// Flank points round a player: the game's own surround, which its choice never picks.
public static partial class NpcActions
{
    /// <summary>How far from the player a flank point stands unless asked otherwise, in metres.</summary>
    public const float SurroundMetres = 6f;
    // "Surround my target": a move to an event of the game's formations, in the combat state, listed by the regular men's
    // rig. It carries the Ignored priority, so it runs lifted (see Lifted).
    private const string SurroundGroup = "CombatSurroundTarget";
    // How long a mark stands; the arc's points either side of the bearing and a step in and out from the distance asked;
    // and what one degree off the bearing is worth against a metre off the distance when places are put in order. A search
    // stops at a millisecond or the fourteenth place.
    private const float SurroundHoldSeconds = 15f, SurroundDepth = 2f, SurroundMetreCost = 5f, SurroundSearchMs = 1f;
    private const int SurroundChecks = 14, SurroundArc = 5;
    private static readonly float[] SurroundDepths = { 0f, -SurroundDepth, SurroundDepth };
    private static readonly List<(float Cost, Vector3 At, bool Tree)> FlankPlaces = new();
    private static readonly List<(int Npc, Group Group, Vector3 Mark)> SurroundRuns = new();

    /// <summary>Sends an NPC round a player to a flank point: a place at a bearing from him, where his eyes don't reach it
    /// if there is one.</summary>
    /// <param name="target">The player it goes round.</param>
    /// <param name="bearing">Where round him, in degrees: the angle of the flat line from him to the place, z over x.</param>
    /// <param name="hidden">Whether his eyes reach none of the lines to a body standing at the place chosen.</param>
    /// <param name="metres">How far from him, 3 to 20 m.</param>
    /// <param name="spread">How far either side of the bearing a place may be taken, 0 to 90 degrees.</param>
    /// <remarks>
    /// The game's own surround: its <c>CombatSurroundTarget</c> ("Surround my target", a move in the combat state) aimed at
    /// the game's <c>SurroundTargetStimuli</c>, placed there for 15 s. The game's choice never runs that group, and drops it
    /// for any other thought at once (it carries the Ignored priority), so it runs as a copy made once per rig at the
    /// priority of the rig's own flank (<c>CombatFlankPlayer</c>): what the game rates higher (circling him close in, an
    /// attack in reach, a hit) still breaks it off. The regular men's rig lists it; other rigs answer NoBehaviour. The places tried are 0.7 m
    /// behind each standing tree within the arc, away from him, and points along the arc at the distance asked and two
    /// metres in and out, nearest the bearing and the distance first: the first where his eyes reach none of the knee,
    /// chest and head lines and the NPC can stand is taken, among up to fourteen checked in at most a millisecond, or else
    /// the first it can stand on, in his sight. Places another NPC went to in the last seconds, round him or to cover, are
    /// passed over. Done means the move is queued: it starts in the next frame, so the search and the game's move and path
    /// are never paid in one. The game may break it off for something it rates higher (a hit, an attack in reach).
    /// </remarks>
    public static NpcActionResult Surround(int npcId, PlayerKey target, float bearing, out bool hidden, float metres = SurroundMetres, float spread = 35f)
    {
        const string action = "surround";
        hidden = false;
        var scope = NpcScope.Npc(npcId);
        if (!Ready(scope, out var early)) return Note(action, scope, early);
        try
        {
            using var measure = AiTelemetry.Measure(AiScope.Actions);
            using var capture = Timings.MeasureCapture("Npc.Actions");
            var actor = NpcDirectory.FindActor(npcId);
            if (actor == null) return Note(action, scope, Result(NpcActionStatus.NotActive, "no full actor has that id now"));
            if (actor.IsDead() || actor.IsDying()) return Note(action, scope, Result(NpcActionStatus.Dead, null));
            var player = Player(target);
            if (player == null) return Note(action, scope, Result(NpcActionStatus.OutOfReach, "the player is not known here"));
            if (!NpcBehaviours.TryFind(actor, SurroundGroup, out var own)) return Note(action, scope, Result(NpcActionStatus.NoBehaviour, "its type has no " + SurroundGroup));
            if (own._thoughts is not { WasCollected: false, Count: > 0 }) return Note(action, scope, Result(NpcActionStatus.NoBehaviour, own.name + " has no thoughts"));
            var group = Lifted(actor, own, out var unmade);
            if (group == null) return Note(action, scope, Result(NpcActionStatus.NoBehaviour, unmade));
            if (!Spend()) return Note(action, scope, Result(NpcActionStatus.Budget, null));
            metres = Math.Clamp(metres, 3f, 20f);
            spread = Math.Clamp(spread, 0f, 90f);
            bool found;
            Vector3 at;
            string what;
            using (Timings.MeasureCapture("Npc.Actions.Surround")) found = FlankPlace(actor, player.Position, bearing, metres, spread, out at, out hidden, out what);
            if (!found)
                return Note(action, scope, Result(NpcActionStatus.NoTarget, "no place " + F(metres) + " m out within " + F(spread) + " deg of " + F(bearing) + " deg that it can stand on (" + what + ")"));
            SurroundRuns.RemoveAll(run => run.Npc == npcId);
            SurroundRuns.Add((npcId, group, at));
            return Note(action, scope, new NpcActionResult(NpcActionStatus.Done, 1, group.name + " to " + what + ", " + F(Vector3.Distance(actor.transform.position, at))
                + " m off, " + F(Vector3.Distance(at, player.Position)) + " m from the player"));
        }
        catch (Exception error) { return Note(action, scope, Fault(error)); }
    }

    /// <summary>Which way a player's body faces, as a bearing in degrees (the angle of its flat forward, z over x).</summary>
    public static bool TryReadFacing(PlayerKey player, out float bearing)
    {
        bearing = 0;
        if (!GameplayAuthority.IsAuthority || !GameRuntime.IsWorldLoaded) return false;
        try
        {
            var found = Player(player);
            var body = found == null ? null : found.IsLocal ? LocalPlayer.Transform : found.Entity is { WasCollected: false } entity && entity ? entity.transform : null;
            if (!Live(body)) return false;
            var forward = body.forward;
            if (forward.x * forward.x + forward.z * forward.z < 1e-4f) return false;
            bearing = MathF.Atan2(forward.z, forward.x) * (180f / MathF.PI);
            return true;
        }
        catch (Exception error)
        {
            GameplayRuntime.ReportHandler("npc player facing", error);
            return false;
        }
    }

    // One move a frame, the frame after its search: the mark with the game's surround stimulus, and the group aimed at it.
    private static void RunSurround()
    {
        var (npcId, group, at) = SurroundRuns[0];
        SurroundRuns.RemoveAt(0);
        try
        {
            using var capture = Timings.MeasureCapture("Npc.Actions.Surround.Run");
            var actor = NpcDirectory.FindActor(npcId);
            if (actor == null || actor.IsDead() || actor.IsDying() || !Live(group)) return;
            var mark = new GameObject("Modstoke flank " + npcId);
            mark.transform.position = at;
            var stimulus = mark.AddComponent<SurroundTargetStimuli>();
            Keep(mark, SurroundHoldSeconds);
            if (!Live(stimulus) || !Aim(actor, group, stimulus))
                RuntimeEntryPoint.LogSource?.LogWarning("[Npc] npc " + npcId + "'s surround did not start: " + (Live(stimulus) ? group.name + " has no thoughts" : "the mark has no stimulus"));
        }
        catch (Exception error) { GameplayRuntime.ReportHandler("npc surround run", error); }
    }

    // The first place along the arc that hides the NPC from the player and that it can stand on, else the first it can
    // stand on; without one, what says why the places checked failed.
    private static bool FlankPlace(VailActor actor, Vector3 player, float bearing, float metres, float spread, out Vector3 place, out bool hidden, out string what)
    {
        place = default;
        hidden = false;
        what = null;
        var started = Stopwatch.GetTimestamp();
        var now = Time.unscaledTime;
        TakenPlaces.RemoveAll(taken => now >= taken.Until);
        GatherFlank(player, bearing, metres, spread);
        var eye = player + Vector3.up * EyeMetres;
        var mask = actor.GetNavGraphMask();
        int checks = 0, off = 0, open = 0, first = -1;
        var standing = Vector3.zero;
        for (var i = 0; i < FlankPlaces.Count && checks < SurroundChecks; i++)
        {
            if (checks > 0 && Stopwatch.GetElapsedTime(started).TotalMilliseconds >= SurroundSearchMs) break;
            checks++;
            var at = FlankPlaces[i].At;
            if (!Physics.Raycast(new Vector3(at.x, at.y + 4f, at.z), Vector3.down, out var ground, 10f, SightMask))
            {
                off++;
                continue;
            }
            var stand = global::Sons.Ai.AiUtilities.GetClosestNavMeshPoint(ground.point, mask, 1.5f, out var walkable);
            if (!walkable)
            {
                off++;
                continue;
            }
            if (Hides(eye, stand, out _))
            {
                Cut(eye, stand + Vector3.up * SightHeights[1], null, out var blocker);
                place = stand;
                hidden = true;
                what = FlankPlaces[i].Tree ? "behind a tree" : "behind " + blocker;
                break;
            }
            open++;
            if (first < 0) (first, standing) = (i, stand);
        }
        if (!hidden)
        {
            if (first < 0)
            {
                what = FlankPlaces.Count + " place(s), " + checks + " checked: " + off + " off the ground or the nav mesh";
                return false;
            }
            place = standing;
            what = "a place in his sight (" + open + " of " + checks + " checked were)";
        }
        TakenPlaces.Add((place, now + CoverTakenSeconds));
        return true;
    }

    // The places along the arc to try, nearest the bearing and the distance first: behind each standing tree on it, and
    // points either side of the bearing at the distance and a step in and out.
    private static void GatherFlank(Vector3 player, float bearing, float metres, float spread)
    {
        FlankPlaces.Clear();
        var manager = TreeManager._instance;
        if (Live(manager))
        {
            _treesFound ??= new Il2CppSystem.Collections.Generic.List<WorldObjectLocator>();
            _treesFound.Clear();
            manager.GetTreesInSphere(_treesFound, player, metres + SurroundDepth + TreeMetres);
            for (var i = 0; i < _treesFound.Count; i++)
            {
                if (_treesFound[i] is not { WasCollected: false } found || !found.IsTree || found.GetState() != WorldObjectState.Default) continue;
                var away = Flat(found.Position - player);
                if (away.sqrMagnitude < 1f) continue;
                var at = found.Position + away.normalized * TreeMetres;
                var depth = Flat(at - player).magnitude - metres;
                var off = Off(MathF.Atan2(at.z - player.z, at.x - player.x) * (180f / MathF.PI), bearing);
                if (off <= spread && MathF.Abs(depth) <= SurroundDepth) Flank(at, off + SurroundMetreCost * MathF.Abs(depth), true);
            }
            _treesFound.Clear();
        }
        for (var step = -SurroundArc; step <= SurroundArc; step++)
        {
            var off = spread * step / SurroundArc;
            var angle = (bearing + off) * (MathF.PI / 180f);
            var line = new Vector3(MathF.Cos(angle), 0, MathF.Sin(angle));
            foreach (var depth in SurroundDepths)
                Flank(player + line * (metres + depth), MathF.Abs(off) + SurroundMetreCost * MathF.Abs(depth), false);
        }
        FlankPlaces.Sort((a, b) => a.Cost.CompareTo(b.Cost));
    }

    private static void Flank(Vector3 at, float cost, bool tree)
    {
        foreach (var taken in TakenPlaces)
            if (Flat(taken.At - at).sqrMagnitude < CoverTakenMetres * CoverTakenMetres) return;
        FlankPlaces.Add((cost, at, tree));
    }

    private static float Off(float a, float b)
    {
        var apart = MathF.Abs(a - b) % 360f;
        return apart > 180f ? 360f - apart : apart;
    }

    private static void ResetSurround()
    {
        SurroundRuns.Clear();
        FlankPlaces.Clear();
    }
}
