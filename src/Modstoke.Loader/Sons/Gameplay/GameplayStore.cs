// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Text.Json;
using Modstoke.Loader;

namespace Modstoke.Sons.Gameplay;

/// <summary>Turns a record saved by an older schema into the current one. False keeps the record read-only.</summary>
public delegate bool RecordMigration<T>(int fromVersion, JsonElement stored, out T value);

public enum StoreRoute : byte
{
    /// <summary>No world is loaded.</summary>
    None,
    /// <summary>Single player and servers: inside the world save, restored with it by Saved Games.</summary>
    WorldRecords,
    /// <summary>A joined client: records live on the server and reach this side through NetState.</summary>
    ClientMirror
}

/// <summary>A mod's share of the world save, in UTF-8 bytes as last saved.</summary>
public readonly record struct StoreBudget(string ModId, int AllowedBytes, int UsedBytes)
{
    public bool Over => UsedBytes > AllowedBytes;
}

/// <summary>One versioned document per world.</summary>
public interface IWorldState<T>
{
    string ModId { get; }
    string Name { get; }
    int Version { get; }
    /// <summary>A world is loaded on an authority and this document was read for it.</summary>
    bool IsReady { get; }
    /// <summary>Saved by a newer schema or unreadable: kept exactly as it was and never overwritten.</summary>
    bool IsReadOnly { get; }
    /// <summary>The stored value. For a class this is the live instance: change it, then call <see cref="Write"/>.</summary>
    bool TryRead(out T value);
    /// <summary>Replaces the value and marks it for the next game save. Nothing touches disk now.</summary>
    bool Write(in T value);
    /// <summary>Raised when this world's document has been read, including a new world's empty start.</summary>
    event Action Loaded;
}

/// <summary>One versioned document per player, keyed by <see cref="PlayerKey"/>.</summary>
public interface IPlayerRecords<T>
{
    string ModId { get; }
    string Name { get; }
    int Version { get; }
    bool IsReady { get; }
    bool IsReadOnly { get; }
    /// <summary>Authority only. For a class this is the live instance: change it, then call <see cref="Write"/>.</summary>
    bool TryRead(PlayerKey player, out T value);
    /// <summary>The player's record, or a new one from the factory that is kept once written.</summary>
    T GetOrCreate(PlayerKey player);
    bool Write(PlayerKey player, in T value);
    bool Remove(PlayerKey player);
    IReadOnlyCollection<PlayerKey> Players { get; }
    /// <summary>A stored player's record became readable after the world loaded.</summary>
    event Action<PlayerKey> Loaded;
    /// <summary>Lets a save over the mod's budget replace records with summaries: players unseen for this many game days
    /// first, then the least recently seen, until it fits.</summary>
    /// <remarks>A summary keeps what the player can't earn back; returning null drops a record that holds nothing.</remarks>
    void SetCompaction(Func<T, T> summarize, double unseenGameDays = 60);
}

/// <summary>Per-world and per-player gameplay data in the world save, for every mod.</summary>
/// <remarks>
/// Game thread only. One logical record per (mod, name): the store splits it across save records by size, so no
/// mod shards by hand. Writes only mark data dirty; documents are captured when the game saves the world. A newer
/// schema loads read-only and is never overwritten. Over its budget a per-player document with compaction is
/// summarized until it fits, and saved over the budget (logged) if summaries alone don't; any other document keeps its
/// last saved form and its new data waits (logged every ten minutes). A save never fails because of it.
/// </remarks>
public static class GameplayStore
{
    internal const int DefaultBudgetBytes = 131072;
    private static readonly Dictionary<string, int> Budgets = new(StringComparer.Ordinal)
    {
        ["modstoke.progression"] = 524288, ["modstoke.survival"] = 524288, ["modstoke.wilds"] = 524288,
        ["modstoke.journal"] = 393216, ["modstoke.workshop"] = 393216, ["modstoke.companions"] = 131072,
        ["modstoke"] = 32768
    };

    public static StoreRoute Route => StoreDocuments.Route;

    /// <summary>Raised after every registered document was read for a newly loaded or started world.</summary>
    public static event Action Loaded
    {
        add => StoreDocuments.Loaded += value;
        remove => StoreDocuments.Loaded -= value;
    }

    /// <summary>Registers a world document. Ids are lowercase letters, digits, '.', '_' or '-'.</summary>
    /// <exception cref="ArgumentException">The id is invalid or already registered.</exception>
    public static IWorldState<T> RegisterWorld<T>(string modId, string name, int version, RecordMigration<T> migrate, Func<T> create)
        => StoreDocuments.Add(new WorldDocument<T>(modId, name, version, migrate, create));

    /// <summary>Registers a per-player document. Ids are lowercase letters, digits, '.', '_' or '-'.</summary>
    /// <exception cref="ArgumentException">The id is invalid or already registered.</exception>
    public static IPlayerRecords<T> RegisterPlayers<T>(string modId, string name, int version, RecordMigration<T> migrate, Func<T> create)
        => StoreDocuments.Add(new PlayerDocument<T>(modId, name, version, migrate, create));

    public static StoreBudget Budget(string modId) =>
        new(modId, Allowed(modId), StoreDocuments.UsedBytes(modId));

    internal static int Allowed(string modId) => modId != null && Budgets.TryGetValue(modId, out var bytes) ? bytes : DefaultBudgetBytes;

    internal static JsonSerializerOptions Json { get; } = new() { IncludeFields = true, MaxDepth = 32 };
}
