// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using HarmonyLib;
using Modstoke.Loader;
using Modstoke.Sons.Gameplay;
using global::Sons.Ai.Vail;
using global::Sons.Ai.Vail.StimuliTypes;
using global::Sons.Gameplay;
using global::Sons.Gameplay.CarryBody;
using Vector3 = System.Numerics.Vector3;

namespace Modstoke.Sons.Npc;

/// <summary>What happened to a dead NPC's body.</summary>
public enum NpcBodyChange : byte
{
    /// <summary>A player picked it up; <see cref="NpcBodyEvent.Player"/> carries it.</summary>
    Carried,
    /// <summary>The player carrying it put it down or threw it, at <see cref="NpcBodyEvent.Position"/>.</summary>
    Dropped,
    /// <summary>It burned away, leaving bones.</summary>
    Burned,
    /// <summary>The game took it out of the world: cleared after a while or when far from everyone.</summary>
    Gone
}

/// <param name="Player">Who carried or dropped it; for Burned, who set the fire when <see cref="NpcFire"/> knows; invalid otherwise.</param>
public readonly record struct NpcBodyEvent(NpcBodyChange Change, int NpcId, int TypeId, int FamilyId, Vector3 Position, PlayerKey Player);

/// <summary>A dead NPC's body as it lies now.</summary>
/// <param name="Chest">Where the game's fire has to reach it to burn it: the chest, or the hip on a heavy or a fat one.</param>
/// <param name="Ground">The ground under <paramref name="Chest"/>, where a fire laid for him stands.</param>
/// <param name="Mourned">It carries what the game's mourning looks for. Heavies' and the faceless' bodies do not, so nobody
/// mourns them of the game's own accord.</param>
/// <param name="Burning">It is burning now; in some 35 s it is bones.</param>
public readonly record struct NpcBody(int NpcId, int TypeId, int FamilyId, Vector3 Position, Vector3 Chest, Vector3 Ground, bool Mourned, bool Burning);

/// <summary>Dead NPCs' bodies: carried off by a player, put down again, burned to bones, or gone from the world.</summary>
/// <remarks>
/// Authority only, game thread. A body is the dead actor itself, so it keeps the NPC's id. Picking one up takes the
/// actor out of the world while it is carried, which is told as Carried and not as Gone; put down, it is followed again
/// where it lies. Events are raised on the next NPC tick. <c>ai.bodies</c> lists the last ones.
/// </remarks>
public static class NpcBodies
{
    private const float BurnSeconds = 90f, SweepSeconds = 1f, SettleSeconds = 5f, OverSeconds = 60f;
    private const int MaximumRecent = 24, MaximumQueued = 32, MaximumWatched = 48;
    // The terrain and the default layer: what a body lies on, and not the body itself.
    private const int GroundLayers = 1 << 26 | 1;
    private static readonly Dictionary<int, (PlayerKey Player, NpcInfo Body)> Held = new();
    private static readonly Dictionary<int, (PlayerKey Player, float At)> Burning = new();
    private static readonly List<NpcBodyEvent> Queued = new();
    // Dead actors still lying in the world, by id: the game's registry lets them go long before the body does.
    private static readonly Dictionary<int, (VailActor Actor, NpcInfo Body)> Lying = new();
    // Bodies just put down, until the game shows them again where they landed.
    private static readonly Dictionary<int, (VailActor Actor, NpcInfo Body, float Until)> Settling = new();
    // Bodies told burned or gone: one followed two ways is told once.
    private static readonly Dictionary<int, float> Over = new();
    private static readonly List<int> Ended = new();
    private static float _nextSweep;
    private static readonly NpcBodyEvent[] Kept = new NpcBodyEvent[MaximumRecent];
    private static int _recent;

    /// <summary>A body was carried, dropped, burned away or taken out of the world (authority).</summary>
    public static event Action<NpcBodyEvent> Changed;

    /// <summary>The last body events, oldest first.</summary>
    public static IReadOnlyList<NpcBodyEvent> Recent
    {
        get
        {
            var count = Math.Min(_recent, MaximumRecent);
            var list = new NpcBodyEvent[count];
            for (var i = 0; i < count; i++) list[i] = Kept[(_recent - count + i) % MaximumRecent];
            return list;
        }
    }

