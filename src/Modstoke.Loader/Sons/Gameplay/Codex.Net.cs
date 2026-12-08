// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Modstoke.Loader;

namespace Modstoke.Sons.Gameplay;

// A joined player's codex: the server sends each Modstoke player their own entries (an Owner key), and the player claims
// what it saw for itself. A player's first claim, empty if it has seen nothing yet, says its codex is listening, and the
// server answers with its view, so everything after the join is news. Views go out at most once a second per player,
// and claims at most twice a second.
public static partial class Codex
{
    private const string ViewKey = "codex", ClaimIntent = "codex.claim";
    private const float PublishSeconds = 1f, ClaimSeconds = 0.5f, ClaimBackoffLimit = 30f, ClaimRetrySeconds = 10f;
    // Per claim: a request stays inside one intent packet (600 bytes) with room for its framing.
    private const int ClaimBytes = 520, ClaimLimit = 32;
    private static readonly HashSet<PlayerKey> Dirty = new();
    // Joined players whose codex said hello this session: the only remote players a server keeps a new record for.
    private static readonly HashSet<PlayerKey> Readers = new();
    private static readonly Dictionary<DefId, CodexMark> Known = new();
    // What this player saw for itself this session, kept beside the server's view until the view has caught up.
    private static readonly Dictionary<DefId, CodexMark> Sightings = new();
    // Counts not yet claimed, by entry; 0 claims the entry alone.
    private static readonly Dictionary<DefId, int> Pending = new();
    private static readonly Dictionary<Guid, (EntryClaim[] Claims, float At)> InFlight = new();
    private static NetStateKey<View> _view;
    private static float _nextPublish, _nextClaim, _claimBackoff = ClaimSeconds;
    private static bool _synced, _announced;
    private static long _claimsTaken;

    /// <summary>One player's entries as the server sends them: id, count (capped at the entry's last note), day found, trust.</summary>
    internal sealed class View
    {
        internal readonly List<(DefId Id, byte Count, ushort Day, Trust Trust)> Entries = new();
    }

    /// <summary>One entry a joined player claims, with how many more times it saw it (capped at the entry's last note).</summary>
    internal readonly record struct EntryClaim(DefId Id, byte Count);

    // Grouped by mod, so a mod's id is written once: about 15 bytes an entry, a few dozen entries to a packet.
    private sealed class ViewCodec : INetCodec<View>
    {
        public void Write(BinaryWriter writer, in View value)
        {
            var groups = value.Entries.GroupBy(e => e.Id.Mod, StringComparer.Ordinal).ToArray();
            writer.Write((byte)groups.Length);
            foreach (var group in groups)
            {
                writer.Write(group.Key);
                writer.Write((ushort)group.Count());
                foreach (var (id, count, day, trust) in group)
                {
                    writer.Write(id.Name);
                    writer.Write(count);
                    writer.Write(day);
                    writer.Write((byte)trust);
                }
            }
        }

        public View Read(BinaryReader reader)
        {
            var view = new View();
            var groups = reader.ReadByte();
            for (var g = 0; g < groups; g++)
            {
                var mod = reader.ReadString();
                var count = reader.ReadUInt16();
                for (var i = 0; i < count; i++)
                {
                    var name = reader.ReadString();
                    var marks = reader.ReadByte();
                    var day = reader.ReadUInt16();
                    var trust = reader.ReadByte();
                    if (trust > (byte)Trust.ServerAuthored) throw new InvalidDataException();
                    view.Entries.Add((new DefId(mod, name), marks, day, (Trust)trust));
                }
            }
            return view;
        }
    }

    private sealed class ClaimCodec : INetCodec<EntryClaim[]>
    {
        public void Write(BinaryWriter writer, in EntryClaim[] value)
        {
            writer.Write((byte)value.Length);
            foreach (var claim in value)
            {
                writer.Write(claim.Id.ToString());
                writer.Write(claim.Count);
            }
        }

