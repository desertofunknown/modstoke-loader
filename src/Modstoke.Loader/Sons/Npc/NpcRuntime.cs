// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using Modstoke.Loader;
using Modstoke.Sons.Gameplay;
using global::Sons.Ai.Vail;

namespace Modstoke.Sons.Npc;

/// <summary>Drives the NPC directory, awareness and concealment from the gameplay tick.</summary>
/// <remarks>
/// Every frame it only counts the frame. Five times a second it refreshes the players, checks remote players'
/// concealment on a server, and opens a pass over the game's registry of full actors. The pass is worked through a
/// slice per frame, each slice ended by the clock rather than by a count, so a busy village never puts one long frame
/// on the server; when the actors are done, those that left are let go on a frame of their own and each player's
/// awareness view is sent on the frames after it, one player a frame.
/// None of it patches the AI's own hot paths (Thought.CanRun, VailActor.Tick): everything is read from fields the AI
/// keeps anyway.
/// </remarks>
internal static class NpcRuntime
{
    private const float BeatSeconds = 0.2f;
    // A slice stops once it has used this much of a frame, but never before one actor, so a pass always ends. An actor
    // newly followed costs up to 1.7 ms (its activation and every listener's), so the clock is read after each one: a
    // party arriving in one frame is followed over several.
    private const double SliceMs = 0.3;
    private const int MinimumActorsPerFrame = 1, MaximumFailures = 8;
    private static readonly long SliceTicks = (long)(SliceMs * System.Diagnostics.Stopwatch.Frequency / 1000);
    // The registry as it stood when the pass opened: the game's own list shifts as actors leave it mid-pass, which would
    // skip the one sliding into the part already walked.
    private static readonly List<VailActor> Actors = new();
    private static IntPtr _manager;
    private static int _cursor, _pass, _failures;
    private static float _nextBeat, _passStarted;
    // _visitWarmed: an actor's state and sight memory were read once this process, so a first visit doesn't read them cold.
    private static bool _open, _running, _due, _worldWarmed, _visitWarmed;
    private static Part _part;

    private enum Part : byte { Actors, Leavers, Views }

    internal static int Pass => _pass;
    internal static float LastPassSeconds { get; private set; }

    internal static void Install(HarmonyLib.Harmony harmony, Action<string> warning)
    {
        if (harmony != null)
        {
            NpcDirectory.Install(harmony, warning);
            NpcFights.Install(harmony, warning);
            NpcFire.Install(harmony, warning);
            NpcBodies.Install(harmony, warning);
            PlayerConcealment.Install(harmony, warning);
            NpcThoughtPolicy.Install(harmony, warning);
            NpcVillages.Install(harmony, warning);
            NpcTruce.Install(warning);
            StructureEvents.Install(harmony, warning);
            StructureEvents.Changed += NpcActions.NoteStructure;
            NpcBuild.Install(harmony, warning);
            WorldTrees.Install(harmony, warning);
        }
        AiCommands.Register();
        GameRuntime.SceneChanged += OnScene;
    }

