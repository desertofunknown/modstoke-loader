// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Modstoke.Loader;

namespace Modstoke.Sons.Gameplay;

/// <summary>How worn an item is: Sound down to half, Worn to a quarter, Damaged until nothing is left, then Broken.</summary>
public enum ConditionBand : byte { Sound, Worn, Damaged, Broken }

/// <summary>How well an item was made.</summary>
public enum ItemQuality : byte { Crude, Standard, Fine, Masterwork }

/// <summary>An item's condition as a share of new (0 to 1), the most mending can bring it back to, and its quality.</summary>
public readonly record struct ItemConditionState(float Condition, float Maximum, ItemQuality Quality)
{
    public ConditionBand Band => ItemCondition.BandOf(Condition);
}

/// <summary>One player's item changed: on the authority any player's, on a client its own as the server sent it.</summary>
public readonly record struct ConditionChange(PlayerKey Owner, int ItemId, ItemConditionState Before, ItemConditionState After, string Reason);

/// <summary>The condition and quality of the tools and weapons players carry, kept by the authority per player and item.</summary>
/// <remarks>
/// Game thread only. The game's items carry nothing a save could keep a value on, and a player carries one of each
/// tool, so a record belongs to an account and an item id: wherever a player's axe goes, its condition stays with the
/// account, and dropping it or storing it never resets it. On a server a record moves to another account with the item
/// when the server sees it go: stored by one joined player and taken from that storage by another, or dropped by one and
/// picked up from that drop by another. An item that arrives some other way (a listen host's own hands, a death bag)
/// takes the account's own record for it, else a new one. The mod that keeps the ledger opens it under its own id and
/// names the items; while its predicate says no, nothing is read, written or sent. Records live in the world save;
/// a client sees only its own, as the server sends them.
/// </remarks>
public static partial class ItemCondition
{
    public const float WornBelow = 0.5f, DamagedBelow = 0.25f;
    private const string ViewKey = "condition";
    // A view goes out at most once a second while an item wears, and at once when its band changes. The serving side
    // looks ten times a second; only the plate follows every frame.
    private const float SendSeconds = 1f, ServeSeconds = 0.1f;
    private static readonly Dictionary<int, ItemQuality> Tracked = new();
    private static readonly Dictionary<int, ItemConditionState> Shown = new();
    private static readonly HashSet<PlayerKey> Dirty = new(), Urgent = new();
    private static readonly List<PlayerKey> Due = new();
    private static readonly Dictionary<PlayerKey, float> SentAt = new();
    private static IPlayerRecords<ConditionLedger> _records;
    private static NetStateKey<ConditionView> _view;
    private static Func<bool> _active;
    private static string _modId;
    // Places name storages and pickups by their network ids, which only hold for one run of a world; the epoch keeps
    // a place saved in an earlier run from matching whatever has that id now.
    private static string _epoch = NewEpoch();
    private static bool _viewReceived, _served;
    private static float _nextServe;

    /// <summary>A record changed. On a client this is its own player's, as the server sent it.</summary>
    public static event Action<ConditionChange> Changed;

    /// <summary>The words the inventory's item info shows under a tracked item, in the player's language: a line, and a band
    /// word for the chip beside it (null for none). A null line shows nothing. Asked only when the item or its state changes.</summary>
    public static Func<int, ItemConditionState, (string Line, string Band)> PlateText { get; set; }

    /// <summary>The ledger is open and its mod's predicate allows it now.</summary>
    public static bool IsActive => _active != null && _active();

    /// <summary>On a client, whether the server keeps condition for it (it has sent this player's records).</summary>
    public static bool IsKept => GameplayAuthority.IsAuthority ? IsActive : IsActive && _viewReceived;

    public static ConditionBand BandOf(float condition) => condition <= 0 ? ConditionBand.Broken
        : condition < DamagedBelow ? ConditionBand.Damaged
        : condition < WornBelow ? ConditionBand.Worn
        : ConditionBand.Sound;

