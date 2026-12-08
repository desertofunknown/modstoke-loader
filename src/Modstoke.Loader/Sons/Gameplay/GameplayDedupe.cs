// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System.Collections.Generic;

namespace Modstoke.Sons.Gameplay;

/// <summary>Which side reports each kind of action for which player, so one action reaches the bus once.</summary>
/// <remarks>
/// The rule per kind:
/// <list type="bullet">
/// <item>This machine's own player is reported by the local feeders and the game's own events (session 0). On a
/// listen host the server hooks also see the host's actions, with no remote connection; the remote feeders drop
/// those, so the host's tree, build or pickup is counted once, by the local side.</item>
/// <item>A joined player's action is reported by the server hooks when the server sees it (<see cref="ServerObserves"/>),
/// and otherwise only as a client claim. A claim of a kind the server sees is refused, so the two never add up.</item>
/// <item>The same remote action seen twice within a short time (a resent tree spawn, a pickup event repeated) is
/// one action; <see cref="First"/> keeps the first.</item>
/// <item>Remote AI hits come only from CombatEvidence; <c>ServerVailHits.Processed</c> sees the same hits and is
/// not a source.</item>
/// </list>
/// </remarks>
internal static class GameplayDedupe
{
    private const int Remembered = 1024;
    private static readonly Dictionary<(GameplayEventKind, ulong, ulong), float> Recent = new();
    private static readonly Queue<(GameplayEventKind, ulong, ulong)> Order = new();

    /// <summary>Kinds a server observes for joined players through its own hooks.</summary>
    internal static bool ServerObserves(GameplayEventKind kind) => kind is GameplayEventKind.TreeFelled
        or GameplayEventKind.NpcHurt or GameplayEventKind.NpcKilled or GameplayEventKind.StructureCompleted
        or GameplayEventKind.ItemPickedUp or GameplayEventKind.Moved or GameplayEventKind.Slept or GameplayEventKind.DaySurvived
        or GameplayEventKind.PlayerDied or GameplayEventKind.PlayerRevived or GameplayEventKind.CompanionOrderCompleted;

    /// <summary>True the first time this kind, player and node meet within <paramref name="window"/> seconds.</summary>
    internal static bool First(GameplayEventKind kind, PlayerKey actor, ulong node, float now, float window)
    {
        var key = (kind, actor.SteamId, node);
        if (Recent.TryGetValue(key, out var at) && now - at < window) return false;
        if (!Recent.ContainsKey(key))
        {
            Order.Enqueue(key);
            while (Order.Count > Remembered) Recent.Remove(Order.Dequeue());
        }
        Recent[key] = now;
        return true;
    }

    internal static void Clear()
    {
        Recent.Clear();
        Order.Clear();
    }
}
