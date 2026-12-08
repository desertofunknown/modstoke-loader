// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using Modstoke.Sons.Gameplay;
using global::Sons.Ai.Vail.StimuliTypes;
using global::Sons.Multiplayer;
using TheForest.Utils;
using UnityEngine;

namespace Modstoke.Sons.Npc;

/// <summary>One player the AI can perceive, on the authority.</summary>
/// <remarks>
/// A remote player is the server's proxy of them: its <c>PlayerStimuli</c> is what NPCs look for, and its visibility is the
/// number the client reports through its replicated state. The single player and a listen host's own player are local
/// and computed here. A dedicated server has no local player.
/// </remarks>
internal sealed class AiPlayer
{
    internal PlayerKey Key;
    internal bool IsLocal;
    internal BoltConnection Connection;
    internal BoltEntity Entity;
    internal BoltPlayerSetup Setup;
    internal IPlayerState State;
    internal PlayerStimuli Stimuli;
    internal IntPtr StimuliPointer, SetupPointer;
    internal Vector3 Position;
    internal int Generation;

    internal string Name => IsLocal ? Key + " (local)" : Key + " (connection " + Connection.ConnectionId + ")";
}

/// <summary>The players on this authority, refreshed with each NPC pass.</summary>
internal static class AiPlayers
{
    internal static readonly List<AiPlayer> All = new();
    private static int _generation;

    /// <summary>Real time of the last refresh, so callers between passes don't repeat it.</summary>
    internal static float RefreshedAt { get; private set; } = float.NegativeInfinity;

    internal static void Refresh()
    {
        RefreshedAt = Time.unscaledTime;
        _generation++;
        if (!GameplayAuthority.IsDedicated) RefreshLocal();
        if (BoltNetwork.isRunning && BoltNetwork.isServer) RefreshRemote();
        for (var i = All.Count - 1; i >= 0; i--)
            if (All[i].Generation != _generation) All.RemoveAt(i);
    }

    internal static AiPlayer FindByStimuli(IntPtr stimuli)
    {
        if (stimuli == IntPtr.Zero) return null;
        foreach (var player in All)
            if (player.StimuliPointer == stimuli) return player;
        return null;
    }

    internal static AiPlayer FindBySetup(IntPtr setup)
    {
        foreach (var player in All)
            if (player.SetupPointer == setup) return player;
        return null;
    }

    // The player whose body holds this, such as a weapon in their hands: this machine's own, or the server's copy of a
    // joined one.
    internal static bool TryFindHolder(Transform held, out PlayerKey player)
    {
        player = default;
        if (held is null || held.WasCollected || !held) return false;
        RefreshIfStale();
        var root = held.root.Pointer;
        foreach (var candidate in All)
        {
            var stimuli = candidate.Stimuli;
            if (stimuli is null || stimuli.WasCollected || !stimuli || stimuli.transform.root.Pointer != root) continue;
            player = candidate.Key;
            return player.IsValid;
        }
        return false;
    }

    internal static bool TryFindNearest(Vector3 place, float metres, out PlayerKey player)
    {
        player = default;
        RefreshIfStale();
        var best = metres * metres;
        foreach (var candidate in All)
        {
            var squared = (candidate.Position - place).sqrMagnitude;
            if (squared > best) continue;
            best = squared;
            player = candidate.Key;
        }
        return player.IsValid;
    }

    private static void RefreshIfStale()
    {
        var now = Time.unscaledTime;
        if (now - RefreshedAt > 0.5f || now < RefreshedAt) Refresh();
    }

    internal static void Reset()
    {
        All.Clear();
        RefreshedAt = float.NegativeInfinity;
    }

    private static void RefreshLocal()
    {
        var transform = LocalPlayer.Transform;
        var stimuli = LocalPlayer.PlayerStimuli;
        if (transform is null || transform.WasCollected || !transform || stimuli is null || stimuli.WasCollected || !stimuli
            || !GameplayAuthority.TryGetLocalKey(out var key)) return;
        var player = Find(p => p.IsLocal) ?? Add(new AiPlayer { IsLocal = true });
        player.Key = key;
        player.Stimuli = stimuli;
        player.StimuliPointer = stimuli.Pointer;
        player.Position = transform.position;
        player.Generation = _generation;
    }

    private static void RefreshRemote()
    {
        var clients = BoltNetwork.clients.GetEnumerator();
        try
        {
            var iterator = clients.Cast<Il2CppSystem.Collections.IEnumerator>();
            while (iterator.MoveNext())
            {
                var connection = clients.Current;
                if (connection is null || connection.WasCollected) continue;
                var player = Find(p => !p.IsLocal && p.Connection.Pointer == connection.Pointer
                    && p.Connection.ConnectionId == connection.ConnectionId);
                if (player != null && !Current(player)) { All.Remove(player); player = null; }
                player ??= Bind(connection);
                if (player == null) continue;
                var transform = player.Entity.transform;
                if (transform is null || transform.WasCollected || !transform) continue;
                player.Position = transform.position;
                player.Generation = _generation;
            }
        }
        finally { clients.Cast<Il2CppSystem.IDisposable>().Dispose(); }
    }

    // The proxy appears a moment after the connection, so a connection without one is simply tried again next pass.
    private static AiPlayer Bind(BoltConnection connection)
    {
        if (!GameServerManager.GetRegisteredClient(connection, out var steam) || steam.m_SteamID == 0) return null;
        var entity = MultiplayerUtilities.GetEntityFromBoltConnectionForServer(connection);
        if (entity is null || entity.WasCollected || !entity || !entity.isAttached) return null;
        var setup = entity.GetComponent<BoltPlayerSetup>();
        var stimuli = setup is null || setup.WasCollected || !setup ? null : setup._playerStimuli;
        if (stimuli is null || stimuli.WasCollected || !stimuli) return null;
        return Add(new AiPlayer
        {
            Key = new PlayerKey(steam.m_SteamID),
            Connection = connection,
            Entity = entity,
            Setup = setup,
            SetupPointer = setup.Pointer,
            State = entity.GetState<IPlayerState>(),
            Stimuli = stimuli,
            StimuliPointer = stimuli.Pointer
        });
    }

    // A respawn or rejoin brings a new proxy under the same connection.
    private static bool Current(AiPlayer player)
    {
        var entity = player.Entity;
        if (entity is null || entity.WasCollected || !entity || !entity.isAttached) return false;
        var stimuli = player.Stimuli;
        if (stimuli is null || stimuli.WasCollected || !stimuli) return false;
        var now = MultiplayerUtilities.GetEntityFromBoltConnectionForServer(player.Connection);
        return now is not null && !now.WasCollected && now.Pointer == entity.Pointer;
    }

    private static AiPlayer Find(Predicate<AiPlayer> match)
    {
        foreach (var player in All)
            if (match(player)) return player;
        return null;
    }

    private static AiPlayer Add(AiPlayer player)
    {
        All.Add(player);
        return player;
    }
}
