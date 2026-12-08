// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using Il2CppInterop.Runtime;
using Modstoke.Loader;
using Modstoke.Sons.Gameplay;
using global::Sons.Ai;
using global::Sons.Ai.Vail;
using global::Sons.Ai.Vail.StimuliTypes;
using UnityEngine;

namespace Modstoke.Sons.Npc;

// Actions aimed at something the game's own choice would not pick: another NPC to throw at, a light the AI sees, a
// prayer spot placed for a family, the body of one of their own to mourn.
public static partial class NpcActions
{
    /// <summary>How far an NPC's light reaches by default: a Puffy's near distance, inside which it runs from light.</summary>
    public const float LightMetres = 15f;
    private const float PrayerSearchMetres = 3000f, LightSweepSeconds = 0.5f;
    private const int PrayerPlaces = 6;
    private static readonly Dictionary<int, (VailActor Actor, GameObject Light)> Lights = new();
    private static readonly Dictionary<int, (PrayLocation Spot, float Until)> Prayers = new();
    private static readonly List<int> Dark = new();
    private static float _nextLightSweep;
    // The game's prayer spot the placed ones are copied from, found once a world: the search is a few milliseconds.
    private static PrayLocation _prayerTemplate;

    /// <summary>Makes a thrower throw what it carries at another NPC, such as a mutant attacking its family.</summary>
    /// <param name="reach">Metres, up to <see cref="MaximumReach"/>; 0 keeps the game's own range (the NPC's near distance).</param>
    /// <param name="load">What this one throw carries instead of the thrower's own spear or rock; given back afterwards.</param>
    /// <remarks>The thrower's own throw, run with that NPC as its target through the call the game's choice ends in. The
    /// thrower must be in a fight (the game drops a throw outside one), and the target a full actor near a player whose
    /// stimulus is on: a tied captive's is off, and NoTarget says so.</remarks>
    public static NpcActionResult ThrowAt(int npcId, int targetNpcId, float reach = 0, NpcAim? aim = null, NpcLoad? load = null)
    {
        const string action = "throw at";
        var scope = NpcScope.Npc(npcId);
        if (!Ready(scope, out var early)) return Note(action, scope, early);
        try
        {
            using var measure = AiTelemetry.Measure(AiScope.Actions);
            using var capture = Timings.MeasureCapture("Npc.Actions");
            var actor = NpcDirectory.FindActor(npcId);
            if (actor == null) return Note(action, scope, Result(NpcActionStatus.NotActive, "no full actor has that id now"));
            if (actor.IsDead() || actor.IsDying()) return Note(action, scope, Result(NpcActionStatus.Dead, null));
            var target = NpcDirectory.FindActor(targetNpcId);
            if (target == null || target.Pointer == actor.Pointer) return Note(action, scope, Result(NpcActionStatus.NoTarget, "no other full actor is npc " + targetNpcId));
            if (target.IsDead()) return Note(action, scope, Result(NpcActionStatus.NoTarget, "npc " + targetNpcId + " is dead"));
            if (!actor._isCombatAware) return Note(action, scope, Result(NpcActionStatus.Refused, "it is not in a fight; the game drops a throw outside one"));
            var stimulus = target._actorStimuli;
            if (stimulus is null || stimulus.WasCollected || !stimulus) return Note(action, scope, Result(NpcActionStatus.NoTarget, "npc " + targetNpcId + " has no stimulus to aim at"));
            // Capture switches the actor's own stimulus off, and the game lets go of a target whose stimulus is off before
            // the spear leaves the hand.
            if (!stimulus.isActiveAndEnabled)
                return Note(action, scope, Result(NpcActionStatus.NoTarget, "npc " + targetNpcId + "'s stimulus is off, as a captive's is; the game would drop the throw"));
            reach = reach <= 0 ? actor.GetNearDistance() : Math.Min(reach, MaximumReach);
            var distance = Vector3.Distance(actor.transform.position, target.transform.position);
            if (distance > reach) return Note(action, scope, Result(NpcActionStatus.OutOfReach, F(distance) + " m is beyond " + F(reach) + " m"));
            string name;
            int item;
            if (Spears(actor) > 0) (name, item) = ("ThrowSpear", SpearItem);
            else if (NpcBehaviours.TryFind(actor, "ThrowRock", out _)) (name, item) = ("ThrowRock", RockItem);
            else return Note(action, scope, Result(NpcActionStatus.NotArmed, CanCarrySpears(actor) ? "its spears are spent" : "it carries no spears and throws no rocks"));
            if (!NpcBehaviours.TryFind(actor, name, out var group)) return Note(action, scope, Result(NpcActionStatus.NoBehaviour, "its type has no group " + name));
            if (!Spend()) return Note(action, scope, Result(NpcActionStatus.Budget, null));
            if (!Aim(actor, group, stimulus)) return Note(action, scope, Result(NpcActionStatus.NoBehaviour, name + " has no thoughts"));
            return Note(action, scope, Loose(actor, item, aim, load, new NpcActionResult(NpcActionStatus.Done, 1, name + " at npc " + targetNpcId + ", "
                + F(distance) + " m"), distance, targetNpcId, default));
        }
        catch (Exception error) { return Note(action, scope, Fault(error)); }
    }

