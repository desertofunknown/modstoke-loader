// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using global::Sons.Ai.Vail;
using UnityEngine;

namespace Modstoke.Sons.Npc;

// A family's own places at home: the village fire to sit and dance by, the ring to fight in, a friend to clap for.
public static partial class NpcActions
{
    private const float SeatMetres = 1f;

    /// <summary>Runs one of the game's groups for an NPC or a family with one thought of it named.</summary>
    /// <param name="thought">The thought's own message, as <c>ai.groups</c> writes it; the others of the group are not tried.</param>
    public static NpcActionResult Run(NpcScope scope, string group, string thought, bool force = false)
        => Each("run " + group, scope, actor => Start(actor, group, thought, force, 0));

    /// <summary>Runs one of the game's groups aimed at the camp fire of the NPC's own village.</summary>
    /// <param name="group">Such as <c>WorldSitByFire</c>, or <c>DanceInVillage</c> with the thought <c>Dance by Fire</c>.</param>
    /// <param name="thought">The thought's own message; the group's first one when null.</param>
    /// <remarks>
    /// The group's own action at that fire, through the call the game's own choice ends in, whatever fire is nearest and
    /// whatever its conditions say: a dance by the fire is the game's after dark only, and a fire it would sit by is one
    /// within 35 m. The fire need not be lit. A rig without the group answers NoBehaviour (heavies and muddies don't sit).
    /// </remarks>
    public static NpcActionResult AtFire(NpcScope scope, string group, string thought = null)
        => Each("fire " + group, scope, actor =>
        {
            var fire = NpcVillages.FireOf(actor.FamilyId);
            if (fire == null) return Result(NpcActionStatus.NoTarget, "family " + actor.FamilyId + " has no village fire");
            return AimAt(actor, group, thought, fire);
        });

    /// <summary>Keeps the seat of an NPC's village fire nearest a place for him, so the game's sit by that fire
    /// (<see cref="AtFire"/>) takes him there and not to a free seat of its own choosing.</summary>
    /// <param name="near">A seat's place (<see cref="NpcVillages.CopyFireSeats"/>), within a metre.</param>
    /// <remarks>
    /// The game's own hold on a seat, which its sit otherwise takes at random among the free ones. It lasts until his sit
    /// there ends, so it is asked again before each. Refused while someone else holds that seat; NoTarget when the fire has
    /// no seat that near.
    /// </remarks>
    public static NpcActionResult HoldSeat(int npcId, System.Numerics.Vector3 near)
        => Each("seat at the fire", NpcScope.Npc(npcId), actor =>
        {
            var places = NpcVillages.FireOf(actor.FamilyId)?._reservableLocations;
            if (places is null || places.WasCollected) return Result(NpcActionStatus.NoTarget, "family " + actor.FamilyId + " has no village fire");
            var seat = SeatNear(places, near);
            if (seat == null) return Result(NpcActionStatus.NoTarget, "the fire has no seat within " + SeatMetres + " m of that place");
            if (seat._registered && seat._registeredTo is { WasCollected: false } other && other && other.Pointer != actor.Pointer)
                return Result(NpcActionStatus.Refused, "npc " + other._worldSimUniqueId + " holds that seat");
            // The game's sit goes to the first seat it finds held for him, so he holds no other.
            for (var i = 0; i < places.Count; i++)
                if (places[i] is { WasCollected: false } place && place._registered && place._registeredTo is { WasCollected: false } holder && holder.Pointer == actor.Pointer)
                    place._registered = false;
            seat._registeredTo = actor;
            seat._registered = true;
            return new NpcActionResult(NpcActionStatus.Done, 1, null);
        }, false);

    // Whether the seat of his village fire by a place is held for him now: his sit went there, or is on its way.
    internal static bool HoldsSeat(VailActor actor, System.Numerics.Vector3 near)
    {
        var places = NpcVillages.FireOf(actor.FamilyId)?._reservableLocations;
        var seat = places is null || places.WasCollected ? null : SeatNear(places, near);
        return seat is not null && seat._registered && seat._registeredTo is { WasCollected: false } holder && holder.Pointer == actor.Pointer;
    }

    private static MonoBehaviourStimuli.ReservableLocation SeatNear(Il2CppSystem.Collections.Generic.List<MonoBehaviourStimuli.ReservableLocation> places,
        System.Numerics.Vector3 near)
    {
        MonoBehaviourStimuli.ReservableLocation seat = null;
        var nearest = SeatMetres * SeatMetres;
        for (var i = 0; i < places.Count; i++)
        {
            if (places[i] is not { WasCollected: false } place || place._transform is not { WasCollected: false } at || !at) continue;
            var p = at.position;
            var metres = (p.x - near.X) * (p.x - near.X) + (p.z - near.Z) * (p.z - near.Z);
            if (metres >= nearest) continue;
            nearest = metres;
            seat = place;
        }
        return seat;
    }

