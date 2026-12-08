// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using global::Sons.Ai.Vail;
using UnityEngine;

namespace Modstoke.Sons.Npc;

/// <summary>The game's AI groups by name, per actor type, and the copies of them that look further for their target.</summary>
/// <remarks>
/// A group is found only among those the actor's own controllers list, so an NPC is never given a behaviour its rig has
/// no animations for. The lists are read once per controller and dropped with the world. A list is some hundred names,
/// each a string fetched from the game, about two milliseconds in all: it is read a slice a frame from when the first
/// actor of that controller is followed, so the first action asked of one seldom has to finish it. The rig's animator
/// parameters (129 on the male) are read the same way after its groups.
/// </remarks>
internal static class NpcBehaviours
{
    private const string DistanceQuery = "Distance";
    private const double SliceMs = 0.15;
    private static readonly long SliceTicks = (long)(SliceMs * System.Diagnostics.Stopwatch.Frequency / 1000);
    private static readonly Dictionary<IntPtr, Dictionary<string, Group>> ByController = new();
    private static readonly Dictionary<IntPtr, Reading> Unread = new();
    private static readonly Dictionary<IntPtr, HashSet<string>> ByAnimator = new();
    private static readonly Dictionary<IntPtr, ParameterReading> UnreadParameters = new();
    private static readonly List<IntPtr> Finished = new();

    // A controller's lists part read: which controller (its own, then its overrides), state set and group comes next.
    private sealed class Reading
    {
        internal readonly List<VailControllerBase> Controllers = new();
        internal readonly Dictionary<string, Group> Groups = new(StringComparer.Ordinal);
        internal int Controller, Set, Group;
    }

    // An animator controller's parameters part read, one a call: the whole array at once was some milliseconds.
    private sealed class ParameterReading
    {
        internal Animator Animator;
        internal readonly HashSet<string> Names = new(StringComparer.Ordinal);
        internal int Next, Count = -1;
        internal bool Gone;
    }
    private static readonly Dictionary<(IntPtr Group, int Metres), Group> Reaching = new();
    // Every group any controller read so far lists, by name: what a rig without one may borrow.
    private static readonly Dictionary<string, Group> Index = new(StringComparer.Ordinal);
    private static IntPtr _simulation;

    internal static int Copies => Reaching.Count;

    /// <summary>A group some rig read so far lists, for one whose own list lacks it.</summary>
    internal static bool TryIndex(string name, out Group group)
    {
        CheckWorld();
        return Index.TryGetValue(name, out group) && group is not null && !group.WasCollected && group;
    }

    internal static bool TryFind(VailActor actor, string name, out Group group)
    {
        group = null;
        var groups = GroupsOf(actor);
        return groups != null && groups.TryGetValue(name, out group) && group is not null && !group.WasCollected && group;
    }

    /// <summary>Every group an actor's rig lists, by name.</summary>
    internal static List<string> Names(VailActor actor)
    {
        var groups = GroupsOf(actor);
        return groups == null ? new List<string>() : new List<string>(groups.Keys);
    }

    // An actor's groups by name, from its controller's lists; read in full now if the slices have not got there yet.
    private static Dictionary<string, Group> GroupsOf(VailActor actor)
    {
        var controller = actor._controller;
        if (controller is null || controller.WasCollected || !controller) return null;
        CheckWorld();
        if (ByController.TryGetValue(controller.Pointer, out var groups)) return groups;
        var reading = Begin(actor, controller);
        Read(reading, long.MaxValue);
        Unread.Remove(controller.Pointer);
        return ByController[controller.Pointer] = reading.Groups;
    }

    /// <summary>The animator parameters an actor's rig has, by name; read in full now if the slices have not got there
    /// yet. Null without an animator that has any.</summary>
    internal static HashSet<string> Parameters(VailActor actor)
    {
        if (!AnimatorOf(actor, out var animator, out var key)) return null;
        CheckWorld();
        if (ByAnimator.TryGetValue(key, out var names)) return names;
        if (!UnreadParameters.Remove(key, out var reading)) reading = new ParameterReading { Animator = animator };
        ReadParameters(reading, long.MaxValue);
        return reading.Gone ? null : ByAnimator[key] = reading.Names;
    }

    /// <summary>An actor is followed from now on: its controller's groups and its animator's parameters are queued to be read.</summary>
    internal static void Note(VailActor actor)
    {
        var controller = actor._controller;
        if (controller is null || controller.WasCollected || !controller) return;
        CheckWorld();
        if (!ByController.ContainsKey(controller.Pointer)) Begin(actor, controller);
        if (AnimatorOf(actor, out var animator, out var key) && !ByAnimator.ContainsKey(key) && !UnreadParameters.ContainsKey(key))
            UnreadParameters[key] = new ParameterReading { Animator = animator };
    }

