// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using Modstoke.Loader;
using Modstoke.Sons.Gameplay;
using global::Sons.Ai.Vail;
using global::Sons.Ai.Vail.StimuliTypes;
using Construction.Utils;
using global::Sons.Gameplay.TreeCutting;
using UnityEngine;
using Vector3 = System.Numerics.Vector3;

namespace Modstoke.Sons.Npc;

/// <summary>A log lying loose: a section of a felled trunk, or one a player dropped.</summary>
/// <param name="Id">Its own id while it lies in the world.</param>
/// <param name="Pull">Which way the game's drag takes it, flat and of unit length: from its middle out through the end a
/// woman takes hold of.</param>
public readonly record struct LogInfo(int Id, Vector3 Position, Vector3 Pull);

/// <summary>A log being dragged home now.</summary>
/// <param name="Dragging">She has hold of it and pulls, not still on her way to it or setting it down.</param>
/// <param name="Metres">How far the log lies from home.</param>
public readonly record struct NpcHaul(int NpcId, int LogId, Vector3 Log, Vector3 Home, bool Dragging, float Metres, float Seconds);

/// <summary>A haul that ended.</summary>
/// <param name="Home">The log lies home; false when something stopped her first.</param>
/// <param name="Player">The player whose noticing or blow stopped her, when it was one.</param>
/// <param name="Stuck">The log would not come: it came no nearer home for a minute, she came no nearer it for half a minute
/// or never took hold of it, or it went under the ground a second time and was put back. Sending her for it again ends the
/// same way.</param>
public readonly record struct NpcHaulEnded(int NpcId, int LogId, Vector3 Log, bool Home, float Metres, float Seconds, string Why, PlayerKey Player,
    bool Stuck = false);

/// <summary>Logs dragged home by NPCs: the game's own log drag, pointed at a place.</summary>
/// <remarks>
/// Authority only, game thread. The drag is the game's (<c>StealLog</c>: walk to the log, take hold of an end, pull it
/// backwards; women and Elise), aimed at the log asked for. Only a log she can take now is found: one the game counts
/// valid for the drag, and no section still joined to the rest of a fallen trunk. She is sent only for a log her kind's
/// navigation reaches from home (<see cref="NpcActionStatus.NoTarget"/> for one cut off from it or well off the ground
/// she walks on), with a copy of the game's drag whose walk may end a little off the log and leave her village's
/// bounds, where the game's own keeps to within 0.2 m of it and inside them. The game pulls a log out
/// through the end she takes hold of (<see cref="LogInfo.Pull"/>), whichever way she came, and turning her does not
/// change it, so a log whose pull points away from home is turned toward home on the ground first, as she is sent and
/// each time she has set it down. A log turned across a slope rolls, so one on ground too steep or rough to turn, or that
/// turned would lie in a rock, a wall or another log, is left as it lies, and <see cref="Drag"/> answers
/// <see cref="NpcActionStatus.NoTarget"/> for one that would be dragged away from home there. When she sets it down
/// short of home she takes hold again. A log that goes under the ground is put back where it last lay on it. The haul
/// ends, raising <see cref="Ended"/>, when the log lies within the home radius; when she dies, leaves the full
/// simulation, is alerted to a player, fights or is hurt (as work at trees does, <see cref="NpcTrees"/>); when the log is
/// gone or went under the ground; when it has come no nearer home for a minute; and when she has come no nearer it for
/// half a minute on her way. However it ends, a drag of hers still running is stopped and she lets go of the log where
/// it is.
/// </remarks>
public static class NpcLogs
{
    public const int MaximumHauls = 8;
    private const float StepSeconds = 0.25f, AskSeconds = 5f, HoldMinimumMetres = 0.3f, HoldMaximumMetres = 4f, StuckSeconds = 60f, StuckMetres = 1f, LateSeconds = 120f,
        ReachSeconds = 30f, WalkMetres = 8f, PathEndMetres = 1.5f, AimDegrees = 15f, AwayDegrees = 90f, RollDegrees = 10f,
        SteepDegrees = 30f, GroundSearchMetres = 4f, ClearMetres = 0.4f, LiftMetres = 0.8f, CoreMetres = 0.15f, SunkMetres = 1f, SkyMetres = 30f,
        StillSpeed = 0.5f;
    private const string DragGroup = "StealLog", WorldState = "World";
    private static readonly int DragSlot = Animator.StringToHash("Base Layer.CustomInteractions.LogDragging.DragCycle"),
        PickUpSlot = Animator.StringToHash("Base Layer.CustomInteractions.LogDragging.PickUp");
    private static readonly List<Haul> Hauls = new();
    private static readonly List<NpcHaulEnded> Pending = new();
    private static readonly Dictionary<int, DragLogStimuli> Found = new();
    // Each rig's drag as hauls run it (DragOf), by the game's group.
    private static readonly Dictionary<IntPtr, Group> Drags = new();
    private static readonly List<(float Metres, int Id, Vector3 At, Vector3 Pull)> Sorted = new();
    // Logs that have gone under the ground once in this world.
    private static readonly HashSet<int> Sunk = new();
    private static Il2CppReferenceArray<Collider> _touching;
    private static Il2CppSystem.Collections.Generic.List<Il2CppSystem.Type> _logTypes;
    private static float _next;
    private static long _home, _stopped, _sunk;
    private static int _joined, _invalid;