    /// <summary>Sends an NPC or a family into the fight ring by its own village.</summary>
    /// <param name="group"><c>FightClub</c> for the first fighter, who waits there; <c>FightClubJoin</c> for the second,
    /// whose arrival starts the fight.</param>
    /// <remarks>
    /// The game's own slap fight: the first to reach the ring waits for a second, then both fight it out and the loser is
    /// knocked down. Only regular males, Frank, Henry and Igor fight. Refused while the ring rests (three game hours after
    /// a fight; <see cref="NpcVillages.OpenRing"/> ends that) or a fight is on in it. The ring is anyone's: a man of
    /// another family near it may be the one who joins. The game counts the first as waiting only some time after he
    /// takes his place, if at all (36 s in one test, never in five others), so a caller watches
    /// <see cref="VillageRing.Waiting"/> and gives up after a while.
    /// </remarks>
    public static NpcActionResult AtRing(NpcScope scope, string group = "FightClub")
        => Each("ring " + group, scope, actor =>
        {
            var ring = NpcVillages.RingOf(actor.FamilyId, out _);
            if (ring == null) return Result(NpcActionStatus.NoTarget, "no fight ring stands by the village of family " + actor.FamilyId);
            if (ring._fightStarted) return Result(NpcActionStatus.Refused, "a fight is on in the ring");
            if (!ring.IsValid()) return Result(NpcActionStatus.Refused, "the ring rests after its last fight");
            return AimAt(actor, group, null, ring);
        });

    /// <summary>Runs one of the game's groups aimed at another NPC near a player, through the call the game's choice ends in.</summary>
    /// <param name="group">Such as <c>ClapForFriend</c> for one dancing or fighting.</param>
    /// <param name="thought">The thought's own message; the group's first one when null.</param>
    /// <remarks>Whatever the group's own conditions say: the game claps only for a friend whose animation is tagged as a
    /// performance, which its dance by the fire is not, and only with some Sentimentality.</remarks>
    public static NpcActionResult AtNpc(NpcScope scope, string group, int targetNpcId, string thought = null)
        => Each(group + " at npc " + targetNpcId, scope, actor =>
        {
            var target = NpcDirectory.FindActor(targetNpcId);
            if (target == null || target.IsDead()) return Result(NpcActionStatus.NoTarget, "npc " + targetNpcId + " is not a living full actor");
            var stimulus = target._actorStimuli;
            if (stimulus is null || stimulus.WasCollected || !stimulus) return Result(NpcActionStatus.NoTarget, "npc " + targetNpcId + " has no stimulus");
            return AimAt(actor, group, thought, stimulus);
        });

    // The game's Energy stat (0 to 100), or -1 when it has none.
    internal static float EnergyOf(VailActor actor)
    {
        var stat = actor.GetStat(Energy);
        return stat is null || stat.WasCollected ? -1 : stat.Sample();
    }

    private static Il2CppSystem.Type _energy;
    private static Il2CppSystem.Type Energy => _energy ??= Il2CppInterop.Runtime.Il2CppType.Of<global::Sons.StatSystem.EnergyStat>();

    // A group's named thought (or its first) run at one target, as Aim does.
    internal static NpcActionResult AimAt(VailActor actor, string name, string message, UnityEngine.Object target)
        => NpcBehaviours.TryFind(actor, name, out var group) ? AimAt(actor, group, message, target)
            : Result(NpcActionStatus.NoBehaviour, "its type has no group " + name);

    // A group of the actor's own or a copy of one (a haul's drag), run the same way.
    internal static NpcActionResult AimAt(VailActor actor, Group group, string message, UnityEngine.Object target)
    {
        var name = group.name;
        var thoughts = group._thoughts;
        if (thoughts is null || thoughts.WasCollected) return Result(NpcActionStatus.NoBehaviour, name + " has no thoughts");
        for (var i = 0; i < thoughts.Count; i++)
        {
            var thought = thoughts[i];
            if (thought is null || thought.WasCollected || message != null && !string.Equals(thought._thoughtMessage, message, StringComparison.Ordinal)) continue;
            using var capture = Modstoke.Loader.Timings.MeasureCapture("Npc.Actions.Run");
            NpcThoughtPolicy.Acting = true;
            try { actor.PerformAction(group, new IStimuli(target.Pointer), thought, false); }
            finally { NpcThoughtPolicy.Acting = false; }
            _lastGroup = name;
            return new NpcActionResult(NpcActionStatus.Done, 1, _lastGroup);
        }
        return Result(NpcActionStatus.NoBehaviour, name + " has no thought " + message);
    }
}
