// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using global::Sons.Gameplay.GameSetup;
using TheForest.Items.Inventory;
using TheForest.Utils;

namespace Modstoke.Sons.Gameplay;

/// <summary>Why gameplay systems should hold still for a player. Several can hold at once.</summary>
[Flags]
public enum GateReason : ushort
{
    None = 0,
    /// <summary>Creative mode is on, including an admin switching it on mid-session.</summary>
    Creative = 1,
    /// <summary>Dying, downed, dead or respawning.</summary>
    Dead = 2,
    /// <summary>The world's immortal-players setting is on.</summary>
    Immortal = 4,
    /// <summary>The inventory is open and the world pauses stats there (the game's own setting).</summary>
    PausedInInventory = 8,
    Loading = 16,
    Cutscene = 32
}

/// <summary>A gate change. <see cref="Player"/> is <see cref="PlayerKey.None"/> for world-wide reasons on a server.</summary>
public readonly record struct GateChanged(PlayerKey Player, GateReason Before, GateReason After)
{
    public bool Opened => Before != GateReason.None && After == GateReason.None;
    public bool Closed => Before == GateReason.None && After != GateReason.None;
}

/// <summary>One answer to "should my system run for this player now", shared by every gameplay mod.</summary>
/// <remarks>
/// Followed at 4 Hz on the game thread, so a change shows within a quarter second. A server follows a joined player
/// once a second from what it observes of them: dying or dead, loading in, and the world's immortal setting, on top of
/// the world-wide reasons. Their inventory and cutscenes stay on their own machine.
/// </remarks>
public static class GameplayGate
{
    private const float PeriodSeconds = 0.25f;
    private static readonly Dictionary<PlayerKey, GateReason> Remote = new();
    private static GateReason _local = GateReason.Loading, _world = GateReason.Loading;
    private static PlayerKey _localKey;
    private static bool _cutscene;
    private static float _next;

    public static GateReason Local => _local;

    /// <summary>Reasons that hold for everyone in this world.</summary>
    public static GateReason World => _world;

    public static event Action<GateChanged> Changed;

    /// <summary>The local player's reasons for their own key; on a server, what it observes of a joined player.</summary>
    public static GateReason Closed(PlayerKey player) => player.IsValid && player == _localKey ? _local
        : _world | Remote.GetValueOrDefault(player);

    public static bool IsOpen(PlayerKey player) => Closed(player) == GateReason.None;

    internal static void CutsceneMode(bool on) => _cutscene = on;

    internal static void Update(float now)
    {
        if (now < _next) return;
        _next = now + PeriodSeconds;
        var world = ReadWorld();
        var local = world;
        if (GameplayAuthority.TryGetLocalKey(out var key)) local |= ReadLocal(world);
        _localKey = key;
        var (wasWorld, wasLocal) = (_world, _local);
        _world = world;
        _local = local;
        var handlers = Changed;
        if (handlers == null) return;
        if (world != wasWorld && GameplayAuthority.Mode == GameplayMode.Server)
            Raise(handlers, new GateChanged(PlayerKey.None, wasWorld, world));
        if (local != wasLocal && key.IsValid)
            Raise(handlers, new GateChanged(key, wasLocal, local));
    }

    internal static void Reset()
    {
        _local = _world = GateReason.Loading;
        _cutscene = false;
        _next = 0;
        Remote.Clear();
    }

    /// <summary>A joined player's own reasons as the server observes them; None forgets the player.</summary>
    internal static void SetRemote(PlayerKey player, GateReason reasons)
    {
        var before = Remote.GetValueOrDefault(player);
        if (reasons == before) return;
        if (reasons == GateReason.None) Remote.Remove(player);
        else Remote[player] = reasons;
        if (Changed is { } handlers) Raise(handlers, new GateChanged(player, _world | before, _world | reasons));
    }

    /// <summary>The world's immortal-players setting, which holds for joined players too.</summary>
    internal static bool ImmortalPlayers() =>
        GameSetupManager.GetSetting(GameSetupManager.PlayersGodModeKey, GameSetupManager.DefaultPlayersGodModeSettingValue);

    private static GateReason ReadWorld()
    {
        if (!GameRuntime.IsWorldLoaded) return GateReason.Loading;
        var reasons = GateReason.None;
        if (GameSetupManager.GetSetting(GameSetupManager.CreativeModeKey, GameSetupManager.DefaultCreativeModeSettingValue))
            reasons |= GateReason.Creative;
        return reasons;
    }

    private static GateReason ReadLocal(GateReason world)
    {
        if ((world & GateReason.Loading) != 0) return GateReason.None;
        var reasons = GateReason.None;
        if (ImmortalPlayers()) reasons |= GateReason.Immortal;
        if (GameRuntime.IsWorldStarting) return reasons | GateReason.Loading;
        var inventory = LocalPlayer._Inventory_k__BackingField;
        var view = Live(inventory) ? inventory._currentView : PlayerInventory.PlayerViews.Loading;
        switch (view)
        {
            case PlayerInventory.PlayerViews.Loading:
                reasons |= GateReason.Loading;
                break;
            case PlayerInventory.PlayerViews.PlaneCrash or PlayerInventory.PlayerViews.WakingUp:
                reasons |= GateReason.Cutscene;
                break;
            case PlayerInventory.PlayerViews.Death:
                reasons |= GateReason.Dead;
                break;
            case PlayerInventory.PlayerViews.Inventory or PlayerInventory.PlayerViews.ClosingInventory
                when GameSetupManager.GetSetting(GameSetupManager.PausedInInventoryKey, GameSetupManager.DefaultPausedInInventorySettingValue):
                reasons |= GateReason.PausedInInventory;
                break;
        }
        if (_cutscene) reasons |= GateReason.Cutscene;
        var stats = LocalPlayer._Stats_k__BackingField;
        var vitals = LocalPlayer._Vitals_k__BackingField;
        if (Live(stats) && (stats._dyingState != PlayerStats.DyingState.Alive || stats._playerIsDowned || stats._respawning)
            || Live(vitals) && vitals._hasDied)
            reasons |= GateReason.Dead;
        return reasons;
    }

    private static void Raise(Action<GateChanged> handlers, GateChanged change)
    {
        foreach (var handler in Delegate.EnumerateInvocationList(handlers))
        {
            try { handler(change); }
            catch (Exception error) { GameplayRuntime.ReportHandler("gate", error); }
        }
    }

    internal static string Describe(GateReason reasons) => reasons == GateReason.None ? "open" : reasons.ToString();

    private static bool Live(UnityEngine.Object value) => value is not null && !value.WasCollected && value;

    internal static IEnumerable<string> Lines()
    {
        yield return "local " + Describe(_local) + (_localKey.IsValid ? " (" + _localKey + ")" : "");
        yield return "world " + Describe(_world);
        foreach (var (player, reasons) in Remote) yield return "joined " + player + " " + Describe(_world | reasons);
    }
}