    private sealed class Haul
    {
        internal int Npc, Log;
        internal DragLogStimuli Target;
        internal Transform Root;
        internal Rigidbody Body;
        internal Group Drag;
        internal Vector3 Home, At;
        internal float HomeMetres, Started, AskAt, Best = float.MaxValue, BestAt, DraggedFrom = float.NaN, Metres, TurnedAt = float.NaN, Near = float.MaxValue,
            NearAt;
        internal int Asks, Turns, Step = -1;
        // Held: she has had hold of the log since it was last asked for, so it lies where she set it down.
        internal bool Dragging, Taking, Held;
        // Where the log last lay still with its middle above the terrain, for putting it back.
        internal UnityEngine.Vector3 LayAt;
        internal Quaternion LayTurn;
        internal string Reached;
        internal string StopWhy;
        internal PlayerKey StopPlayer;
        internal readonly List<IDisposable> Holds = new();
    }

    /// <summary>A haul ended: the log home, or the drag stopped.</summary>
    public static event Action<NpcHaulEnded> Ended;

    public static int Count => Hauls.Count;

    /// <summary>Logs the last <see cref="Find"/> passed over, and why; empty when it passed over none.</summary>
    public static string Skipped => (_joined > 0 ? _joined + " still joined to a fallen trunk" : "") + (_joined > 0 && _invalid > 0 ? ", " : "")
        + (_invalid > 0 ? _invalid + " the game would not let her take now" : "");

    /// <summary>Loose logs near a place, nearest first, none that anyone has hold of.</summary>
    /// <remarks>Only logs the game has near players; the ids stay good for <see cref="Drag"/> until the next search.</remarks>
    public static int Find(Vector3 centre, float radius, Span<LogInfo> into) => Find(centre, radius, into, null);

    /// <summary>Loose logs near a place, nearest first, none that anyone has hold of, and only those <paramref name="wanted"/>
    /// takes by their id and place, so logs a mod has no use for (lying home already, passed over) never fill the span.</summary>
    /// <remarks>A log <paramref name="wanted"/> refuses is read no further and not counted in <see cref="Skipped"/>.</remarks>
    public static int Find(Vector3 centre, float radius, Span<LogInfo> into, Func<int, Vector3, bool> wanted)
    {
        if (!GameplayAuthority.IsAuthority || !GameRuntime.IsWorldLoaded) return 0;
        try
        {
            using var capture = Timings.MeasureCapture("Npc.Logs.Find");
            _logTypes ??= NpcTrees.Types(Il2CppType.Of<DragLogStimuli>());
            var found = Stimuli.GetStimuliInRadius(NpcTrees.U(centre), Math.Clamp(radius, 1f, 100f), _logTypes);
            Found.Clear();
            Sorted.Clear();
            _joined = _invalid = 0;
            for (var i = 0; found != null && i < found.Count; i++)
            {
                var log = found[i]?.TryCast<DragLogStimuli>();
                if (log is null || log.WasCollected || !log || !log.isActiveAndEnabled || log._registeredActors is { WasCollected: false, Count: > 0 }) continue;
                var id = log.GetInstanceID();
                if (Hauled(id)) continue;
                var at = NpcTrees.N(log.transform.position);
                if (wanted != null && !wanted(id, at)) continue;
                if (!log.IsValid())
                {
                    _invalid++;
                    continue;
                }
                if (Joined(log))
                {
                    _joined++;
                    continue;
                }
                Found[id] = log;
                Sorted.Add((Vector3.DistanceSquared(at, centre), id, at, PullOf(log)));
            }
            Sorted.Sort((a, b) => a.Metres.CompareTo(b.Metres));
            var written = 0;
            foreach (var (_, id, at, pull) in Sorted)
            {
                if (written == into.Length) break;
                into[written++] = new LogInfo(id, at, pull);
            }
            Sorted.Clear();
            return written;
        }
        catch (Exception error)
        {
            GameplayRuntime.ReportHandler("log find", error);
            return 0;
        }
    }

