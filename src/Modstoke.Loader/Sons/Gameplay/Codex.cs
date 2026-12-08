// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using Modstoke.Loader;

namespace Modstoke.Sons.Gameplay;

/// <summary>A note of a codex entry, readable once the player's count for the entry reaches <see cref="At"/>.</summary>
public readonly record struct CodexNote(int At, string TextKey);

/// <summary>A codex entry as its mod defines it in <c>defs</c>, kind <c>codex.entry</c>.</summary>
/// <remarks>
/// Text fields are keys in the defining mod's text. An entry unlocks only from evidence the player saw: one of its
/// <see cref="Items"/> picked up, made, eaten or worn (or already crafted, eaten or looked over in the save), one of its
/// <see cref="Actors"/> fought, one of its <see cref="Places"/> found on the GPS, or one of its <see cref="Flags"/> reached.
/// </remarks>
public sealed class CodexEntry
{
    internal CodexEntry(DefId id, string section, int order, string nameKey, CodexNote[] notes, int[] items, int[] actors,
        string[] places, string[] flags)
    {
        Id = id;
        Key = id.ToString();
        Section = section;
        Order = order;
        NameKey = nameKey;
        Notes = notes;
        Items = items;
        Actors = actors;
        Places = places;
        Flags = flags;
    }

    public DefId Id { get; }
    /// <summary>The id as "mod:name", as records keep it.</summary>
    internal string Key { get; }
    /// <summary>"items", "creatures", "places", or a section of the mod's own.</summary>
    public string Section { get; }
    public int Order { get; }
    public string NameKey { get; }
    /// <summary>In order of <see cref="CodexNote.At"/>; the first is readable as soon as the entry is found.</summary>
    public IReadOnlyList<CodexNote> Notes { get; }
    /// <summary>Item ids. Every pickup, craft, meal, print or wearing counts once.</summary>
    public IReadOnlyList<int> Items { get; }
    /// <summary>Actor type ids (the game's VailActorTypeId). Hurting one unlocks the entry; every kill counts.</summary>
    public IReadOnlyList<int> Actors { get; }
    /// <summary>GPS points of interest by link name, as the game saves "PointOfInterestFound_" and the name.</summary>
    public IReadOnlyList<string> Places { get; }
    /// <summary>The game's named story values, reached once above zero.</summary>
    public IReadOnlyList<string> Flags { get; }
    /// <summary>Unlocked by its own mod on the authority (<see cref="Codex.TryUnlock"/>, <see cref="Codex.TryNote"/>),
    /// from evidence only that mod has; <c>"granted": true</c> in the definition.</summary>
    public bool Granted { get; private init; }

    /// <summary>
    /// Whether a joined player's own report can unlock it: anything a client sees for itself. Creatures are only ever
    /// unlocked from fights the server observed.
    /// </summary>
    public bool Claimable => Items.Count > 0 || Places.Count > 0 || Flags.Count > 0;

    /// <summary>How many notes a count makes readable; a found entry always shows its first.</summary>
    public int NotesAt(int count)
    {
        var readable = 0;
        while (readable < Notes.Count && Notes[readable].At <= Math.Max(count, 1)) readable++;
        return readable;
    }

    /// <summary>The count past which nothing new can be read.</summary>
    internal int LastNoteAt => Math.Max(1, Notes[^1].At);

    internal static bool TryParse(DefId id, JsonElement json, out CodexEntry entry, out string error)
    {
        entry = null;
        var section = Text(json, "section");
        var name = Text(json, "name");
        error = section == null ? "it needs a \"section\"" : name == null ? "it needs a \"name\" key" : null;
        if (error != null) return false;
        var notes = new List<CodexNote>();
        if (json.TryGetProperty("notes", out var list) && list.ValueKind == JsonValueKind.Array)
            foreach (var note in list.EnumerateArray())
            {
                var text = Text(note, "text");
                var at = note.TryGetProperty("at", out var a) && a.TryGetInt32(out var n) ? n : 1;
                if (text == null || at < 1 || at > byte.MaxValue || notes.Count > 0 && at <= notes[^1].At)
                {
                    // Joined players hear counts as a byte, so a later note would never reach them.
                    error = "each note needs a \"text\" key and an \"at\" count from 1 to 255, above the note before";
                    return false;
                }
                notes.Add(new CodexNote(at, text));
            }
        if (notes.Count == 0 || notes[0].At > 1)
        {
            error = "it needs a first note at 1";
            return false;
        }
        var items = Numbers(json, "items");
        var actors = Numbers(json, "actors");
        var places = Texts(json, "places");
        var flags = Texts(json, "flags");
        if (items == null || actors == null || places == null || flags == null)
        {
            error = "\"items\" and \"actors\" are lists of ids above zero, \"places\" and \"flags\" lists of names";
            return false;
        }
        var granted = json.TryGetProperty("granted", out var g) && g.ValueKind == JsonValueKind.True;
        if (items.Length + actors.Length + places.Length + flags.Length == 0 && !granted)
        {
            error = "nothing unlocks it: give it items, actors, places or flags, or \"granted\": true for one its mod unlocks itself";
            return false;
        }
        var order = json.TryGetProperty("order", out var o) && o.TryGetInt32(out var value) ? value : 0;
        entry = new CodexEntry(id, section, order, name, notes.ToArray(), items, actors, places, flags) { Granted = granted };
        return true;
    }

