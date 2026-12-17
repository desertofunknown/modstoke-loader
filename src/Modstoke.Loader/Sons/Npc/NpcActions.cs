// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Globalization;
using Endnight.Types;
using Il2CppInterop.Runtime;
using Modstoke.Loader;
using Modstoke.Sons.Gameplay;
using global::Sons.Ai;
using global::Sons.Ai.Vail;
using global::Sons.Ai.Vail.StimuliTypes;
using global::Sons.Characters;
using global::Sons.StatSystem;
using global::Sons.Weapon;
using UnityEngine;

namespace Modstoke.Sons.Npc;

/// <summary>Why an action did or didn't happen.</summary>
public enum NpcActionStatus : byte
{
    Done,
    /// <summary>This machine doesn't run the AI (a joined client).</summary>
    NotAuthority,
    NoWorld,
    /// <summary>The scope names nobody: an action needs one NPC or one family.</summary>
    NoScope,
    /// <summary>No full actor with that id, or no living member of that family, is near a player now.</summary>
    NotActive,
    Dead,
    /// <summary>The NPC's type has no such behaviour in the game's data (its rig has no animation for it).</summary>
    NoBehaviour,
    /// <summary>The behaviour found nothing to act on: no enemy in range and sight, no home, no such place.</summary>
    NoTarget,
    /// <summary>It carries nothing to throw.</summary>
    NotArmed,
    /// <summary>The player is unknown here or further than the reach asked for.</summary>
    OutOfReach,
    /// <summary>The game's own conditions for the behaviour said no (facing, distance, anger, fear and the like).</summary>
    Refused,
    /// <summary>Too many actions this frame; ask again on the next.</summary>
    Budget,
    Failed
}

/// <param name="Affected">How many NPCs started the behaviour.</param>
public readonly record struct NpcActionResult(NpcActionStatus Status, int Affected, string Detail)
{
    public bool Ok => Status == NpcActionStatus.Done;
    public override string ToString() => Status + (Affected > 1 ? " x" + Affected : "") + (string.IsNullOrEmpty(Detail) ? "" : ": " + Detail);
}

/// <summary>One action as it was asked and answered, for <c>ai.inspect</c> and <c>ai.act</c>.</summary>
/// <param name="GameTime">The AI's clock (Time.time) when it was asked.</param>
public readonly record struct NpcActionRecord(float GameTime, string Action, NpcScope Scope, NpcActionResult Result);

/// <summary>
/// How a thrower aims, as the game's own numbers on its weapon. A value that is not a number keeps the weapon's own.
/// </summary>
/// <param name="VerticalDegrees">Aim offset at no distance; positive aims lower.</param>
/// <param name="VerticalDegreesPerMetre">Added per metre to the target; negative aims higher with distance.</param>
/// <param name="SpreadDegrees">Random error either way.</param>
/// <param name="LeadPerMetre">How far ahead of a moving target, as a share of its velocity per metre of distance.</param>
/// <param name="MaxAdjustDegrees">The most the throw may turn from where the hand points.</param>
/// <param name="PitchDegrees">The most the throw may tilt up or down toward a target above or below the thrower.</param>
public readonly record struct NpcAim(float VerticalDegrees = float.NaN, float VerticalDegreesPerMetre = float.NaN,
    float SpreadDegrees = float.NaN, float LeadPerMetre = float.NaN, float MaxAdjustDegrees = float.NaN, float PitchDegrees = float.NaN);

/// <summary>Whether an NPC could walk to a player, and how far it reaches without walking.</summary>
/// <param name="CanWalkTo">The player stands on ground the NPC's own navigation covers (not water, a raft, a roof or a tree).</param>
/// <param name="Metres">Metres between them now.</param>
/// <param name="NearMetres">The NPC's own "near" distance, which caps the game's throws (20 m for cannibals).</param>
/// <param name="WaterDepth">How deep the NPC itself stands in water, in metres.</param>
public readonly record struct NpcReach(bool CanWalkTo, float Metres, float NearMetres, float WaterDepth);

/// <summary>Starts things the game's NPCs already know how to do: search a place, flee, throw, go home, send a party.</summary>
/// <remarks>
/// Authority only (single player, listen host, dedicated server), game thread. Every action runs one of the game's own
/// groups for the NPC through the game's own entry (<c>Group.TryRunThought</c>), so targets, navigation, animation and
/// replication are native and a vanilla client sees an ordinary cannibal doing an ordinary thing. A group is used only
/// when the NPC's own controller lists it. At most <see cref="MaximumPerFrame"/> behaviours start per frame. Each call
/// answers with a status and a reason, and the last ones are kept for <c>ai.inspect</c>.
/// </remarks>
public static partial class NpcActions
{
    public const int MaximumPerFrame = 12;
    /// <summary>The furthest a throw may be asked to reach, in metres.</summary>
    public const float MaximumReach = 40f;
    /// <summary>The spears a thrower's back holds.</summary>
    public const int MaximumSpears = 3;

    // The game's own name for a carried spear, as it hands them out when an actor wakes.
    private const string SpearType = "spear";
    private const int SpearItem = 474, RockItem = 476, MaximumFamily = 24, MaximumPlaces = 16, MaximumRecords = 32;
    private const float SnapMetres = 25f, FleeFear = 95f, FleeReach = 80f, AimHoldSeconds = 7f, PartyTargetSeconds = 1800f;
    // A heard sound comes from this high on its source (a falling trunk); the noise that carries it to the NPC stands at
    // most this far from him.
    private const float SoundMetres = 2f, NoiseStepMetres = 8f;
    // One per rig: regular males and heavies, females, muddies, mutants.
    private static readonly string[] FleeGroups = { "FleeArea", "FemaleFleeArea", "MuddyFleeArea", "FleeAreaCreepy" };
    private static readonly string[] HomeGroups = { "CombatHeadHomeTired", "WorldMoveHome", "WorldHeadHomeTired" };
    private static readonly string[] SearchGroups = { "CannibalSearchParty", "GotoSearchArea" };
    // A run of ten metres from the enemy, then the shorter retreats, for the rigs that have them.
    private static readonly string[] StepBackGroups = { "RunBack10m", "BackUpRunBackMale", "BackUpRunBack", "StepBackCautious" };
    private const string TorchWeapon = "Torch", DefaultOutfit = "Default";
    private static readonly List<(int Npc, string Group)> Queued = new();
    private static readonly List<(GameObject Object, float Until)> Places = new();
    private static readonly List<HeldAim> Aims = new();
    private static readonly List<VailActor> Members = new();
    private static readonly NpcActionRecord[] Records = new NpcActionRecord[MaximumRecords];
    private static readonly Dictionary<int, NpcActionRecord> LastByNpc = new();
    // What each NPC handed a torch wore before it, put back when the torch is taken away.
    private static readonly Dictionary<int, int> OutfitsBefore = new();
    private static int _records, _frame = -1, _started;
    private static Il2CppSystem.Type _fear, _anger;
    private static long _done, _refused;
    private static string _lastGroup;

