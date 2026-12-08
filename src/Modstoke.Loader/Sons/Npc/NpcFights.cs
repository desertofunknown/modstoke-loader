// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using HarmonyLib;
using Modstoke.Loader;
using Modstoke.Sons.Gameplay;
using global::Sons.Ai.Vail;
using Vector3 = System.Numerics.Vector3;

namespace Modstoke.Sons.Npc;

/// <summary>One NPC's hit on another, as the authority resolved it.</summary>
/// <param name="Amount">Health the hit removed.</param>
/// <param name="How">melee, ranged, explosion or other, as the game typed the impact.</param>
/// <param name="Metres">Between the two when the hit landed.</param>
public readonly record struct NpcHit(int AttackerId, int AttackerType, int AttackerFamily, int VictimId, int VictimType, int VictimFamily,
    float Amount, bool Killed, string How, Vector3 Position, float Metres)
{
    public NpcKind AttackerKind => NpcDirectory.KindOf(AttackerType);
    public NpcKind VictimKind => NpcDirectory.KindOf(VictimType);
}

/// <summary>Hits between NPCs: cannibals and mutants fighting each other, or anything else the game lets one NPC hit.</summary>
/// <remarks>
/// Authority only, game thread. An observer on <c>VailActor.ServerProcessImpact</c>, the same place <see cref="CombatEvidence"/>
/// reads player hits, taking the ones no player dealt and whose source stimulus belongs to another actor (a melee
/// swing arrives with the attacker's own stimulus). A hit the game gives no source for is not told. Events are raised
/// on the next NPC tick, as deaths are. Fights only happen between full actors near a player: the offscreen
/// simulation has none. <c>ai.fights</c> lists the last hits.
/// </remarks>
public static class NpcFights
{
    private const int MaximumQueued = 64, MaximumRecent = 48;
    private static readonly List<NpcHit> Queued = new();
    private static readonly NpcHit[] Kept = new NpcHit[MaximumRecent];
    private static int _recent;
    private static long _hurt, _killed, _unsourced;

    private sealed class Before
    {
        internal float Health;
        internal bool Dead, HasHealth;
        internal int Attacker, AttackerType, AttackerFamily;
        internal UnityEngine.Vector3 From;
        internal string How;
    }

    /// <summary>An NPC lost health to another NPC's hit (authority).</summary>
    public static event Action<NpcHit> HurtByNpc;

    /// <summary>An NPC died of another NPC's hit (authority). The same hit was told as <see cref="HurtByNpc"/> first.</summary>
    public static event Action<NpcHit> KilledByNpc;

    /// <summary>Hits that hurt and hits that killed since the game started, and hits with no attacker to name.</summary>
    public static (long Hurt, long Killed, long Unsourced) Counts => (_hurt, _killed, _unsourced);

    /// <summary>The last hits, oldest first.</summary>
    public static IReadOnlyList<NpcHit> Recent
    {
        get
        {
            var count = Math.Min(_recent, MaximumRecent);
            var list = new NpcHit[count];
            for (var i = 0; i < count; i++) list[i] = Kept[(_recent - count + i) % MaximumRecent];
            return list;
        }
    }

    internal static void Install(HarmonyLib.Harmony harmony, Action<string> warning)
    {
        try
        {
            var process = AccessTools.Method(typeof(VailActor), nameof(VailActor.ServerProcessImpact))
                ?? throw new MissingMethodException(nameof(VailActor), nameof(VailActor.ServerProcessImpact));
            harmony.Patch(process, prefix: new HarmonyMethod(typeof(NpcFights), nameof(BeforeImpact)) { priority = HarmonyLib.Priority.Last },
                postfix: new HarmonyMethod(typeof(NpcFights), nameof(AfterImpact)) { priority = HarmonyLib.Priority.Last });
        }
        catch (Exception error)
        {
            warning?.Invoke("Fights between NPCs are not followed: " + error.Message);
        }
    }

    internal static void Raise()
    {
        if (Queued.Count == 0) return;
        var hits = Queued.ToArray();
        Queued.Clear();
        using var timing = Timings.MeasureCapture("Npc.Fights");
        foreach (var hit in hits)
        {
            Raise(HurtByNpc, hit);
            if (hit.Killed) Raise(KilledByNpc, hit);
        }
    }

