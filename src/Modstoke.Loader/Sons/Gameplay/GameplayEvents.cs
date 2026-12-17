// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Numerics;

namespace Modstoke.Sons.Gameplay;

public enum GameplayEventKind : ushort
{
    ItemPickedUp, ItemCrafted, ItemConsumed, ItemPrinted, StructureCompleted, ArmorEquipped, ClothingAdded,
    LogPlaced, DugHole, PointOfInterestDiscovered, ViewedRecording, PlayerDied, DaySurvived, Slept, StoryFlagChanged,
    // Local feeders, from Harmony only where the game raises no event.
    WeaponSwung, ItemLifted, TreeFelled, Moved,
    // CombatEvidence and player hits.
    NpcHurt, NpcKilled, PlayerHurt,
    CompanionOrderCompleted, PlayerRevived,
    /// <summary>The native strength stat grew; Amount is the gain, read after the game applied it.</summary>
    StrengthGained,
    /// <summary>This machine's player fired a ranged weapon; ItemId is the weapon. A joined player's shots are not told.</summary>
    WeaponFired,
    /// <summary>An item left this machine's player's inventory for the ground; ItemId, Amount as the count, Position where it lies.</summary>
    ItemDropped,
    /// <summary>This machine's player drank: from open water or a cooking pot (ItemId 0), or from a flask or another
    /// container in the inventory (ItemId the container). Key is the game's drink recipe by its asset name, which tells
    /// lake water, dirty and boiled water and each stew apart; Amount is the hydration the recipe gives.</summary>
    Drank,
    /// <summary>First value for mod-defined kinds; tell them apart by <see cref="GameplayEvent.Key"/>.</summary>
    Custom = 1024
}

/// <summary>How a player moved over the last second, for <see cref="GameplayEventKind.Moved"/>.</summary>
public enum MoveMode : byte { Still, Walk, Run, Swim, Climb, Ride }

/// <summary>Which events a subscriber wants.</summary>
public enum EventSide : byte
{
    Any,
    /// <summary>This machine's own player (session 0).</summary>
    Local,
    /// <summary>Other players, as a server observes them.</summary>
    Remote
}

/// <summary>One thing a player did, copied out of native code at once and delivered at the end of the frame.</summary>
/// <remarks>
/// Fields a kind doesn't use stay zero. Per kind: pickups, crafts, prints, consumes and lifts carry ItemId (pickups
/// and lifts also Amount as the count); ItemConsumed carries Key as the food's state when it spoils (raw, cooked, dried,
/// stale, rotten, burnt), or pickup when eaten straight from the world; WeaponSwung carries Amount as the stamina cost, ItemId as the held item and Key as
/// what it paid for when not a plain swing or stab (tree, ground, dig, and saw or chainsaw for half a second of the
/// chainsaw in a tree or not);
/// TreeFelled carries NodeId as the tree's instance id; Moved carries Amount as metres over the last second and Key
/// as the <see cref="MoveMode"/> name; Slept carries Amount as game hours asleep; NpcHurt and NpcKilled carry
/// ActorTypeId, Amount as health removed, NodeId as the actor's instance id and Key as how (melee, ranged, nonlethal, explosion,
/// trap, other); PlayerHurt carries Amount as the damage the game was asked to deal (before armour and blocking), Key
/// as how (melee, ranged, explosion, demonic, fall, other: poison, fire and traps), ItemId 1 when the player blocked it
/// and Position as where the attacker stood when the game gave one; each machine reports its own player's hits, and a
/// server the hits it routes to joined players, whose block only their own machine knows (ItemId 0 there);
/// StrengthGained carries Amount and the new level in ItemId. Other native events carry what the game
/// passes: a number in ItemId or Amount, text in Key.
/// </remarks>
public readonly struct GameplayEvent
{
    public GameplayEventKind Kind { get; init; }
    public PlayerKey Actor { get; init; }
    /// <summary>The source connection on a server; 0 for this machine's own player.</summary>
    public uint Session { get; init; }
    public Trust Trust { get; init; }
    public int ItemId { get; init; }
    public int ActorTypeId { get; init; }
    public ulong NodeId { get; init; }
    public float Amount { get; init; }
    public Vector3 Position { get; init; }
    /// <summary>A short qualifier, such as how a hit was dealt.</summary>
    public string Key { get; init; }
    public double GameHours { get; init; }
    public int Frame { get; init; }

    public override string ToString()
    {
        var text = Kind + " " + (Actor.IsValid ? Actor.ToString() : "-") + " " + Trust;
        if (Session != 0) text += " session " + Session;
        if (ItemId != 0) text += " item " + ItemId;
        if (ActorTypeId != 0) text += " actor " + ActorTypeId;
        if (NodeId != 0) text += " node " + NodeId;
        if (Amount != 0) text += " amount " + Amount.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
        if (!string.IsNullOrEmpty(Key)) text += " " + Key;
        return text;
    }
}