    private sealed class HeldAim
    {
        internal RangedWeapon Weapon;
        internal float Until, MaxAdjust, Pitch, Variation, Lead, Vertical, VerticalByDistance;
    }

    /// <summary>Actions that started a behaviour, and those that did not, since the world loaded.</summary>
    public static (long Done, long Refused) Counts => (_done, _refused);

    /// <summary>The last actions, oldest first.</summary>
    public static IReadOnlyList<NpcActionRecord> Recent
    {
        get
        {
            var count = Math.Min(_records, MaximumRecords);
            var list = new NpcActionRecord[count];
            for (var i = 0; i < count; i++) list[i] = Records[(_records - count + i) % MaximumRecords];
            return list;
        }
    }

    /// <summary>The last action asked of one NPC, if any is remembered.</summary>
    public static bool TryGetLast(int npcId, out NpcActionRecord record) => LastByNpc.TryGetValue(npcId, out record);

    /// <summary>Runs one of the game's groups for an NPC or a family now.</summary>
    /// <param name="group">The game's group name, as <c>ai.groups</c> writes it.</param>
    /// <param name="force">Skips the group's own conditions. Its target must still exist.</param>
    /// <param name="reach">Above 0, the target is looked for within this many metres instead of the group's own query.</param>
    public static NpcActionResult Run(NpcScope scope, string group, bool force = false, float reach = 0)
        => Each("run " + group, scope, actor => Start(actor, group, null, force, reach));

    /// <summary>Makes an NPC or a family run from its enemy until out of sight, as a frightened one does.</summary>
    /// <remarks>Raises its Fear to the level the game's own flight needs (inside the stat's range) and starts that flight.</remarks>
    public static NpcActionResult Flee(NpcScope scope)
        => Each("flee", scope, actor =>
        {
            Raise(actor, Fear, FleeFear);
            return StartFirst(actor, FleeGroups, false, FleeReach);
        });

    /// <summary>Makes an NPC or a family run from its enemy until out of sight, without frightening it.</summary>
    /// <remarks>The same run as <see cref="Flee"/>, started past its fear condition: the NPC breaks off and leaves, and
    /// its mood stays its own.</remarks>
    public static NpcActionResult Withdraw(NpcScope scope) => Each("withdraw", scope, actor => StartFirst(actor, FleeGroups, true, FleeReach));

    /// <summary>Makes an NPC or a family back off some ten metres from its enemy and stay in the fight.</summary>
    /// <param name="reach">Above 0, the enemy to back away from is looked for within this many metres; the game's own
    /// retreats look 15 to 20 m.</param>
    /// <remarks>The game's own retreat (a frightened cannibal's run back), started past its fear condition.</remarks>
    public static NpcActionResult StepBack(NpcScope scope, float reach = 0)
        => Each("stepback", scope, actor => StartFirst(actor, StepBackGroups, true, Math.Min(Math.Max(0, reach), FleeReach)));

    /// <summary>Puts a lit torch in the hand of an NPC or a family, or takes it away again.</summary>
    /// <remarks>
    /// The game's own "Torch" outfit, which regular males and muddy males have and wear at night by its own choice; an
    /// NPC whose rig has none answers NoBehaviour. The game's torch attacks burn what they hit. The outfit stays until
    /// the game next dresses the actor (when it wakes it from the offscreen simulation) or this is called with false,
    /// which puts back the outfit it wore before the torch (the default one when that is not known).
    /// </remarks>
    public static NpcActionResult CarryTorch(NpcScope scope, bool carry = true)
        => Each("torch", scope, actor =>
        {
            var variations = actor._actorVariations;
            var outfits = variations is null || variations.WasCollected || !variations ? null : variations._outfits;
            if (outfits is null || outfits.WasCollected) return Result(NpcActionStatus.NoBehaviour, "its type has no outfits");
            var id = actor._worldSimUniqueId;
            var wearing = variations.GetCurrentVariationId();
            // Taken away: back to what it wore before the torch, else the default outfit.
            var back = !carry && OutfitsBefore.Remove(id, out var before) ? before : -1;
            var chosen = -1;
            for (var i = 0; i < outfits.Count; i++)
            {
                var outfit = outfits[i];
                if (outfit is null || outfit.WasCollected) continue;
                if (carry ? string.Equals(outfit._weapon, TorchWeapon, StringComparison.Ordinal) : outfit._variationId == back)
                {
                    chosen = i;
                    break;
                }
                if (!carry && chosen < 0 && string.Equals(outfit._name, DefaultOutfit, StringComparison.Ordinal)) chosen = i;
            }
            if (chosen >= 0)
            {
                var outfit = outfits[chosen];
                if (wearing != outfit._variationId)
                {
                    if (carry && OutfitsBefore.Count < 256) OutfitsBefore.TryAdd(id, wearing);
                    variations.SetVariationId(outfit._variationId);
                }
                return new NpcActionResult(NpcActionStatus.Done, 1, outfit._name);
            }
            return Result(NpcActionStatus.NoBehaviour, carry ? "its type carries no torch" : "its type has no default outfit");
        }, false);