    internal static void Reset() => Queued.Clear();

    internal static void WarmListeners()
    {
        Warmup.Listeners(HurtByNpc);
        Warmup.Listeners(KilledByNpc);
    }

    internal static void Describe(List<string> lines, int count)
    {
        lines.Add("fights between NPCs: " + _hurt + " hit(s) that hurt, " + _killed + " that killed, " + _unsourced + " with no attacker named");
        var last = Recent;
        for (var i = Math.Max(0, last.Count - count); i < last.Count; i++)
        {
            var hit = last[i];
            lines.Add("  npc " + hit.AttackerId + " " + (VailActorTypeId)hit.AttackerType + Family(hit.AttackerFamily) + " -> npc " + hit.VictimId + " "
                + (VailActorTypeId)hit.VictimType + Family(hit.VictimFamily) + ": " + hit.How + ", " + F(hit.Amount) + " health at " + F(hit.Metres)
                + " m" + (hit.Killed ? ", killed" : ""));
        }
    }

    private static string Family(int family) => family == 0 ? "" : " (family " + family + ")";

    // fromPlayer (15) and fromPlayerTrap (16) as ServerProcessImpact's callers set them; sourceStimuli is argument 3.
    private static void BeforeImpact(VailActor __instance, MonoBehaviourStimuli __3, ImpactType __5, bool __15, bool __16, bool __runOriginal,
        out Before __state)
    {
        __state = null;
        if (!__runOriginal || __15 || __16 || __instance is null || __instance.WasCollected || !GameplayAuthority.IsAuthority) return;
        try
        {
            var source = __3 is null || __3.WasCollected || !__3 ? null : __3._parentActor;
            if (source is null || source.WasCollected || !source || source.Pointer == __instance.Pointer)
            {
                _unsourced++;
                return;
            }
            __state = new Before
            {
                Dead = __instance._isDead, Attacker = source._worldSimUniqueId, AttackerType = (int)source._id, AttackerFamily = source.FamilyId,
                From = source.transform.position,
                How = __5 switch
                {
                    ImpactType.Melee => "melee",
                    ImpactType.Projectile => "ranged",
                    ImpactType.Explosion => "explosion",
                    _ => "other"
                }
            };
            __state.HasHealth = CombatEvidence.TryHealth(__instance, out __state.Health);
        }
        catch (Exception error)
        {
            __state = null;
            GameplayRuntime.ReportHandler("npc fights", error);
        }
    }

    private static void AfterImpact(VailActor __instance, Before __state)
    {
        if (__state == null || __instance is null || __instance.WasCollected) return;
        try
        {
            using var _ = Timings.MeasureCapture("Npc.Fights.Hook");
            var hasHealth = CombatEvidence.TryHealth(__instance, out var health) && __state.HasHealth;
            var removed = hasHealth ? Math.Max(0, __state.Health - health) : 0;
            var died = !__state.Dead && (__instance._isDead || hasHealth && __state.Health > 0 && health <= 0);
            if (removed <= 0 && !died) return;
            var at = __instance.transform.position;
            var hit = new NpcHit(__state.Attacker, __state.AttackerType, __state.AttackerFamily, __instance._worldSimUniqueId, (int)__instance._id,
                __instance.FamilyId, removed, died, __state.How, new Vector3(at.x, at.y, at.z), UnityEngine.Vector3.Distance(at, __state.From));
            _hurt++;
            if (died) _killed++;
            Kept[_recent++ % MaximumRecent] = hit;
            if (Queued.Count < MaximumQueued && (HurtByNpc != null || KilledByNpc != null)) Queued.Add(hit);
        }
        catch (Exception error) { GameplayRuntime.ReportHandler("npc fights", error); }
    }

    private static void Raise(Action<NpcHit> handlers, NpcHit hit)
    {
        if (handlers == null) return;
        foreach (var handler in handlers.GetInvocationList())
        {
            try { ((Action<NpcHit>)handler)(hit); }
            catch (Exception error) { GameplayRuntime.ReportHandler("npc fights", error); }
        }
    }

    private static string F(float value) => value.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture);
}
