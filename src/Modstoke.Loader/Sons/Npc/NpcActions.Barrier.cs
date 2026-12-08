// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using Construction;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using Modstoke.Loader;
using Modstoke.Sons.Gameplay;
using Pathfinding;
using global::Sons.Ai;
using global::Sons.Ai.Vail;
using global::Sons.Ai.Vail.StimuliTypes;
using UnityEngine;

namespace Modstoke.Sons.Npc;

public enum NpcBarrierKind : byte { None, Wall, Palisade, Gate, Door, Window, Other }

/// <summary>What stands between an NPC and a player.</summary>
/// <param name="Blocked">The NPC's own navigation has no way to the player.</param>
/// <param name="Kind">What was built in the way; None for a rock, a cliff or water, or when they are not on ground at all.</param>
/// <param name="Height">From the ground in front of the structure, on the NPC's side, to its top, in metres.</param>
/// <param name="Climbable">The game's own climb place on it is clear for this NPC, it is no higher than a vault and not spiked;
/// for a window, the window's own climb place is clear, whatever the wall's height.</param>
/// <param name="Bashable">The game lets NPCs break it (structure damage is on and it is a player's piece).</param>
/// <param name="CanClimb">The NPC's rig climbs walls.</param>
/// <param name="CanBash">The NPC's rig breaks structures, with its own group or (BashBorrowed) a borrowed one.</param>
public readonly record struct NpcBarrier(bool Blocked, NpcBarrierKind Kind, StructureRef Structure, System.Numerics.Vector3 Point, float Metres,
    float Height, bool Climbable, bool Window, bool Spiked, bool Bashable, float Health, bool CanClimb, bool CanBash, bool BashBorrowed, string Detail);

public static partial class NpcActions
{
    /// <summary>The highest piece a climber is sent over, in metres from the ground in front of it.</summary>
    /// <remarks>Measured on player log walls: the game's vault gets a male over any wall with a climb place (five logs and
    /// up; three and four cut paths but get none), and looks right up to a full six-log wall (about 2.6 m); a seven-log
    /// wall (3.1 m) is cleared too, an eight-log one (3.5 m) with a leap no body could make.</remarks>
    public const float VaultMetres = 2.8f;
    private const string StructureDamageKey = "Structure.Damage", LentBash = "AttackStructure";
    private const float ChestMetres = 1.2f, CastRadius = 0.3f, PlayerGroundMetres = 3f, PieceSeconds = 30f, GroundStepMetres = 0.6f, KneeMetres = 0.5f,
        PiecesNearMetres = 25f;
    private const int MaximumPieces = 64;
    private static readonly StructureInfo[] NearPieces = new StructureInfo[StructureEvents.MaximumNear];
    private static readonly string[] OwnBashes = { "AttackStructure_2m", "RunAttackStructure", "ChargeAttackStructure", "AttackStructure", "AttackStructureWorld" };
    private static readonly string[] BashNeeds = { "AttackWall" };
    private static readonly string[] ClimbGroups = { "CombatClimbWall", "ClimbWallReaction" };
    private static readonly string[] WindowGroups = { "CombatClimbIntoWindow", "ClimbWindowReaction" };
    private static readonly Dictionary<int, NNConstraint> Constraints = new();
    private static readonly Dictionary<StructureRef, Piece> Pieces = new();
    private static Il2CppStructArray<RaycastHit> _castHits;
    private static readonly int[] CastOrder = new int[64];
    private static readonly float[] CastDistance = new float[64];
    private static StructureRef _firstPiece;
    private static int _firstPieceStep;
    private static bool _pieceWarmed;

    // What a read needs of a structure that only changes as it is built onto: kept for half a minute.
    private sealed class Piece
    {
        internal float Until;
        internal WallStimuli Wall;
        internal WindowStimuli Window;
        internal bool Spiked, Breakable;
    }

    /// <summary>The game's Structure Damage setting: whether NPCs (and players) can break built pieces.</summary>
    public static bool StructureDamageAllowed
    {
        get
        {
            try { return global::Sons.Settings.GameSettingsManager.GetSetting(StructureDamageKey, true); }
            catch (Exception) { return true; }
        }
    }