    /// <summary>Whether a full actor is on fire now. False for one that is not near a player.</summary>
    public static bool IsBurning(int npcId)
    {
        if (!GameplayAuthority.IsAuthority || !GameRuntime.IsWorldLoaded) return false;
        try
        {
            var actor = NpcDirectory.FindActor(npcId);
            return actor != null && (actor.IsOnFire() || actor.IsBodyBurning());
        }
        catch (Exception error)
        {
            GameplayRuntime.ReportHandler("npc burning", error);
            return false;
        }
    }

    /// <summary>Raises an NPC's or a family's Fear to at least this much (0 to 100, inside the stat's own range).</summary>
    public static NpcActionResult Frighten(NpcScope scope, float fear)
        => Each("frighten", scope, actor =>
        {
            Raise(actor, Fear, Math.Clamp(fear, 0, 100));
            return Result(NpcActionStatus.Done, null);
        }, false);

    /// <summary>Raises an NPC's or a family's Anger to at least this much (0 to 100, inside the stat's own range).</summary>
    /// <remarks>The game's attacks and throws need some anger (10 for a spear), and a cannibal at 20 or less grows bored and
    /// leaves a fight.</remarks>
    public static NpcActionResult Enrage(NpcScope scope, float anger)
        => Each("enrage", scope, actor =>
        {
            Raise(actor, Anger, Math.Clamp(anger, 0, 100));
            return Result(NpcActionStatus.Done, null);
        }, false);

    /// <summary>Sends an NPC or a family home to its village, leaving a fight if it is in one.</summary>
    public static NpcActionResult ReturnHome(NpcScope scope) => Each("home", scope, actor => StartFirst(actor, HomeGroups, true, 0));

    // Once a world, while it comes up: the reaching copy of the flight each cannibal rig in the game's actor pools runs,
    // made here rather than in the frame a family first pulls back from a player it cannot reach (0.4 ms each in game).
    internal static void WarmFlight()
    {
        try
        {
            using var capture = Timings.MeasureCapture("Npc.Actions.Warm");
            var sim = VailWorldSimulation._instance;
            var pools = Live(sim) ? sim._actorPools : null;
            var byType = Live(pools) ? pools._poolsByType : null;
            if (byType is not { WasCollected: false }) return;
            for (var i = 0; i < byType.Count; i++)
            {
                if (byType[i] is not { WasCollected: false } pool || !Live(pool.prefab) || RigOf(pool.id) is NpcRig.Mutant or NpcRig.Other) continue;
                // The first group of the rig's list, as StartFirst runs it.
                foreach (var name in FleeGroups)
                    if (NpcBehaviours.TryFind(pool.prefab, name, out var group))
                    {
                        NpcBehaviours.Reach(group, FleeReach);
                        break;
                    }
            }
        }
        catch (Exception error) { GameplayRuntime.ReportHandler("npc flight warm", error); }
    }

    /// <summary>Sends an NPC or a family to a place to search around it, as the game's search parties do.</summary>
    /// <param name="minutes">Real minutes the place stays marked for the family.</param>
    /// <remarks>The place is snapped to ground the NPC can walk on and marked with the game's own search target for its
    /// family, so other members may come too, and keep coming back while the mark lasts.</remarks>
    public static NpcActionResult Search(NpcScope scope, System.Numerics.Vector3 place, float minutes = 3)
    {
        const string action = "search";
        if (!Ready(scope, out var early)) return Note(action, scope, early);
        try
        {
            using var measure = AiTelemetry.Measure(AiScope.Actions);
            using var capture = Timings.MeasureCapture("Npc.Actions");
            var count = Collect(scope);
            if (count == 0) return Note(action, scope, Result(NpcActionStatus.NotActive, "no living member is active"));
            var family = Members[0].FamilyId;
            // The place as the first member could stand on it: a mark in the air or in water would never be reached.
            Vector3 ground;
            bool walkable;
            using (Timings.MeasureCapture("Npc.Actions.Ground"))
                ground = AiUtilities.GetClosestNavMeshPoint(new Vector3(place.X, place.Y, place.Z), Members[0].GetNavGraphMask(), SnapMetres, out walkable);
            if (!walkable) return Note(action, scope, Result(NpcActionStatus.NoTarget, "no ground it can walk on within " + F(SnapMetres) + " m of the place"));
            string mark;
            using (Timings.MeasureCapture("Npc.Actions.Mark")) mark = Mark(ground, family, Math.Clamp(minutes, 0.5f, 30f));
            if (mark != null) return Note(action, scope, Result(NpcActionStatus.Failed, mark));
            return Note(action, scope, Every(action, scope, actor => StartFirst(actor, SearchGroups, true, 0)));
        }
        catch (Exception error) { return Note(action, scope, Fault(error)); }
        finally { Members.Clear(); }
    }

