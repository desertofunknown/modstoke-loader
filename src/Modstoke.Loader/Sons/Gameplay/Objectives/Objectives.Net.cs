// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using Modstoke.Loader;

namespace Modstoke.Sons.Gameplay;

// A joined player's objectives: the server sends the world's story threads to every Modstoke player with the content
// (a World key) and each player their own orientation and tracked objective (an Owner key), each at most once a second
// and only when something changed. The player's Journal says hello once it is connected, which is when the server
// starts a record for it; tracking is a request the server checks against what that player can see.
public static partial class Objectives
{
    private const string WorldKey = "objectives.world", OwnKey = "objectives.player", TrackIntent = "objectives.track";
    private const float PublishSeconds = 1f, HelloSeconds = 10f;
    private const int MaxEntries = 256;
    private static readonly HashSet<PlayerKey> Dirty = new();
    private static readonly HashSet<PlayerKey> RefusalLogged = new();
    private static readonly Dictionary<Guid, DefId> _trackPending = new();
    private static NetStateKey<View> _worldView, _ownView;
    private static View _receivedWorld, _receivedOwn;
    private static Guid _helloRequest;
    private static float _nextPublish, _nextHello;
    private static bool _netStarted, _worldDirty, _worldSynced, _ownSynced, _helloAccepted;

    private static bool Synced => _worldSynced && _ownSynced;

    internal enum TrackOp : byte { Hello, Track, Untrack }

    internal readonly record struct TrackRequest(TrackOp Op, DefId Id);

    internal readonly record struct ViewEntry(DefId Id, ObjectiveState State, byte Step, ushort Count, float Hours, Vector2? Mark, byte Variant);

    /// <summary>Objectives as the server sends them: their progress and, for a player's own view, the tracked id.</summary>
    internal sealed class View
    {
        internal string Tracked = "";
        internal readonly List<ViewEntry> Entries = new();
    }

    // Grouped by mod, so a mod's id is written once: about a dozen bytes an objective.
    private sealed class ViewCodec : INetCodec<View>
    {
        public void Write(BinaryWriter writer, in View value)
        {
            writer.Write(value.Tracked ?? "");
            var groups = value.Entries.GroupBy(e => e.Id.Mod, StringComparer.Ordinal).ToArray();
            writer.Write((byte)groups.Length);
            foreach (var group in groups)
            {
                writer.Write(group.Key);
                writer.Write((ushort)group.Count());
                foreach (var entry in group)
                {
                    writer.Write(entry.Id.Name);
                    writer.Write((byte)entry.State);
                    writer.Write(entry.Step);
                    writer.Write(entry.Count);
                    writer.Write(entry.Hours);
                    writer.Write(entry.Variant);
                    writer.Write(entry.Mark.HasValue);
                    if (entry.Mark is not { } mark) continue;
                    writer.Write(mark.X);
                    writer.Write(mark.Y);
                }
            }
        }

        public View Read(BinaryReader reader)
        {
            var view = new View { Tracked = reader.ReadString() };
            var groups = reader.ReadByte();
            for (var g = 0; g < groups; g++)
            {
                var mod = reader.ReadString();
                var count = reader.ReadUInt16();
                if (view.Entries.Count + count > MaxEntries) throw new InvalidDataException();
                for (var i = 0; i < count; i++)
                {
                    var name = reader.ReadString();
                    var state = reader.ReadByte();
                    if (state > (byte)ObjectiveState.Done) throw new InvalidDataException();
                    var step = reader.ReadByte();
                    var counted = reader.ReadUInt16();
                    var hours = reader.ReadSingle();
                    var variant = reader.ReadByte();
                    Vector2? mark = reader.ReadBoolean() ? new Vector2(reader.ReadSingle(), reader.ReadSingle()) : null;
                    view.Entries.Add(new ViewEntry(new DefId(mod, name), (ObjectiveState)state, step, counted, hours, mark, variant));
                }
            }
            return view;
        }
    }

    private sealed class TrackCodec : INetCodec<TrackRequest>
    {
        public void Write(BinaryWriter writer, in TrackRequest value)
        {
            writer.Write((byte)value.Op);
            writer.Write(value.Id == default ? "" : value.Id.ToString());
        }