    /// <summary>Has an NPC mourn a dead member of its family where the body lies: a woman kneels and wails over him, a man
    /// crouches to look at him.</summary>
    /// <remarks>
    /// The rig's own mourning, run at that body through the call the game's choice ends in: <c>MournLovedOne</c> for women
    /// (a 28.5 s loop), <c>WorldMournBody</c> for men (9 s), <c>CombatMournBody</c> for men in a fight. Heavies, the fat
    /// and the muddy women have none (NoBehaviour); the bodies of heavies and the faceless carry nothing the game mourns at
    /// (NoTarget), and neither does a body that is burning. The game's own wish to mourn plays no part: it only needs the
    /// body and the rig.
    /// </remarks>
    public static NpcActionResult Mourn(int npcId, int bodyNpcId)
    {
        const string action = "mourn";
        var scope = NpcScope.Npc(npcId);
        if (!Ready(scope, out var early)) return Note(action, scope, early);
        try
        {
            using var measure = AiTelemetry.Measure(AiScope.Actions);
            using var capture = Timings.MeasureCapture("Npc.Actions");
            var actor = NpcDirectory.FindActor(npcId);
            if (actor == null) return Note(action, scope, Result(NpcActionStatus.NotActive, "no full actor has that id now"));
            if (actor.IsDead() || actor.IsDying()) return Note(action, scope, Result(NpcActionStatus.Dead, null));
            var body = NpcBodies.Find(bodyNpcId);
            if (body == null) return Note(action, scope, Result(NpcActionStatus.NoTarget, "no body of npc " + bodyNpcId + " lies near a player"));
            var dead = body._deadObject;
            var stimulus = dead is null || dead.WasCollected || !dead ? null : dead.GetComponentInChildren<DeadBodyCannibalStimuli>();
            if (stimulus is null || stimulus.WasCollected || !stimulus || body.IsBodyBurning())
                return Note(action, scope, Result(NpcActionStatus.NoTarget, "npc " + bodyNpcId + "'s body has nothing the game mourns at"));
            // The game's own readiness: a second after death, until it burns. Its full check also wants a free place by the
            // body, but the mourning finds its own place there, as the game's mourners do around a body already mourned.
            var alive = stimulus.TimeAlive();
            if (!stimulus._isValid || alive < 1f)
                return Note(action, scope, Result(NpcActionStatus.NoTarget, "npc " + bodyNpcId + "'s body is not ready to be mourned ("
                    + (stimulus._isValid ? F(alive) + " s dead" : "the game has set it aside") + ")"));
            var name = RigOf(actor.TypeId) == NpcRig.Female ? "MournLovedOne" : actor._isCombatAware ? "CombatMournBody" : "WorldMournBody";
            if (!NpcBehaviours.TryFind(actor, name, out var group)) return Note(action, scope, Result(NpcActionStatus.NoBehaviour, "its rig does not mourn"));
            if (!Spend()) return Note(action, scope, Result(NpcActionStatus.Budget, null));
            if (!Aim(actor, group, stimulus)) return Note(action, scope, Result(NpcActionStatus.NoBehaviour, name + " has no thoughts"));
            return Note(action, scope, new NpcActionResult(NpcActionStatus.Done, 1, name + " at npc " + bodyNpcId + ", "
                + F(Vector3.Distance(actor.transform.position, body.transform.position)) + " m"));
        }
        catch (Exception error) { return Note(action, scope, Fault(error)); }
    }

