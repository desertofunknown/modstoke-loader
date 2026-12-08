// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Modstoke.Loader;

namespace Modstoke.Sons.Gameplay;

/// <summary>The registered documents and their life with the world save.</summary>
internal static class StoreDocuments
{
    // 75 % of a world record, so one document never fills a record by itself.
    internal const int ShardBytes = 393216;
    // The fewest characters a part may carry: the default encoder writes quotes and non-ASCII as six-byte \uXXXX
    // escapes, so even a worst case part (6 x 65536 bytes) stays inside a shard. Parts start larger and shrink to fit.
    private const int PartChars = 65536;
    // A document over its share is told at most this often, so a save that keeps hitting the limit is never silent.
    private const long OverBudgetLogMs = 600000;
    private const int FitRounds = 4;
    private const string IndexOwner = "modstoke", IndexName = "gameplay";
    private static readonly List<StoreDocument> All = new();
    private static readonly HashSet<string> Keys = new(StringComparer.Ordinal) { IndexOwner + ":" + IndexName };
    private static readonly Dictionary<string, long> OverBudgetLogged = new(StringComparer.Ordinal);
    private static readonly HashSet<string> FailedLogged = new(StringComparer.Ordinal);
    private static WorldRecordContext _context;
    private static string _index;

    internal static event Action Loaded;

    internal static StoreRoute Route => !GameRuntime.IsWorldLoaded ? StoreRoute.None
        : GameplayAuthority.IsAuthority ? StoreRoute.WorldRecords : StoreRoute.ClientMirror;

    internal static WorldRecordContext Context => _context is { IsCurrent: true } current ? current : null;

    internal static IReadOnlyList<StoreDocument> Documents => All;

    internal static TDocument Add<TDocument>(TDocument document) where TDocument : StoreDocument
    {
        if (!ValidId(document.ModId) || !ValidId(document.Name) || document.Name.Contains("..", StringComparison.Ordinal))
            throw new ArgumentException("Store ids are 1-64 lowercase letters, digits, '.', '_' or '-', without \"..\".");
        if (document.Version < 1) throw new ArgumentException("Store versions start at 1.");
        if (!Keys.Add(document.Key)) throw new ArgumentException(document.Key + " is already registered.");
        All.Add(document);
        if (Context is { } context) Load(document, context);
        return document;
    }

    /// <summary>A mod's saved bytes, counting a document that couldn't be saved at the size it wanted.</summary>
    internal static int UsedBytes(string modId) => All.Where(d => d.ModId == modId).Sum(d => Math.Max(d.SavedBytes, d.PendingBytes));

    /// <summary>Reads every document when a new world's records become available.</summary>
    /// <remarks>
    /// Documents only unload on leaving the world (or joining a server), never because a check flickered mid-world:
    /// unloading drops changes not yet saved. A different world record context is a different world, read afresh.
    /// </remarks>
    internal static void Tick()
    {
        if (!GameplayAuthority.IsAuthority)
        {
            if (_context != null) Unload();
            return;
        }
        if (!GameRuntime.IsWorldLoaded || !WorldRecords.TryGetCurrent(out var context, out _) || ReferenceEquals(context, _context))
            return;
        _context = context;
        _index = null;
        OverBudgetLogged.Clear();
        var hasIndex = WorldRecords.ReadJson(context, IndexOwner, IndexName, out _) == WorldRecordStatus.Success;
        if (!hasIndex && global::Sons.Gameplay.GameSetup.GameSetupManager.GameLoadedFromSave())
            RuntimeEntryPoint.LogSource?.LogInfo("Gameplay records: this save has none yet (made before them or without them), so every mod starts empty.");
        foreach (var document in All) Load(document, context);
        Raise(Loaded);
    }

    // A mod's migration or record type can throw anything; that document goes read-only and the rest still load.
    private static void Load(StoreDocument document, WorldRecordContext context)
    {
        try { Read(document, context); }
        catch (Exception error)
        {
            document.Fail("its saved record could not be read (" + error.GetType().Name + ": " + error.Message + ")");
        }
    }