        public TrackRequest Read(BinaryReader reader)
        {
            var op = reader.ReadByte();
            if (op > (byte)TrackOp.Untrack) throw new InvalidDataException();
            var text = reader.ReadString();
            if (text.Length > 0 && !DefId.TryParse(text, out _) || text.Length > 160) throw new InvalidDataException();
            return new TrackRequest((TrackOp)op, text.Length == 0 ? default : DefId.TryParse(text, out var id) ? id : default);
        }
    }

    private static void StartNet()
    {
        if (_netStarted) return;
        _netStarted = true;
        _worldView = NetState.Register(ModId, WorldKey, NetScope.World, new ViewCodec());
        _ownView = NetState.Register(ModId, OwnKey, NetScope.Owner, new ViewCodec());
        _worldView.Changed += ReceivedWorld;
        _ownView.Changed += ReceivedOwn;
        NetIntents.Handle(ModId, TrackIntent, new TrackCodec(), Handle);
        NetIntents.Answered += Answered;
    }

    private static void ResetNet()
    {
        Dirty.Clear();
        RefusalLogged.Clear();
        _trackPending.Clear();
        _receivedWorld = _receivedOwn = null;
        _worldDirty = _worldSynced = _ownSynced = _helloAccepted = false;
        _helloRequest = Guid.Empty;
        _nextHello = 0;
    }

    private static void TickNet(float now)
    {
        switch (GameplayAuthority.Mode)
        {
            case GameplayMode.Offline:
                Dirty.Clear();
                _worldDirty = false;
                return;
            case GameplayMode.Server:
                Publish(now);
                return;
            default:
                Hello(now);
                return;
        }
    }

    // ---- the server ----

    // The world's threads when they changed, and each joined reader's own view when theirs did. A reader whose value
    // the network let go of (a new session) is sent again.
    private static void Publish(float now)
    {
        if (!_netStarted || now < _nextPublish || !Ready || !_backfilled) return;
        _nextPublish = now + PublishSeconds;
        if (_worldDirty || _worldView.Version == 0)
        {
            _worldDirty = false;
            var view = new View();
            if (_world.TryRead(out var world))
                foreach (var def in _defs)
                    if (def.Scope == ObjectiveScope.World && world.Objectives.TryGetValue(def.Key, out var progress) && progress.State != ObjectiveState.Hidden)
                        view.Entries.Add(Wire(def, progress));
            _worldView.TrySet(view);
        }
        GameplayAuthority.TryGetLocalKey(out var host);
        foreach (var reader in Readers)
            if (!_ownView.TryGet(reader, out _)) Dirty.Add(reader);
        foreach (var player in Dirty)
        {
            if (player == host || !Readers.Contains(player)) continue;
            var view = new View();
            if (_players.TryRead(player, out var record))
            {
                view.Tracked = record.Tracked ?? "";
                foreach (var def in _defs)
                    if (def.Scope == ObjectiveScope.Player && record.Objectives.TryGetValue(def.Key, out var progress) && progress.State != ObjectiveState.Hidden)
                        view.Entries.Add(Wire(def, progress));
            }
            _ownView.TrySet(player, view);
        }
        Dirty.Clear();
    }

    private static ViewEntry Wire(ObjectiveDefinition def, Progress progress)
    {
        var entry = Entry(def, progress);
        return new ViewEntry(def.Id, entry.State, (byte)entry.Step, (ushort)Math.Clamp(entry.Count, 0, ushort.MaxValue), (float)entry.DoneHours, entry.Mark,
            entry.Variant);
    }