    /// <summary>Makes an NPC or a family give off light the AI sees, as a player's torch does, or takes it away.</summary>
    /// <remarks>
    /// A torch in an NPC's hand lights the scene but gives the AI nothing to see; the mutants that run from light (the
    /// Puffies) only ever see a player's. This gives the NPC the game's own light stimulus, reaching that far around it,
    /// so the game's own reactions to light answer it. The light goes with the NPC: it is taken back when the NPC leaves
    /// the world or dies, and nothing of it is saved or sent to clients.
    /// </remarks>
    public static NpcActionResult AddLight(NpcScope scope, bool on = true, float metres = LightMetres)
        => Each(on ? "light" : "nolight", scope, actor =>
        {
            var id = actor._worldSimUniqueId;
            if (!on)
            {
                if (!Lights.Remove(id, out var lit)) return Result(NpcActionStatus.NoTarget, "it gives no light");
                Remove(lit.Light);
                return Result(NpcActionStatus.Done, "light taken away");
            }
            metres = Math.Clamp(metres, 2f, MaximumReach);
            if (!Lights.TryGetValue(id, out var light) || light.Actor.Pointer != actor.Pointer || light.Light is null || light.Light.WasCollected || !light.Light)
            {
                if (light.Light is not null) Remove(light.Light);
                var holder = new GameObject("Modstoke light");
                holder.transform.SetParent(actor.transform, false);
                holder.transform.localPosition = new Vector3(0, 1.4f, 0);
                holder.AddComponent<LightStimuli>();
                Lights[id] = light = (actor, holder);
            }
            var stimulus = light.Light.GetComponent<LightStimuli>();
            if (stimulus is null || stimulus.WasCollected || !stimulus) return Result(NpcActionStatus.Failed, "the light stimulus could not be added");
            stimulus._isCone = false;
            stimulus._distance = metres;
            stimulus._visibleRangeMultiplier = 1f;
            stimulus.SetIllumination(1f);
            stimulus.SetValid(true);
            return new NpcActionResult(NpcActionStatus.Done, 1, "light to " + F(metres) + " m");
        }, false);

    /// <summary>Whether an NPC gives off light the AI sees (<see cref="AddLight"/>).</summary>
    public static bool HasLight(int npcId) => Lights.ContainsKey(npcId);