    // Runs inside the gameplay tick, so a fault here must not take the rest of that tick with it: it is reported and the
    // pass starts over. A pass that completes clears the count; after a few faults in a row the NPC work stops until the
    // next world, and the marks already sent are taken back.
    internal static void Tick(float now)
    {
        AiTelemetry.NextFrame();
        // Apart from the pass below, so a fault there never strands a queued redirect or a marked place.
        try
        {
            NpcActions.Tick(now);
            AiCommands.TickRig();
            NpcBehaviours.Step();
            if (NpcGatherings.Count > 0) NpcGatherings.Tick();
            if (NpcTrees.Busy) NpcTrees.Tick(now);
        }
        catch (Exception error) { GameplayRuntime.ReportHandler("npc actions", error); }
        // What the game's own hooks saw this frame, told outside them.
        try
        {
            NpcFights.Raise();
            NpcFire.Raise();
            NpcBodies.Raise();
        }
        catch (Exception error) { GameplayRuntime.ReportHandler("npc events", error); }
        // Building, village pieces and climb places, each cheap when idle.
        try
        {
            StructureEvents.Tick();
            NpcBuild.Tick();
            NpcVillages.TickGrowth(UnityEngine.Time.unscaledTime);
            NpcClimbPlaces.Sweep(UnityEngine.Time.unscaledTime);
        }
        catch (Exception error) { GameplayRuntime.ReportHandler("npc building", error); }
        if (!_worldWarmed && GameplayAuthority.IsAuthority && (GameRuntime.IsWorldStarting || GameplayAuthority.IsDedicated && GameRuntime.IsWorldLoaded))
            WarmWorld();
        if (_failures >= MaximumFailures) return;
        try { Run(now); }
        catch (Exception error)
        {
            _open = false;
            if (++_failures < MaximumFailures)
            {
                GameplayRuntime.ReportHandler("npc pass", error);
                return;
            }
            RuntimeEntryPoint.LogSource?.LogWarning("NPC awareness and concealment checks stopped until the next world after "
                + MaximumFailures + " failures in a row; the last: " + error);
            try { NpcAwareness.Withdraw(); }
            catch (Exception withdraw) { GameplayRuntime.ReportHandler("npc withdraw", withdraw); }
        }
    }

    private static void Run(float now)
    {
        if (!GameplayAuthority.IsAuthority || !GameRuntime.IsWorldLoaded)
        {
            if (_running) Reset();
            return;
        }
        _running = true;
        var beat = now >= _nextBeat;
        if (beat)
        {
            _nextBeat = now + BeatSeconds;
            NpcDirectory.RaiseDeaths(now);
            var server = BoltNetwork.isRunning && BoltNetwork.isServer;
            _due = NpcDirectory.Wanted;
            if (server || NpcDirectory.Wanted)
                using (AiTelemetry.Measure(AiScope.Awareness))
                using (Timings.MeasureCapture("Npc.Awareness.Players"))
                    AiPlayers.Refresh();
            // A respawned player has a new stimulus; the pairs held follow it.
            if (NpcTruce.Count > 0) NpcTruce.Sync();
            if (server)
            {
                using (AiTelemetry.Measure(AiScope.Concealment))
                using (Timings.MeasureCapture("Npc.Concealment"))
                    PlayerConcealment.Sweep(now);
            }
        }
        // A beat that falls inside a long pass is kept, so the next pass opens as soon as this one ends.
        if (!_open && !_due) return;
        using (AiTelemetry.Measure(AiScope.Awareness))
        using (Timings.MeasureCapture("Npc.Awareness"))
            Step(now);
    }

    private static void Step(float now)
    {
        if (!_open)
        {
            _due = false;
            using (Timings.MeasureCapture("Npc.Awareness.Open"))
                if (!Open(now)) return;
        }
        switch (_part)
        {
            case Part.Actors:
                using (Timings.MeasureCapture("Npc.Awareness.Actors")) Visit();
                return;
            case Part.Leavers:
                using (Timings.MeasureCapture("Npc.Awareness.Leavers"))
                {
                    NpcDirectory.Sweep(_pass);
                    if (NpcAwareness.Enabled) NpcAwareness.BeginPublish(_pass);
                }
                _part = Part.Views;
                return;
            default:
                using (Timings.MeasureCapture("Npc.Awareness.Views"))
                    if (NpcAwareness.Enabled && NpcAwareness.PublishNext()) return;
                _open = false;
                LastPassSeconds = now - _passStarted;
                _failures = 0;
                return;
        }
    }