    /// <summary>Lets an NPC hear a sound from a place, such as a tree coming down: it turns to it and goes a few steps to
    /// see what it was.</summary>
    /// <param name="metres">Earshot in the open; half of it carries through a wall or a rise of the ground between them.</param>
    /// <remarks>The game's own medium noise is made a few metres from the NPC toward the place, and its <c>HeardNoise</c>
    /// answers it ("What was that sound?": a turn and a short walk to the noise). The game's hearing carries about 20 m, so
    /// others near the NPC may answer the same noise. A sound out of earshot answers OutOfReach.</remarks>
    public static NpcActionResult Hear(int npcId, System.Numerics.Vector3 place, float metres)
    {
        const string action = "hear";
        var scope = NpcScope.Npc(npcId);
        if (!Ready(scope, out var early)) return Note(action, scope, early);
        try
        {
            using var measure = AiTelemetry.Measure(AiScope.Actions);
            using var capture = Timings.MeasureCapture("Npc.Actions");
            var actor = NpcDirectory.FindActor(npcId);
            if (actor == null) return Note(action, scope, Result(NpcActionStatus.NotActive, "no full actor has that id now"));
            if (actor.IsDead() || actor.IsDying()) return Note(action, scope, Result(NpcActionStatus.Dead, null));
            var at = actor.transform.position;
            var ear = at + Vector3.up * EyeMetres;
            var line = new Vector3(place.X, place.Y + SoundMetres, place.Z) - ear;
            var distance = line.magnitude;
            var walled = distance > 0.1f && Physics.Raycast(ear, line / distance, out _, distance, WallMask);
            var where = F(distance) + " m off" + (walled ? " behind a wall or a rise" : "");
            if (distance > (walled ? metres * 0.5f : metres)) return Note(action, scope, Result(NpcActionStatus.OutOfReach, where + ", out of earshot"));
            if (!Spend()) return Note(action, scope, Result(NpcActionStatus.Budget, null));
            var toward = Flat(line);
            var step = Math.Min(NoiseStepMetres, toward.magnitude * 0.5f);
            VailAudioManager.SpawnNoise(at + toward.normalized * step + Vector3.up, VailAudioManager.Noise.Medium, null, null, null, true);
            return Note(action, scope, new NpcActionResult(NpcActionStatus.Done, 1, "a noise " + F(step) + " m toward it, " + where));
        }
        catch (Exception error) { return Note(action, scope, Fault(error)); }
    }