    /// <summary>Whether an NPC's way to a player is shut, and by what.</summary>
    public static bool TryReadBarrier(int npcId, PlayerKey target, out NpcBarrier barrier)
    {
        barrier = default;
        if (!GameplayAuthority.IsAuthority || !GameRuntime.IsWorldLoaded) return false;
        try
        {
            using var capture = Timings.MeasureCapture("Npc.Barrier");
            var actor = NpcDirectory.FindActor(npcId);
            var player = Player(target);
            if (actor == null || player == null) return false;
            var from = actor.transform.position;
            var to = player.Position;
            var astar = AstarPath.active;
            if (astar is null || astar.WasCollected || !astar) return false;
            var path = Timings.MeasureCapture("Npc.Barrier.Path");
            var constraint = ConstraintFor(actor);
            var mine = astar.GetNearest(from, constraint);
            var theirs = astar.GetNearest(to, constraint);
            var flat = new Vector2(theirs.position.x - to.x, theirs.position.z - to.z);
            if (theirs.node is null || flat.magnitude > PlayerGroundMetres || Math.Abs(theirs.position.y - to.y) > 4f)
            {
                path.Dispose();
                barrier = new NpcBarrier(true, NpcBarrierKind.None, default, default, Vector3.Distance(from, to), 0, false, false, false, false, 1,
                    HasAny(actor, ClimbGroups), CanBash(actor, out var could), could, "no ground under them" + (theirs.node is null ? " (no node at all)"
                        : " (nearest ground " + flat.magnitude.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + " m off, " + (theirs.position.y - to.y).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + " m up)"));
                return true;
            }
            var open = mine.node is not null && PathUtilities.IsPathPossible(mine.node, theirs.node);
            path.Dispose();
            if (open)
            {
                barrier = new NpcBarrier(false, NpcBarrierKind.None, default, default, Vector3.Distance(from, to), 0, false, false, false, false, 1,
                    false, false, false, "path open");
                return true;
            }
            var canClimb = HasAny(actor, ClimbGroups);
            var canBash = CanBash(actor, out var borrowed);
            // Chest to chest first, then knee to knee for a piece too low for the first cast to meet.
            var casts = Timings.MeasureCapture("Npc.Barrier.Cast");
            var chest = from + Vector3.up * ChestMetres;
            var aim = to + Vector3.up * ChestMetres - chest;
            var met = Cast(chest, aim, out var structure, out var hit);
            if (!Live(structure))
            {
                var knee = from + Vector3.up * KneeMetres;
                var low = to + Vector3.up * KneeMetres - knee;
                var metLow = Cast(knee, low, out var lowStructure, out var lowHit);
                if (Live(lowStructure) || met == 0) (met, structure, hit, aim) = (metLow, lowStructure, lowHit, low);
            }
            casts.Dispose();
            if (met == 0)
            {
                barrier = new NpcBarrier(true, NpcBarrierKind.None, default, default, aim.magnitude, 0, false, false, false, false, 1, canClimb, canBash,
                    borrowed, "nothing built between them (a rock, a cliff, water)");
                return true;
            }
            if (!Live(structure))
            {
                barrier = new NpcBarrier(true, NpcBarrierKind.Other, default, N(hit.point), hit.distance, 0, false, false, false, false, 1, canClimb,
                    canBash, borrowed, "something that is not a player's piece");
                return true;
            }
            using var reads = Timings.MeasureCapture("Npc.Barrier.Piece");
            var describe = Timings.MeasureCapture("Npc.Barrier.Describe");
            StructureEvents.Describe(structure, out var info);
            var height = info.TopMetres - GroundBefore(hit.point, aim.normalized, info.BottomMetres);
            describe.Dispose();
            var piece = PieceOf(structure, info);
            var window = Live(piece.Window);
            bool place;
            using (Timings.MeasureCapture("Npc.Barrier.Climb")) place = window ? piece.Window.Validate(actor) : Live(piece.Wall) && piece.Wall.Validate(actor);
            var climbable = place && (window || height <= VaultMetres && !piece.Spiked);
            var bashable = StructureDamageAllowed && piece.Breakable;
            var kind = info.Kind switch
            {
                StructureKind.Wall => window ? NpcBarrierKind.Window : NpcBarrierKind.Wall,
                StructureKind.Palisade => NpcBarrierKind.Palisade,
                StructureKind.Gate => NpcBarrierKind.Gate,
                StructureKind.Door => NpcBarrierKind.Door,
                _ => NpcBarrierKind.Other
            };
            barrier = new NpcBarrier(true, kind, info.Structure, N(hit.point), hit.distance, height, climbable, window, piece.Spiked, bashable, info.Health,
                canClimb, canBash, borrowed, info.Kind + " " + info.Structure + (window ? place ? ", window clear" : ", window taken or blocked"
                    : place ? ", climb place clear" : Live(piece.Wall) ? ", climb place taken or blocked" : ", no climb place"));
            return true;
        }
        catch (Exception error)
        {
            GameplayRuntime.ReportHandler("npc barrier", error);
            return false;
        }
    }