    /// <summary>Sends a woman to drag a log home, the log found by the last <see cref="Find"/>.</summary>
    /// <param name="homeMetres">The log is home once it lies this near <paramref name="home"/>.</param>
    public static NpcActionResult Drag(int npcId, int logId, Vector3 home, float homeMetres)
    {
        if (!GameplayAuthority.IsAuthority) return Result(NpcActionStatus.NotAuthority, "only the host or server sets NPCs to work");
        if (!GameRuntime.IsWorldLoaded) return Result(NpcActionStatus.NoWorld, null);
        try
        {
            using var capture = Timings.MeasureCapture("Npc.Logs.Drag");
            var actor = NpcDirectory.FindActor(npcId);
            if (actor == null) return Result(NpcActionStatus.NotActive, "no full actor has that id now");
            if (actor.IsDead() || actor.IsDying()) return Result(NpcActionStatus.Dead, null);
            if (Hauls.Count >= MaximumHauls) return Result(NpcActionStatus.Budget, MaximumHauls + " are dragging already");
            if (TryRead(npcId, out _) || NpcTrees.TryRead(npcId, out _)) return Result(NpcActionStatus.Refused, "it is at work already");
            if (!Found.TryGetValue(logId, out var log) || log is null || log.WasCollected || !log) return Result(NpcActionStatus.NoTarget, "no log " + logId + " lies here now");
            if (Hauled(logId)) return Result(NpcActionStatus.Refused, "someone drags that log already");
            if (!NpcBehaviours.TryFind(actor, DragGroup, out var group)) return Result(NpcActionStatus.NoBehaviour, "its rig does not drag logs");
            var middle = log.transform.position;
            var at = NpcTrees.N(middle);
            var metres = Flat(at, home);
            if (metres <= homeMetres) return Result(NpcActionStatus.Refused, "the log lies home already");
            // Asked from home, not from where she stands: one woman caught in a corner of the paths is no reason to pass a
            // log over.
            if (!NpcActions.CanWalk(actor, NpcTrees.U(home), middle, WalkMetres, out var ground))
                return Result(NpcActionStatus.NoTarget, ground > WalkMetres ? "she can't walk to the log: the nearest ground she walks on is " + NpcTrees.F(ground)
                    + " m from it" : "she can't walk to the log: no way from home to the ground by it");
            var drag = DragOf(group);
            var body = log.GetComponentInParent<Rigidbody>();
            if (body is null || body.WasCollected || !body) body = null;
            var root = body != null ? body.transform : log.transform;
            var (lay, layTurn) = (root.position, root.rotation);
            var turning = TurnHome(log, root, at, home, out var left);
            var off = Off(PullOf(log), home - at);
            if (turning == Turning.Left && off > AwayDegrees)
                return Result(NpcActionStatus.NoTarget, "the log is pulled " + NpcTrees.F(off) + " degrees from home and can't be turned: " + left);
            var now = Time.time;
            var haul = new Haul
            {
                Npc = npcId, Log = logId, Target = log, Root = root, Body = body, Drag = drag, Home = home, HomeMetres = homeMetres, Started = now,
                At = at, Metres = metres, Best = metres, BestAt = now, NearAt = now, LayAt = lay, LayTurn = layTurn,
                TurnedAt = turning == Turning.Turned ? now : float.NaN
            };
            NpcTrees.Hold(npcId, haul.Holds);
            Hauls.Add(haul);
            NpcTrees.Listen();
            Ask(haul, actor, now);
            return new NpcActionResult(NpcActionStatus.Done, 1, "walking " + NpcTrees.F(UnityEngine.Vector3.Distance(actor.transform.position, middle))
                + " m to " + What(log) + " " + NpcTrees.F(metres) + " m from home, its pull " + NpcTrees.F(off) + " degrees off home"
                + (turning == Turning.Turned ? " (turned toward home)" : turning == Turning.Left ? " (left as it lies: " + left + ")" : ""));
        }
        catch (Exception error)
        {
            GameplayRuntime.ReportHandler("npc haul", error);
            return Result(NpcActionStatus.Failed, error.GetType().Name + ": " + error.Message);
        }
    }

    /// <summary>Stops a woman's haul; she sets the log down where it is.</summary>
    public static bool Stop(int npcId, string why = null) => Stop(npcId, why ?? "stopped", default);

    public static bool TryRead(int npcId, out NpcHaul haul)
    {
        foreach (var each in Hauls)
            if (each.Npc == npcId)
            {
                haul = new NpcHaul(each.Npc, each.Log, each.At, each.Home, each.Dragging, each.Metres, Time.time - each.Started);
                return true;
            }
        haul = default;
        return false;
    }

    internal static bool Stop(int npcId, string why, PlayerKey player)
    {
        foreach (var haul in Hauls)
            if (haul.Npc == npcId)
            {
                haul.StopWhy ??= why;
                haul.StopPlayer = player;
                return true;
            }
        return false;
    }