    private static void Visit()
    {
        var time = UnityEngine.Time.time;
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var visited = 0;
        for (; _cursor < Actors.Count; _cursor++)
        {
            if (visited >= MinimumActorsPerFrame && System.Diagnostics.Stopwatch.GetTimestamp() - started >= SliceTicks) return;
            var actor = Actors[_cursor];
            if (actor is null || actor.WasCollected || !actor || !actor.isActiveAndEnabled) continue;
            // A world that came up with no actor to read (a dedicated server's) reads the first one met in a frame of its
            // own, and follows it in the next.
            if (!_visitWarmed && NpcAwareness.Enabled)
            {
                _visitWarmed = true;
                using (Timings.MeasureCapture("Npc.Awareness.Warm")) NpcAwareness.WarmVisit(actor);
                return;
            }
            visited++;
            NpcDirectory.Tracked npc;
            // Apart, so a slow pass shows whether a newly followed actor or the reading of one paid for it.
            using (Timings.MeasureCapture("Npc.Awareness.Touch")) npc = NpcDirectory.Touch(actor, _pass);
            if (npc == null || npc.Dead || !NpcAwareness.Enabled || npc.Kind is not (NpcKind.Cannibal or NpcKind.Creepy)) continue;
            using (Timings.MeasureCapture("Npc.Awareness.Visit")) NpcAwareness.Visit(npc, time, _pass);
        }
        Actors.Clear();
        _part = Part.Leavers;
    }

    private static bool Open(float now)
    {
        var manager = VailActorManager._instance;
        if (manager is null || manager.WasCollected || !manager) return false;
        var actors = manager._activeActors;
        if (actors is null || actors.WasCollected) return false;
        // A new manager is a new world: nothing followed from the last one is still valid.
        if (manager.Pointer != _manager)
        {
            if (_manager != IntPtr.Zero) Forget();
            _manager = manager.Pointer;
        }
        Actors.Clear();
        for (var i = 0; i < actors.Count; i++) Actors.Add(actors[i]);
        _cursor = 0;
        _pass++;
        _passStarted = now;
        _part = Part.Actors;
        _open = true;
        return true;
    }

    // Once a world, while it comes up (a dedicated server, with no player of its own, on its first loaded frame): the
    // code the first awareness visit, barrier read, cover run and NPC build of a session would run cold in play.
    private static void WarmWorld()
    {
        _worldWarmed = true;
        var player = TheForest.Utils.LocalPlayer.Transform;
        var at = player is { WasCollected: false } && player ? player.position : UnityEngine.Vector3.zero;
        if (NpcAwareness.Enabled && NpcActions.AnyActor() is { } actor)
        {
            NpcAwareness.WarmVisit(actor);
            _visitWarmed = true;
        }
        NpcActions.WarmBarrier(at);
        NpcActions.WarmFlight();
        NpcActions.WarmPrayer(at);
        NpcActions.WarmCoverWorld(at);
        NpcVillages.WarmRings();
        NpcBuild.Warm(new System.Numerics.Vector3(at.x, at.y, at.z));
        NpcTrees.Warm(at);
    }

    private static void OnScene(SceneEvent scene)
    {
        if (scene.Phase != "Loaded" || scene.SceneKind is not (SceneKind.Title or SceneKind.Loading)) return;
        _worldWarmed = false;
        Reset();
        NpcGatherings.Reset();
        NpcActions.Reset();
        NpcVillages.Reset();
        StructureEvents.Reset();
        NpcBuild.Reset();
        NpcClimbPlaces.Reset();
        WorldTrees.Reset();
        NpcTrees.Reset();
        NpcFights.Reset();
        NpcFire.Reset();
        NpcBodies.Reset();
        if (scene.SceneKind != SceneKind.Loading) return;
        if (NpcAwareness.Enabled) NpcAwareness.Warm();
        NpcActions.Warm();
    }

    private static void Reset()
    {
        _running = false;
        _failures = 0;
        _manager = IntPtr.Zero;
        Forget();
        PlayerConcealment.Reset();
    }

    private static void Forget()
    {
        _open = false;
        Actors.Clear();
        NpcDirectory.Reset();
        NpcAwareness.Reset();
        AiPlayers.Reset();
    }
}