    internal static void Install(HarmonyLib.Harmony harmony, Action<string> warning)
    {
        try
        {
            var hide = AccessTools.Method(typeof(CarryBody), nameof(CarryBody.HideDeadActor))
                ?? throw new MissingMethodException(nameof(CarryBody), nameof(CarryBody.HideDeadActor));
            var drop = AccessTools.Method(typeof(CarryBody), nameof(CarryBody.DropBodyServerOrOffline))
                ?? throw new MissingMethodException(nameof(CarryBody), nameof(CarryBody.DropBodyServerOrOffline));
            harmony.Patch(hide, prefix: new HarmonyMethod(typeof(NpcBodies), nameof(BeforeCarried)));
            harmony.Patch(drop, prefix: new HarmonyMethod(typeof(NpcBodies), nameof(BeforeDropped)));
        }
        catch (Exception error)
        {
            warning?.Invoke("Carried bodies are not followed: " + error.Message);
        }
    }

    /// <summary>The body of a dead NPC that still lies in the world, near a player.</summary>
    public static bool TryRead(int npcId, out NpcBody body)
    {
        body = default;
        if (!GameplayAuthority.IsAuthority || !GameRuntime.IsWorldLoaded) return false;
        try
        {
            var actor = Find(npcId);
            if (actor == null) return false;
            var dead = actor._deadObject;
            var at = actor.transform.position;
            var burnable = Live(dead) ? dead.GetComponentInChildren<BurnableBody>(true) : null;
            var chest = Live(burnable) ? burnable.transform.position : at;
            var ground = UnityEngine.Physics.Raycast(chest + UnityEngine.Vector3.up, UnityEngine.Vector3.down, out var hit, 4f, GroundLayers)
                ? hit.point : chest + UnityEngine.Vector3.down * 0.2f;
            var mourned = Live(dead) && dead.GetComponentInChildren<DeadBodyCannibalStimuli>(true) is { WasCollected: false } stimulus && stimulus;
            var family = actor.FamilyId != 0 ? actor.FamilyId : NpcDirectory.TryGet(npcId, out var known) ? known.FamilyId : 0;
            body = new NpcBody(npcId, (int)actor._id, family, new Vector3(at.x, at.y, at.z), new Vector3(chest.x, chest.y, chest.z),
                new Vector3(ground.x, ground.y, ground.z), mourned, Burns(actor, burnable) || Burning.ContainsKey(npcId));
            return true;
        }
        catch (Exception error)
        {
            GameplayRuntime.ReportHandler("npc bodies", error);
            return false;
        }
    }

    /// <summary>Sets a dead NPC's body burning where it lies, as the game's fire does when it reaches one.</summary>
    /// <remarks>The game's own burn, so it ends in the same bones every client sees. Like any fire with no player behind
    /// it, <see cref="NpcFire"/> names nobody for it.</remarks>
    public static NpcActionResult Ignite(int npcId)
    {
        if (!GameplayAuthority.IsAuthority) return new NpcActionResult(NpcActionStatus.NotAuthority, 0, "only the host or server burns bodies");
        if (!GameRuntime.IsWorldLoaded) return new NpcActionResult(NpcActionStatus.NoWorld, 0, null);
        try
        {
            var actor = Find(npcId);
            if (actor == null) return new NpcActionResult(NpcActionStatus.NoTarget, 0, "no body of npc " + npcId + " lies near a player");
            var dead = actor._deadObject;
            var burnable = Live(dead) ? dead.GetComponentInChildren<BurnableBody>(true) : null;
            if (Burns(actor, burnable)) return new NpcActionResult(NpcActionStatus.Done, 1, "it is burning already");
            using var capture = Timings.MeasureCapture("Npc.Bodies");
            actor.IgniteBody(true);
            return Burns(actor, burnable) ? new NpcActionResult(NpcActionStatus.Done, 1, "set burning")
                : new NpcActionResult(NpcActionStatus.Refused, 0, "the game did not set it burning");
        }
        catch (Exception error)
        {
            GameplayRuntime.ReportHandler("npc bodies", error);
            return new NpcActionResult(NpcActionStatus.Failed, 0, error.GetType().Name + ": " + error.Message);
        }
    }