    /// <summary>Puts a prayer spot for a family at a place, for a while: its members pray there as at their village's own.</summary>
    /// <param name="minutes">Real minutes it stays. A family has one placed spot: placing another moves it.</param>
    /// <param name="ringMetres">Above 0, the praying stand on a ring of places that far around the spot, facing it, as a
    /// family stands around a body; otherwise on the spot's own places.</param>
    /// <remarks>
    /// A copy of a prayer spot of the game's own, found once a world, snapped to ground the family can walk on and given
    /// to that family. A spot that sits on its own object is copied whole, its point generator with it; one on a carved
    /// effigy (the only kind found so far) gives a bare spot with no model. The game's prayer (<c>WorldPray</c>) looks
    /// for spots as far as an NPC sees, so a family may still go to its own; <see cref="Pray"/> sends members to the
    /// placed one.
    /// </remarks>
    public static NpcActionResult PlacePrayer(int familyId, System.Numerics.Vector3 place, float minutes = 10, float ringMetres = 0)
    {
        const string action = "pray place";
        var scope = NpcScope.Family(familyId);
        if (!Ready(scope, out var early)) return Note(action, scope, early);
        try
        {
            using var capture = Timings.MeasureCapture("Npc.Actions");
            var at = new Vector3(place.X, place.Y, place.Z);
            if (Collect(scope) > 0)
            {
                var ground = AiUtilities.GetClosestNavMeshPoint(at, Members[0].GetNavGraphMask(), SnapMetres, out var walkable);
                if (!walkable) return Note(action, scope, Result(NpcActionStatus.NoTarget, "no ground the family can walk on within " + F(SnapMetres) + " m"));
                at = ground;
            }
            var template = PrayerTemplate(at);
            if (template == null) return Note(action, scope, Result(NpcActionStatus.NoBehaviour, "the world has no prayer spot to copy"));
            if (Prayers.Remove(familyId, out var old) && old.Spot is { WasCollected: false } gone && gone) Remove(gone.gameObject);
            // A spot that sits on its own object is copied whole, its point generator with it; one on a carved prayer
            // effigy is given a bare object of its own, so no model appears that only the host would see.
            var bare = template.GetComponentInChildren<Renderer>(true) is { WasCollected: false } shown && shown;
            GameObject copy;
            PrayLocation spot;
            if (!bare)
            {
                copy = UnityEngine.Object.Instantiate(template.gameObject, at, template.transform.rotation);
                spot = copy.GetComponent<PrayLocation>();
            }
            else
            {
                copy = new GameObject();
                copy.transform.SetPositionAndRotation(at, template.transform.rotation);
                spot = copy.AddComponent<PrayLocation>();
                if (spot is { WasCollected: false } && spot) CopySpot(template, spot);
            }
            copy.name = "Modstoke prayer spot " + familyId;
            if (spot is null || spot.WasCollected || !spot)
            {
                Remove(copy);
                return Note(action, scope, Result(NpcActionStatus.Failed, "the copy has no prayer spot"));
            }
            spot.SetFamilyId(familyId);
            spot.SetValid(true);
            if (ringMetres > 0) Ring(spot, at, Math.Clamp(ringMetres, 1f, 8f));
            var seconds = Math.Clamp(minutes, 0.5f, 60f) * 60f;
            Keep(copy, seconds);
            Prayers[familyId] = (spot, Time.unscaledTime + seconds);
            return Note(action, scope, new NpcActionResult(NpcActionStatus.Done, 1, (bare ? "a bare spot like " : "copied ") + template.gameObject.name
                + " (" + copy.transform.childCount + " part(s), uses " + spot._uses + ") at (" + F(at.x) + ", " + F(at.y) + ", " + F(at.z) + ")"));
        }
        catch (Exception error) { return Note(action, scope, Fault(error)); }
        finally { Members.Clear(); }
    }

    /// <summary>Takes a family's placed prayer spot away before its time; those praying at it stop.</summary>
    /// <remarks>A prayer at a placed spot lasts as long as the spot does, and an NPC at prayer does not even fall when it
    /// is killed until the prayer ends, so a spot is taken away as soon as it is not wanted.</remarks>
    public static bool RemovePrayer(int familyId)
    {
        if (!Prayers.Remove(familyId, out var placed)) return false;
        if (placed.Spot is { WasCollected: false } spot && spot) Remove(spot.gameObject);
        return true;
    }

    /// <summary>Sends an NPC or a family to pray at the spot placed for its family (<see cref="PlacePrayer"/>).</summary>
    /// <remarks>The game's own prayer, run with that spot as its target; a rig without it answers NoBehaviour.</remarks>
    public static NpcActionResult Pray(NpcScope scope)
        => Each("pray", scope, actor =>
        {
            if (!Prayers.TryGetValue(actor.FamilyId, out var placed) || Time.unscaledTime > placed.Until || placed.Spot is null
                || placed.Spot.WasCollected || !placed.Spot) return Result(NpcActionStatus.NoTarget, "no prayer spot is placed for family " + actor.FamilyId);
            if (!NpcBehaviours.TryFind(actor, "WorldPray", out var group)) return Result(NpcActionStatus.NoBehaviour, "its type does not pray");
            return Aim(actor, group, placed.Spot) ? new NpcActionResult(NpcActionStatus.Done, 1, group.name)
                : Result(NpcActionStatus.NoBehaviour, "WorldPray has no thoughts");
        });

