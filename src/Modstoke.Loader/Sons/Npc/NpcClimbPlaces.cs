// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using Il2CppInterop.Runtime;
using Modstoke.Loader;
using Modstoke.Sons.Gameplay;
using global::Sons.Ai.Vail;
using global::Sons.Ai.Vail.StimuliTypes;
using UnityEngine;
using Vector3 = System.Numerics.Vector3;

namespace Modstoke.Sons.Npc;

/// <param name="Right">Along the edge; the climber goes over it at right angles.</param>
/// <param name="Until">Real time it is taken back (infinity: when the world closes).</param>
public readonly record struct ClimbPlace(int Id, Vector3 Centre, Vector3 Right, float Width, float Length, float Until);

/// <summary>Places where the game's own climbers go over, added at run time: a rock ledge, the edge of a platform.</summary>
/// <remarks>
/// Each is the game's own climb place (a <c>WallStimuli</c>, as a player's wall carries one), set up the way the game
/// sets up a wall's, so regular males and the named ones climb it with their own clips once it lies toward where they
/// are going. The game only checks that the top and sides are clear, not that anything stands there: put one only on a
/// real face no higher than a vault (about 2.2 m). Session only, never saved, at most 32; swept when they run out and
/// when the world closes.
/// </remarks>
public static class NpcClimbPlaces
{
    /// <summary>How many can stand at once.</summary>
    public const int Maximum = 32;
    private static readonly List<(ClimbPlace Place, GameObject Object)> Places = new();
    private static int _ids;
    private static bool _off;

    /// <summary>Puts a climb place at the top of a face, its edge along <paramref name="right"/>.</summary>
    /// <param name="width">Along the edge, 0.3 to 4 m.</param>
    /// <param name="length">Across it, 0.5 to 4 m.</param>
    /// <param name="seconds">How long it stays; 0 until the world closes.</param>
    public static NpcActionResult Add(Vector3 centre, Vector3 right, out int id, float width = 0.6f, float length = 1f, float seconds = 0)
    {
        id = 0;
        if (!GameplayAuthority.IsAuthority) return new(NpcActionStatus.NotAuthority, 0, "only the host or server places climb spots");
        if (!GameRuntime.IsWorldLoaded) return new(NpcActionStatus.NoWorld, 0, null);
        if (_off) return new(NpcActionStatus.Failed, 0, "climb places are off for this session");
        if (Places.Count >= Maximum) return new(NpcActionStatus.Refused, 0, "already " + Maximum + " climb places");
        var flat = new UnityEngine.Vector3(right.X, 0, right.Z);
        if (flat.sqrMagnitude < 0.01f) return new(NpcActionStatus.NoTarget, 0, "the edge needs a direction along the ground");
        GameObject made = null;
        try
        {
            using var capture = Timings.MeasureCapture("Npc.Climb");
            var at = new UnityEngine.Vector3(centre.X, centre.Y, centre.Z);
            width = Math.Clamp(width, 0.3f, 4f);
            length = Math.Clamp(length, 0.5f, 4f);
            made = new GameObject("Modstoke climb place " + (_ids + 1));
            made.transform.position = at;
            var stimulus = made.AddComponent(Il2CppType.Of<WallStimuli>()).Cast<WallStimuli>();
            stimulus.Initialize(flat.normalized, width, length, at);
            var actor = Nearest(at);
            if (actor != null) stimulus.Validate(actor);
            id = ++_ids;
            var until = seconds > 0 ? Time.unscaledTime + seconds : float.PositiveInfinity;
            Places.Add((new ClimbPlace(id, centre, new Vector3(flat.x, 0, flat.z), width, length, until), made));
            return new(NpcActionStatus.Done, 1, "climb place " + id + (actor == null ? " (no actor near to check it with)" : ""));
        }
        catch (Exception error)
        {
            _off = true;
            if (made is not null && !made.WasCollected && made) UnityEngine.Object.Destroy(made);
            RuntimeEntryPoint.LogSource?.LogWarning("Climb places are off for this session: " + error);
            return new(NpcActionStatus.Failed, 0, error.GetType().Name + ": " + error.Message);
        }
    }

    /// <summary>Takes one away; false when no climb place has that id.</summary>
    public static bool Remove(int id)
    {
        for (var i = 0; i < Places.Count; i++)
        {
            if (Places[i].Place.Id != id) continue;
            Drop(Places[i].Object);
            Places.RemoveAt(i);
            return true;
        }
        return false;
    }

    /// <summary>The climb places standing now, as they were set up.</summary>
    public static int Copy(Span<ClimbPlace> into)
    {
        var written = 0;
        foreach (var (place, _) in Places)
        {
            if (written == into.Length) break;
            into[written++] = place;
        }
        return written;
    }

    internal static void Sweep(float now)
    {
        for (var i = Places.Count - 1; i >= 0; i--)
        {
            if (now < Places[i].Place.Until && Places[i].Object is { WasCollected: false } live && live) continue;
            Drop(Places[i].Object);
            Places.RemoveAt(i);
        }
    }

    internal static void Reset()
    {
        foreach (var (_, made) in Places) Drop(made);
        Places.Clear();
    }

    private static VailActor Nearest(UnityEngine.Vector3 at)
    {
        var manager = VailActorManager._instance;
        var actors = manager is null || manager.WasCollected || !manager ? null : manager._activeActors;
        if (actors is null || actors.WasCollected) return null;
        VailActor best = null;
        var metres = float.MaxValue;
        for (var i = 0; i < actors.Count; i++)
        {
            var actor = actors[i];
            if (actor is null || actor.WasCollected || !actor || !actor.isActiveAndEnabled) continue;
            var distance = (actor.transform.position - at).sqrMagnitude;
            if (distance >= metres) continue;
            metres = distance;
            best = actor;
        }
        return best;
    }

    private static void Drop(GameObject made)
    {
        if (made is not null && !made.WasCollected && made) UnityEngine.Object.Destroy(made);
    }
}