    internal static void Unload()
    {
        _context = null;
        _index = null;
        OverBudgetLogged.Clear();
        foreach (var document in All) document.Unload();
    }

    /// <summary>Captures dirty documents into the world records; runs inside the game's world save.</summary>
    internal static void BeforeSave()
    {
        var context = Context;
        if (context == null) return;
        foreach (var mod in All.GroupBy(d => d.ModId))
            foreach (var document in mod)
            {
                if (!document.Dirty || document.IsReadOnly) continue;
                // One document that can't be written (a NaN, a cycle, a throwing summary) keeps its last saved form;
                // it never stops the others or the game's save.
                try { Save(context, document, mod); }
                catch (Exception error)
                {
                    if (FailedLogged.Add(document.Key))
                        RuntimeEntryPoint.LogSource?.LogWarning("Gameplay records: " + document.Key + " could not be saved ("
                            + error.GetType().Name + ": " + error.Message + "); its last saved form is kept.");
                }
            }
        // The index only changes when documents or their versions do; rewriting the world record costs a full encode.
        var index = new JsonObject();
        foreach (var document in All) index[document.Key] = document.Version;
        var text = new JsonObject { ["documents"] = index }.ToJsonString();
        if (text != _index && WorldRecords.WriteJson(context, IndexOwner, IndexName, text) == WorldRecordStatus.Success) _index = text;
    }

    // Over its mod's share, a document that can summarize does so: what has gone unseen past its span first, then the
    // least recently seen, until it fits. A summary keeps each player's levels and progress, so no one's progress is
    // dropped for room; if every record is already a summary, the document is saved over the share and the overrun is
    // logged. A document that can't summarize keeps its last saved form and says so, at most every ten minutes.
    private static void Save(WorldRecordContext context, StoreDocument document, IEnumerable<StoreDocument> mod)
    {
        var allowed = GameplayStore.Allowed(document.ModId);
        var room = allowed - mod.Where(d => d != document).Sum(d => d.SavedBytes);
        var text = document.Serialize();
        var size = Encoding.UTF8.GetByteCount(text);
        for (var round = 0; round < FitRounds && size > room && document.Shrink(size - room); round++)
        {
            text = document.Serialize();
            size = Encoding.UTF8.GetByteCount(text);
        }
        var over = size > room;
        if (over && !document.CanSummarize)
        {
            document.PendingBytes = size;
            TellOverBudget(document, "would take " + document.ModId + " to " + (allowed - room + size) + " of its " + allowed
                + " bytes, so its last saved form is kept and its newer data waits.");
            return;
        }
        if (!Write(context, document, text, size)) return;
        document.Dirty = false;
        document.PendingBytes = 0;
        if (over)
            TellOverBudget(document, "takes " + document.ModId + " to " + (allowed - room + size) + " of its " + allowed
                + " bytes with every player summarized; it is saved all the same.");
        else OverBudgetLogged.Remove(document.Key);
    }

    private static void TellOverBudget(StoreDocument document, string message)
    {
        var now = Environment.TickCount64;
        if (OverBudgetLogged.TryGetValue(document.Key, out var at) && now - at < OverBudgetLogMs) return;
        OverBudgetLogged[document.Key] = now;
        RuntimeEntryPoint.LogSource?.LogWarning("Gameplay records: " + document.Key + " " + message);
    }