    /// <summary>Opens the ledger for the mod that keeps it. Call once at mod start on every side; again after a restart.</summary>
    /// <remarks>The ledger is stored and sent under <paramref name="modId"/>, so only that mod's players receive it.
    /// <paramref name="active"/> is asked on every read and write, so keep it to a cached value.</remarks>
    public static bool TryOpen(string modId, Func<bool> active, out string problem)
    {
        problem = null;
        if (active == null) problem = "The ledger needs a predicate for when it is in use.";
        else if (_modId != null && _modId != modId) problem = "The item condition ledger is already kept by " + _modId + ".";
        if (problem != null) return false;
        if (_records == null)
        {
            try
            {
                _records = GameplayStore.RegisterPlayers<ConditionLedger>(modId, "condition", ConditionLedger.Version, Migrate,
                    () => new ConditionLedger());
                _view = NetState.Register(modId, ViewKey, NetScope.Owner, new ViewCodec());
            }
            catch (ArgumentException error)
            {
                _records = null;
                problem = error.Message;
                return false;
            }
            _records.SetCompaction(ConditionLedger.Summarize);
            _view.Changed += Received;
            ServerSessions.PlayerJoined += Joined;
            GameplayStore.Loaded += StoreLoaded;
            InstallCustody();
        }
        _modId = modId;
        _active = active;
        return true;
    }

    /// <summary>Stops reading and writing until opened again. The stored records stay in the save.</summary>
    public static void Close()
    {
        _active = null;
        PlateText = null;
        ClearShown();
    }

    /// <summary>Names an item that carries condition, with the quality one starts at. Call at mod start on every side.</summary>
    /// <remarks>
    /// A record is kept under the game's item id. A weapon item that replaces a game weapon reads and writes that
    /// weapon's record, so a tool keeps its wear between single player, a server and a world without the mod.
    /// </remarks>
    public static bool TryTrack(int itemId, ItemQuality quality = ItemQuality.Standard)
    {
        if (itemId <= 0) return false;
        Tracked[WeaponItems.GameIdOf(itemId)] = quality;
        return true;
    }

    public static bool IsTracked(int itemId) => Tracked.ContainsKey(WeaponItems.GameIdOf(itemId));

    /// <summary>A player's record for an item on the authority, or a new item's when there is none yet. Allocation free.</summary>
    public static bool TryRead(PlayerKey owner, int itemId, out ItemConditionState state)
    {
        state = default;
        itemId = WeaponItems.GameIdOf(itemId);
        if (!Tracked.TryGetValue(itemId, out var quality) || !IsActive || !GameplayAuthority.IsAuthority
            || _records is not { IsReady: true }) return false;
        state = _records.TryRead(owner, out var ledger) && ledger.Find(itemId) is { } entry ? entry.State : New(quality);
        return true;
    }

    /// <summary>This machine's player's item: the ledger on an authority, the server's last word on a client.</summary>
    public static bool TryReadLocal(int itemId, out ItemConditionState state)
    {
        itemId = WeaponItems.GameIdOf(itemId);
        if (GameplayAuthority.IsAuthority)
        {
            state = default;
            return GameplayAuthority.TryGetLocalKey(out var key) && TryRead(key, itemId, out state);
        }
        if (!IsKept || !Tracked.TryGetValue(itemId, out var quality))
        {
            state = default;
            return false;
        }
        if (!Shown.TryGetValue(itemId, out state)) state = New(quality);
        return true;
    }

    /// <summary>Takes <paramref name="amount"/> (a share of new) off a player's item. Authority only.</summary>
    public static bool TryWear(PlayerKey owner, int itemId, float amount, string reason, out ItemConditionState after)
        => Change(owner, itemId, Edit.Wear, amount, 0, default, reason, out after);

    /// <summary>Restores up to <paramref name="restore"/> and lowers the item's maximum by <paramref name="maximumLoss"/>
    /// first. Authority only; refused for an item already at its maximum.</summary>
    public static bool TryMend(PlayerKey owner, int itemId, float restore, float maximumLoss, string reason, out ItemConditionState after)
        => Change(owner, itemId, Edit.Mend, restore, maximumLoss, default, reason, out after);

    /// <summary>Sets a player's item outright, for tests and staff. Authority only.</summary>
    public static bool TrySet(PlayerKey owner, int itemId, in ItemConditionState state, string reason, out ItemConditionState after)
        => Change(owner, itemId, Edit.Set, 0, 0, state, reason, out after);

