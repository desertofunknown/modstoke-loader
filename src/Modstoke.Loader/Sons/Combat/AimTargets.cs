// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using Construction.Utils;
using Modstoke.Loader;
using Modstoke.Sons.Npc;
using global::Sons.Ai.Vail;
using global::Sons.Weapon;
using TheForest.Utils;
using UnityEngine;

namespace Modstoke.Sons.Combat;

/// <summary>A living NPC near the centre of the local player's view.</summary>
/// <param name="Id">The NPC's world id (<see cref="NpcInfo.Id"/>), 0 where the game gave it none.</param>
/// <param name="Point">Where on it an aim settles: its upper torso, or a metre above its feet where no node says so.</param>
/// <param name="Degrees">How far the point is from the view's centre.</param>
/// <param name="Reach">The angle the point counts as near, from the bubble's size at its distance.</param>
public readonly record struct AimTarget(int Id, int TypeId, NpcKind Kind, Vector3 Point, float Distance, float Degrees, float Reach);

/// <summary>
/// NPCs near the local player's view, for aim assistance against the world only: cannibals, mutants and animals that
/// are alive and in sight. Players, companions and NPCs the game classes as neither are never found.
/// </summary>
/// <remarks>
/// Game thread. Reads the game's active actors (single player and the host; a joined client may hold none of them) and
/// one ray of sight per frame it is asked; the answer is kept for the frame, so several readers cost one search.
/// </remarks>
public static class AimTargets
{
    // A point closer than this is inside the player's own reach and needs no help.
    private const float Nearest = 1f;
    private const float LeastDegrees = 1.5f, MostDegrees = 8f;
    private const int NodeCacheLimit = 512;

    // Each actor object's aim node, null where it has none; actors are pooled per type, so an object keeps its nodes.
    private static readonly Dictionary<IntPtr, Transform> Nodes = new();
    private static int _sightMask, _frame = -1;
    private static float _bubble, _range;
    private static bool _found;
    private static AimTarget _target;

    /// <summary>
    /// The NPC whose aim point is nearest the view's centre, measured against <paramref name="bubble"/> metres about the
    /// point at its distance (1.5 to 8 degrees), within <paramref name="range"/> metres and with nothing solid between.
    /// </summary>
    public static bool TryFind(float bubble, float range, out AimTarget target)
    {
        var frame = Time.frameCount;
        if (frame != _frame || bubble != _bubble || range != _range)
        {
            _frame = frame;
            _bubble = bubble;
            _range = range;
            _found = Search(bubble, range, out _target);
        }
        target = _target;
        return _found;
    }

    private static bool Search(float bubble, float range, out AimTarget found)
    {
        found = default;
        if (GameBuild.IsDedicatedServer || !(bubble > 0) || !(range > Nearest)) return false;
        var camera = LocalPlayer.MainCam;
        if (camera is null || camera.WasCollected || !camera) return false;
        var manager = VailActorManager._instance;
        var actors = manager is null || manager.WasCollected || !manager ? null : manager._activeActors;
        if (actors is null || actors.WasCollected) return false;
        var view = camera.transform;
        var eye = view.position;
        var forward = view.forward;
        AimTarget first = default, second = default;
        float firstScore = float.MaxValue, secondScore = float.MaxValue;
        for (var i = 0; i < actors.Count; i++)
        {
            var actor = actors[i];
            if (actor is null || actor.WasCollected || !actor || !actor.isActiveAndEnabled || actor.IsDead()) continue;
            var kind = NpcDirectory.KindOf(actor.TypeId);
            if (kind is not (NpcKind.Cannibal or NpcKind.Creepy or NpcKind.Animal)) continue;
            var point = AimPoint(actor);
            var to = point - eye;
            var distance = to.magnitude;
            if (distance < Nearest || distance > range) continue;
            var along = (to.x * forward.x + to.y * forward.y + to.z * forward.z) / distance;
            if (along <= 0) continue;
            var degrees = MathF.Acos(Math.Min(1f, along)) * (180 / MathF.PI);
            var reach = Math.Clamp(MathF.Atan(bubble / distance) * (180 / MathF.PI), LeastDegrees, MostDegrees);
            if (degrees > reach) continue;
            var score = degrees / reach;
            var candidate = new AimTarget(actor._worldSimUniqueId, (int)actor.TypeId, kind, point, distance, degrees, reach);
            if (score < firstScore)
            {
                (second, secondScore) = (first, firstScore);
                (first, firstScore) = (candidate, score);
            }
            else if (score < secondScore) (second, secondScore) = (candidate, score);
        }
        if (firstScore < float.MaxValue && InSight(eye, first)) found = first;
        else if (secondScore < float.MaxValue && InSight(eye, second)) found = second;
        else return false;
        return true;
    }

    private static bool InSight(Vector3 eye, AimTarget target)
    {
        var to = target.Point - eye;
        // Short of the point, so the target's own body never counts against it.
        return !Physics.Raycast(eye, to / target.Distance, Math.Max(0, target.Distance - .5f), SightMask, QueryTriggerInteraction.Ignore);
    }

    // The solid world: terrain, scenery, trees and built structures. The gun's pull-back at walls reads the same.
    internal static int SightMask => _sightMask != 0 ? _sightMask
        : _sightMask = Layers.TerrainMask | Layers.ObjectsAndSceneryMask | 1 << Layers.TreeWS | VailActor.StructureLayerMask.value;

    private static Vector3 AimPoint(VailActor actor)
    {
        var node = AimNode(actor);
        return node is not null ? node.position : actor.transform.position + Vector3.up;
    }

    private static Transform AimNode(VailActor actor)
    {
        var key = actor.Pointer;
        if (Nodes.TryGetValue(key, out var node) && (node is null || !node.WasCollected && node)) return node;
        node = null;
        Transform lower = null, named = null;
        foreach (var each in actor.GetComponentsInChildren<DamageNode>(true))
        {
            if (each is null || each.WasCollected || !each || each._isArmour) continue;
            var zone = DamageZones.OfLocal(each, out _, out _);
            if (zone == DamageZone.UpperTorso)
            {
                node = each.transform;
                break;
            }
            if (zone == DamageZone.LowerTorso) lower ??= each.transform;
            var name = each._name ?? "";
            if (named is null && (name.IndexOf("spine", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("chest", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("torso", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("body", StringComparison.OrdinalIgnoreCase) >= 0))
                named = each.transform;
        }
        node ??= lower ?? named;
        if (Nodes.Count >= NodeCacheLimit) Nodes.Clear();
        Nodes[key] = node;
        return node;
    }
}