    // Hello starts a joined player's record and view; tracking is checked against what the player can see and kept
    // with them, so it survives a save and a reconnect. A refused request is logged once per player and session.
    private static IntentVerdict Handle(IntentContext<TrackRequest> context)
    {
        var sender = context.Sender;
        if (!sender.IsValid) return IntentVerdict.Reject("No player to track this for.");
        if (!Ready || !_backfilled) return IntentVerdict.Reject("The world isn't ready yet.");
        if (!context.IsLocal && Readers.Add(sender)) OpenFor(sender);
        var request = context.Request;
        if (request.Op == TrackOp.Hello)
        {
            Dirty.Add(sender);
            return IntentVerdict.Accept();
        }
        var id = request.Op == TrackOp.Untrack ? default : request.Id;
        if (id != default && id != PersonalId && !VisibleTo(sender, id))
        {
            _refused++;
            if (RefusalLogged.Add(sender))
                RuntimeEntryPoint.LogSource?.LogInfo("Objectives: refused " + sender + " tracking " + id + ", which isn't visible to them; "
                    + "later refusals for this player aren't logged.");
            return IntentVerdict.Reject("That objective isn't open to you.");
        }
        var record = _players.GetOrCreate(sender);
        var text = id == default ? null : id.ToString();
        if (record.Tracked == text) return IntentVerdict.Accept();
        record.Tracked = text;
        _players.Write(sender, record);
        MarkPlayer(sender, false);
        return IntentVerdict.Accept();
    }

    private static bool VisibleTo(PlayerKey player, DefId id)
        => ById.TryGetValue(id, out var def) && Find(def, player, false, out _) is { State: not ObjectiveState.Hidden };

    // ---- a joined player ----

    // Once connected, the Journal says hello, and again if no answer came: the server may have been loading.
    private static void Hello(float now)
    {
        if (!_netStarted || !NetState.IsConnected || _helloAccepted || now < _nextHello) return;
        _nextHello = now + HelloSeconds;
        if (NetIntents.TrySend(ModId, TrackIntent, new TrackRequest(TrackOp.Hello, default), out var request)) _helloRequest = request;
    }

    private static void Answered(IntentAnswer answer)
    {
        if (answer.ModId != ModId || answer.Name != TrackIntent) return;
        if (answer.Id == _helloRequest)
        {
            _helloAccepted = answer.Accepted;
            return;
        }
        if (!_trackPending.Remove(answer.Id, out var previous) || answer.Accepted) return;
        RuntimeEntryPoint.LogSource?.LogInfo("Objectives: the server refused tracking: " + answer.Reason);
        SetTracked(previous, false);
    }

    private static void ReceivedWorld(View view)
    {
        if (GameplayAuthority.IsAuthority) return;
        var quiet = !_worldSynced;
        _worldSynced = true;
        _receivedWorld = view;
        Merge(ObjectiveScope.World, view, quiet);
    }

    private static void ReceivedOwn(View view)
    {
        if (GameplayAuthority.IsAuthority) return;
        var quiet = !_ownSynced;
        _ownSynced = true;
        _helloAccepted = true;
        _receivedOwn = view;
        Merge(ObjectiveScope.Player, view, quiet);
        // A track request still on its way wins over the view that came before it.
        if (_trackPending.Count == 0) SetTracked(DefId.TryParse(view.Tracked, out var tracked) ? tracked : default, quiet);
    }

    // The server's view replaces what was known of that scope, objective by objective.
    private static void Merge(ObjectiveScope scope, View view, bool quiet)
    {
        var entries = new Dictionary<DefId, ViewEntry>(view.Entries.Count);
        foreach (var entry in view.Entries) entries[entry.Id] = entry;
        foreach (var def in _defs)
        {
            if (def.Scope != scope) continue;
            var local = entries.TryGetValue(def.Id, out var e) ? new LocalEntry
            {
                State = e.State, Step = Math.Min(e.Step, def.Steps.Count - 1), Count = e.Count, DoneHours = e.Hours, Mark = e.Mark, Variant = e.Variant
            } : default;
            SetLocal(def.Index, local, quiet);
        }
    }

    /// <summary>A development check: track requests no honest client sends, which the server must refuse and log once.</summary>
    private static bool SendForged()
    {
        if (GameplayAuthority.IsAuthority || !_netStarted || !NetState.IsConnected) return false;
        var hidden = _defs.FirstOrDefault(def => _local[def.Index].State == ObjectiveState.Hidden)?.Id ?? new DefId(ModId, "never-opened");
        var sent = NetIntents.TrySend(ModId, TrackIntent, new TrackRequest(TrackOp.Track, new DefId(ModId, "no-such-objective")), out _);
        return NetIntents.TrySend(ModId, TrackIntent, new TrackRequest(TrackOp.Track, hidden), out _) && sent;
    }
}