    // Every frame from the work runner (NpcTrees.Tick) while anyone works; the work is four times a second.
    internal static void Tick(float now)
    {
        if (now < _next && now >= _next - StepSeconds) return;
        _next = now + StepSeconds;
        if (!GameplayAuthority.IsAuthority || !GameRuntime.IsWorldLoaded)
        {
            Reset();
            return;
        }
        // The work keeps the AI's own clock, which stands still while the game is paused.
        var time = Time.time;
        using (Timings.MeasureCapture("Npc.Logs"))
            for (var i = Hauls.Count - 1; i >= 0; i--)
                Step(Hauls[i], time);
        Flush();
    }

    private static void Step(Haul haul, float now)
    {
        if (haul.StopWhy != null)
        {
            End(haul, false, haul.StopWhy, haul.StopPlayer);
            return;
        }
        var actor = NpcDirectory.FindActor(haul.Npc);
        if (actor == null || actor.IsDead() || actor.IsDying())
        {
            End(haul, false, actor == null ? "she left the full simulation" : "she died", default);
            return;
        }
        if (actor._isCombatAware)
        {
            End(haul, false, "she went into a fight (" + NpcTrees.Fighting(actor) + ")", default);
            return;
        }
        var log = haul.Target;
        if (log is null || log.WasCollected || !log || !log.isActiveAndEnabled)
        {
            End(haul, false, "the log is gone", default);
            return;
        }
        var middle = log.transform.position;
        haul.At = NpcTrees.N(middle);
        if (Under(haul, middle, out var depth))
        {
            if (depth > SunkMetres)
            {
                Sank(haul, depth, now);
                return;
            }
            if (depth < 0 && (haul.Body == null || haul.Body.velocity.sqrMagnitude < StillSpeed * StillSpeed))
                (haul.LayAt, haul.LayTurn) = (haul.Root.position, haul.Root.rotation);
        }
        haul.Metres = Flat(haul.At, haul.Home);
        if (haul.Metres <= haul.HomeMetres)
        {
            End(haul, true, "home", default);
            return;
        }
        // Progress counts from her first hold of it.
        if (haul.Metres < haul.Best - StuckMetres || float.IsNaN(haul.DraggedFrom))
        {
            haul.Best = Math.Min(haul.Best, haul.Metres);
            haul.BestAt = now;
        }
        else if (now - haul.BestAt > StuckSeconds)
        {
            End(haul, false, "the log came no nearer home in " + NpcTrees.F(StuckSeconds) + " s", default, true);
            return;
        }
        var animator = actor._animator;
        var slot = animator is { WasCollected: false } && animator ? animator.GetCurrentAnimatorStateInfo(0).fullPathHash : 0;
        haul.Dragging = slot == DragSlot;
        haul.Taking = slot == PickUpSlot;
        if (haul.Dragging || haul.Taking)
        {
            if (float.IsNaN(haul.DraggedFrom)) haul.DraggedFrom = now;
            haul.Held = true;
            return;
        }
        if (float.IsNaN(haul.DraggedFrom))
        {
            // On her way to it: one she comes no nearer for half a minute she can't get to, whatever the graph said.
            var off = Flat(NpcTrees.N(actor.transform.position), haul.At);
            if (off < haul.Near - StuckMetres) (haul.Near, haul.NearAt) = (off, now);
            var late = now - haul.Started > LateSeconds;
            if (late || now - haul.NearAt > ReachSeconds)
            {
                End(haul, false, (late ? "she never took hold" : "she came no nearer the log in " + NpcTrees.F(ReachSeconds) + " s, " + NpcTrees.F(off) + " m off")
                    + " (asked " + haul.Asks + " times; the drag got as far as " + (haul.Reached ?? "nothing") + "; the game "
                    + (log.IsValid() ? "lets" : "would not let") + " her take the log now)", default, true);
                return;
            }
        }
        var running = Running(haul, actor);
        if (running) Reach(haul, actor);
        if (!running && now >= haul.AskAt && Free(actor) && !Holding(log)) Ask(haul, actor, now);
    }

    private static bool Running(Haul haul, VailActor actor)
    {
        var group = actor._activeGroup;
        return group is { WasCollected: false } && group && group.Pointer == haul.Drag.Pointer;
    }

    // The game's drag still has the log: its interaction lets go of it a moment after her drag ends. She is asked again, and
    // the log turned, only once it has; on the rig server a log turned again as she set it down rose 9 m and came down
    // 15 m off.
    private static bool Holding(DragLogStimuli log)
    {
        var drag = log._target?.TryCast<DragLogInteraction>();
        return drag is { WasCollected: false } && drag && (drag.enabled || drag._joint is { WasCollected: false } joint && joint);
    }

