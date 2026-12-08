// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using Modstoke.Sons.Gameplay;
using global::Sons.Ai.Vail;
using UnityEngine;

namespace Modstoke.Sons.Npc;

/// <summary>What a full actor is doing now, as the game's own AI names it.</summary>
/// <param name="Group">The group whose thought it is acting on; null between thoughts.</param>
/// <param name="Scared">The game's own "is scared" (it shows on the face and in the walk).</param>
/// <param name="Fighting">In one of the game's combat-aware states.</param>
/// <param name="State">The game's name of its state, such as World, Combat, Injured or Captured.</param>
/// <param name="WaterDepth">How deep it stands in water, in metres.</param>
public readonly record struct NpcActivity(string Group, string Thought, bool Scared, bool Fighting, float Fear, float Anger, string State = null,
    float WaterDepth = 0)
{
    /// <summary>Tied up by cannibals (a mutant on a stake in a village).</summary>
    public bool Captive => string.Equals(State, "Captured", StringComparison.Ordinal);
}

// The calm half of the actions: an NPC that comes to look instead of to fight.
public static partial class NpcActions
{
    // The walk that stops well short of the enemy, then the stand and watch, by rig: regular males, heavies, females.
    // Some of these groups hold other thoughts too, so the one meant is named.
    private static readonly (string Group, string Thought)[] ApproachMoves =
    {
        ("CombatGetCloser", "Approach enemy"), ("HeavyCombatStalkplayer", "I should approach target"),
        ("FemaleCannibalCombatStalkplayer", "Approach target"), ("EliseStalkPlayer", "Approach target"), ("StepForwardCurious", null)
    };
    private static readonly (string Group, string Thought)[] WatchMoves =
    {
        ("CombatWatchEnemy", "I like to watch"), ("HeavyCombatStalkplayer", "I should watch"), ("CombatIdleFaceEnemy", null),
        ("PuffyWatchEnemy", null)
    };

    /// <summary>Lowers an NPC's or a family's Anger and Fear to at most these (0 to 100).</summary>
    /// <remarks>The game's attacks and throws need some anger (10 for a spear, and its attack reactions the same), so an
    /// NPC kept under that looks on instead of striking.</remarks>
    public static NpcActionResult Calm(NpcScope scope, float anger = 0, float fear = 0)
        => Each("calm", scope, actor =>
        {
            Lower(actor, Anger, Math.Clamp(anger, 0, 100));
            Lower(actor, Fear, Math.Clamp(fear, 0, 100));
            return Result(NpcActionStatus.Done, null);
        }, false);

    /// <summary>Makes an NPC or a family put away what it holds, or take it out again.</summary>
    /// <remarks>The game's own stash of everything equipped (club, torch, spear in hand). It lasts until the game next
    /// dresses the actor, or this is called with false.</remarks>
    public static NpcActionResult Stash(NpcScope scope, bool stashed = true)
        => Each(stashed ? "stash" : "unstash", scope, actor =>
        {
            actor.SetStashAllActiveEquipped(stashed);
            return Result(NpcActionStatus.Done, null);
        }, false);

    /// <summary>Makes an NPC or a family walk toward its enemy and stop well short, as a wary one does.</summary>
    /// <param name="reach">Above 0, the enemy is looked for within this many metres instead of the group's own query.</param>
    public static NpcActionResult Approach(NpcScope scope, float reach = 0)
        => Each("approach", scope, actor => StartFirst(actor, ApproachMoves, Math.Min(Math.Max(0, reach), FleeReach)));

    /// <summary>Makes an NPC or a family stand where it is and watch its enemy.</summary>
    /// <param name="reach">Above 0, the enemy is looked for within this many metres instead of the group's own query.</param>
    /// <remarks>The game's own "I like to watch", started past its mood conditions.</remarks>
    public static NpcActionResult Watch(NpcScope scope, float reach = 0)
        => Each("watch", scope, actor => StartFirst(actor, WatchMoves, Math.Min(Math.Max(0, reach), FleeReach)));

    /// <summary>What a full actor is doing now. False for one that is not near a player.</summary>
    public static bool TryReadActivity(int npcId, out NpcActivity activity)
    {
        activity = default;
        if (!GameplayAuthority.IsAuthority || !GameRuntime.IsWorldLoaded) return false;
        try
        {
            using var capture = Modstoke.Loader.Timings.MeasureCapture("Npc.Activity");
            var actor = NpcDirectory.FindActor(npcId);
            if (actor == null) return false;
            var group = actor._activeGroup;
            var thought = actor._activeThought;
            activity = new NpcActivity(group is not null && !group.WasCollected && group ? group.name : null,
                thought is not null && !thought.WasCollected ? thought._thoughtMessage : null, actor.IsScared(), actor._isCombatAware,
                actor.GetStat(Fear)?.Sample() ?? 0, actor.GetStat(Anger)?.Sample() ?? 0, actor._currentState?._name, actor.DepthInWater());
            return true;
        }
        catch (Exception error)
        {
            GameplayRuntime.ReportHandler("npc activity", error);
            return false;
        }
    }