    internal static IEnumerable<string> Dump(string modId)
    {
        foreach (var document in All)
        {
            if (modId != null && document.ModId != modId) continue;
            var text = document.IsReady ? document.Serialize() : "";
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..12].ToLowerInvariant();
            yield return document.Key + " v" + document.Version + " " + document.State + " " + Encoding.UTF8.GetByteCount(text)
                + " bytes sha " + hash + (document.Dirty ? " (unsaved changes)" : "");
            if (text.Length > 0) yield return "  " + (text.Length > 4000 ? text[..4000] + " ..." : text);
        }
    }

    private static void Read(StoreDocument document, WorldRecordContext context)
    {
        var status = WorldRecords.ReadJson(context, document.ModId, document.Name, out var head);
        if (status == WorldRecordStatus.NotFound)
        {
            document.Start(null, 0, 0);
            return;
        }
        if (status != WorldRecordStatus.Success)
        {
            document.Fail("the world records answered " + status);
            return;
        }
        var (text, parts, generation) = Join(context, document, head);
        document.Start(text, Encoding.UTF8.GetByteCount(text), parts);
        document.SavedGeneration = generation;
    }

    private static (string Text, int Parts, int Generation) Join(WorldRecordContext context, StoreDocument document, string head)
    {
        int count, generation;
        using (var root = JsonDocument.Parse(head))
        {
            if (!root.RootElement.TryGetProperty("parts", out var parts)) return (head, 0, 0);
            count = parts.GetInt32();
            generation = root.RootElement.GetProperty("generation").GetInt32();
        }
        var builder = new StringBuilder();
        for (var i = 1; i <= count; i++)
        {
            if (WorldRecords.ReadJson(context, document.ModId, PartName(document, generation, i), out var part) != WorldRecordStatus.Success)
                throw new InvalidOperationException("part " + i + " of " + count + " is missing");
            using var parsed = JsonDocument.Parse(part);
            builder.Append(parsed.RootElement.GetProperty("text").GetString());
        }
        return (builder.ToString(), count, generation);
    }

    /// <summary>Writes a document whole, or in parts under a new generation that only the head switches to.</summary>
    /// <remarks>
    /// The new parts, the head and the removal of the old parts are one change to the world records, checked against
    /// their limits with a single encode: a refusal (the world save's own limits) leaves the old head and its parts
    /// exactly as they were. Parts are as large as a shard allows.
    /// </remarks>
    private static bool Write(WorldRecordContext context, StoreDocument document, string text, int size)
    {
        var generation = document.SavedGeneration + 1;
        var writes = new List<KeyValuePair<string, string>>();
        if (size > ShardBytes)
            for (var start = 0; start < text.Length;)
            {
                var (part, length) = Part(text, start);
                writes.Add(new(PartName(document, generation, writes.Count + 1), part));
                start += length;
            }
        var parts = writes.Count;
        writes.Add(new(document.Name, parts == 0 ? text : new JsonObject { ["parts"] = parts, ["generation"] = generation }.ToJsonString()));
        var removals = new List<string>();
        for (var i = 1; i <= document.SavedParts; i++) removals.Add(PartName(document, document.SavedGeneration, i));
        var status = WorldRecords.Replace(context, document.ModId, writes, removals);
        if (status != WorldRecordStatus.Success)
        {
            RuntimeEntryPoint.LogSource?.LogWarning("Gameplay records: " + document.Key + " was not saved (" + status + "); its last saved form is kept.");
            return false;
        }
        document.SavedParts = parts;
        document.SavedGeneration = parts > 0 ? generation : 0;
        document.SavedBytes = size;
        return true;
    }

    // The longest piece from start that encodes inside a shard: tried at a shard's length, then cut in proportion to its
    // encoded size, never below PartChars (which always fits) and never between the halves of a surrogate pair.
    private static (string Json, int Length) Part(string text, int start)
    {
        var length = Math.Min(text.Length - start, ShardBytes);
        while (true)
        {
            if (start + length < text.Length && char.IsHighSurrogate(text[start + length - 1])) length--;
            var json = new JsonObject { ["text"] = text.Substring(start, length) }.ToJsonString();
            var bytes = Encoding.UTF8.GetByteCount(json);
            if (bytes <= ShardBytes || length <= PartChars)
                return bytes <= WorldRecords.MaxRecordBytes ? (json, length)
                    : throw new InvalidOperationException("a part encodes larger than a world record");
            length = Math.Max(PartChars, (int)(length * 0.95 * ShardBytes / bytes));
        }
    }

    // Registered names can't hold "..", so a part name never meets one.
    private static string PartName(StoreDocument document, int generation, int part) => document.Name + ".." + generation + "." + part;

    private static bool ValidId(string value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 64) return false;
        foreach (var c in value)
            if (!(c is >= 'a' and <= 'z' or >= '0' and <= '9' or '.' or '_' or '-')) return false;
        return true;
    }

    internal static void Raise(Action handlers)
    {
        if (handlers == null) return;
        foreach (var handler in Delegate.EnumerateInvocationList(handlers))
        {
            try { handler(); }
            catch (Exception error) { GameplayRuntime.ReportHandler("store", error); }
        }
    }
}