    // Each time she is to take hold. Once she has set the log down, the last pull may have left it lying the other way; a
    // log she never got to is not turned again.
    private static void Ask(Haul haul, VailActor actor, float now)
    {
        haul.AskAt = now + AskSeconds;
        haul.Asks++;
        if (haul.Held && TurnHome(haul.Target, haul.Root, haul.At, haul.Home, out _) == Turning.Turned)
        {
            haul.Turns++;
            haul.TurnedAt = now;
        }
        haul.Held = false;
        NpcActions.AimAt(actor, haul.Drag, null, haul.Target);
    }

    // While the world comes up: the drag of each women's rig in the game's actor pools copied, which the session's first
    // haul paid for in play (2.6 ms on the rig server).
    internal static void WarmDrags()
    {
        var sim = VailWorldSimulation._instance;
        var pools = sim is { WasCollected: false } && sim ? sim._actorPools : null;
        var byType = pools is { WasCollected: false } && pools ? pools._poolsByType : null;
        for (var i = 0; byType is { WasCollected: false } && i < byType.Count; i++)
            if (byType[i] is { WasCollected: false } pool && NpcActions.RigOf(pool.id) == NpcRig.Female && pool.prefab is { WasCollected: false } prefab && prefab
                && NpcBehaviours.TryFind(prefab, DragGroup, out var group)) DragOf(group);
    }

    // The game's drag walks her to a log only by a path that ends within 0.2 m of it and keeps to her village's bounds: of
    // logs lying a little off the ground she walks on or out where the family fells, she stood where she was and was asked
    // again every five seconds. Hers is a copy, one a session for each rig's drag, whose walk ends within 1.5 m of the log
    // and may leave her bounds; the rest is the game's own.
    private static Group DragOf(Group game)
    {
        if (Drags.TryGetValue(game.Pointer, out var known) && known is { WasCollected: false } && known) return known;
        var copy = UnityEngine.Object.Instantiate(game);
        copy.name = game.name + " (haul)";
        // Kept across the asset sweeps scene loads run: nothing in a scene refers to it.
        copy.hideFlags = HideFlags.HideAndDontSave;
        var walks = 0;
        var thoughts = copy._thoughts;
        for (var i = 0; thoughts is { WasCollected: false } && i < thoughts.Count; i++)
        {
            if (thoughts[i] is not { WasCollected: false } thought || thought._action is not { WasCollected: false } action) continue;
            var original = action._sequence;
            if (original is null || original.WasCollected || !original) continue;
            var sequence = UnityEngine.Object.Instantiate(original);
            sequence.name = original.name + " (haul)";
            sequence.hideFlags = HideFlags.HideAndDontSave;
            var moves = sequence._actions;
            var theirs = original._actions;
            for (var m = 0; moves is { WasCollected: false } && m < moves.Count; m++)
            {
                if (moves[m]?.TryCast<global::Sons.Animation.Mae.MoveTo>() is not { WasCollected: false } walk) continue;
                // One the copy shares with the original would change every woman's own drag too.
                if (theirs is { WasCollected: false } && m < theirs.Count && theirs[m] is { WasCollected: false } shared && shared.Pointer == walk.Pointer) continue;
                walk._maxPathEndDistance = Math.Max(walk._maxPathEndDistance, PathEndMetres);
                walk._ignorePathBounds = true;
                walks++;
            }
            action._sequence = sequence;
            thought._action = action;
        }
        Drags[game.Pointer] = copy;
        RuntimeEntryPoint.LogSource?.LogInfo("[Work] hauls drag with a copy of " + game.name + ": " + walks + " walk(s) made to end within "
            + NpcTrees.F(PathEndMetres) + " m of the log, past her bounds");
        return copy;
    }

    // The terrain's height at the log's middle, from above where it last lay; how far the middle is under it.
    private static bool Under(Haul haul, UnityEngine.Vector3 middle, out float depth)
    {
        depth = 0;
        var top = Math.Max(middle.y, haul.LayAt.y) + SkyMetres;
        if (!Physics.Raycast(new UnityEngine.Vector3(middle.x, top, middle.z), UnityEngine.Vector3.down, out var ground, top - middle.y + SkyMetres,
                Layers.TerrainMask, QueryTriggerInteraction.Ignore)) return false;
        depth = ground.point.y - middle.y;
        return true;
    }