public delegate void GameplayHandler(in GameplayEvent e);

/// <summary>Counters for diagnostics; copied, so they don't change under the reader.</summary>
public readonly record struct GameplayEventsState(int Bridges, long Published, long Delivered, long Dropped, long HandlerFailures);

/// <summary>One evidence bus for every gameplay mod: native events, local feeders and mod events, in one trust ladder.</summary>
/// <remarks>
/// Game thread only. Events are recorded the moment they happen and handed to subscribers in one batch at the end of
/// the frame, so handlers never run inside native code. Handlers may publish; those events go out in the next batch.
/// Native events are only listened to, never raised (raising them would tick Steam achievements).
/// </remarks>
public static class GameplayEvents
{
    private const int RingSize = 512;
    private const int MaxPending = 4096;
    private const int MaxKeys = 1024;
    private static readonly GameplayEvent[] Ring = new GameplayEvent[RingSize];
    // Copied on change, so a handler can subscribe or leave while a batch is being delivered.
    private static readonly Dictionary<GameplayEventKind, Subscription[]> ByKind = new();
    private static Subscription[] _all = Array.Empty<Subscription>();
    private static readonly Dictionary<string, string> Keys = new(StringComparer.Ordinal);
    private static GameplayEvent[] _pending = new GameplayEvent[64], _delivering = new GameplayEvent[64];
    private static int _pendingCount;
    private static long _written, _published, _delivered, _dropped, _failures;
    private static bool _flushing;

    public static GameplayEventsState State =>
        new(GameplayNativeEvents.Bridges, _published, _delivered, _dropped, _failures);