    private static string Text(JsonElement json, string name)
        => json.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString() : null;

    private static int[] Numbers(JsonElement json, string name)
    {
        if (!json.TryGetProperty(name, out var list)) return Array.Empty<int>();
        if (list.ValueKind != JsonValueKind.Array) return null;
        var numbers = new List<int>();
        foreach (var item in list.EnumerateArray())
        {
            if (!item.TryGetInt32(out var number) || number <= 0) return null;
            numbers.Add(number);
        }
        return numbers.ToArray();
    }

    private static string[] Texts(JsonElement json, string name)
    {
        if (!json.TryGetProperty(name, out var list)) return Array.Empty<string>();
        if (list.ValueKind != JsonValueKind.Array) return null;
        var texts = new List<string>();
        foreach (var item in list.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString())) return null;
            texts.Add(item.GetString());
        }
        return texts.ToArray();
    }
}

/// <summary>What a player has of an entry.</summary>
/// <param name="Count">Kills for a creature, times held, made or eaten for an item; 0 for an entry found without one.</param>
/// <param name="FirstHours">Game hours when it was found.</param>
/// <param name="AtLeast">The count is a floor: a joined player hears counts only up to the entry's last note.</param>
public readonly record struct CodexMark(int Count, double FirstHours, Trust Trust, bool AtLeast = false);

/// <summary>A player found an entry, or read deeper into one.</summary>
/// <param name="Notes">How many of the entry's notes are readable now.</param>
/// <param name="Quiet">Found by reading the save, or by a joining player's first sync, rather than by something just done.</param>
/// <param name="IsNew">The entry was just found, whatever its count; otherwise a note further into it was reached.</param>
public readonly record struct CodexUnlocked(PlayerKey Player, CodexEntry Entry, int Notes, Trust Trust, bool Quiet, bool IsNew);

/// <summary>The survivor's codex: entries mods define, unlocked per player from what that player saw and did.</summary>
/// <remarks>
/// Game thread only. The authority (single player or a server) keeps each player's entries in the world save and sends a
/// joined player theirs. A joined player's own crafting, eating and first looks reach the server as claims, which can
/// unlock codex entries and nothing else; creatures unlock only from fights the server saw. The codex notes what was
/// seen in any mode, creative included, since it grants nothing. Players and servers without codex content send and
/// receive nothing, and vanilla players never hear of it.
/// </remarks>
public static partial class Codex
{
    public const string Kind = "codex.entry";
    // The records, the view and the claims belong to the Journal's share of the save and its network module, so a
    // player without codex content announces nothing for them.
    internal const string ModId = "modstoke.journal";
    private const int Schema = 1, CountLimit = 1_000_000;
    private static readonly Dictionary<DefId, CodexEntry> ById = new();
    private static readonly Dictionary<int, CodexEntry[]> ByItem = new(), ByActor = new();
    private static readonly List<IDisposable> Subscriptions = new();
    private static CodexEntry[] _entries = Array.Empty<CodexEntry>();
    private static IPlayerRecords<CodexRecord> _records;
    private static bool _installed;

    /// <summary>Every loaded entry, by section and order.</summary>
    public static IReadOnlyList<CodexEntry> Entries => _entries;

    /// <summary>A player found an entry or read deeper into one: on the authority for every player, elsewhere for this one.</summary>
    public static event Action<CodexUnlocked> Unlocked;

    public static bool TryGetEntry(DefId id, out CodexEntry entry) => ById.TryGetValue(id, out entry);

    /// <summary>This machine's player's mark on an entry, in single player, for a listen host and for a joined player.</summary>
    public static bool TryGetMark(DefId entry, out CodexMark mark)
    {
        mark = default;
        if (!GameplayAuthority.IsAuthority) return Known.TryGetValue(entry, out mark);
        return GameplayAuthority.TryGetLocalKey(out var local) && TryGetMark(local, entry, out mark);
    }