    // Through the ground: put back where it last lay still on it, and the haul ends there. The line says when it went: in
    // play it was as she took hold of a log lying on a slope, the game's drag joining its end to her hand. Sent for again,
    // such a log came home in single player, so only one that goes under a second time counts as one that would not come.
    private static void Sank(Haul haul, float depth, float now)
    {
        var under = haul.At;
        var root = haul.Root;
        if (root is { WasCollected: false } && root)
        {
            root.SetPositionAndRotation(haul.LayAt + UnityEngine.Vector3.up * ClearMetres, haul.LayTurn);
            if (haul.Body is { WasCollected: false } body && body && !body.isKinematic)
                body.velocity = body.angularVelocity = UnityEngine.Vector3.zero;
            haul.At = NpcTrees.N(haul.Target.transform.position);
        }
        _sunk++;
        var when = haul.Dragging ? "while she pulled it" : haul.Taking ? "as she took hold of it" : float.IsNaN(haul.DraggedFrom) ? "before she took hold"
            : "after she set it down";
        var turned = float.IsNaN(haul.TurnedAt) ? "never turned" : NpcTrees.F(now - haul.TurnedAt) + " s after it was last turned";
        var again = !Sunk.Add(haul.Log);
        End(haul, false, "the log went " + NpcTrees.F(depth) + " m under the ground at " + NpcTrees.At(under) + " " + when + ", " + turned
            + "; put back where it lay" + (again ? ", the second time it went under" : ""), default, again);
    }

    // The furthest step of the game's drag she has come to, for the haul's ending.
    private static void Reach(Haul haul, VailActor actor)
    {
        var sequence = actor._activeActionAsset;
        if (sequence is null || sequence.WasCollected || !sequence || sequence._current <= haul.Step) return;
        haul.Step = sequence._current;
        var actions = sequence._actions;
        haul.Reached = "step " + (haul.Step + 1) + (actions is { WasCollected: false } && haul.Step < actions.Count && actions[haul.Step] is { WasCollected: false } action
            ? " (" + Named(action) + ")" : "") + " of " + sequence.name;
    }

    // An action of the drag by its type; a walk with where its path must end and whether it keeps to her bounds.
    private static string Named(global::Sons.Animation.Mae.ActionTemplate action)
    {
        var name = action.GetIl2CppType().Name;
        var walk = action.TryCast<global::Sons.Animation.Mae.MoveTo>();
        return walk is null ? name : name + ", its path to end within " + NpcTrees.F(walk._maxPathEndDistance) + " m of the log, "
            + (walk._ignorePathBounds ? "past her bounds" : "within her bounds");
    }

    // A section of a fallen trunk still held to the rest by the game's joint between them.
    private static bool Joined(DragLogStimuli log)
    {
        var trunk = log.GetComponentInParent<FallingTreeTrunkNetworkProxy>();
        if (trunk is null || trunk.WasCollected || !trunk) return false;
        var body = log.GetComponentInParent<Rigidbody>();
        if (body is null || body.WasCollected || !body) return true;
        return Joins(trunk._sectionAJoint, body) || Joins(trunk._sectionBJoint, body) || Joins(trunk._sectionCJoint, body) || Joins(trunk._sectionDJoint, body);
    }

    private static bool Joins(Joint joint, Rigidbody body)
    {
        if (joint is null || joint.WasCollected || !joint) return false;
        if (joint.gameObject.Pointer == body.gameObject.Pointer) return true;
        var other = joint.connectedBody;
        return other is { WasCollected: false } && other && other.Pointer == body.Pointer;
    }

    // The log as the game names it, for the haul's log lines.
    private static string What(DragLogStimuli log)
    {
        var body = log.GetComponentInParent<Rigidbody>();
        var root = log.transform.root;
        return "log " + (root.Pointer == log.transform.Pointer ? log.name : root.name + "/" + log.name)
            + (body is { WasCollected: false } && body && body.isKinematic ? " (kinematic)" : "");
    }

    private static bool Free(VailActor actor)
    {
        var state = actor._currentState;
        return state is { WasCollected: false } && string.Equals(state._name, WorldState, StringComparison.Ordinal);
    }

    private static void End(Haul haul, bool home, string why, PlayerKey player, bool stuck = false)
    {
        Hauls.Remove(haul);
        foreach (var hold in haul.Holds) hold.Dispose();
        haul.Holds.Clear();
        LetGo(haul);
        if (home) _home++;
        else _stopped++;
        var seconds = Time.time - haul.Started;
        RuntimeEntryPoint.LogSource?.LogInfo("[Work] npc " + haul.Npc + " dragging log " + haul.Log + " ended after " + NpcTrees.F(seconds) + " s, the log "
            + NpcTrees.F(haul.Metres) + " m from home at " + NpcTrees.At(haul.At) + ", asked " + haul.Asks + (haul.Turns > 0 ? ", turned again " + haul.Turns : "")
            + ": " + why);
        Pending.Add(new NpcHaulEnded(haul.Npc, haul.Log, haul.At, home, haul.Metres, seconds, why, player, stuck));
    }

