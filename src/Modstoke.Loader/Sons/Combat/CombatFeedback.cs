// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.IO;
using Endnight.Extensions;
using Modstoke.Loader;
using Modstoke.Sons.Gameplay;
using UdpKit;
using SdkPackets = SonsSdk.Networking.Packets;
using Vector3 = System.Numerics.Vector3;

namespace Modstoke.Sons.Combat;

[Flags]
public enum HitMarks : byte
{
    None = 0,
    Hit = 1,
    Head = 2,
    Armour = 4,
    Kill = 8,
    Blocked = 16
}

/// <summary>A hit the local player landed on an NPC.</summary>
/// <param name="Damage">The damage the authority applied, or the attacker's own figure for a prediction.</param>
/// <param name="Predicted">This machine's guess from its own impact, before the authority answers.</param>
public readonly record struct HitConfirm(DamageZone Zone, HitMarks Marks, int ActorTypeId, float Damage, bool Predicted);

/// <summary>A hit on the local player.</summary>
/// <param name="From">Where the attacker stood, in world space.</param>
public readonly record struct IncomingHit(Vector3 From, float Damage, ImpactType Impact, bool Blocked);

/// <summary>Telling the local player their hits landed, and where hits on them come from.</summary>
/// <remarks>
/// <see cref="Confirmed"/> is the authority's word: in single player and for a listen host's own hits it comes in the
/// same frame as the impact; a joined client gets the frame's confirms from its server in one packet at the end of that
/// frame, only for its own hits and only once its game has asked with <see cref="Listen"/>, so vanilla players and
/// servers never see a packet. <see cref="Predicted"/> comes at once on a joined client from its own impact, for a
/// marker that the confirm then completes with head, armour or kill. <see cref="Hurt"/> reports hits on the local player
/// with where the attacker stood. Hooks go on with the first handler. Game thread only.
/// </remarks>
public static class CombatFeedback
{
    private const string IntentName = "combat.listen";
    private const byte Protocol = 1;
    // One confirm is 8 bytes; a frame's confirms for one player go in one packet of at most this many.
    private const int Size = 8, PerPacket = 32;
    // An ask that heard nothing back goes again, waiting longer each time.
    private const long AnswerMs = 5000, FirstRetryMs = 2000, LastRetryMs = 30000;
    private static readonly Dictionary<uint, Listener> Listeners = new();
    private static Action<HitConfirm> _predicted, _confirmed;
    private static Action<IncomingHit> _hurt;
    private static Channel _channel;
    private static IntPtr _askedServer;
    private static uint _askedConnection;
    private static Guid _pending;
    private static long _retryAt, _retryMs = FirstRetryMs;
    private static bool _listening, _answered, _queued;

    private sealed class Listener(BoltConnection connection)
    {
        internal readonly BoltConnection Connection = connection;
        internal readonly byte[] Buffer = new byte[PerPacket * Size];
        internal int Count;
    }

    /// <summary>This machine's own hit as its game resolved it, on a joined client only.</summary>
    public static event Action<HitConfirm> Predicted
    {
        add
        {
            _predicted += value;
            CombatHooks.InstallAttacker();
        }
        remove => _predicted -= value;
    }

    /// <summary>The authority's judgement of the local player's hit.</summary>
    public static event Action<HitConfirm> Confirmed
    {
        add
        {
            _confirmed += value;
            CombatHooks.InstallAuthority();
        }
        remove => _confirmed -= value;
    }

    /// <summary>The local player was hit by something with a position.</summary>
    public static event Action<IncomingHit> Hurt
    {
        add
        {
            _hurt += value;
            CombatHooks.InstallHurt();
        }
        remove => _hurt -= value;
    }

    internal static bool WantsPredictions => _predicted != null;
    internal static bool WantsConfirms => _confirmed != null || Listeners.Count > 0;
    internal static bool WantsHurt => _hurt != null;
    internal static int ListenerCount => Listeners.Count;

    /// <summary>Asks the server for this player's confirms; call while showing them. Asks once per join until answered.</summary>
    public static void Listen()
    {
        _listening = true;
        if (!BoltNetwork.isRunning || BoltNetwork.isServer || !GameplayNet.Welcomed) return;
        var server = BoltNetwork.server;
        if (server == null || server.WasCollected) return;
        if (server.Pointer != _askedServer || server.ConnectionId != _askedConnection)
        {
            _askedServer = server.Pointer;
            _askedConnection = server.ConnectionId;
            _answered = false;
            _pending = Guid.Empty;
            _retryAt = 0;
            _retryMs = FirstRetryMs;
        }
        var now = Environment.TickCount64;
        if (_answered || now < _retryAt) return;
        // Requests travel unacknowledged: one that hears nothing within the answer window is asked again.
        _retryAt = now + Math.Max(AnswerMs, _retryMs);
        _retryMs = Math.Min(_retryMs * 2, LastRetryMs);
        if (!NetIntents.TrySend(GameplayNet.LoaderModule, IntentName, 1, out var id)) return;
        _pending = id;
    }

    internal static void Initialize()
    {
        NetIntents.Handle<int>(GameplayNet.LoaderModule, IntentName, NetCodecs.Int32, OnListen);
        NetIntents.Answered += OnAnswered;
        if (_channel != null || !SdkPackets.SupportsClientRelayPolicy) return;
        _channel = new Channel();
        SdkPackets.Register(_channel);
    }

    internal static void Reset()
    {
        Listeners.Clear();
        _askedServer = IntPtr.Zero;
        _askedConnection = 0;
        _pending = Guid.Empty;
        _answered = _queued = false;
    }

    internal static void Predict(in HitConfirm confirm) => Raise(_predicted, confirm with { Predicted = true }, "combat predicted");

