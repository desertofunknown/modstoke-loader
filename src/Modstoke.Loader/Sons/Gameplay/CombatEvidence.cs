// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using HarmonyLib;
using Il2CppInterop.Runtime;
using Modstoke.Loader;
using global::Sons.Ai.Vail;
using global::Sons.Multiplayer;
using global::Sons.StatSystem;
using Vector3 = System.Numerics.Vector3;

namespace Modstoke.Sons.Gameplay;

/// <summary>Player hits on NPCs as the server resolves them, in single player, for a listen host's own hits and for remote ones.</summary>
/// <remarks>
/// An observer on <c>VailActor.ServerProcessImpact</c>, the one place every player hit on an AI actor passes on its
/// authority. It publishes NpcHurt when a hit lowered the actor's health and NpcKilled when it died in that call.
/// Single player and the host's own hits are LocalAuthority; a remote client's hit is ServerObserved, attributed to
/// the account the game registered for its connection. Remote hits arrive through the server's VailHitEvent callback
/// (<c>CoopServerCallbacks.OnEvent</c> calls <c>ReceivedImpactFromClient</c>), so one that <c>ServerVailHits</c> refuses
/// never reaches here. A hit nobody can be named for, such as a trap's on a server, is not published, so it can never
/// pass as the host's own. It never changes a hit.
/// Not seen: remote dismember hits and damage over time, which bypass this method.
/// </remarks>
public static class CombatEvidence
{
    [ThreadStatic] private static Remote _remote;
    private static long _hurt, _killed;

    private sealed class Remote
    {
        internal uint Connection;
        internal ulong SteamId;
        internal int Depth;
    }

    private sealed class Before
    {
        internal float Health;
        internal bool Dead, HasHealth;
        internal string Via;
    }

    public static long Hurt => _hurt;
    public static long Killed => _killed;

    internal static void Install(HarmonyLib.Harmony harmony, Action<string> warning)
    {
        try
        {
            var process = AccessTools.Method(typeof(VailActor), nameof(VailActor.ServerProcessImpact))
                ?? throw new MissingMethodException(nameof(VailActor), nameof(VailActor.ServerProcessImpact));
            var remote = AccessTools.Method(typeof(VailActor), nameof(VailActor.ReceivedImpactFromClient), new[] { typeof(VailHitEvent) })
                ?? throw new MissingMethodException(nameof(VailActor), nameof(VailActor.ReceivedImpactFromClient));
            harmony.Patch(remote, prefix: new HarmonyMethod(typeof(CombatEvidence), nameof(EnterRemote)),
                finalizer: new HarmonyMethod(typeof(CombatEvidence), nameof(LeaveRemote)));
            harmony.Patch(process, prefix: new HarmonyMethod(typeof(CombatEvidence), nameof(BeforeImpact)) { priority = HarmonyLib.Priority.Last },
                postfix: new HarmonyMethod(typeof(CombatEvidence), nameof(AfterImpact)) { priority = HarmonyLib.Priority.Last });
        }
        catch (Exception error)
        {
            warning?.Invoke("Combat evidence was not installed: " + error.Message);
        }
    }

    private static void EnterRemote(VailHitEvent __0)
    {
        var remote = _remote ??= new Remote();
        if (remote.Depth++ > 0) return;
        remote.Connection = 0;
        remote.SteamId = 0;
        var connection = __0?.RaisedBy;
        if (connection == null || connection.WasCollected) return;
        remote.Connection = connection.ConnectionId;
        // The same attribution ServerVailHits gives the request: the connection's session, else the game's registration.
        if (GameplayAuthority.TryGetKey(ServerSessions.ResolveSource(connection), out var key)) remote.SteamId = key.SteamId;
        else if (GameServerManager.GetRegisteredClient(connection, out var steam)) remote.SteamId = steam.m_SteamID;
    }

    private static Exception LeaveRemote(Exception __exception)
    {
        if (_remote != null) _remote.Depth--;
        return __exception;
    }

