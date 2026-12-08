// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using Construction;
using Modstoke.Loader;
using global::Sons.Ai.Vail;
using UnityEngine;

namespace Modstoke.Sons.Npc;

/// <summary>Which body and animations an NPC has, as its type gives them.</summary>
public enum NpcRig : byte { Unknown, Male, Named, Heavy, Fat, Female, Muddy, Mutant, Other }

public static partial class NpcActions
{
    private const float BorrowLeaveSeconds = 3f, BorrowStaySeconds = 20f, LoanCheckSeconds = 0.25f;
    private static readonly List<Loan> Borrowed = new();
    private static readonly HashSet<(string Group, NpcRig Rig)> RefusedLoans = new();
    private static float _nextLoanCheck;

    // A group run by an NPC whose own list lacks it. Run is the group it runs (the borrowed one or its reaching copy);
    // with a target, the run is getting somewhere while the target loses health.
    private sealed class Loan
    {
        internal int Npc;
        internal string Group;
        internal IntPtr Run;
        internal NpcRig Rig;
        internal Structure Target;
        internal float Started, Progress, Health;
        internal bool Left;
    }

    /// <summary>The NPC's rig, from its type.</summary>
    public static bool TryReadRig(int npcId, out NpcRig rig)
    {
        rig = NpcRig.Unknown;
        if (!NpcDirectory.TryGet(npcId, out var npc)) return false;
        rig = RigOf((VailActorTypeId)npc.TypeId);
        return true;
    }

    internal static NpcRig RigOf(VailActorTypeId type) => type switch
    {
        VailActorTypeId.Carl or VailActorTypeId.Andy or VailActorTypeId.Danny or VailActorTypeId.Billy or VailActorTypeId.PaintedMale => NpcRig.Male,
        VailActorTypeId.Brandy or VailActorTypeId.Crystal or VailActorTypeId.Destiny or VailActorTypeId.Angel or VailActorTypeId.PaintedFemale
            or VailActorTypeId.Elise => NpcRig.Female,
        VailActorTypeId.Frank or VailActorTypeId.Henry or VailActorTypeId.Igor or VailActorTypeId.Eddy or VailActorTypeId.Greg => NpcRig.Named,
        VailActorTypeId.HeavyMale => NpcRig.Heavy,
        VailActorTypeId.FatMale or VailActorTypeId.FatFemale => NpcRig.Fat,
        VailActorTypeId.MuddyMale or VailActorTypeId.MuddyFemale => NpcRig.Muddy,
        VailActorTypeId.Fingers or VailActorTypeId.Twins or VailActorTypeId.MrPuffy or VailActorTypeId.MissPuffy or VailActorTypeId.Baby
            or VailActorTypeId.Armsy or VailActorTypeId.Legsy or VailActorTypeId.Holey or VailActorTypeId.BossMutant or VailActorTypeId.Demon
            or VailActorTypeId.DemonBoss or VailActorTypeId.FacelessMale or VailActorTypeId.PuffyBossMale or VailActorTypeId.PuffyBossFemale => NpcRig.Mutant,
        _ => NpcRig.Other
    };

    /// <summary>Runs one of the game's groups, borrowing it from another rig when the NPC's own list lacks it.</summary>
    /// <param name="needs">Animator parameters the group's moves set (from the game's data); a rig whose animator
    /// lacks one is refused, so nothing is asked that its body cannot play.</param>
    /// <remarks>
    /// A group is borrowed only from a rig that has been near a player this world (its lists are read then). A borrowed
    /// run is watched: one the NPC has not taken up within 3 s is stopped with a step back and that group is refused to
    /// that rig for the session, since its body cannot run it; one still running after 20 s with nothing to show for it
    /// is stepped back and may be asked again.
    /// </remarks>
    public static NpcActionResult Borrow(NpcScope scope, string group, bool force = false, float reach = 0, params string[] needs)
        => Each("borrow " + group, scope, actor =>
        {
            if (NpcBehaviours.TryFind(actor, group, out var own)) return StartGroup(actor, own, group, null, force, reach);
            if (RefuseLoan(actor, group, needs, out var borrowed) is { } why) return Result(NpcActionStatus.NoBehaviour, why);
            var result = StartGroup(actor, borrowed, group, null, force, reach);
            if (result.Ok) Lend(actor, borrowed, reach > 0 ? NpcBehaviours.Reach(borrowed, reach) : borrowed, null);
            return result;
        });

    // Why this NPC may not borrow the group, or null when it may.
    private static string RefuseLoan(VailActor actor, string group, string[] needs, out Group borrowed)
    {
        borrowed = null;
        var rig = RigOf(actor.TypeId);
        if (RefusedLoans.Contains((group, rig))) return group + " stalled on a " + rig + " before; refused this session";
        if (!NpcBehaviours.TryIndex(group, out borrowed)) return "no rig near a player lists " + group + " yet";
        if (needs is not { Length: > 0 }) return null;
        var have = NpcBehaviours.Parameters(actor);
        foreach (var need in needs)
            if (have == null || !have.Contains(need)) return "its rig lacks " + need;
        return null;
    }

    private static void Lend(VailActor actor, Group borrowed, Group run, Structure target)
    {
        var now = Time.unscaledTime;
        Borrowed.Add(new Loan
        {
            Npc = actor._worldSimUniqueId, Group = borrowed.name, Run = run.Pointer, Rig = RigOf(actor.TypeId), Target = target, Started = now,
            Progress = now, Health = target is null ? 1f : StructureEvents.HealthOf(target)
        });
    }

    // Four times a second while anything is lent. A run the NPC never took up is its body's fault and the rig is refused
    // the group; a run that stopped getting anywhere is only stepped out of.
    private static void WatchBorrowed()
    {
        var time = Time.unscaledTime;
        if (time < _nextLoanCheck) return;
        _nextLoanCheck = time + LoanCheckSeconds;
        using var capture = Timings.MeasureCapture("Npc.Actions.Loans");
        for (var i = Borrowed.Count - 1; i >= 0; i--)
        {
            var loan = Borrowed[i];
            var actor = NpcDirectory.FindActor(loan.Npc);
            if (actor == null || actor.IsDead())
            {
                Borrowed.RemoveAt(i);
                continue;
            }
            var group = actor._activeGroup;
            var running = group is not null && !group.WasCollected && group.Pointer == loan.Run;
            if (running) loan.Left = true;
            else if (loan.Left)
            {
                Borrowed.RemoveAt(i);
                continue;
            }
            if (running && loan.Target is not null)
            {
                var health = StructureEvents.HealthOf(loan.Target);
                if (health < loan.Health) (loan.Health, loan.Progress) = (health, time);
            }
            var never = !loan.Left && time - loan.Started > BorrowLeaveSeconds;
            if (!never && !(running && time - loan.Progress > BorrowStaySeconds)) continue;
            Borrowed.RemoveAt(i);
            if (never) RefusedLoans.Add((loan.Group, loan.Rig));
            var back = StepBack(NpcScope.Npc(loan.Npc));
            RuntimeEntryPoint.LogSource?.LogInfo("[Npc] borrowed " + loan.Group + " on npc " + loan.Npc + " (" + loan.Rig + ") "
                + (never ? "was never taken up; stepped back (" + back.Status + "); refused to that rig this session"
                    : "ran " + BorrowStaySeconds + " s with nothing to show; stepped back (" + back.Status + ")"));
        }
    }

    private static void ResetBorrowed()
    {
        Borrowed.Clear();
        RefusedLoans.Clear();
        _nextLoanCheck = 0;
    }
}