    /// <summary>Sends a regular or named male over a wall or palisade at its own climb place (or in through its window).</summary>
    /// <remarks>The climb place is asked for first, so two climbers never take one spot; then the rig's climb is run
    /// with that place as its target, through the same call the game's own choice makes.</remarks>
    public static NpcActionResult Climb(int npcId, StructureRef wall, bool window = false)
    {
        var scope = NpcScope.Npc(npcId);
        return Each(window ? "climb window" : "climb", scope, actor =>
        {
            using var capture = Timings.MeasureCapture("Npc.Climb");
            if (!StructureEvents.TryFind(wall, out var structure)) return Result(NpcActionStatus.NoTarget, "no structure " + wall);
            StructureClimbStimuli place = window ? structure.GetComponentInChildren<WindowStimuli>() : structure.GetComponentInChildren<WallStimuli>();
            if (!Live(place)) return Result(NpcActionStatus.NoTarget, window ? "it has no window" : "it has no climb place");
            if (!place.TryRequestLocation(actor, out _)) return Result(NpcActionStatus.Refused, "its climb place is taken or blocked");
            foreach (var name in window ? WindowGroups : ClimbGroups)
                if (NpcBehaviours.TryFind(actor, name, out var group) && Aim(actor, group, place)) return new NpcActionResult(NpcActionStatus.Done, 1, group.name);
            return Result(NpcActionStatus.NoBehaviour, "its rig does not climb");
        });
    }

    /// <summary>Has an NPC break at one structure: with its rig's own bash, or for a rig that has none (the women) the
    /// regular male's, borrowed where its animator has the move. Either is run with that structure as its target.</summary>
    /// <remarks>The game's swing lands on the piece in front of the NPC: on player walls, asked for a piece 2.3 m along
    /// the side from the one he stood at, the one before him lost the health. Ask for the piece in his way, or one he
    /// stands at. A borrowed bash is watched as <see cref="Borrow"/> says, and counts as getting somewhere while the
    /// structure loses health. Refused while <see cref="StructureDamageAllowed"/> is off, and for a piece the game does
    /// not let NPCs break.</remarks>
    public static NpcActionResult Bash(int npcId, StructureRef piece)
    {
        if (!StructureDamageAllowed) return Note("bash", NpcScope.Npc(npcId), Result(NpcActionStatus.Refused, "structure damage is off"));
        var scope = NpcScope.Npc(npcId);
        return Each("bash", scope, actor =>
        {
            using var capture = Timings.MeasureCapture("Npc.Bash");
            if (!StructureEvents.TryFind(piece, out var structure)) return Result(NpcActionStatus.NoTarget, "no structure " + piece);
            if (!actor._canAttackStructures) return Result(NpcActionStatus.NoBehaviour, "its type never attacks structures");
            var target = structure.GetComponentInChildren<PlayerStructureStimuli>();
            if (!Live(target)) return Result(NpcActionStatus.NoTarget, piece + " is not a piece the game lets NPCs break");
            foreach (var name in OwnBashes)
                if (NpcBehaviours.TryFind(actor, name, out var group) && Aim(actor, group, target)) return new NpcActionResult(NpcActionStatus.Done, 1, group.name);
            if (RefuseLoan(actor, LentBash, BashNeeds, out var borrowed) is { } why) return Result(NpcActionStatus.NoBehaviour, "no bash of its own, and " + why);
            if (!Aim(actor, borrowed, target)) return Result(NpcActionStatus.NoBehaviour, LentBash + " has no thoughts");
            Lend(actor, borrowed, borrowed, structure);
            _lastGroup = borrowed.name + " (borrowed)";
            return new NpcActionResult(NpcActionStatus.Done, 1, _lastGroup);
        });
    }