    /// <summary>A player's mark on an entry. Authority only.</summary>
    public static bool TryGetMark(PlayerKey player, DefId entry, out CodexMark mark)
    {
        mark = default;
        if (_records == null || !_records.TryRead(player, out var record)
            || !record.Entries.TryGetValue(ById.TryGetValue(entry, out var known) ? known.Key : entry.ToString(), out var stored))
            return false;
        mark = new CodexMark(stored.Count, stored.First, (Trust)stored.Trust);
        return true;
    }

    /// <summary>How many entries this machine's player has found.</summary>
    public static int Found
    {
        get
        {
            var found = 0;
            foreach (var entry in _entries)
                if (TryGetMark(entry.Id, out _)) found++;
            return found;
        }
    }

    /// <summary>Unlocks an entry for a player from a mod's own evidence. Authority only; false when it was already found.</summary>
    /// <remarks>Never grant rewards from an unlock: a claim from a joined player can unlock entries too.</remarks>
    public static bool TryUnlock(PlayerKey player, DefId entry, Trust trust)
        => GameplayAuthority.IsAuthority && ById.TryGetValue(entry, out var found) && Mark(player, found, 0, trust, false) == MarkResult.Found;

    /// <summary>Raises a player's count on an entry to at least <paramref name="count"/>, finding the entry if need be.</summary>
    /// <remarks>
    /// Authority only; for entries whose notes follow something the mod itself keeps, such as a stage reached. True
    /// when the entry was found or its count rose. The count never falls.
    /// </remarks>
    public static bool TryNote(PlayerKey player, DefId entry, int count, Trust trust)
    {
        if (!GameplayAuthority.IsAuthority || count < 0 || !ById.TryGetValue(entry, out var found)) return false;
        var have = TryGetMark(player, entry, out var mark) ? mark.Count : 0;
        return Mark(player, found, Math.Max(0, count - have), trust, false) != MarkResult.Unchanged;
    }

    // The first note of a session otherwise compiles the codex's own write and every listener's reaction to it (a
    // toast, a journal line) in the frame it is granted.
    internal static void Warm()
    {
        try
        {
            Warmup.Prepare(typeof(Codex), typeof(CodexEntry), typeof(Hud), typeof(HudToasts));
            Warmup.Listeners(Unlocked);
        }
        catch (Exception error) { GameplayRuntime.ReportHandler("codex warm", error); }
    }

    internal static void Install()
    {
        if (_installed) return;
        _installed = true;
        _records = GameplayStore.RegisterPlayers<CodexRecord>(ModId, "codex", CodexRecord.Version, Migrate, () => new CodexRecord());
        _records.SetCompaction(Summarize);
        _records.Loaded += player => Dirty.Add(player);
        Definitions.Reloaded += _ => Refresh();
        Definitions.TryRegisterKind<CodexEntry>(Kind, Schema, CodexEntry.TryParse);
        Refresh();
    }

    // Entries arrive when the Loader has listed the mods, and again on a reload. The network and the event handlers
    // start with the first entries and stay for the run, since keys and intents can't be registered twice.
    private static void Refresh()
    {
        _entries = Definitions.All<CodexEntry>().OrderBy(e => e.Section, StringComparer.Ordinal).ThenBy(e => e.Order)
            .ThenBy(e => e.Id.ToString(), StringComparer.Ordinal).ToArray();
        ById.Clear();
        foreach (var entry in _entries) ById[entry.Id] = entry;
        Index(ByItem, entry => entry.Items);
        Index(ByActor, entry => entry.Actors);
        foreach (var gone in Pending.Keys.Where(id => !ById.ContainsKey(id)).ToArray()) Pending.Remove(gone);
        if (_entries.Length == 0 || Subscriptions.Count > 0) return;
        foreach (var kind in new[] { GameplayEventKind.ItemPickedUp, GameplayEventKind.ItemCrafted, GameplayEventKind.ItemConsumed,
                     GameplayEventKind.ItemPrinted, GameplayEventKind.ClothingAdded, GameplayEventKind.ItemLifted })
            Subscriptions.Add(GameplayEvents.Subscribe(kind, OnItem));
        Subscriptions.Add(GameplayEvents.Subscribe(GameplayEventKind.NpcHurt, OnActor));
        Subscriptions.Add(GameplayEvents.Subscribe(GameplayEventKind.NpcKilled, OnActor));
        Subscriptions.Add(GameplayEvents.Subscribe(GameplayEventKind.PointOfInterestDiscovered, OnPlace, EventSide.Local));
        StartNet();
        RuntimeEntryPoint.LogSource?.LogInfo("Codex: " + _entries.Length + " entries from " + string.Join(", ",
            _entries.Select(e => e.Id.Mod).Distinct(StringComparer.Ordinal)) + ".");
    }