internal abstract class StoreDocument(string modId, string name, int version)
{
    internal string ModId { get; } = modId;
    internal string Name { get; } = name;
    internal int Version { get; } = version;
    internal string Key => ModId + ":" + Name;
    internal bool Dirty { get; set; }
    internal int SavedBytes { get; set; }
    internal int SavedParts { get; set; }
    /// <summary>The generation the saved parts are named under; 0 when the document is saved whole.</summary>
    internal int SavedGeneration { get; set; }
    /// <summary>The size a save wanted but couldn't write over the mod's share; 0 once a save goes through.</summary>
    internal int PendingBytes { get; set; }
    internal bool IsReady { get; private set; }
    internal bool IsReadOnly { get; private set; }

    internal string State => IsReadOnly ? "read-only" : IsReady ? "ready" : "not loaded";

    internal void Start(string text, int bytes, int parts)
    {
        Clear();
        IsReadOnly = false;
        SavedBytes = bytes;
        SavedParts = parts;
        PendingBytes = 0;
        Dirty = false;
        if (text != null)
        {
            try
            {
                using var root = JsonDocument.Parse(text);
                var stored = root.RootElement.GetProperty("v").GetInt32();
                if (stored > Version)
                {
                    IsReadOnly = true;
                    RuntimeEntryPoint.LogSource?.LogWarning("Gameplay records: " + Key + " was saved by a newer version (" + stored
                        + ", this build reads " + Version + "). It stays exactly as saved until that version runs again.");
                }
                else if (!Read(root.RootElement, stored))
                    IsReadOnly = true;
            }
            catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException
                or FormatException or NotSupportedException)
            {
                Fail("its saved data could not be read (" + error.Message + ")");
                return;
            }
        }
        IsReady = true;
        Opened();
    }

    internal void Fail(string reason)
    {
        Clear();
        IsReadOnly = true;
        IsReady = true;
        RuntimeEntryPoint.LogSource?.LogWarning("Gameplay records: " + Key + " is read-only for this world because " + reason
            + ". It is kept unchanged in the save.");
        Opened();
    }

    internal void Unload()
    {
        IsReady = false;
        IsReadOnly = false;
        Dirty = false;
        SavedBytes = SavedParts = SavedGeneration = PendingBytes = 0;
        Clear();
    }

    protected bool CanWrite => IsReady && !IsReadOnly && GameplayAuthority.IsAuthority;

    internal abstract string Serialize();
    protected abstract bool Read(JsonElement root, int storedVersion);
    protected abstract void Clear();
    protected abstract void Opened();

    /// <summary>Whether this document can summarize its records to make room.</summary>
    internal virtual bool CanSummarize => false;

    /// <summary>Summarizes to save about this many bytes; false when nothing more can be summarized.</summary>
    internal virtual bool Shrink(int bytes) => false;

    /// <summary>Summarizes now what has gone unseen this many game hours, as a save over budget would.</summary>
    internal virtual bool Compact(double unseenHours) => false;

    protected bool Migrate<T>(RecordMigration<T> migrate, int storedVersion, JsonElement data, out T value)
    {
        if (storedVersion == Version)
        {
            value = data.Deserialize<T>(GameplayStore.Json);
            return true;
        }
        value = default;
        if (migrate != null && migrate(storedVersion, data, out value)) return true;
        RuntimeEntryPoint.LogSource?.LogWarning("Gameplay records: " + Key + " v" + storedVersion + " could not be brought up to v" + Version
            + ", so it stays read-only and unchanged.");
        return false;
    }
}