    /// <summary>
    /// Makes the code the first action of a session runs ready while the world loads, so the frame that asks it pays
    /// for the action alone.
    /// </summary>
    internal static void Warm()
    {
        try
        {
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            _ = Fear;
            _ = Anger;
            var ready = Warmup.Prepare(typeof(NpcActions), typeof(NpcBehaviours), typeof(NpcThoughtPolicy), typeof(NpcThought), typeof(NpcTruce),
                typeof(NpcVillages), typeof(NpcDirectory), typeof(NpcRuntime), typeof(AiPlayers), typeof(AiTelemetry), typeof(CombatEvidence),
                typeof(GameplayEvents), typeof(ServerPlayerEnvironment), typeof(NpcBuild), typeof(NpcClimbPlaces), typeof(StructureEvents), typeof(WorldTrees),
                typeof(NpcFights), typeof(NpcFire), typeof(NpcBodies), typeof(HeldTools), typeof(NpcGatherings));
            NpcDirectory.WarmListeners();
            NpcGatherings.WarmListeners();
            NpcFights.WarmListeners();
            NpcFire.WarmListeners();
            NpcBodies.WarmListeners();
            Warmup.Listeners(ThrowHit);
            StructureEvents.WarmTypes();
            WarmCover();
            Warmup.Touch(typeof(Group), typeof(Thought), typeof(VailActor), typeof(VailActorManager), typeof(VailWorldSimulation),
                typeof(VailControllerBase), typeof(WorldSimActor), typeof(ConditionSet), typeof(global::Sons.Ai.AiUtilities),
                typeof(global::Sons.Weapon.RangedWeapon), typeof(global::Sons.Characters.VailWorldEvents),
                typeof(global::Sons.Ai.Vail.StimuliTypes.WallStimuli), typeof(global::Sons.Ai.Vail.StimuliTypes.StructureClimbStimuli),
                typeof(global::Sons.Ai.Vail.StimuliTypes.WindowStimuli), typeof(global::Sons.Ai.Vail.StimuliTypes.PlayerStructureStimuli),
                typeof(global::Sons.Ai.Vail.StimuliTypes.CannibalBuildStimuli), typeof(CannibalBuildData), typeof(EffigyEquip), typeof(IConstructionVailActions),
                typeof(Construction.RuntimeStructureDatabase), typeof(Construction.Structure), typeof(Construction.WallStructure),
                typeof(Construction.DefensiveWallStructure), typeof(global::Sons.TerrainDetail.TreeManager), typeof(global::Sons.TerrainDetail.WorldObjectLocator),
                typeof(Pathfinding.PathUtilities), typeof(global::Sons.Characters.VillageObject), typeof(FireSphere),
                typeof(global::Sons.Gameplay.BurnableBody), typeof(global::Sons.Ai.Vail.StimuliTypes.LightStimuli),
                typeof(global::Sons.Ai.Vail.StimuliTypes.PrayLocation), typeof(global::Sons.Ai.Vail.StimuliTypes.DeadBodyCannibalStimuli),
                typeof(global::Sons.Ai.Vail.StimuliTypes.CampFireStimuli), typeof(global::Sons.Ai.Vail.StimuliTypes.FightClubStimuli));
            if (ready > 0)
                Modstoke.Loader.RuntimeEntryPoint.LogSource?.LogInfo("NPC actions: " + ready + " methods made ready in "
                    + System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds.ToString("0", System.Globalization.CultureInfo.InvariantCulture) + " ms.");
        }
        catch (Exception error) { GameplayRuntime.ReportHandler("npc actions warm", error); }
    }

    private static NpcActionResult StartFirst(VailActor actor, (string Group, string Thought)[] moves, float reach)
    {
        var last = Result(NpcActionStatus.NoBehaviour, "its type has none of the groups for this");
        foreach (var (group, thought) in moves)
        {
            var result = Start(actor, group, thought, true, reach);
            if (result.Ok) return result;
            if (result.Status != NpcActionStatus.NoBehaviour) last = result;
        }
        return last;
    }

    private static void Lower(VailActor actor, Il2CppSystem.Type type, float atMost)
    {
        var stat = actor.GetStat(type);
        if (stat is null || stat.WasCollected) return;
        if (stat.Sample() > atMost) stat.SetCurrentValue(atMost);
    }
}