    /// <summary>Handles one kind. Dispose the result to stop.</summary>
    public static IDisposable Subscribe(GameplayEventKind kind, GameplayHandler handler, EventSide side = EventSide.Any)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var subscription = new Subscription(kind, handler, side);
        ByKind[kind] = [.. ByKind.GetValueOrDefault(kind, Array.Empty<Subscription>()), subscription];
        return subscription;
    }

    /// <summary>Handles every kind, for logs and journals.</summary>
    public static IDisposable SubscribeAll(GameplayHandler handler, EventSide side = EventSide.Any)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var subscription = new Subscription(null, handler, side);
        _all = [.. _all, subscription];
        return subscription;
    }

    /// <summary>Publishes a mod's event. Trust is capped by this side: a client can only claim.</summary>
    /// <returns>False when this frame's queue is full (4096 events) and the event was dropped.</returns>
    public static bool Publish(in GameplayEvent e)
    {
        var cap = GameplayAuthority.IsAuthority ? Trust.ServerAuthored : Trust.ClientClaim;
        return Record(e.Trust > cap ? e with { Trust = cap } : e);
    }

    /// <summary>Copies the newest events, oldest first, and returns how many were copied.</summary>
    public static int CopyRecent(Span<GameplayEvent> into)
    {
        var available = (int)Math.Min(_written, RingSize);
        var count = Math.Min(available, into.Length);
        var start = _written - count;
        for (var i = 0; i < count; i++)
            into[i] = Ring[(start + i) % RingSize];
        return count;
    }

    internal static bool Record(in GameplayEvent e)
    {
        if (_pendingCount == MaxPending)
        {
            _dropped++;
            return false;
        }
        var stamped = e with
        {
            Key = Intern(e.Key),
            GameHours = e.GameHours != 0 ? e.GameHours : GameClock.GameHours,
            Frame = e.Frame != 0 ? e.Frame : UnityEngine.Time.frameCount
        };
        Ring[_written++ % RingSize] = stamped;
        if (_pendingCount == _pending.Length) Array.Resize(ref _pending, _pending.Length * 2);
        _pending[_pendingCount++] = stamped;
        _published++;
        return true;
    }

    internal static void Flush()
    {
        if (_flushing || _pendingCount == 0) return;
        _flushing = true;
        var count = _pendingCount;
        (_pending, _delivering) = (_delivering, _pending);
        _pendingCount = 0;
        try
        {
            for (var i = 0; i < count; i++)
            {
                ref readonly var e = ref _delivering[i];
                // Named by kind in a capture: one flush took 2.5 ms once in play, in handlers nothing else named.
                using (global::Modstoke.Loader.Timings.MeasureCapture(
                    global::Modstoke.Loader.PerformanceCapture.Active ? KindScope(e.Kind) : null))
                {
                    if (ByKind.TryGetValue(e.Kind, out var list)) Deliver(list, e);
                    Deliver(_all, e);
                }
                _delivered++;
            }
        }
        finally
        {
            Array.Clear(_delivering, 0, count);
            _flushing = false;
        }
    }

    internal static void Clear()
    {
        Array.Clear(_pending, 0, _pendingCount);
        _pendingCount = 0;
    }

    private static readonly Dictionary<GameplayEventKind, string> KindScopes = new();

    private static string KindScope(GameplayEventKind kind)
    {
        if (!KindScopes.TryGetValue(kind, out var name))
            KindScopes[kind] = name = "Sons.GameplayEvents." + (kind >= GameplayEventKind.Custom ? "Custom" : kind.ToString());
        return name;
    }

    private static void Deliver(Subscription[] list, in GameplayEvent e)
    {
        foreach (var subscription in list)
        {
            if (!subscription.Wants(e)) continue;
            // Each handler is named in a capture: a Moved flush once took 2.5 ms inside one of them.
            using var timing = global::Modstoke.Loader.Timings.MeasureCapture(
                global::Modstoke.Loader.PerformanceCapture.Active ? subscription.ScopeName : null);
            try { subscription.Handler(e); }
            catch (Exception error)
            {
                _failures++;
                GameplayRuntime.ReportHandler("event " + e.Kind, error);
            }
        }
    }

    private static string Intern(string key)
    {
        if (string.IsNullOrEmpty(key)) return null;
        if (Keys.TryGetValue(key, out var known)) return known;
        if (Keys.Count < MaxKeys) Keys[key] = key;
        return key;
    }

    private sealed class Subscription(GameplayEventKind? kind, GameplayHandler handler, EventSide side) : IDisposable
    {
        internal readonly GameplayHandler Handler = handler;
        private bool _disposed;
        private string _scopeName;

        internal string ScopeName => _scopeName ??= "Sons.GameplayEvents.Handler."
            + (Handler.Method.DeclaringType?.FullName ?? "?") + "." + Handler.Method.Name;

        internal bool Wants(in GameplayEvent e) => !_disposed
            && (side == EventSide.Any || (side == EventSide.Local) == (e.Session == 0));

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (kind is not { } k) _all = Array.FindAll(_all, s => s != this);
            else if (ByKind.TryGetValue(k, out var list)) ByKind[k] = Array.FindAll(list, s => s != this);
        }
    }
}