    /// <summary>Every record on the authority: owner, item, state and where the ledger last saw it.</summary>
    public static IEnumerable<(PlayerKey Owner, int ItemId, ItemConditionState State, string Place)> Records()
    {
        if (_records is not { IsReady: true } || !GameplayAuthority.IsAuthority) yield break;
        foreach (var owner in _records.Players)
            if (_records.TryRead(owner, out var ledger))
                foreach (var entry in ledger.Items) yield return (owner, entry.Item, entry.State, entry.Place);
    }

    internal static void Tick(float now)
    {
        using (Timings.MeasureCapture("Gameplay.Condition"))
        {
            // The plate is courtesy; whatever breaks it must never stop the ledger or the foundations ticking after it.
            // It also carries mod items' descriptions, so it runs without a keeping mod too.
            try { ConditionPlate.Tick(); }
            catch (Exception error)
            {
                ConditionPlate.Stop();
                GameplayRuntime.ReportHandler("item condition plate", error);
            }
            if (_records == null || now < _nextServe) return;
            _nextServe = now + ServeSeconds;
            Serve(now);
        }
    }

    private static void Serve(float now)
    {
        if (GameplayAuthority.Mode == GameplayMode.Client)
        {
            if (_viewReceived && !NetState.IsConnected) ClearShown();
            return;
        }
        if (GameplayAuthority.Mode != GameplayMode.Server || !IsActive)
        {
            if (_served) Withdraw();
            _served = false;
            Dirty.Clear();
            Urgent.Clear();
            HeldStorage.Clear();
            return;
        }
        // Switched on in play: everyone already here gets their records, which also tells them the server keeps them.
        if (!_served)
        {
            _served = true;
            MarkJoined();
        }
        if (!_records.IsReady) return;
        SettleStorage();
        Send(now);
    }

    private static ItemConditionState New(ItemQuality quality) => new(1, 1, quality);

    private enum Edit : byte { Wear, Mend, Set }

    private static bool Change(PlayerKey owner, int itemId, Edit edit, float amount, float loss, in ItemConditionState set, string reason,
        out ItemConditionState after)
    {
        after = default;
        itemId = WeaponItems.GameIdOf(itemId);
        if (!owner.IsValid || !Tracked.TryGetValue(itemId, out var quality) || !IsActive || !GameplayAuthority.IsAuthority
            || _records is not { IsReady: true, IsReadOnly: false } || !float.IsFinite(amount) || !float.IsFinite(loss)) return false;
        var ledger = _records.GetOrCreate(owner);
        var entry = ledger.Find(itemId);
        var before = entry?.State ?? New(quality);
        // A mend that wouldn't raise the condition (it is already within the maximum's loss of it) is no mend.
        if (edit == Edit.Mend && Math.Min(Math.Clamp(before.Maximum - Math.Max(0, loss), 0.05f, 1), before.Condition + Math.Max(0, amount))
            <= before.Condition) return false;
        if (edit == Edit.Set && (!float.IsFinite(set.Condition) || !float.IsFinite(set.Maximum) || set.Quality > ItemQuality.Masterwork))
            return false;
        entry ??= ledger.Add(itemId, quality);
        switch (edit)
        {
            case Edit.Wear:
                entry.Condition = Clean(entry.Condition - Math.Max(0, amount));
                break;
            case Edit.Mend:
                entry.Maximum = Math.Clamp(entry.Maximum - Math.Max(0, loss), 0.05f, 1);
                entry.Condition = Math.Min(entry.Maximum, Clean(entry.Condition + Math.Max(0, amount)));
                break;
            default:
                entry.Maximum = Math.Clamp(set.Maximum, 0.05f, 1);
                entry.Condition = Math.Min(entry.Maximum, Clean(set.Condition));
                entry.Quality = set.Quality;
                break;
        }
        // Wear and mending happen in the player's own hands or on their mat.
        entry.Place = "";
        entry.Hours = GameClock.GameHours;
        _records.Write(owner, ledger);
        after = entry.State;
        if (after != before) Report(owner, itemId, before, after, reason);
        return true;
    }

    // Float wear never quite reaches nothing; a tenth of a percent is nothing.
    private static float Clean(float condition) => condition < 0.001f ? 0 : Math.Min(condition, 1);