    // Found while the world comes up, so the first placing in play does not pay for the search.
    internal static void WarmPrayer(Vector3 at)
    {
        try
        {
            using var capture = Timings.MeasureCapture("Npc.Actions.Warm");
            PrayerTemplate(at);
        }
        catch (Exception error) { GameplayRuntime.ReportHandler("npc prayer warm", error); }
    }

    private static PrayLocation PrayerTemplate(Vector3 near)
    {
        if (_prayerTemplate is { WasCollected: false } known && known) return known;
        var found = Stimuli.GetClosestStimuli(near, PrayerSearchMetres, Il2CppType.Of<PrayLocation>())?.TryCast<PrayLocation>();
        _prayerTemplate = found is { WasCollected: false } && found ? found : null;
        return _prayerTemplate;
    }

    // The places the praying stand at, round the spot and facing it, on ground the family walks on where there is some.
    private static void Ring(PrayLocation spot, Vector3 centre, float metres)
    {
        spot.ClearLocationArray(true);
        for (var i = 0; i < PrayerPlaces; i++)
        {
            var angle = i * (2f * Mathf.PI / PrayerPlaces);
            var point = centre + new Vector3(Mathf.Cos(angle), 0, Mathf.Sin(angle)) * metres;
            if (Members.Count > 0)
            {
                var ground = AiUtilities.GetClosestNavMeshPoint(point, Members[0].GetNavGraphMask(), 2f, out var walkable);
                if (walkable) point = ground;
            }
            var facing = centre - point;
            facing.y = 0;
            var location = new GameObject("Modstoke prayer place " + i).transform;
            location.SetParent(spot.transform, false);
            location.SetPositionAndRotation(point, facing.sqrMagnitude > 0.01f ? Quaternion.LookRotation(facing) : Quaternion.identity);
            spot.AddLocation(location);
        }
        spot._reserveClosestAvailableLocation = true;
    }

    // What the game's data sets on a prayer spot, for one made bare.
    private static void CopySpot(PrayLocation from, PrayLocation to)
    {
        to._uses = from._uses;
        to._cooldown = from._cooldown;
        to._consumeTime = from._consumeTime;
        to._foodTypeAnimParam = from._foodTypeAnimParam;
        to._visibleRangeMultiplier = from._visibleRangeMultiplier;
        to._overlapCheckRadius = from._overlapCheckRadius;
        to._reserveClosestAvailableLocation = from._reserveClosestAvailableLocation;
        to._reserveFlags = from._reserveFlags;
        to._validateNavGraph = from._validateNavGraph;
        to._navGraphIndex = from._navGraphIndex;
    }

    // Lights belong to pooled actors that other NPCs wear later.
    private static void SweepLights(float now)
    {
        if (Lights.Count == 0 || now < _nextLightSweep) return;
        _nextLightSweep = now + LightSweepSeconds;
        Dark.Clear();
        foreach (var (id, lit) in Lights)
        {
            var actor = lit.Actor;
            if (actor is null || actor.WasCollected || !actor || !actor.isActiveAndEnabled || actor._worldSimUniqueId != id || actor.IsDead()
                || lit.Light is null || lit.Light.WasCollected || !lit.Light) Dark.Add(id);
        }
        foreach (var id in Dark)
        {
            Remove(Lights[id].Light);
            Lights.Remove(id);
        }
    }

    private static void ResetTargets()
    {
        foreach (var lit in Lights.Values) Remove(lit.Light);
        Lights.Clear();
        Prayers.Clear();
        _prayerTemplate = null;
    }
}