    /// <summary>Makes a thrower throw what it carries at the nearest enemy it sees within reach.</summary>
    /// <param name="target">The player it is meant for; the throw is refused when they are beyond <paramref name="reach"/>.</param>
    /// <param name="reach">Metres, up to <see cref="MaximumReach"/>; 0 keeps the game's own range (the NPC's near distance).</param>
    /// <param name="aim">Aim numbers for this one throw; the weapon gets its own back afterwards.</param>
    /// <param name="load">What this one throw carries instead of the thrower's own spear or rock; given back afterwards.</param>
    /// <remarks>
    /// The game's own conditions hold: it must carry a spear or be a rock thrower, face the target within 75 degrees, be
    /// further than 4 m and be angry enough. The game picks the nearest visible enemy in reach, which is usually but not
    /// always the player named. Every throw started is kept with the depth its thrower stood at (<see cref="RecentThrows"/>)
    /// and matched to what it hit (<see cref="ThrowHit"/>).
    /// </remarks>
    public static NpcActionResult Throw(int npcId, PlayerKey target, float reach = 0, NpcAim? aim = null, NpcLoad? load = null)
    {
        const string action = "throw";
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
            if (!Spend()) return Note(action, scope, Result(NpcActionStatus.Budget, null));
            var near = actor.GetNearDistance();
            reach = reach <= 0 ? near : Math.Min(reach, MaximumReach);
            var distance = Vector3.Distance(actor.transform.position, player.Position);
            if (distance > reach)
                return Note(action, scope, Result(NpcActionStatus.OutOfReach, F(distance) + " m is beyond " + F(reach) + " m"));
            string group;
            int item;
            if (Spears(actor) > 0) (group, item) = ("ThrowSpear", SpearItem);
            else if (NpcBehaviours.TryFind(actor, "ThrowRock", out _)) (group, item) = ("ThrowRock", RockItem);
            else return Note(action, scope, Result(NpcActionStatus.NotArmed, CanCarrySpears(actor) ? "its spears are spent" : "it carries no spears and throws no rocks"));
            var result = Start(actor, group, null, false, reach > near ? reach : 0);
            if (result.Ok) result = Loose(actor, item, aim, load, result, distance, 0, target);
            return Note(action, scope, result);
        }
        catch (Exception error) { return Note(action, scope, Fault(error)); }
    }

    /// <summary>Fills a spear thrower's pack, up to the three spears its back holds.</summary>
    /// <remarks>
    /// Only NPCs the game gives a spear to throw (Eddy and the few others saved with one) can carry any. The game hands
    /// each of them one to three when it wakes them and never lets them pick one up again.
    /// </remarks>
    public static NpcActionResult Rearm(NpcScope scope, int spears = MaximumSpears)
        => Each("rearm", scope, actor =>
        {
            if (!CanCarrySpears(actor)) return Result(NpcActionStatus.NotArmed, "its type has nowhere to carry a spear");
            var wanted = Math.Clamp(spears, 1, MaximumSpears);
            var inventory = actor._inventoryManager;
            for (var have = Spears(actor); have < wanted && !inventory.IsFull(SpearType); have++) actor.InstantCarry(SpearType);
            return new NpcActionResult(NpcActionStatus.Done, 1, Spears(actor) + " spear(s)");
        }, false);

    /// <summary>Whether an NPC's own rig lists one of the game's groups, so that <see cref="Run"/> (or a thought redirected
    /// to it) can start it when its conditions allow. Each type of rig has its own set: the heavy cannibal has no flank,
    /// for one.</summary>
    public static bool HasGroup(int npcId, string group)
    {
        if (!GameplayAuthority.IsAuthority || !GameRuntime.IsWorldLoaded || string.IsNullOrEmpty(group)) return false;
        try
        {
            var actor = NpcDirectory.FindActor(npcId);
            return actor != null && NpcBehaviours.TryFind(actor, group, out _);
        }
        catch (Exception error)
        {
            GameplayRuntime.ReportHandler("npc group", error);
            return false;
        }
    }

    /// <summary>Whether an NPC leads its family as the game sees it: by the leadership its traits give it, which the game's
    /// own leader conditions read, or by its type, for the two the game always counts as leaders (the gold mask and
    /// Frank).</summary>
    public static bool IsLeader(int npcId)
    {
        if (!GameplayAuthority.IsAuthority || !GameRuntime.IsWorldLoaded) return false;
        try
        {
            var actor = NpcDirectory.FindActor(npcId);
            return actor != null && (actor.IsLeader() || VailTypes.IsCannibalLeader(actor.TypeId));
        }
        catch (Exception error)
        {
            GameplayRuntime.ReportHandler("npc leader", error);
            return false;
        }
    }

    /// <summary>Whether an NPC has something to throw now: a spear, or the rock throw of a rig that has one.</summary>
    public static bool HasThrow(int npcId)
    {
        if (!GameplayAuthority.IsAuthority || !GameRuntime.IsWorldLoaded) return false;
        try
        {
            var actor = NpcDirectory.FindActor(npcId);
            return actor != null && (Spears(actor) > 0 || NpcBehaviours.TryFind(actor, "ThrowRock", out _));
        }
        catch (Exception error)
        {
            GameplayRuntime.ReportHandler("npc throw", error);
            return false;
        }
    }

    /// <summary>How many spears an NPC carries now; 0 for one that never carries any.</summary>
    public static int CountSpears(int npcId)
    {
        if (!GameplayAuthority.IsAuthority || !GameRuntime.IsWorldLoaded) return 0;
        try
        {
            var actor = NpcDirectory.FindActor(npcId);
            return actor == null ? 0 : Spears(actor);
        }
        catch (Exception error)
        {
            GameplayRuntime.ReportHandler("npc spears", error);
            return 0;
        }
    }

    /// <summary>Starts one of the game's search parties toward a place, as its own night events do.</summary>
    /// <param name="party">The event's name in the game's data ("Cannibal Crew"), or null for the latest one the day allows.</param>
    /// <remarks>
    /// The game chooses where the party starts (a village near the place) and spawns it as a new family, so it is the
    /// island's answer rather than a named family's. Creative and peaceful worlds spawn no enemies and so no party.
    /// </remarks>
    public static NpcActionResult SendParty(System.Numerics.Vector3 place, string party = null)
    {
        const string action = "party";
        if (!Ready(NpcScope.Npc(0), out var early)) return Note(action, default, early);
        try
        {
            using var measure = AiTelemetry.Measure(AiScope.Actions);
            using var capture = Timings.MeasureCapture("Npc.Actions");
            var events = SingletonBehaviour<VailWorldEvents>._instance;
            var sim = VailWorldSimulation._instance;
            var data = events is null || events.WasCollected || !events ? null : events._worldEventData;
            var parties = data is null || data.WasCollected || !data ? null : data._searchPartyEvents;
            if (parties is null || parties.WasCollected) return Note(action, default, Result(NpcActionStatus.NoWorld, "the game's events are not loaded"));
            var day = sim.DaysPassed;
            VailWorldEventData.SearchPartyEvent chosen = null;
            for (var i = 0; i < parties.Count; i++)
            {
                var candidate = parties[i];
                if (candidate is null || candidate.WasCollected || !candidate.enabled) continue;
                if (party != null)
                {
                    if (string.Equals(candidate.name, party, StringComparison.OrdinalIgnoreCase)) { chosen = candidate; break; }
                    continue;
                }
                if (candidate.endgameOnly || candidate.effigyEvent || !candidate.IsEnemy || candidate.minMaxDay.x > day) continue;
                if (chosen == null || candidate.minMaxDay.x >= chosen.minMaxDay.x) chosen = candidate;
            }
            if (chosen == null)
            {
                if (party == null) return Note(action, default, Result(NpcActionStatus.NoBehaviour, "no party fits day " + day));
                var names = new List<string>();
                for (var i = 0; i < parties.Count; i++)
                    if (parties[i] is { WasCollected: false } known && known.enabled) names.Add(known.name);
                return Note(action, default, Result(NpcActionStatus.NoBehaviour, "no party is called " + party + "; the game's are " + string.Join(", ", names)));
            }
            var target = new GameObject("Modstoke party target");
            target.transform.position = new Vector3(place.X, place.Y, place.Z);
            Keep(target, PartyTargetSeconds);
            var started = events.RunEvent(chosen, sim.TimeInHours, day, target.transform);
            return Note(action, default, started ? new NpcActionResult(NpcActionStatus.Done, 1, chosen.name)
                : Result(NpcActionStatus.Refused, "the game would not start " + chosen.name + " there (no start point, no path, or outside the forest)"));
        }
        catch (Exception error) { return Note(action, default, Fault(error)); }
    }

    /// <summary>Whether an NPC could walk to a player now, and how far it reaches without walking.</summary>
    public static bool TryReadReach(int npcId, PlayerKey target, out NpcReach reach)
    {
        reach = default;
        if (!GameplayAuthority.IsAuthority || !GameRuntime.IsWorldLoaded) return false;
        try
        {
            using var capture = Timings.MeasureCapture("Npc.Reach");
            var actor = NpcDirectory.FindActor(npcId);
            var player = Player(target);
            if (actor == null || player == null) return false;
            reach = new NpcReach(Walkable(actor, player.Position), Vector3.Distance(actor.transform.position, player.Position),
                actor.GetNearDistance(), actor.DepthInWater());
            return true;
        }
        catch (Exception error)
        {
            GameplayRuntime.ReportHandler("npc reach", error);
            return false;
        }
    }

    /// <summary>An NPC's Fear and Anger now (0 to 100).</summary>
    public static bool TryReadMood(int npcId, out float fear, out float anger)
    {
        fear = anger = 0;
        if (!GameplayAuthority.IsAuthority || !GameRuntime.IsWorldLoaded) return false;
        try
        {
            var actor = NpcDirectory.FindActor(npcId);
            if (actor == null) return false;
            fear = actor.GetStat(Fear)?.Sample() ?? 0;
            anger = actor.GetStat(Anger)?.Sample() ?? 0;
            return true;
        }
        catch (Exception error)
        {
            GameplayRuntime.ReportHandler("npc mood", error);
            return false;
        }
    }

    /// <summary>An NPC's health now and at most, and whether it lies dying (down and crawling, as a friend can drag it).</summary>
    public static bool TryReadHealth(int npcId, out float health, out float maximum, out bool dying)
    {
        health = maximum = 0;
        dying = false;
        if (!GameplayAuthority.IsAuthority || !GameRuntime.IsWorldLoaded) return false;
        try
        {
            var actor = NpcDirectory.FindActor(npcId);
            if (actor == null) return false;
            health = actor.GetHealth();
            maximum = actor.GetMaxHealth();
            dying = actor.IsDying();
            return true;
        }
        catch (Exception error)
        {
            GameplayRuntime.ReportHandler("npc health", error);
            return false;
        }
    }

    internal static void Queue(int npcId, string group)
    {
        if (Queued.Count < 64) Queued.Add((npcId, group));
    }

    // Every frame from the NPC runtime: redirects asked inside the game's own choice start here, a frame later and
    // outside it; marks and aims that ran out are taken back.
    internal static void Tick(float now)
    {
        if (Borrowed.Count > 0) WatchBorrowed();
        PrepareCover();
        if (SurroundRuns.Count > 0) RunSurround();
        if (_firstPieceStep > 0) WarmFirstPiece();
        SweepLights(now);
        SweepLoads();
        if (Queued.Count == 0 && Places.Count == 0 && Aims.Count == 0 && NpcThoughtPolicy.Subscriptions == 0) return;
        using var measure = AiTelemetry.Measure(AiScope.Actions);
        if (Queued.Count > 0)
        {
            var queued = Queued.ToArray();
            Queued.Clear();
            foreach (var (npc, group) in queued) Run(NpcScope.Npc(npc), group);
        }
        for (var i = Places.Count - 1; i >= 0; i--)
        {
            if (now < Places[i].Until) continue;
            Remove(Places[i].Object);
            Places.RemoveAt(i);
        }
        for (var i = Aims.Count - 1; i >= 0; i--)
        {
            if (now < Aims[i].Until) continue;
            Restore(Aims[i]);
            Aims.RemoveAt(i);
        }
        NpcThoughtPolicy.Sweep(Time.time);
    }

    internal static void Reset()
    {
        Queued.Clear();
        foreach (var place in Places) Remove(place.Object);
        Places.Clear();
        foreach (var aim in Aims) Restore(aim);
        Aims.Clear();
        LastByNpc.Clear();
        OutfitsBefore.Clear();
        _records = 0;
        _done = _refused = 0;
        ResetBorrowed();
        ResetTargets();
        ResetCover();
        ResetSurround();
        ResetLoads();
        NpcBehaviours.Reset();
    }

    internal static void Describe(List<string> lines)
    {
        lines.Add("actions: " + _done + " started, " + _refused + " not; " + Places.Count + " place(s) marked, " + Aims.Count
            + " aim(s) held, " + Lights.Count + " light(s) given, " + Prayers.Count + " prayer spot(s) placed, " + NpcBehaviours.Copies + " reaching cop" + (NpcBehaviours.Copies == 1 ? "y" : "ies"));
        foreach (var record in Recent)
            lines.Add("  " + F(Time.time - record.GameTime) + " s ago " + record.Action + " " + record.Scope + " -> " + record.Result);
    }

    private static Il2CppSystem.Type Fear => _fear ??= Il2CppType.Of<FearStat>();
    private static Il2CppSystem.Type Anger => _anger ??= Il2CppType.Of<AngerStat>();

    private static NpcActionResult Each(string action, NpcScope scope, Func<VailActor, NpcActionResult> act, bool budgeted = true)
    {
        if (!Ready(scope, out var early)) return Note(action, scope, early);
        try
        {
            using var measure = AiTelemetry.Measure(AiScope.Actions);
            using var capture = Timings.MeasureCapture("Npc.Actions");
            if (Collect(scope) == 0) return Note(action, scope, Result(NpcActionStatus.NotActive, "no living member is active"));
            return Note(action, scope, Every(action, scope, act, budgeted));
        }
        catch (Exception error) { return Note(action, scope, Fault(error)); }
        finally { Members.Clear(); }
    }

    // The first refusal is the answer when nobody started; one start makes the whole call Done.
    private static NpcActionResult Every(string action, NpcScope scope, Func<VailActor, NpcActionResult> act, bool budgeted = true)
    {
        var done = 0;
        NpcActionResult first = default, last = default;
        var any = false;
        _lastGroup = null;
        if (LastByNpc.Count > 256) LastByNpc.Clear();
        foreach (var actor in Members)
        {
            if (budgeted && !Spend()) { if (!any) first = Result(NpcActionStatus.Budget, null); any = true; break; }
            var result = act(actor);
            if (result.Ok) last = result;
            LastByNpc[actor._worldSimUniqueId] = new NpcActionRecord(Time.time, action, scope, result);
            if (result.Ok) done++;
            else if (!any) { first = result; any = true; }
        }
        return done > 0 ? new NpcActionResult(NpcActionStatus.Done, done, done == 1 ? _lastGroup ?? last.Detail : null) : first;
    }

    private static int Collect(NpcScope scope)
    {
        Members.Clear();
        if (scope.IsNpc)
        {
            var actor = NpcDirectory.FindActor(scope.Id);
            if (actor != null && !actor.IsDead() && !actor.IsDying()) Members.Add(actor);
            return Members.Count;
        }
        var manager = VailActorManager._instance;
        var actors = manager is null || manager.WasCollected || !manager ? null : manager._activeActors;
        if (actors is null || actors.WasCollected) return 0;
        for (var i = 0; i < actors.Count && Members.Count < MaximumFamily; i++)
        {
            var actor = actors[i];
            if (actor is null || actor.WasCollected || !actor || !actor.isActiveAndEnabled || actor.FamilyId != scope.Id
                || actor._worldSimUniqueId == 0 || actor.IsDead() || actor.IsDying()) continue;
            Members.Add(actor);
        }
        return Members.Count;
    }

    private static NpcActionResult StartFirst(VailActor actor, string[] groups, bool force, float reach)
    {
        NpcActionResult last = Result(NpcActionStatus.NoBehaviour, "its type has none of " + string.Join(", ", groups));
        foreach (var group in groups)
        {
            var result = Start(actor, group, null, force, reach);
            if (result.Ok) return result;
            if (result.Status != NpcActionStatus.NoBehaviour) last = result;
        }
        return last;
    }

    private static NpcActionResult Start(VailActor actor, string name, string message, bool force, float reach)
    {
        Group group;
        using (Timings.MeasureCapture("Npc.Actions.Find"))
            if (!NpcBehaviours.TryFind(actor, name, out group))
                return Result(NpcActionStatus.NoBehaviour, "its type has no group " + name);
        return StartGroup(actor, group, name, message, force, reach);
    }

    // A group with the Ignored priority (the regular men's surround and their order to surround, a burning man's rush)
    // is never picked by the game, which drops it for the next thought the moment one is started. Forced, it runs as a
    // copy at the priority of the rig's own flank instead, made once per group: what the game rates higher still breaks
    // it off.
    private const string IgnoredPriority = "Ignored", LiftedPriorityFrom = "CombatFlankPlayer";
    private static readonly Dictionary<IntPtr, Group> LiftedGroups = new();

    private static Group Lifted(VailActor actor, Group own, out string why)
    {
        why = null;
        if (own._priorityValue is not { WasCollected: false } held || held._id != IgnoredPriority) return own;
        if (LiftedGroups.TryGetValue(own.Pointer, out var copy) && Live(copy)) return copy;
        if (!NpcBehaviours.TryFind(actor, LiftedPriorityFrom, out var flank) || flank._priorityValue is not { WasCollected: false } priority)
        {
            why = own.name + " carries the Ignored priority and its type has no " + LiftedPriorityFrom + " to take one from";
            return null;
        }
        using var capture = Timings.MeasureCapture("Npc.Actions.Lift");
        copy = UnityEngine.Object.Instantiate(own);
        copy.name = own.name + " (at " + priority._id + ")";
        copy.hideFlags = HideFlags.HideAndDontSave;
        copy._priorityValue = priority;
        LiftedGroups[own.Pointer] = copy;
        return copy;
    }

    // The game's own entry for a group's thoughts, one after another until one starts.
    private static NpcActionResult StartGroup(VailActor actor, Group group, string name, string message, bool force, float reach)
    {
        if (force)
        {
            group = Lifted(actor, group, out var unlifted);
            if (group == null) return Result(NpcActionStatus.NoBehaviour, unlifted);
        }
        Group run;
        using (Timings.MeasureCapture("Npc.Actions.Find")) run = reach > 0 ? NpcBehaviours.Reach(group, reach) : group;
        using var capture = Timings.MeasureCapture("Npc.Actions.Run");
        var thoughts = run._thoughts;
        if (thoughts is null || thoughts.WasCollected || thoughts.Count == 0) return Result(NpcActionStatus.NoBehaviour, name + " has no thoughts");
        var started = false;
        var hadTarget = false;
        NpcThoughtPolicy.Acting = true;
        try
        {
            for (var i = 0; i < thoughts.Count && !started; i++)
            {
                var thought = thoughts[i];
                if (thought is null || thought.WasCollected) continue;
                if (message != null && !string.Equals(thought._thoughtMessage, message, StringComparison.Ordinal)) continue;
                started = run.TryRunThought(thought, actor, false, force);
                // Asked again with the conditions off only to tell "no target" from "conditions said no".
                if (!started && !force && !hadTarget)
                {
                    IStimuli found = null;
                    hadTarget = thought.CanRun(actor, out found, run._conditionSet, true);
                }
            }
        }
        finally { NpcThoughtPolicy.Acting = false; }
        if (started)
        {
            _lastGroup = run.name;
            return new NpcActionResult(NpcActionStatus.Done, 1, _lastGroup);
        }
        return force || !hadTarget ? Result(NpcActionStatus.NoTarget, name + " found nothing to act on")
            : Result(NpcActionStatus.Refused, name + ": the game's own conditions said no");
    }

    private static int Spears(VailActor actor)
    {
        var inventory = actor._inventoryManager;
        return inventory is null || inventory.WasCollected || !inventory ? 0 : inventory.GetCount(SpearType);
    }

    // A spear thrower is an actor whose prefab has the spear in its hand to throw: the game fires that object, and
    // only prefabs with it are ever handed spears.
    private static bool CanCarrySpears(VailActor actor)
    {
        var inventory = actor._inventoryManager;
        var equipped = actor._equipItems;
        if (inventory is null || inventory.WasCollected || !inventory || equipped is null || equipped.WasCollected) return false;
        for (var i = 0; i < equipped.Count; i++)
            if (equipped[i] is { WasCollected: false } item && item._itemId == SpearItem) return true;
        return false;
    }

    private static void Raise(VailActor actor, Il2CppSystem.Type type, float atLeast)
    {
        var stat = actor.GetStat(type);
        if (stat is null || stat.WasCollected) return;
        var wanted = Math.Min(atLeast, stat.GetMax());
        if (stat.Sample() < wanted) stat.SetCurrentValue(wanted);
    }

    // A family's own search target, as the game's parties place them. Returns what went wrong, or null.
    private static string Mark(Vector3 place, int family, float minutes)
    {
        var events = SingletonBehaviour<VailWorldEvents>._instance;
        var prefab = events is null || events.WasCollected || !events ? null : events._searchTargetPrefab;
        var sim = VailWorldSimulation._instance;
        if (prefab is null || prefab.WasCollected || !prefab || sim is null || !sim) return "the game's search target is not loaded";
        if (Places.Count >= MaximumPlaces)
        {
            Remove(Places[0].Object);
            Places.RemoveAt(0);
        }
        var mark = UnityEngine.Object.Instantiate(prefab, place, Quaternion.identity);
        mark.name = "Modstoke search target " + family;
        // Game hours are 60 real minutes a day by default; the mark is ours to remove either way.
        mark.Initialize(family, (VailActorTypeId)0, sim.TimeInHours, 12f, -1);
        Keep(mark.gameObject, minutes * 60f);
        return null;
    }

    private static void Keep(GameObject target, float seconds) => Places.Add((target, Time.unscaledTime + seconds));

    private static void Remove(GameObject target)
    {
        if (target is not null && !target.WasCollected && target) UnityEngine.Object.Destroy(target);
    }

    // A started throw takes its aim and load; a load the weapon can't take leaves the throw as the game's own.
    private static NpcActionResult Loose(VailActor actor, int item, NpcAim? aim, NpcLoad? load, NpcActionResult started, float metres, int target,
        PlayerKey player)
    {
        if (aim is { } wanted) Hold(actor, item, wanted);
        var own = item == SpearItem ? "spear" : "rock";
        if (load is not { } carried)
        {
            Thrown(actor, item, own, metres, target, player);
            return started;
        }
        var refused = Load(actor, item, carried);
        Thrown(actor, item, refused == null ? carried.Name : own, metres, target, player);
        return refused == null ? started with { Detail = started.Detail + " with a " + carried.Name }
            : started with { Detail = started.Detail + " with its own " + own + " (no " + carried.Name + ": " + refused + ")" };
    }

    private static RangedWeapon HeldWeapon(VailActor actor, int item)
    {
        var held = actor.GetEquippedObject(item, false);
        var weapon = held is null || held.WasCollected || !held ? null : held.GetComponent<RangedWeapon>();
        return weapon is null || weapon.WasCollected || !weapon ? null : weapon;
    }

    private static void Hold(VailActor actor, int item, NpcAim aim)
    {
        var weapon = HeldWeapon(actor, item);
        if (weapon == null) return;
        foreach (var existing in Aims)
            if (existing.Weapon.Pointer == weapon.Pointer) { Restore(existing); Aims.Remove(existing); break; }
        Aims.Add(new HeldAim
        {
            Weapon = weapon, Until = Time.unscaledTime + AimHoldSeconds, MaxAdjust = weapon._vailMaxAngleAdjust, Pitch = weapon._vailPitchAim,
            Variation = weapon._vailAngleVariation, Lead = weapon._vailShotLeadPerMeter, Vertical = weapon._vailVerticalAdjustAngle,
            VerticalByDistance = weapon._vailVerticalAdjustByDist
        });
        if (!float.IsNaN(aim.MaxAdjustDegrees)) weapon._vailMaxAngleAdjust = Math.Clamp(aim.MaxAdjustDegrees, 0, 90);
        if (!float.IsNaN(aim.PitchDegrees)) weapon._vailPitchAim = Math.Clamp(aim.PitchDegrees, 0, 60);
        if (!float.IsNaN(aim.SpreadDegrees)) weapon._vailAngleVariation = Math.Clamp(aim.SpreadDegrees, 0, 30);
        if (!float.IsNaN(aim.LeadPerMetre)) weapon._vailShotLeadPerMeter = Math.Clamp(aim.LeadPerMetre, 0, 0.2f);
        if (!float.IsNaN(aim.VerticalDegrees)) weapon._vailVerticalAdjustAngle = Math.Clamp(aim.VerticalDegrees, -45, 45);
        if (!float.IsNaN(aim.VerticalDegreesPerMetre)) weapon._vailVerticalAdjustByDist = Math.Clamp(aim.VerticalDegreesPerMetre, -3, 3);
    }

    // The weapon belongs to a pooled actor that another NPC will wear later: it always gets its own numbers back.
    private static void Restore(HeldAim held)
    {
        var weapon = held.Weapon;
        if (weapon is null || weapon.WasCollected || !weapon) return;
        weapon._vailMaxAngleAdjust = held.MaxAdjust;
        weapon._vailPitchAim = held.Pitch;
        weapon._vailAngleVariation = held.Variation;
        weapon._vailShotLeadPerMeter = held.Lead;
        weapon._vailVerticalAdjustAngle = held.Vertical;
        weapon._vailVerticalAdjustByDist = held.VerticalByDistance;
    }

    private static bool Walkable(VailActor actor, Vector3 position)
    {
        using var capture = Timings.MeasureCapture("Npc.Reach.NavMesh");
        return AiUtilities.IsNearNavMesh(position, 2.5f, actor.GetNavGraphMask(), 3f);
    }

    private static AiPlayer Player(PlayerKey key)
    {
        // The NPC pass refreshes the players five times a second; only without it is that done here.
        var now = Time.unscaledTime;
        if (now - AiPlayers.RefreshedAt > 0.3f || now < AiPlayers.RefreshedAt) AiPlayers.Refresh();
        foreach (var player in AiPlayers.All)
            if (player.Key == key) return player;
        return null;
    }

    private static bool Ready(NpcScope scope, out NpcActionResult early)
    {
        early = default;
        if (!GameplayAuthority.IsAuthority) early = Result(NpcActionStatus.NotAuthority, "only the host or server moves NPCs");
        else if (!GameRuntime.IsWorldLoaded || VailWorldSimulation._instance is not { WasCollected: false } sim || !sim)
            early = Result(NpcActionStatus.NoWorld, null);
        else if (!scope.IsNpc && !scope.IsFamily) early = Result(NpcActionStatus.NoScope, "name one NPC or one family");
        else return true;
        return false;
    }

    private static bool Spend()
    {
        var frame = Time.frameCount;
        if (frame != _frame) { _frame = frame; _started = 0; }
        return _started++ < MaximumPerFrame;
    }

    private static NpcActionResult Result(NpcActionStatus status, string detail) => new(status, 0, detail);

    private static NpcActionResult Fault(Exception error)
    {
        GameplayRuntime.ReportHandler("npc action", error);
        return Result(NpcActionStatus.Failed, error.GetType().Name + ": " + error.Message);
    }

    private static NpcActionResult Note(string action, NpcScope scope, NpcActionResult result)
    {
        if (result.Ok) _done++; else _refused++;
        var record = new NpcActionRecord(Time.time, action, scope, result);
        Records[_records++ % MaximumRecords] = record;
        if (scope.IsNpc && scope.Id != 0) LastByNpc[scope.Id] = record;
        return result;
    }

    private static string F(float value) => value.ToString("0.#", CultureInfo.InvariantCulture);
}