        public EntryClaim[] Read(BinaryReader reader)
        {
            var count = reader.ReadByte();
            if (count > ClaimLimit) throw new InvalidDataException();
            var claims = new EntryClaim[count];
            for (var i = 0; i < count; i++)
            {
                if (!DefId.TryParse(reader.ReadString(), out var id)) throw new InvalidDataException();
                claims[i] = new EntryClaim(id, reader.ReadByte());
            }
            return claims;
        }
    }

    // The count a joined player hears: enough to read every note, and no more.
    private static int Shown(CodexEntry entry, int count) => Math.Min(count, entry.LastNoteAt);

    private static bool Reads(PlayerKey player) => Readers.Contains(player) || GameplayAuthority.TryGetLocalKey(out var local) && local == player;

    private static void StartNet()
    {
        _view = NetState.Register(ModId, ViewKey, NetScope.Owner, new ViewCodec());
        _view.Changed += Received;
        NetIntents.Handle(ModId, ClaimIntent, new ClaimCodec(), Claimed);
        NetIntents.Answered += Answered;
    }

    // The server's side: each Modstoke player's changed entries, at most once a second. A player whose value the
    // network let go of (a new session) is sent again, and a reader with no record yet gets an empty view, so its first
    // sync is the join and not its first find.
    private static void Publish(float now)
    {
        if (_view == null || GameplayAuthority.Mode != GameplayMode.Server || now < _nextPublish) return;
        _nextPublish = now + PublishSeconds;
        if (_records == null || !_records.IsReady) return;
        GameplayAuthority.TryGetLocalKey(out var host);
        foreach (var player in _records.Players)
            if (player != host && !_view.TryGet(player, out _)) Dirty.Add(player);
        foreach (var player in Readers)
            if (!_view.TryGet(player, out _)) Dirty.Add(player);
        foreach (var player in Dirty)
        {
            if (player == host) continue;
            var view = new View();
            if (_records.TryRead(player, out var record))
            {
                foreach (var (text, mark) in record.Entries)
                    if (DefId.TryParse(text, out var id) && ById.TryGetValue(id, out var entry))
                        view.Entries.Add((id, (byte)Shown(entry, mark.Count),
                            (ushort)Math.Clamp(mark.First / 24, 0, ushort.MaxValue), (Trust)mark.Trust));
            }
            else if (!Readers.Contains(player)) continue;
            _view.TrySet(player, view);
        }
        Dirty.Clear();
    }

    // A joined player's side: the server's view replaces what was known, keeping what this player saw that the view
    // doesn't show yet. The first view of a session is quiet; later ones tell of entries found and notes reached.
    private static void Received(View view)
    {
        if (GameplayAuthority.IsAuthority || !GameplayAuthority.TryGetLocalKey(out var local)) return;
        var quiet = !_synced;
        _synced = true;
        var before = new Dictionary<DefId, CodexMark>(Known);
        Known.Clear();
        foreach (var (id, count, day, trust) in view.Entries)
            if (ById.TryGetValue(id, out var entry))
                Known[id] = new CodexMark(count, day * 24.0, trust, count >= entry.LastNoteAt);
        foreach (var (id, mark) in Sightings)
            if (!Known.TryGetValue(id, out var shown)) Known[id] = mark;
            else if (mark.Count > shown.Count) Known[id] = shown with { Count = mark.Count };
        foreach (var (id, mark) in Known)
        {
            if (!ById.TryGetValue(id, out var entry)) continue;
            var found = !before.TryGetValue(id, out var old);
            var notes = entry.NotesAt(mark.Count);
            if (found || notes > entry.NotesAt(old.Count)) Raise(new CodexUnlocked(local, entry, notes, mark.Trust, quiet, found));
        }
    }