    private static void Report(PlayerKey owner, int itemId, ItemConditionState before, ItemConditionState after, string reason)
    {
        Dirty.Add(owner);
        if (before.Band != after.Band || reason != "wear") Urgent.Add(owner);
        Raise(new ConditionChange(owner, itemId, before, after, reason));
    }

    private static void Raise(in ConditionChange change)
    {
        var handlers = Changed;
        if (handlers == null) return;
        foreach (var handler in Delegate.EnumerateInvocationList(handlers))
            try { handler(change); }
            catch (Exception error) { GameplayRuntime.ReportHandler("item condition", error); }
    }

    // Each joined Modstoke player gets their own records when they join and as they change; an empty view still tells the
    // client that this server keeps condition. The host's own player reads the ledger directly.
    private static void Send(float now)
    {
        if (Dirty.Count == 0) return;
        GameplayAuthority.TryGetLocalKey(out var host);
        foreach (var owner in Dirty)
            if (Urgent.Contains(owner) || !SentAt.TryGetValue(owner, out var at) || now - at >= SendSeconds || now < at) Due.Add(owner);
        foreach (var owner in Due)
        {
            Dirty.Remove(owner);
            Urgent.Remove(owner);
            if (owner == host || !InWorld(owner)) continue;
            _view.TrySet(owner, ConditionView.Of(_records.TryRead(owner, out var ledger) ? ledger : null));
            SentAt[owner] = now;
        }
        Due.Clear();
    }

    private static bool InWorld(PlayerKey key)
    {
        foreach (var player in ServerSessions.Players)
            if (GameplayAuthority.TryGetKey(player.Session, out var joined) && joined == key) return true;
        return false;
    }

    private static void Joined(ServerPlayer player)
    {
        if (!GameplayAuthority.TryGetKey(player.Session, out var key)) return;
        Dirty.Add(key);
        Urgent.Add(key);
    }

    private static void MarkJoined()
    {
        foreach (var player in ServerSessions.Players) Joined(player);
    }

    private static void StoreLoaded()
    {
        _epoch = NewEpoch();
        HeldStorage.Clear();
        StorageAt.Clear();
        SentAt.Clear();
        MarkJoined();
    }

    private static string NewEpoch() => Guid.NewGuid().ToString("N")[..8];

    // Switched off in play: everyone who had records is told the server keeps none now, and a player joining later
    // hears the same, so no client goes on showing what the server stopped keeping.
    private static void Withdraw()
    {
        foreach (var owner in SentAt.Keys) _view.TrySet(owner, ConditionView.Withdrawn);
        SentAt.Clear();
    }

    // The first view after joining is the records as they stand, not news; later ones report what changed. An item missing
    // from a view has no record any more (it went to another player with the item), so it reads as new again.
    private static void Received(ConditionView view)
    {
        if (GameplayAuthority.IsAuthority || view == null) return;
        // The server switched condition off. A view that arrives before this client's copy of the rule says on is kept;
        // reads wait for the rule anyway.
        if (!view.Kept)
        {
            ClearShown();
            return;
        }
        var news = _viewReceived;
        GameplayAuthority.TryGetLocalKey(out var local);
        var before = new Dictionary<int, ItemConditionState>(Shown);
        Shown.Clear();
        foreach (var (itemId, state) in view.Items)
            if (Tracked.ContainsKey(itemId)) Shown[itemId] = state;
        _viewReceived = true;
        if (!news) return;
        foreach (var (itemId, quality) in Tracked)
        {
            var was = before.TryGetValue(itemId, out var shown) ? shown : New(quality);
            var now = Shown.TryGetValue(itemId, out var current) ? current : New(quality);
            if (was != now) Raise(new ConditionChange(local, itemId, was, now, "server"));
        }
    }

    private static void ClearShown()
    {
        Shown.Clear();
        _viewReceived = false;
    }

    // Version 1 is the first; nothing older exists.
    private static bool Migrate(int fromVersion, JsonElement stored, out ConditionLedger value)
    {
        value = null;
        return false;
    }

    /// <summary>One account's records, as saved.</summary>
    internal sealed class ConditionLedger
    {
        internal const int Version = 1;
        // A player holds one of each tool; the rest are ones they put somewhere, kept to follow the item back.
        private const int PerItem = 4;