    // fromPlayer (15) and fromPlayerTrap (16) as ServerProcessImpact's callers set them; impactType is argument 5 and
    // the projectile's kind 6.
    private static void BeforeImpact(VailActor __instance, ImpactType __5, int __6, bool __15, bool __16, bool __runOriginal, out Before __state)
    {
        __state = null;
        if (!__runOriginal || !__15 && !__16 || __instance is null || __instance.WasCollected) return;
        __state = new Before
        {
            Dead = __instance._isDead,
            Via = __16 ? "trap" : __5 switch
            {
                ImpactType.Melee => "melee",
                ImpactType.Projectile => __6 == (int)ImpactProjectileType.NonLethal ? "nonlethal" : "ranged",
                ImpactType.Explosion => "explosion",
                _ => "other"
            }
        };
        __state.HasHealth = TryHealth(__instance, out __state.Health);
    }

    private static void AfterImpact(VailActor __instance, Before __state)
    {
        if (__state == null || __instance is null || __instance.WasCollected) return;
        try
        {
            using var _ = Timings.MeasureCapture("Gameplay.CombatEvidence");
            var hasHealth = TryHealth(__instance, out var health) && __state.HasHealth;
            var removed = hasHealth ? Math.Max(0, __state.Health - health) : 0;
            // Death can be applied after this call; health reaching zero in it is the kill all the same.
            var died = !__state.Dead && (__instance._isDead || hasHealth && __state.Health > 0 && health <= 0);
            if (removed <= 0 && !died) return;
            var remote = _remote is { Depth: > 0 } ? _remote : null;
            PlayerKey actor = default;
            var item = 0;
            if (remote != null) actor = remote.SteamId != 0 ? new PlayerKey(remote.SteamId) : default;
            else if (!GameplayAuthority.IsDedicated)
            {
                var trap = __state.Via == "trap";
                // A trap's owner isn't known on a server; in single player it can only be the player's.
                if (!trap || GameplayAuthority.Mode == GameplayMode.Offline) GameplayAuthority.TryGetLocalKey(out actor);
                if (!trap) item = GameplayFeeders.HeldItem();
            }
            if (!actor.IsValid) return;
            var position = __instance.transform.position;
            var e = new GameplayEvent
            {
                Actor = actor,
                Session = remote?.Connection ?? 0,
                Trust = remote != null ? Trust.ServerObserved : Trust.LocalAuthority,
                ItemId = item,
                ActorTypeId = (int)__instance._id,
                NodeId = (ulong)(uint)__instance.GetInstanceID(),
                Amount = removed,
                Position = new Vector3(position.x, position.y, position.z),
                Key = __state.Via
            };
            if (removed > 0)
            {
                _hurt++;
                GameplayEvents.Record(e with { Kind = GameplayEventKind.NpcHurt });
            }
            if (died)
            {
                _killed++;
                GameplayEvents.Record(e with { Kind = GameplayEventKind.NpcKilled });
            }
        }
        catch (Exception error) { GameplayRuntime.ReportHandler("combat evidence", error); }
    }

    // As native GetHealth reads it: the first stat whose exact class is HealthStat. Fields only, no stat callbacks.
    internal static bool TryHealth(VailActor actor, out float health)
    {
        health = 0;
        var owner = actor._statsManager;
        if (owner is null || owner.WasCollected || !owner) return false;
        var manager = owner._statsManager;
        if (manager is null || manager.WasCollected) return false;
        var stats = manager._stats;
        if (stats is null || stats.WasCollected) return false;
        var healthClass = Il2CppClassPointerStore<HealthStat>.NativeClassPtr;
        for (var i = 0; i < stats.Count; i++)
        {
            var stat = stats[i];
            if (stat is null || stat.WasCollected) return false;
            if (IL2CPP.il2cpp_object_get_class(stat.Pointer) != healthClass) continue;
            health = stat._currentValue;
            return float.IsFinite(health);
        }
        return false;
    }
}