    // A group run at one target through the call the game's own choice ends in: Group.TryRunThought finds the thought's
    // target and hands it to VailActor.PerformAction.
    private static bool Aim(VailActor actor, Group group, UnityEngine.Object target)
    {
        var thoughts = group._thoughts;
        if (thoughts is null || thoughts.WasCollected || thoughts.Count == 0 || thoughts[0] is not { WasCollected: false } thought) return false;
        NpcThoughtPolicy.Acting = true;
        try { actor.PerformAction(group, new IStimuli(target.Pointer), thought, false); }
        finally { NpcThoughtPolicy.Acting = false; }
        _lastGroup = group.name;
        return true;
    }

    private static bool CanBash(VailActor actor, out bool borrowed)
    {
        borrowed = false;
        if (!actor._canAttackStructures) return false;
        if (HasAny(actor, OwnBashes)) return true;
        borrowed = RefuseLoan(actor, LentBash, BashNeeds, out _) == null;
        return borrowed;
    }

    private static bool HasAny(VailActor actor, string[] groups)
    {
        foreach (var name in groups)
            if (NpcBehaviours.TryFind(actor, name, out _)) return true;
        return false;
    }

    private static Piece PieceOf(Structure structure, in StructureInfo info)
    {
        var now = Time.unscaledTime;
        if (Pieces.TryGetValue(info.Structure, out var piece) && now < piece.Until && (piece.Wall is null || Live(piece.Wall)) && (piece.Window is null || Live(piece.Window))) return piece;
        if (Pieces.Count >= MaximumPieces) Pieces.Clear();
        using var capture = Timings.MeasureCapture("Npc.Barrier.Pieces");
        var wall = structure.GetComponentInChildren<WallStimuli>();
        var window = structure.GetComponentInChildren<WindowStimuli>();
        Pieces[info.Structure] = piece = new Piece
        {
            Until = now + PieceSeconds, Wall = Live(wall) ? wall : null, Window = Live(window) ? window : null,
            Spiked = info.Kind is StructureKind.Palisade or StructureKind.Gate && Spiked(structure),
            Breakable = Live(structure.GetComponentInChildren<PlayerStructureStimuli>())
        };
        return piece;
    }

    // Sharpened tips are elements of their own on a palisade's posts.
    private static bool Spiked(Structure structure)
    {
        var root = structure.transform;
        for (var i = 0; i < root.childCount; i++)
        {
            var name = root.GetChild(i).name;
            if (name.IndexOf("Spike", StringComparison.Ordinal) >= 0 || name.IndexOf("Sharp", StringComparison.Ordinal) >= 0) return true;
        }
        return false;
    }

    // The nearest player's piece one cast meets, and how many things it met: whatever the NPC stands in and anything
    // else on the layer in front of the piece is passed over. The cast's hits come in no order, and a line through a
    // base meets many posts and logs: they are put nearest first, so only those short of the first piece are looked up.
    private static int Cast(Vector3 from, Vector3 aim, out Structure structure, out RaycastHit hit)
    {
        structure = null;
        hit = default;
        var cast = _castHits ??= new Il2CppStructArray<RaycastHit>(CastOrder.Length);
        var hits = Physics.SphereCastNonAlloc(new Ray(from, aim.normalized), CastRadius, cast, aim.magnitude, VailActor.StructureLayerMask.value,
            QueryTriggerInteraction.UseGlobal);
        var met = 0;
        for (var i = 0; i < hits; i++)
        {
            var distance = cast[i].distance;
            if (distance <= 0) continue;
            var at = met++;
            for (; at > 0 && CastDistance[at - 1] > distance; at--)
            {
                CastDistance[at] = CastDistance[at - 1];
                CastOrder[at] = CastOrder[at - 1];
            }
            CastDistance[at] = distance;
            CastOrder[at] = i;
        }
        if (met > 0) hit = cast[CastOrder[0]];
        for (var i = 0; i < met; i++)
        {
            var next = cast[CastOrder[i]];
            var found = next.collider is { WasCollected: false } collider && collider ? collider.GetComponentInParent<Structure>() : null;
            if (!Live(found)) continue;
            (structure, hit) = (found, next);
            break;
        }
        return met;
    }