        public List<ConditionEntry> Items = new();

        // The record in hand if there is one, else the one they last let go of.
        internal ConditionEntry Find(int itemId)
        {
            ConditionEntry found = null;
            foreach (var entry in Items)
            {
                if (entry.Item != itemId) continue;
                if (entry.Place.Length == 0) return entry;
                if (found == null || entry.Hours > found.Hours) found = entry;
            }
            return found;
        }

        internal ConditionEntry Held(int itemId)
        {
            foreach (var entry in Items)
                if (entry.Item == itemId && entry.Place.Length == 0) return entry;
            return null;
        }

        internal ConditionEntry Add(int itemId, ItemQuality quality) => Keep(new ConditionEntry { Item = itemId, Quality = quality });

        internal ConditionEntry Keep(ConditionEntry entry)
        {
            var count = 0;
            ConditionEntry oldest = null;
            foreach (var other in Items)
            {
                if (other.Item != entry.Item) continue;
                count++;
                if (other.Place.Length > 0 && (oldest == null || other.Hours < oldest.Hours)) oldest = other;
            }
            if (count >= PerItem && oldest != null) Items.Remove(oldest);
            Items.Add(entry);
            return entry;
        }

        // A player long gone keeps only what they held.
        internal static ConditionLedger Summarize(ConditionLedger ledger)
        {
            ledger.Items.RemoveAll(entry => entry.Place.Length > 0);
            return ledger.Items.Count == 0 ? null : ledger;
        }
    }

    internal sealed class ConditionEntry
    {
        public int Item;
        public float Condition = 1, Maximum = 1;
        public ItemQuality Quality = ItemQuality.Standard;
        // "" in the owner's hands; "s:<id>" in that storage; "p:<id>" dropped as that pickup; "?" gone some other way.
        public string Place = "";
        public double Hours;

        internal ItemConditionState State => new(Condition, Maximum, Quality);
    }

    /// <summary>What a joined player sees of their own records.</summary>
    internal sealed class ConditionView
    {
        internal static readonly ConditionView Withdrawn = new() { Kept = false };

        internal readonly List<(int ItemId, ItemConditionState State)> Items = new();
        internal bool Kept = true;

        internal static ConditionView Of(ConditionLedger ledger)
        {
            var view = new ConditionView();
            if (ledger == null) return view;
            var seen = new HashSet<int>();
            foreach (var entry in ledger.Items)
                if (seen.Add(entry.Item)) view.Items.Add((entry.Item, ledger.Find(entry.Item).State));
            return view;
        }
    }

    private sealed class ViewCodec : INetCodec<ConditionView>
    {
        private const byte Format = 2;

        // Truncated, never rounded: the band edges are whole ten-thousandths, so a client never sees a better band than
        // the server judges by.
        public void Write(BinaryWriter writer, in ConditionView value)
        {
            writer.Write(Format);
            writer.Write(value.Kept);
            writer.Write((byte)Math.Min(value.Items.Count, byte.MaxValue));
            for (var i = 0; i < Math.Min(value.Items.Count, byte.MaxValue); i++)
            {
                var (itemId, state) = value.Items[i];
                writer.Write(itemId);
                writer.Write((ushort)Math.Clamp((int)(state.Condition * 10000), 0, 10000));
                writer.Write((ushort)Math.Clamp((int)(state.Maximum * 10000), 0, 10000));
                writer.Write((byte)state.Quality);
            }
        }

        public ConditionView Read(BinaryReader reader)
        {
            if (reader.ReadByte() != Format) throw new InvalidDataException();
            var view = new ConditionView { Kept = reader.ReadBoolean() };
            for (int i = 0, count = reader.ReadByte(); i < count; i++)
            {
                var itemId = reader.ReadInt32();
                var condition = Math.Min(reader.ReadUInt16() / 10000f, 1);
                var maximum = Math.Min(reader.ReadUInt16() / 10000f, 1);
                var quality = reader.ReadByte();
                if (quality > (byte)ItemQuality.Masterwork) throw new InvalidDataException();
                view.Items.Add((itemId, new ItemConditionState(condition, maximum, (ItemQuality)quality)));
            }
            return view;
        }
    }
}