    // A body's actor: one the directory still follows, or one it let go that still lies where it fell.
    internal static VailActor Find(int id)
    {
        if (id == 0) return null;
        if (Lying.TryGetValue(id, out var lying) && !Gone(lying.Actor, id)) return lying.Actor;
        if (Settling.TryGetValue(id, out var settling) && !Gone(settling.Actor, id)) return settling.Actor;
        var actor = NpcDirectory.FindActor(id);
        return actor != null && actor.IsDead() ? actor : null;
    }

    internal static void Raise()
    {
        Sweep(UnityEngine.Time.time);
        if (Queued.Count == 0) return;
        var changes = Queued.ToArray();
        Queued.Clear();
        using var timing = Timings.MeasureCapture("Npc.Bodies");
        foreach (var change in changes)
        {
            var handlers = Changed;
            if (handlers == null) return;
            foreach (var handler in handlers.GetInvocationList())
            {
                try { ((Action<NpcBodyEvent>)handler)(change); }
                catch (Exception error) { GameplayRuntime.ReportHandler("npc bodies", error); }
            }
        }
    }

    internal static void Reset()
    {
        Held.Clear();
        Burning.Clear();
        Queued.Clear();
        Lying.Clear();
        Settling.Clear();
        Over.Clear();
    }

    internal static void WarmListeners() => Warmup.Listeners(Changed);

    internal static void Describe(List<string> lines, int count)
    {
        lines.Add("bodies: " + Lying.Count + " lying where they fell, " + Held.Count + " carried now, " + Settling.Count + " just put down, " + Burning.Count
            + " burning");
        var last = Recent;
        for (var i = Math.Max(0, last.Count - count); i < last.Count; i++)
        {
            var body = last[i];
            lines.Add("  " + body.Change.ToString().ToLowerInvariant() + ": npc " + body.NpcId + " " + (VailActorTypeId)body.TypeId
                + (body.FamilyId != 0 ? " of family " + body.FamilyId : "") + (body.Player.IsValid ? ", player " + body.Player : ""));
        }
    }

    // From NpcFire: a dead body caught fire.
    internal static void Lit(int npc, PlayerKey player)
    {
        if (npc == 0) return;
        if (Burning.Count > 64) Burning.Clear();
        Burning[npc] = (player, UnityEngine.Time.time);
    }

    // From the directory: a dead actor left its list. The body lies there until its object goes or is given to another NPC.
    // A body put down goes back into the game's list and leaves it again, by then without the family the actor had
    // alive: it stays one entry, with the family it was carried with.
    internal static void Watch(VailActor actor, NpcInfo body)
    {
        if (Held.ContainsKey(body.Id)) return;
        if (Lying.Remove(body.Id, out var lying) && body.FamilyId == 0) body = body with { FamilyId = lying.Body.FamilyId };
        if (Settling.Remove(body.Id, out var settling) && body.FamilyId == 0) body = body with { FamilyId = settling.Body.FamilyId };
        if (Gone(actor, body.Id) || Lying.Count >= MaximumWatched)
        {
            Left(body);
            return;
        }
        Lying[body.Id] = (actor, body);
    }

    private static bool Gone(VailActor actor, int id)
        => actor is null || actor.WasCollected || !actor || !actor.gameObject.activeInHierarchy || actor._worldSimUniqueId != id;

    private static bool Live(UnityEngine.Object value) => value is not null && !value.WasCollected && value;

    // The burn itself says so first; the actor's own flag follows only on some paths.
    private static bool Burns(VailActor actor, BurnableBody burnable) => Live(burnable) && burnable.IsBurning || actor.IsBodyBurning();

    private static void Sweep(float now)
    {
        if (Lying.Count == 0 && Settling.Count == 0 || now < _nextSweep) return;
        _nextSweep = now + SweepSeconds;
        if (Settling.Count > 0) Settle(now);
        Ended.Clear();
        foreach (var (id, lying) in Lying)
            if (Held.ContainsKey(id) || Gone(lying.Actor, id)) Ended.Add(id);
        foreach (var id in Ended)
        {
            var body = Lying[id].Body;
            Lying.Remove(id);
            if (!Held.ContainsKey(id)) Left(body);
        }
    }