    // A joined player notes what it saw at once, so the toast doesn't wait on the server, and claims it with how many
    // more times it saw it, until it has seen enough to read every note.
    private static void Claim(CodexEntry entry, int count, bool quiet)
    {
        if (!entry.Claimable || !GameplayAuthority.TryGetLocalKey(out var local)) return;
        var found = !Known.TryGetValue(entry.Id, out var mark);
        if (!found && mark.Count >= entry.LastNoteAt) return;
        var counted = Math.Min(entry.LastNoteAt, (found ? 0 : mark.Count) + count);
        Known[entry.Id] = Sightings[entry.Id] = found ? new CodexMark(Math.Max(counted, 1), GameClock.GameHours, Trust.ClientClaim)
            : mark with { Count = counted };
        Pending[entry.Id] = Math.Min(entry.LastNoteAt, Pending.GetValueOrDefault(entry.Id) + count);
        var notes = entry.NotesAt(counted);
        if (found || notes > entry.NotesAt(mark.Count)) Raise(new CodexUnlocked(local, entry, notes, Trust.ClientClaim, quiet, found));
    }

    private static void SendClaims(float now)
    {
        if (GameplayAuthority.IsAuthority || now < _nextClaim) return;
        // Answers travel unacknowledged, so a batch that heard nothing back goes again; taking a claim twice is harmless.
        if (InFlight.Count > 0)
            foreach (var (lost, sent) in InFlight.ToArray())
                if (now - sent.At > ClaimRetrySeconds)
                {
                    InFlight.Remove(lost);
                    Requeue(sent.Claims);
                }
        if (!NetState.IsConnected || Pending.Count == 0 && _announced) return;
        _nextClaim = now + _claimBackoff;
        var batch = new List<EntryClaim>();
        var bytes = 1;
        foreach (var (id, count) in Pending)
        {
            var size = 3 + id.ToString().Length * 3;
            if (batch.Count == ClaimLimit || bytes + size > ClaimBytes) break;
            batch.Add(new EntryClaim(id, (byte)count));
            bytes += size;
        }
        var claims = batch.ToArray();
        if (!NetIntents.TrySend(ModId, ClaimIntent, claims, out var request)) return;
        InFlight[request] = (claims, now);
        _announced = true;
        foreach (var claim in claims) Pending.Remove(claim.Id);
    }

    // Refused claims wait and go again later, slower each time: the server may be busy, or run no codex at all, in which
    // case this player's notes stay its own for the session.
    private static void Answered(IntentAnswer answer)
    {
        if (answer.ModId != ModId || answer.Name != ClaimIntent || !InFlight.Remove(answer.Id, out var sent)) return;
        if (answer.Accepted)
        {
            _claimBackoff = ClaimSeconds;
            return;
        }
        Requeue(sent.Claims);
        _claimBackoff = Math.Min(ClaimBackoffLimit, _claimBackoff * 2);
    }

    private static void Requeue(EntryClaim[] claims)
    {
        if (claims.Length == 0) _announced = false;
        foreach (var claim in claims)
            if (ById.TryGetValue(claim.Id, out var entry))
                Pending[claim.Id] = Math.Min(entry.LastNoteAt, Pending.GetValueOrDefault(claim.Id) + claim.Count);
    }

    // The server takes a claim for entries a client can see for itself, never creatures, and grants nothing for it.
    private static IntentVerdict Claimed(IntentContext<EntryClaim[]> context)
    {
        if (!context.Sender.IsValid) return IntentVerdict.Reject("No player to note this for.");
        if (_records is not { IsReady: true }) return IntentVerdict.Reject("The world isn't ready yet.");
        Readers.Add(context.Sender);
        foreach (var claim in context.Request)
            if (ById.TryGetValue(claim.Id, out var entry) && entry.Claimable
                && Mark(context.Sender, entry, Math.Min((int)claim.Count, entry.LastNoteAt), Trust.ClientClaim, true) != MarkResult.Unchanged)
                _claimsTaken++;
        return IntentVerdict.Accept();
    }
}