    private static void Index(Dictionary<int, CodexEntry[]> index, Func<CodexEntry, IReadOnlyList<int>> ids)
    {
        index.Clear();
        foreach (var group in _entries.SelectMany(entry => ids(entry).Select(id => (id, entry))).GroupBy(pair => pair.id))
            index[group.Key] = group.Select(pair => pair.entry).Distinct().ToArray();
    }

    private static void OnItem(in GameplayEvent e)
    {
        // An entry names the game's item; a weapon that replaces it counts for it.
        if (!ByItem.TryGetValue(WeaponItems.GameIdOf(e.ItemId), out var entries)) return;
        foreach (var entry in entries) Witness(e, entry, 1);
    }

    // A trap's catch can be something the player never saw, so it only counts toward a creature already found.
    private static void OnActor(in GameplayEvent e)
    {
        if (!ByActor.TryGetValue(e.ActorTypeId, out var entries)) return;
        var trap = e.Key == "trap";
        foreach (var entry in entries)
            if (!trap || GameplayAuthority.IsAuthority && TryGetMark(e.Actor, entry.Id, out _))
                Witness(e, entry, e.Kind == GameplayEventKind.NpcKilled ? 1 : 0);
    }

    // The game names no place in this event, so the places are read from the save at the next sweep.
    private static void OnPlace(in GameplayEvent e) => SweepPlacesSoon();

    // The authority marks what it saw; a joined player notes its own action at once and claims it from the server.
    private static void Witness(in GameplayEvent e, CodexEntry entry, int count)
    {
        if (GameplayAuthority.IsAuthority) Mark(e.Actor, entry, count, e.Trust, false);
        else if (e.Session == 0) Claim(entry, count, false);
    }

    private enum MarkResult : byte { Unchanged, Counted, Found }

    private static MarkResult Mark(PlayerKey player, CodexEntry entry, int count, Trust trust, bool quiet)
    {
        if (!player.IsValid || _records == null || !_records.IsReady || _records.IsReadOnly) return MarkResult.Unchanged;
        if (!_records.TryRead(player, out var record))
        {
            // A record is started only for someone who reads it: this machine's player, a joined player whose codex said
            // hello, or a server's own grant. Vanilla visitors fighting on a server take no room in the save.
            if (!Reads(player) && trust != Trust.ServerAuthored) return MarkResult.Unchanged;
            record = new CodexRecord();
        }
        var found = !record.Entries.TryGetValue(entry.Key, out var mark);
        if (found) record.Entries[entry.Key] = mark = new CodexRecord.Mark { First = Math.Round(GameClock.GameHours, 2), Trust = (byte)trust };
        else if (count == 0 && (byte)trust <= mark.Trust) return MarkResult.Unchanged;
        var before = found ? 0 : entry.NotesAt(mark.Count);
        var (shown, trusted) = (Shown(entry, mark.Count), mark.Trust);
        mark.Count = Math.Min(CountLimit, mark.Count + count);
        mark.Trust = Math.Max(mark.Trust, (byte)trust);
        _records.Write(player, record);
        // A joined player's view changes only with what it shows; kills past an entry's last note send nothing.
        if (found || Shown(entry, mark.Count) != shown || mark.Trust != trusted) Dirty.Add(player);
        var notes = entry.NotesAt(mark.Count);
        if (notes > before) Raise(new CodexUnlocked(player, entry, notes, trust, quiet, found));
        return found ? MarkResult.Found : MarkResult.Counted;
    }

    private static void Raise(in CodexUnlocked unlocked)
    {
        var handlers = Unlocked;
        if (handlers == null) return;
        foreach (var handler in Delegate.EnumerateInvocationList(handlers))
        {
            try { handler(unlocked); }
            catch (Exception error) { GameplayRuntime.ReportHandler("codex", error); }
        }
    }

    // A player unseen for a long while keeps which entries they found and how far into each they read; when and how many
    // times go, which is most of a record.
    private static CodexRecord Summarize(CodexRecord record)
    {
        var summary = new CodexRecord();
        foreach (var (id, mark) in record.Entries)
            summary.Entries[id] = new CodexRecord.Mark
            {
                Count = DefId.TryParse(id, out var key) && ById.TryGetValue(key, out var entry) ? Shown(entry, mark.Count) : mark.Count,
                Trust = mark.Trust
            };
        return summary;
    }