internal sealed class WorldDocument<T>(string modId, string name, int version, RecordMigration<T> migrate, Func<T> create)
    : StoreDocument(modId, name, version), IWorldState<T>
{
    private T _value;
    private bool _has;

    string IWorldState<T>.ModId => ModId;
    string IWorldState<T>.Name => Name;
    int IWorldState<T>.Version => Version;
    bool IWorldState<T>.IsReady => IsReady;
    bool IWorldState<T>.IsReadOnly => IsReadOnly;
    public event Action Loaded;

    public bool TryRead(out T value)
    {
        value = default;
        if (!IsReady || !GameplayAuthority.IsAuthority) return false;
        if (!_has && create != null && create() is { } made)
        {
            _value = made;
            _has = true;
        }
        value = _value;
        return _has;
    }

    public bool Write(in T value)
    {
        if (!CanWrite) return false;
        _value = value;
        _has = true;
        Dirty = true;
        return true;
    }

    internal override string Serialize() => new JsonObject
    {
        ["v"] = Version,
        ["data"] = _has ? JsonSerializer.SerializeToNode(_value, GameplayStore.Json) : null
    }.ToJsonString();

    protected override bool Read(JsonElement root, int storedVersion)
    {
        var data = root.GetProperty("data");
        if (data.ValueKind == JsonValueKind.Null) return true;
        if (!Migrate(migrate, storedVersion, data, out var value)) return false;
        _value = value;
        _has = true;
        Dirty = storedVersion != Version;
        return true;
    }

    protected override void Clear()
    {
        _value = default;
        _has = false;
    }

    protected override void Opened() => StoreDocuments.Raise(Loaded);
}