    /// <summary>Reads on for a slice of a frame. Called every frame by the NPC runtime while anything is unread.</summary>
    internal static void Step()
    {
        if (Unread.Count == 0 && UnreadParameters.Count == 0) return;
        using var capture = Modstoke.Loader.Timings.MeasureCapture("Npc.Actions.Groups");
        var until = System.Diagnostics.Stopwatch.GetTimestamp() + SliceTicks;
        Finished.Clear();
        var done = true;
        foreach (var (pointer, reading) in Unread)
        {
            if (!(done = Read(reading, until))) break;
            ByController[pointer] = reading.Groups;
            Finished.Add(pointer);
        }
        foreach (var pointer in Finished) Unread.Remove(pointer);
        if (!done) return;
        Finished.Clear();
        foreach (var (pointer, reading) in UnreadParameters)
        {
            if (!ReadParameters(reading, until)) break;
            if (!reading.Gone) ByAnimator[pointer] = reading.Names;
            Finished.Add(pointer);
        }
        foreach (var pointer in Finished) UnreadParameters.Remove(pointer);
    }

    private static Reading Begin(VailActor actor, VailControllerBase controller)
    {
        if (Unread.TryGetValue(controller.Pointer, out var reading)) return reading;
        Unread[controller.Pointer] = reading = new Reading();
        reading.Controllers.Add(controller);
        var overrides = actor._overrideControllers;
        if (overrides is not null && !overrides.WasCollected)
            for (var i = 0; i < overrides.Count; i++) reading.Controllers.Add(overrides[i]);
        return reading;
    }

    /// <summary>
    /// A copy of the group whose thoughts find their target within plain metres instead of the actor's "near" distance.
    /// Everything else (target kind, sight check, conditions, action) is the game's own. Never listed in a controller:
    /// it runs only when <see cref="NpcActions"/> starts it for one actor.
    /// </summary>
    internal static Group Reach(Group group, float metres)
    {
        CheckWorld();
        var key = (group.Pointer, Mathf.RoundToInt(metres));
        if (Reaching.TryGetValue(key, out var copy) && copy is not null && !copy.WasCollected && copy) return copy;
        copy = UnityEngine.Object.Instantiate(group);
        copy.name = group.name + " (reach " + key.Item2 + ")";
        // Kept across the asset sweeps scene loads run: nothing in a scene refers to it.
        copy.hideFlags = HideFlags.HideAndDontSave;
        var thoughts = copy._thoughts;
        for (var i = 0; i < thoughts.Count; i++)
        {
            var thought = thoughts[i];
            thought._stimuliQueryType = DistanceQuery;
            thought._maxDistance = key.Item2;
            // Built again from the two fields above the first time the thought is tried.
            thought._stimuliQuery = null;
        }
        Reaching[key] = copy;
        return copy;
    }

    internal static void Reset()
    {
        foreach (var copy in Reaching.Values)
            if (copy is not null && !copy.WasCollected && copy) UnityEngine.Object.Destroy(copy);
        Reaching.Clear();
        Index.Clear();
        ByController.Clear();
        Unread.Clear();
        ByAnimator.Clear();
        UnreadParameters.Clear();
        _simulation = IntPtr.Zero;
    }

    private static void CheckWorld()
    {
        var sim = VailWorldSimulation._instance;
        var pointer = sim is null || sim.WasCollected || !sim ? IntPtr.Zero : sim.Pointer;
        if (pointer == _simulation) return;
        Reset();
        _simulation = pointer;
    }

    // An animator's parameters go by its controller; an override controller's are its base's, read again under its own key.
    private static bool AnimatorOf(VailActor actor, out Animator animator, out IntPtr key)
    {
        key = IntPtr.Zero;
        animator = actor._animator;
        if (animator is null || animator.WasCollected || !animator) return false;
        var controller = animator.runtimeAnimatorController;
        if (controller is null || controller.WasCollected || !controller) return false;
        key = controller.Pointer;
        return true;
    }

    // Reads on until the clock says stop; true when nothing is left. An animator gone, or not set up yet (no parameters
    // at all), leaves nothing to keep, and is read again when next asked.
    private static bool ReadParameters(ParameterReading reading, long until)
    {
        var animator = reading.Animator;
        if (animator is null || animator.WasCollected || !animator)
        {
            reading.Gone = true;
            return true;
        }
        if (reading.Count < 0) reading.Count = animator.parameterCount;
        reading.Gone = reading.Count == 0;
        for (; reading.Next < reading.Count; reading.Next++)
        {
            if (System.Diagnostics.Stopwatch.GetTimestamp() >= until) return false;
            if (animator.GetParameter(reading.Next) is { WasCollected: false } parameter) reading.Names.Add(parameter.name);
        }
        return true;
    }

    // Reads on from where the reading stands until the clock says stop; true when nothing is left.
    private static bool Read(Reading reading, long until)
    {
        for (; reading.Controller < reading.Controllers.Count; reading.Controller++, reading.Set = 0)
        {
            var controller = reading.Controllers[reading.Controller];
            if (controller is null || controller.WasCollected || !controller) continue;
            var sets = controller._stateSets;
            if (sets is null || sets.WasCollected) continue;
            for (; reading.Set < sets.Count; reading.Set++, reading.Group = 0)
            {
                var list = sets[reading.Set]?._groupsList;
                if (list is null || list.WasCollected) continue;
                for (; reading.Group < list.Count; reading.Group++)
                {
                    if (System.Diagnostics.Stopwatch.GetTimestamp() >= until) return false;
                    var group = list[reading.Group]?._group;
                    if (group is null || group.WasCollected || !group) continue;
                    var name = group.name;
                    reading.Groups.TryAdd(name, group);
                    Index.TryAdd(name, group);
                }
            }
        }
        return true;
    }
}