    // The ground a climber stands on in front of a piece: a step out from where the cast met it, as the game reads its
    // own walls' ground. A piece's own origin is no measure: a wall's is the first log above the beam it stands on.
    private static float GroundBefore(Vector3 hit, Vector3 toward, float fallback)
    {
        var ground = AiUtilities.GetStaticGroundHeight(hit - toward * GroundStepMetres + Vector3.up * 2f, 8f);
        return float.IsFinite(ground) && Math.Abs(ground - hit.y) < 6f ? ground : fallback;
    }

    // Whether the actor's kind of navigation has a way from ground by one place to ground within reach of another and 4 m
    // of its height: off is how far from that place the ground is, flat. True when there is no graph to ask, so the
    // game's own walk decides.
    internal static bool CanWalk(VailActor actor, Vector3 from, Vector3 to, float reach, out float off)
    {
        off = 0;
        var astar = AstarPath.active;
        if (astar is null || astar.WasCollected || !astar) return true;
        using var capture = Timings.MeasureCapture("Npc.Reach.Path");
        var constraint = ConstraintFor(actor);
        var theirs = astar.GetNearest(to, constraint);
        if (theirs.node is null)
        {
            off = float.PositiveInfinity;
            return false;
        }
        off = new Vector2(theirs.position.x - to.x, theirs.position.z - to.z).magnitude;
        if (off > reach || Math.Abs(theirs.position.y - to.y) > 4f) return false;
        var mine = astar.GetNearest(from, constraint);
        return mine.node is not null && PathUtilities.IsPathPossible(mine.node, theirs.node);
    }

    private static NNConstraint ConstraintFor(VailActor actor)
    {
        var mask = actor.GetNavGraphMask();
        var key = (int)mask.value;
        if (Constraints.TryGetValue(key, out var constraint) && constraint is not null && !constraint.WasCollected) return constraint;
        constraint = NNConstraint.Default;
        constraint.graphMask = mask;
        constraint.constrainWalkability = true;
        constraint.walkable = true;
        Constraints[key] = constraint;
        return constraint;
    }

    // Once a world, while it comes up: what a barrier read and a bash run for the first time in a session (the graph
    // queries, the casts, the ground step, a structure's reads and kind, a rig's climb and bash groups) is run here on
    // throw-away input instead of in play.
    internal static void WarmBarrier(Vector3 at)
    {
        _pieceWarmed = false;
        _firstPieceStep = 0;
        try
        {
            using var capture = Timings.MeasureCapture("Npc.Barrier.Warm");
            var astar = AstarPath.active;
            if (astar is null || astar.WasCollected || !astar) return;
            var actor = AnyActor();
            var near = astar.GetNearest(at, actor != null ? ConstraintFor(actor) : NNConstraint.Default);
            if (near.node is not null) PathUtilities.IsPathPossible(near.node, near.node);
            Cast(at + Vector3.up * ChestMetres, Vector3.forward * 0.1f, out _, out _);
            GroundBefore(at, Vector3.forward, at.y);
            // Each look-up of a piece's parts is a generic call the interop sets up on first use; the world may have no wall yet.
            astar.GetComponentInParent<Structure>();
            astar.GetComponentInChildren<WallStimuli>();
            astar.GetComponentInChildren<WindowStimuli>();
            astar.GetComponentInChildren<PlayerStructureStimuli>();
            if (actor != null)
            {
                HasAny(actor, ClimbGroups);
                CanBash(actor, out _);
            }
            // A structure's reads, and a climb place's check where the world has a wall with one.
            var database = RuntimeStructureDatabase._instance;
            var lists = Live(database) ? database._structureLists : null;
            if (lists is null || lists.WasCollected) return;
            var read = false;
            for (var i = 0; i < lists.Length; i++)
            {
                if (lists[i] is not { WasCollected: false, Count: > 0 } list || !Live(list[0]) || !StructureEvents.Describe(list[0], out var info)) continue;
                if (!read) GroundBefore(list[0].transform.position, Vector3.forward, info.BottomMetres);
                read = true;
                if (info.Kind is not (StructureKind.Wall or StructureKind.Palisade or StructureKind.Gate)) continue;
                if (PieceOf(list[0], info) is { } piece && actor != null && Live(piece.Wall)) piece.Wall.Validate(actor);
                _pieceWarmed = true;
                break;
            }
            Pieces.Clear();
            WarmPiecesNear(at, actor);
        }
        catch (Exception error) { GameplayRuntime.ReportHandler("npc barrier warm", error); }
    }

