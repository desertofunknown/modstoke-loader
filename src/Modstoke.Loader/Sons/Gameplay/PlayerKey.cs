// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Globalization;
using Modstoke.Loader;
using Steamworks;

namespace Modstoke.Sons.Gameplay;

/// <summary>A player's gameplay identity: their Steam ID in every mode, so a single player world hosted later keeps its data.</summary>
/// <remarks>On a server a remote key is the game's connection registration, not independent authentication.</remarks>
public readonly record struct PlayerKey(ulong SteamId)
{
    public static readonly PlayerKey None = default;

    public bool IsValid => SteamId != 0;

    public override string ToString() => SteamId.ToString(CultureInfo.InvariantCulture);

    public static bool TryParse(string text, out PlayerKey key)
    {
        key = None;
        if (!ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id == 0) return false;
        key = new PlayerKey(id);
        return true;
    }
}

/// <summary>How far an event or claim can be believed, lowest first.</summary>
public enum Trust : byte
{
    /// <summary>A remote client's report of its own action. Codex and orientation only; never rewards.</summary>
    ClientClaim,
    /// <summary>The single player, or a listen host's own action.</summary>
    LocalAuthority,
    /// <summary>Seen by server hooks.</summary>
    ServerObserved,
    /// <summary>Decided by the server: grants, rules, the director.</summary>
    ServerAuthored
}

public enum GameplayMode : byte { Offline, Server, Client }

/// <summary>Who decides gameplay here: single player and servers do, clients ask.</summary>
public static class GameplayAuthority
{
    // Steamworks' lowest individual account, so a Steam-less dev session still has a stable, valid key.
    private const ulong FallbackSteamId = 76561197960265729;
    private static bool _fallbackLogged;
    // The account Steam reported, kept for the run: it cannot change while the game is open, and asking Steam on every
    // call stalled for milliseconds at a time (3 to 50 ms seen in the NPC pass, which asked five times a second).
    private static ulong _steamId;

    public static GameplayMode Mode => !BoltNetwork.isRunning ? GameplayMode.Offline
        : BoltNetwork.isServer ? GameplayMode.Server : GameplayMode.Client;

    public static bool IsAuthority => !BoltNetwork.isRunning || BoltNetwork.isServer;

    /// <summary>A dedicated server: authority with no local player.</summary>
    public static bool IsDedicated => GameBuild.IsDedicatedServer;

    /// <summary>The trust this machine's own actions carry.</summary>
    public static Trust LocalTrust => IsAuthority ? Trust.LocalAuthority : Trust.ClientClaim;

    /// <summary>The local player's key: single player, the listen host and a client. False on a dedicated server.</summary>
    public static bool TryGetLocalKey(out PlayerKey key)
    {
        key = PlayerKey.None;
        if (IsDedicated) return false;
        var id = _steamId;
        if (id == 0)
        {
            using var timing = global::Modstoke.Loader.Timings.MeasureCapture("Gameplay.LocalKey.Steam");
            try { id = SteamUser.GetSteamID().m_SteamID; }
            catch (Exception) { id = 0; }
            _steamId = id;
        }
        if (id == 0)
        {
            if (!_fallbackLogged)
            {
                _fallbackLogged = true;
                RuntimeEntryPoint.LogSource?.LogWarning("Gameplay: Steam reported no account, so this player uses the fallback key "
                    + FallbackSteamId + ". Records saved under it move to a real key when this world is hosted with Steam.");
            }
            id = FallbackSteamId;
        }
        key = new PlayerKey(id);
        return true;
    }

    /// <summary>A remote player's key from their session on this server.</summary>
    public static bool TryGetKey(ServerSession session, out PlayerKey key)
    {
        key = PlayerKey.None;
        if (session?.RegisteredSteamId is not { } id || id == 0) return false;
        key = new PlayerKey(id);
        return true;
    }

    /// <summary>True for the key a Steam-less session falls back to.</summary>
    public static bool IsFallback(PlayerKey key) => key.SteamId == FallbackSteamId;
}