internal sealed class PlayerDocument<T>(string modId, string name, int version, RecordMigration<T> migrate, Func<T> create)
    : StoreDocument(modId, name, version), IPlayerRecords<T>
{
    private readonly Dictionary<PlayerKey, Entry> _players = new();
    private Func<T, T> _summarize;
    private double _unseenHours = 60 * 24;

    private sealed class Entry
    {
        internal T Value;
        internal double Seen;
        internal bool Summary;
    }

    string IPlayerRecords<T>.ModId => ModId;
    string IPlayerRecords<T>.Name => Name;
    int IPlayerRecords<T>.Version => Version;
    bool IPlayerRecords<T>.IsReady => IsReady;
    bool IPlayerRecords<T>.IsReadOnly => IsReadOnly;
    public IReadOnlyCollection<PlayerKey> Players => _players.Keys;
    public event Action<PlayerKey> Loaded;

    public bool TryRead(PlayerKey player, out T value)
    {
        value = default;
        if (!IsReady || !GameplayAuthority.IsAuthority || !_players.TryGetValue(player, out var entry)) return false;
        value = entry.Value;
        return true;
    }

    public T GetOrCreate(PlayerKey player)
    {
        if (TryRead(player, out var value)) return value;
        return create != null ? create() : default;
    }

    public bool Write(PlayerKey player, in T value)
    {
        if (!CanWrite || !player.IsValid) return false;
        if (!_players.TryGetValue(player, out var entry)) _players[player] = entry = new Entry();
        entry.Value = value;
        entry.Seen = GameClock.GameHours;
        entry.Summary = false;
        Dirty = true;
        return true;
    }

    public bool Remove(PlayerKey player)
    {
        if (!CanWrite || !_players.Remove(player)) return false;
        Dirty = true;
        return true;
    }

    public void SetCompaction(Func<T, T> summarize, double unseenGameDays = 60)
    {
        _summarize = summarize;
        _unseenHours = Math.Max(1, unseenGameDays) * 24;
    }

    internal override bool CanSummarize => _summarize != null;

    // First everyone unseen past the mod's span; when that isn't enough, the least recently seen one at a time until the
    // estimated saving covers the excess. The caller measures again and asks for more if needed.
    internal override bool Shrink(int bytes)
    {
        if (Compact(_unseenHours)) return true;
        if (_summarize == null || !CanWrite) return false;
        var saved = 0;
        foreach (var (player, entry) in _players.Where(p => !p.Value.Summary).OrderBy(p => p.Value.Seen).ToList())
        {
            var before = Measure(entry.Value);
            saved += before - (Summarize(player, entry) ? Measure(entry.Value) : 0);
            if (saved >= bytes) break;
        }
        return saved > 0;
    }

    internal override bool Compact(double unseenHours)
    {
        if (_summarize == null || !CanWrite) return false;
        var now = GameClock.GameHours;
        var compacted = false;
        foreach (var (player, entry) in _players.ToList())
        {
            if (entry.Summary || now - entry.Seen < unseenHours) continue;
            Summarize(player, entry);
            compacted = true;
        }
        return compacted;
    }

    // A summary that comes back null held nothing worth keeping, so the player's record goes; false then.
    private bool Summarize(PlayerKey player, Entry entry)
    {
        Dirty = true;
        var summary = _summarize(entry.Value);
        if (summary is null)
        {
            _players.Remove(player);
            return false;
        }
        entry.Value = summary;
        entry.Summary = true;
        return true;
    }

    private static int Measure(T value) => JsonSerializer.SerializeToUtf8Bytes(value, GameplayStore.Json).Length;

    internal override string Serialize()
    {
        var players = new JsonObject();
        foreach (var (key, entry) in _players.OrderBy(p => p.Key.SteamId))
        {
            var node = new JsonObject
            {
                ["seen"] = Math.Round(entry.Seen, 3),
                ["data"] = JsonSerializer.SerializeToNode(entry.Value, GameplayStore.Json)
            };
            if (entry.Summary) node["summary"] = true;
            players[key.ToString()] = node;
        }
        return new JsonObject { ["v"] = Version, ["players"] = players }.ToJsonString();
    }

    protected override bool Read(JsonElement root, int storedVersion)
    {
        foreach (var player in root.GetProperty("players").EnumerateObject())
        {
            if (!PlayerKey.TryParse(player.Name, out var key)) continue;
            if (!Migrate(migrate, storedVersion, player.Value.GetProperty("data"), out var value)) return false;
            _players[key] = new Entry
            {
                Value = value,
                Seen = player.Value.TryGetProperty("seen", out var seen) ? seen.GetDouble() : 0,
                Summary = player.Value.TryGetProperty("summary", out var summary) && summary.GetBoolean()
            };
        }
        Dirty = storedVersion != Version;
        Adopt();
        return true;
    }

    // A single player world hosted for the first time keeps a Steam-less session's records under the host's key.
    private void Adopt()
    {
        if (GameplayAuthority.Mode != GameplayMode.Server || !GameplayAuthority.TryGetLocalKey(out var host)
            || GameplayAuthority.IsFallback(host) || _players.ContainsKey(host)) return;
        var fallback = _players.Keys.FirstOrDefault(GameplayAuthority.IsFallback);
        if (!fallback.IsValid) return;
        _players[host] = _players[fallback];
        _players.Remove(fallback);
        Dirty = true;
        RuntimeEntryPoint.LogSource?.LogInfo("Gameplay records: " + Key + " moved the single player record to the host's account " + host + ".");
    }

    protected override void Clear() => _players.Clear();

    protected override void Opened()
    {
        if (Loaded == null) return;
        foreach (var key in _players.Keys.ToArray())
            foreach (var handler in Delegate.EnumerateInvocationList(Loaded))
            {
                try { ((Action<PlayerKey>)handler)(key); }
                catch (Exception error) { GameplayRuntime.ReportHandler("store", error); }
            }
    }
}