    // A siege the save brings back reads the walls around the player a few seconds after the reveal, and a piece's first
    // read cost 2.7 ms in play (its reads 0.7, its parts 1.1, its ground and climb place the rest): those near the player
    // are read here and their parts kept for it.
    private static void WarmPiecesNear(Vector3 at, VailActor actor)
    {
        var count = StructureEvents.CopyNear(N(at), PiecesNearMetres, NearPieces);
        for (var i = 0; i < count; i++)
        {
            ref readonly var info = ref NearPieces[i];
            if (info.Kind is not (StructureKind.Wall or StructureKind.Palisade or StructureKind.Gate)
                || !StructureEvents.TryFind(info.Structure, out var structure)) continue;
            GroundBefore(structure.transform.position, Vector3.forward, info.BottomMetres);
            var piece = PieceOf(structure, info);
            if (actor != null && Live(piece.Wall)) piece.Wall.Validate(actor);
            _pieceWarmed = true;
        }
    }

    /// <summary>A structure was built or destroyed: the first wall, palisade or gate of a session is read once ahead.</summary>
    internal static void NoteStructure(StructureChange change)
    {
        if (_pieceWarmed || _firstPieceStep > 0 || change.Destroyed || !GameplayAuthority.IsAuthority
            || change.Kind is not (StructureKind.Wall or StructureKind.Palisade or StructureKind.Gate)) return;
        _firstPiece = change.Structure;
        _firstPieceStep = 1;
    }

    // The first wall, palisade or gate built in a session (a world that loads with one had it read on the loading screen):
    // what a barrier read of it does for the first time, 2.2 ms in one frame in game (its reads 0.5, its parts 0.6, its
    // climb place 0.4, a cast against its new colliders 0.6), is done here a step a frame before a siege reads it.
    private static void WarmFirstPiece()
    {
        try
        {
            using var capture = Timings.MeasureCapture("Npc.Barrier.Warm");
            if (!StructureEvents.TryFind(_firstPiece, out var structure) || !StructureEvents.Describe(structure, out var info))
            {
                _firstPieceStep = 0;
                return;
            }
            var at = structure.transform.position;
            switch (_firstPieceStep++)
            {
                case 1:
                    GroundBefore(at, Vector3.forward, info.BottomMetres);
                    return;
                case 2:
                    PieceOf(structure, info);
                    return;
                case 3:
                    if (PieceOf(structure, info).Wall is { } wall && Live(wall) && AnyActor() is { } actor) wall.Validate(actor);
                    return;
            }
            Cast(at + new Vector3(3f, ChestMetres, 0), Vector3.left * 6f, out _, out _);
            _pieceWarmed = true;
            _firstPieceStep = 0;
        }
        catch (Exception error)
        {
            _pieceWarmed = true;
            _firstPieceStep = 0;
            GameplayRuntime.ReportHandler("npc barrier warm", error);
        }
    }

    // The first actor the game has active, of any kind, for warm-ups that need one.
    internal static VailActor AnyActor()
    {
        var manager = VailActorManager._instance;
        var actors = manager is null || manager.WasCollected || !manager ? null : manager._activeActors;
        return actors is { WasCollected: false, Count: > 0 } && actors[0] is { WasCollected: false } first && first ? first : null;
    }

    private static System.Numerics.Vector3 N(Vector3 value) => new(value.x, value.y, value.z);

    private static bool Live(UnityEngine.Object value) => value is not null && !value.WasCollected && value;
}