    // A body put down is followed again once the game shows it; one never shown again has gone.
    private static void Settle(float now)
    {
        Ended.Clear();
        foreach (var (id, settling) in Settling)
        {
            if (Held.ContainsKey(id)) Ended.Add(id);
            else if (!Gone(settling.Actor, id))
            {
                Lying[id] = (settling.Actor, settling.Body);
                Ended.Add(id);
            }
            else if (now >= settling.Until)
            {
                Ended.Add(id);
                Left(settling.Body);
            }
        }
        foreach (var id in Ended) Settling.Remove(id);
    }

    private static void Left(NpcInfo body)
    {
        var now = UnityEngine.Time.time;
        if (Over.TryGetValue(body.Id, out var told) && now - told < OverSeconds && now >= told) return;
        if (Over.Count > 64) Over.Clear();
        Over[body.Id] = now;
        if (Burning.Remove(body.Id, out var fire) && now - fire.At <= BurnSeconds && now >= fire.At)
        {
            Tell(NpcBodyChange.Burned, body, fire.Player);
            return;
        }
        Tell(NpcBodyChange.Gone, body, default);
    }

    private static void BeforeCarried(CarryBody __instance, VailActor __0)
    {
        if (!GameplayAuthority.IsAuthority || __0 is null || __0.WasCollected || !__0) return;
        try
        {
            var id = __0._worldSimUniqueId;
            if (id == 0) return;
            var at = __0.transform.position;
            var body = new NpcInfo(id, (int)__0._id, NpcDirectory.KindOf(__0._id), __0.FamilyId, true, true, new Vector3(at.x, at.y, at.z));
            var player = Carrier(__instance, at);
            if (Held.Count > 32) Held.Clear();
            Held[id] = (player, body);
            Tell(NpcBodyChange.Carried, body, player);
        }
        catch (Exception error) { GameplayRuntime.ReportHandler("npc bodies", error); }
    }

    private static void BeforeDropped(CarryBody __instance, UnityEngine.Vector3 __0)
    {
        if (!GameplayAuthority.IsAuthority || __instance is null || __instance.WasCollected || !__instance) return;
        try
        {
            var actor = __instance._deadBodyActor;
            var id = actor is not null && !actor.WasCollected && actor ? actor._worldSimUniqueId : 0;
            if (id == 0 || !Held.Remove(id, out var held))
            {
                // A body picked up before anything watched: told with what the carrier's copy holds.
                if (id == 0) return;
                held = (Carrier(__instance, __0), new NpcInfo(id, (int)actor._id, NpcDirectory.KindOf(actor._id), actor.FamilyId, true, true, default));
            }
            var body = held.Body with { Position = new Vector3(__0.x, __0.y, __0.z) };
            Tell(NpcBodyChange.Dropped, body, held.Player);
            if (Settling.Count < MaximumWatched) Settling[id] = (actor, body, UnityEngine.Time.time + SettleSeconds);
            else Left(body);
        }
        catch (Exception error) { GameplayRuntime.ReportHandler("npc bodies", error); }
    }

    private static PlayerKey Carrier(CarryBody carry, UnityEngine.Vector3 near)
    {
        if (carry is not null && !carry.WasCollected && carry)
        {
            if (carry.IsLocalPlayer() && GameplayAuthority.TryGetLocalKey(out var local)) return local;
            if (AiPlayers.TryFindHolder(carry.transform, out var holder)) return holder;
        }
        return AiPlayers.TryFindNearest(near, 4f, out var nearest) ? nearest : default;
    }

    private static void Tell(NpcBodyChange change, NpcInfo body, PlayerKey player)
    {
        var told = new NpcBodyEvent(change, body.Id, body.TypeId, body.FamilyId, body.Position, player);
        Kept[_recent++ % MaximumRecent] = told;
        if (Changed != null && Queued.Count < MaximumQueued) Queued.Add(told);
    }
}