    // Version 1 is the first; there is nothing older to read.
    private static bool Migrate(int fromVersion, JsonElement stored, out CodexRecord value)
    {
        value = null;
        return false;
    }

    /// <summary>A world closed: what a joined player knew, and the reads of the save, start again with the next one.</summary>
    internal static void Reset()
    {
        Known.Clear();
        Sightings.Clear();
        Pending.Clear();
        InFlight.Clear();
        Dirty.Clear();
        ResetSweep();
        Readers.Clear();
        _synced = _announced = false;
        _claimBackoff = ClaimSeconds;
    }

    /// <summary>
    /// <c>gameplay.codex [steamId]</c> lists a player's entries (this machine's player by default);
    /// <c>gameplay.codex unlock &lt;mod:entry&gt; [steamId]</c> unlocks one on the authority, for testing, and logs it.
    /// </summary>
    internal static ServerHostReply Command(string[] args)
    {
        var player = PlayerKey.None;
        if (args.Length > 0 && args[0] == "unlock")
        {
            if (args.Length is < 2 or > 3 || !DefId.TryParse(args[1], out var id) || args.Length == 3 && !PlayerKey.TryParse(args[2], out player))
                return ServerHostReply.Fail("invalid-arguments", "gameplay.codex unlock <mod:entry> [steamId]");
            if (!GameplayAuthority.IsAuthority) return ServerHostReply.Fail("refused", "Only single player or the server unlocks entries.");
            if (!player.IsValid && !GameplayAuthority.TryGetLocalKey(out player))
                return ServerHostReply.Fail("invalid-arguments", "Name the player's Steam ID on a dedicated server.");
            if (!ById.TryGetValue(id, out var entry)) return ServerHostReply.Fail("invalid-arguments", "No codex entry " + id + ".");
            if (_records is not { IsReady: true }) return ServerHostReply.Fail("not-ready", "The world's codex records aren't loaded yet.");
            if (_records.IsReadOnly) return ServerHostReply.Fail("read-only", "This world's codex records are read-only.");
            var result = Mark(player, entry, 0, Trust.ServerAuthored, false);
            RuntimeEntryPoint.LogSource?.LogInfo("Codex: " + id + " unlocked for " + player + " from the console (" + result + ").");
            return ServerHostReply.Ok(null, id + (result == MarkResult.Found ? " unlocked for " : " was already found by ") + player);
        }
        if (args.Length > 1 || args.Length == 1 && !PlayerKey.TryParse(args[0], out player))
            return ServerHostReply.Fail("invalid-arguments", "gameplay.codex [steamId] | unlock <mod:entry> [steamId]");
        if (!player.IsValid) GameplayAuthority.TryGetLocalKey(out player);
        var lines = new List<string>
        {
            _entries.Length + " entries, " + (_records?.Players.Count ?? 0) + " player record(s), route " + GameplayStore.Route
                + (Backfilled ? ", backfilled" : "") + (Pending.Count > 0 ? ", " + Pending.Count + " claim(s) waiting" : "")
                + (_claimsTaken > 0 ? ", " + _claimsTaken + " claim(s) taken" : "")
        };
        foreach (var entry in _entries)
        {
            var known = GameplayAuthority.IsAuthority ? TryGetMark(player, entry.Id, out var mark) : Known.TryGetValue(entry.Id, out mark);
            lines.Add("  " + entry.Id + " [" + entry.Section + "] " + (known
                ? "found h" + mark.FirstHours.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) + " count "
                  + mark.Count + (mark.AtLeast ? "+" : "") + " " + mark.Trust + ", notes " + entry.NotesAt(mark.Count) + "/" + entry.Notes.Count
                : "locked"));
        }
        return ServerHostReply.Ok(null, string.Join("\n", lines));
    }

    /// <summary>A player's codex in the world save: entries by id, as "mod:name".</summary>
    internal sealed class CodexRecord
    {
        internal const int Version = 1;

        public Dictionary<string, Mark> Entries = new(StringComparer.Ordinal);

        // Short names, and zeros left out: one of these per entry per player, within the Journal's 384 KiB of the save.
        internal sealed class Mark
        {
            [JsonPropertyName("n"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public int Count;
            [JsonPropertyName("h"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public double First;
            [JsonPropertyName("t"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public byte Trust;
        }
    }
}