    internal static void RaiseHurt(in IncomingHit hit) => Raise(_hurt, hit, "combat hurt");

    // The authority's confirm: here for the local player's own hits; for a listening client it waits in that player's
    // buffer and goes out with the frame's others from Flush.
    internal static void Confirm(uint session, in HitConfirm confirm)
    {
        if (session == 0)
        {
            Raise(_confirmed, confirm, "combat confirmed");
            return;
        }
        if (_channel == null || !Listeners.TryGetValue(session, out var listener) || listener.Count >= PerPacket) return;
        var record = listener.Buffer.AsSpan(listener.Count++ * Size, Size);
        record[0] = Protocol;
        record[1] = (byte)confirm.Zone;
        record[2] = (byte)confirm.Marks;
        record[3] = 0;
        BitConverter.TryWriteBytes(record.Slice(4, 2), (ushort)Math.Clamp(confirm.ActorTypeId, 0, ushort.MaxValue));
        BitConverter.TryWriteBytes(record.Slice(6, 2), (ushort)Math.Clamp(MathF.Round(confirm.Damage), 0, ushort.MaxValue));
        _queued = true;
    }

    // Once a frame: one packet per listening player with the frame's confirms.
    internal static void Flush()
    {
        if (!_queued) return;
        _queued = false;
        List<uint> failed = null;
        foreach (var (session, listener) in Listeners)
        {
            if (listener.Count == 0) continue;
            var count = listener.Count;
            listener.Count = 0;
            try { _channel.Emit(listener.Connection, listener.Buffer.AsSpan(0, count * Size)); }
            catch (Exception error)
            {
                // A connection that can't take a packet is dropped; it can ask again.
                GameplayRuntime.ReportHandler("combat feedback send", error);
                (failed ??= new List<uint>()).Add(session);
            }
        }
        if (failed != null) foreach (var session in failed) Listeners.Remove(session);
    }

    // Drops listeners whose connection is gone; the live set comes from the once-a-second sweep.
    internal static void Retain(HashSet<uint> live)
    {
        if (Listeners.Count == 0) return;
        List<uint> gone = null;
        foreach (var session in Listeners.Keys)
            if (!live.Contains(session)) (gone ??= new List<uint>()).Add(session);
        if (gone != null) foreach (var session in gone) Listeners.Remove(session);
    }

    private static IntentVerdict OnListen(IntentContext<int> context)
    {
        if (context.IsLocal) return IntentVerdict.Accept();
        if (Listeners.ContainsKey(context.Session)) return IntentVerdict.Accept();
        BoltConnection found = null;
        BoltNetwork.clients.ForEach((Action<BoltConnection>)(client =>
        {
            if (client != null && !client.WasCollected && client.ConnectionId == context.Session) found = client;
        }));
        if (found == null) return IntentVerdict.Reject("not connected");
        Listeners[context.Session] = new Listener(found);
        return IntentVerdict.Accept();
    }

    // An accepted ask stops the retries; a refusal waits for the next retry.
    private static void OnAnswered(IntentAnswer answer)
    {
        if (answer.ModId != GameplayNet.LoaderModule || answer.Name != IntentName || answer.Id != _pending) return;
        _pending = Guid.Empty;
        if (answer.Accepted) _answered = true;
    }

    private static void Received(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length == 0 || bytes.Length % Size != 0 || !_listening) return;
        for (var offset = 0; offset < bytes.Length; offset += Size)
        {
            var record = bytes.Slice(offset, Size);
            if (record[0] != Protocol) return;
            var zone = record[1] <= (byte)DamageZone.Armour ? (DamageZone)record[1] : DamageZone.Unknown;
            var marks = (HitMarks)(record[2] & 0x1F);
            Raise(_confirmed, new HitConfirm(zone, marks, BitConverter.ToUInt16(record.Slice(4, 2)), BitConverter.ToUInt16(record.Slice(6, 2)), false),
                "combat confirmed");
        }
    }

    private static void Raise<T>(Action<T> handlers, in T value, string area)
    {
        if (handlers == null) return;
        foreach (var handler in Delegate.EnumerateInvocationList(handlers))
        {
            try { handler(value); }
            catch (Exception error) { GameplayRuntime.ReportHandler(area, error); }
        }
    }

    private sealed class Channel : SdkPackets.NetEvent
    {
        public override string Id => "modstoke.combat.feedback.v1";
        public override bool AllowClientRelay => false;

        // Only a joined client reads these, and only from its own server.
        public override void Read(UdpPacket packet, BoltConnection fromConnection)
        {
            if (!BoltNetwork.isRunning || BoltNetwork.isServer || fromConnection == null || fromConnection.WasCollected || packet == null
                || packet.WasCollected) return;
            var server = BoltNetwork.server;
            if (server == null || server.WasCollected || fromConnection.Pointer != server.Pointer) return;
            try
            {
                // The client's envelope before the payload, as for the gameplay channel.
                const int envelope = 11;
                var size = packet.Size / 8 - envelope - 2;
                if (size < Size || size > PerPacket * Size || packet.Size != (envelope + 2 + size) * 8) return;
                if (packet.ReadUShort() != size) return;
                Span<byte> bytes = stackalloc byte[size];
                PacketPayloads.Read(packet, bytes);
                Received(bytes);
            }
            catch (Exception error) when (error is IOException or ArgumentException) { }
            catch (Exception error) { GameplayRuntime.ReportHandler("combat feedback", error); }
        }

        internal void Emit(BoltConnection connection, ReadOnlySpan<byte> bytes)
        {
            var packet = NewPacket(bytes.Length + 2, connection.ConnectionId);
            packet.Packet.WriteUShort((ushort)bytes.Length);
            PacketPayloads.Write(packet.Packet, bytes);
            Send(packet);
        }
    }
}