    // Her drag, still running as the haul ends, would carry the log on to the end of its pull, home or not: in single
    // player logs she had brought to 15 m lay 18-22 m out on the far side minutes later. She stops and lets go of it
    // where it is.
    private static void LetGo(Haul haul)
    {
        try
        {
            var actor = NpcDirectory.FindActor(haul.Npc);
            if (actor == null || actor.IsDead()) return;
            if (Running(haul, actor)) actor.InterruptCurrentAction(InterruptReason.Priority);
        }
        catch (Exception error) { GameplayRuntime.ReportHandler("npc haul let go", error); }
    }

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
                try { ((Action<NpcHaulEnded>)handler)(ended); }
                catch (Exception error) { GameplayRuntime.ReportHandler("npc haul ended", error); }
            }
        }
    }

    // From the log's middle out through the end a woman takes hold of: the game turns that hold toward the middle.
    private static Vector3 PullOf(DragLogStimuli log)
    {
        var hold = log._dragLocation;
        if (hold is null || hold.WasCollected || !hold) return Vector3.Zero;
        var middle = log.transform.position;
        var end = hold.position;
        var pull = new Vector3(end.x - middle.x, 0, end.z - middle.z);
        return pull.LengthSquared() < 0.0001f ? Vector3.Zero : Vector3.Normalize(pull);
    }

    private enum Turning : byte { Kept, Turned, Left }

    // The loose log turned about the ground's normal under its middle until its pull points home, and set down clear of
    // the ground under both ends (terrain, rock or a building): an end turned into a slope fell through the world. A log
    // turned across a slope rolls off (one went 18 m into rocks on the rig server), while one along it stays, so it is
    // left as it lies (Left, with why) where it would lie across a fall of more than RollDegrees, on ground steeper than
    // SteepDegrees, where an end turned home would meet a rise, or where its core would lie in anything between its ends:
    // a rock whose top the ground under an end was read from inside, a wall, or another log of the same fell lying beside
    // it. The hold stays where the game made it on the log, since the drag's constraints are set from it and a hold moved
    // on its own flung the log when she took it. Only a log whose hold sits at an end, as a log's does, is turned; one
    // already pulled within a few degrees of home is kept.
    private static Turning TurnHome(DragLogStimuli log, Transform root, Vector3 at, Vector3 home, out string left)
    {
        left = null;
        var hold = log._dragLocation;
        if (hold is null || hold.WasCollected || !hold) return Turning.Kept;
        var middle = log.transform.position;
        var end = hold.position;
        var half = new Vector2(end.x - middle.x, end.z - middle.z).magnitude;
        var toward = home - at;
        toward.Y = 0;
        if (half < HoldMinimumMetres || half > HoldMaximumMetres || toward.LengthSquared() < 0.01f || Off(PullOf(log), toward) < AimDegrees) return Turning.Kept;
        // The log's own colliders are not its ground.
        var layer = 1 << root.gameObject.layer;
        var mask = GroundMask & ~layer;
        var centre = new Vector3(middle.x, middle.y, middle.z);
        if (!Ground(centre, mask, out var height, out var normal))
        {
            left = "no ground found under it";
            return Turning.Left;
        }
        var slope = MathF.Acos(Math.Clamp(normal.Y, -1f, 1f)) * 180f / MathF.PI;
        if (slope > SteepDegrees)
        {
            left = "the ground under it slopes " + NpcTrees.F(slope) + " degrees";
            return Turning.Left;
        }
        // On the ground's plane: the way whose flat part points home, and the way the log runs from its middle to the hold.
        var way = Vector3.Normalize(toward);
        var want = Vector3.Normalize(new Vector3(way.X, -(normal.X * way.X + normal.Z * way.Z) / normal.Y, way.Z));
        // The ground's fall across the log turned home, which is what rolls it.
        var roll = MathF.Asin(Math.Clamp(MathF.Abs(Vector3.Cross(normal, want).Y), 0f, 1f)) * 180f / MathF.PI;
        if (roll > RollDegrees)
        {
            left = "turned home it would lie across a fall of " + NpcTrees.F(roll) + " degrees";
            return Turning.Left;
        }
        var length = new Vector3(end.x - middle.x, end.y - middle.y, end.z - middle.z);
        var lying = length - Vector3.Dot(length, normal) * normal;
        if (lying.LengthSquared() < 0.0001f) return Turning.Kept;
        lying = Vector3.Normalize(lying);
        var turn = System.Numerics.Quaternion.CreateFromAxisAngle(normal, MathF.Atan2(Vector3.Dot(normal, Vector3.Cross(lying, want)), Vector3.Dot(lying, want)));
        var along = Vector3.Transform(length, turn);
        // Both ends a little above the ground they now lie over, the log let fall from there.
        var lift = MathF.Max(0, MathF.Max(Below(centre + along, mask), Below(centre - along, mask)));
        if (lift > LiftMetres)
        {
            left = "an end turned home would meet a rise " + NpcTrees.F(lift - ClearMetres) + " m up";
            return Turning.Left;
        }
        // A core along its axis, thinner than the gap under its middle so the ground it lies on is not counted.
        var raised = centre + Vector3.UnitY * lift;
        var core = Math.Clamp((raised.Y - height) * 0.5f, 0.02f, CoreMetres);
        if (Inside(raised + along, raised - along, core, GroundMask | layer, root) is { } blocker)
        {
            left = "turned home it would lie in " + blocker;
            return Turning.Left;
        }
        var from = root.position;
        var offset = Vector3.Transform(new Vector3(from.x - middle.x, from.y - middle.y, from.z - middle.z), turn);
        var q = root.rotation;
        var rotation = turn * new System.Numerics.Quaternion(q.x, q.y, q.z, q.w);
        root.SetPositionAndRotation(new UnityEngine.Vector3(middle.x + offset.X, middle.y + offset.Y + lift, middle.z + offset.Z),
            new Quaternion(rotation.X, rotation.Y, rotation.Z, rotation.W));
        return Turning.Turned;
    }

    private static int GroundMask => Layers.TerrainMask | Layers.ObjectsAndSceneryMask | VailActor.StructureLayerMask.value;

    // The ground under a point on the log's axis, from above it.
    private static bool Ground(Vector3 point, int mask, out float height, out Vector3 normal)
    {
        var top = new UnityEngine.Vector3(point.X, point.Y + GroundSearchMetres, point.Z);
        if (!Physics.Raycast(top, UnityEngine.Vector3.down, out var ground, GroundSearchMetres * 2, mask, QueryTriggerInteraction.Ignore))
        {
            (height, normal) = (0, Vector3.UnitY);
            return false;
        }
        var up = ground.normal;
        (height, normal) = (ground.point.y, new Vector3(up.x, up.y, up.z));
        return true;
    }

    // How far a point on the log's axis would sit below the clearance it needs over the ground under it.
    private static float Below(Vector3 point, int mask) => Ground(point, mask, out var height, out _) ? height + ClearMetres - point.Y : 0;

    // The name of the first thing other than the log itself that a capsule between two points touches; null when clear.
    private static string Inside(Vector3 a, Vector3 b, float radius, int mask, Transform log)
    {
        _touching ??= new Il2CppReferenceArray<Collider>(8);
        var count = Physics.OverlapCapsuleNonAlloc(NpcTrees.U(a), NpcTrees.U(b), radius, _touching, mask, QueryTriggerInteraction.Ignore);
        string blocker = null;
        for (var i = 0; i < count; i++)
        {
            var touched = _touching[i];
            if (blocker == null && touched is { WasCollected: false } && touched && !touched.transform.IsChildOf(log)) blocker = touched.name;
            _touching[i] = null;
        }
        return blocker;
    }

    // Degrees between two flat directions; 180 when either has none.
    internal static float Off(Vector3 a, Vector3 b)
    {
        a.Y = b.Y = 0;
        if (a.LengthSquared() < 0.0001f || b.LengthSquared() < 0.0001f) return 180f;
        return MathF.Acos(Math.Clamp(Vector3.Dot(Vector3.Normalize(a), Vector3.Normalize(b)), -1f, 1f)) * 180f / MathF.PI;
    }

    private static bool Hauled(int logId)
    {
        foreach (var haul in Hauls)
            if (haul.Log == logId) return true;
        return false;
    }

    internal static void Reset()
    {
        for (var i = Hauls.Count - 1; i >= 0; i--) End(Hauls[i], false, "the world closed", default);
        Flush();
        Found.Clear();
        Sunk.Clear();
        _next = 0;
    }

    internal static void Describe(List<string> lines)
    {
        lines.Add("hauls: " + Hauls.Count + " dragging, " + _home + " log(s) home, " + _stopped + " stopped, " + _sunk + " put back from under the ground");
        var now = Time.time;
        foreach (var haul in Hauls)
            lines.Add("  npc " + haul.Npc + " log " + haul.Log + " at " + NpcTrees.At(haul.At) + ", " + NpcTrees.F(haul.Metres) + " m from home, "
                + NpcTrees.F(now - haul.Started) + " s, " + (haul.Dragging ? "pulling" : float.IsNaN(haul.DraggedFrom) ? "on the way" : "between pulls")
                + ", asked " + haul.Asks + (haul.Turns > 0 ? ", turned again " + haul.Turns + " time(s)" : ""));
    }

    private static float Flat(Vector3 a, Vector3 b) => new System.Numerics.Vector2(a.X - b.X, a.Z - b.Z).Length();

    private static NpcActionResult Result(NpcActionStatus status, string detail) => new(status, 0, detail);
}
