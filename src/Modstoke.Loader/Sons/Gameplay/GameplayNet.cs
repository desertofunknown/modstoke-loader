// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Endnight.Extensions;
using Modstoke.Loader;
using global::Sons.Multiplayer;
using UdpKit;
using SdkPackets = SonsSdk.Networking.Packets;

namespace Modstoke.Sons.Gameplay;

/// <summary>The one packet channel under NetState and NetIntents.</summary>
/// <remarks>
/// A client says hello with the mods it runs only once the server has shown it runs Modstoke (the notice handshake),
/// and the server sends nothing to a client that hasn't said hello. So vanilla players never receive a packet, and a
/// Modstoke player on a vanilla server sends at most the notice handshake the Loader already sends. Values are resent
/// every half second until the client acknowledges their version; anything over one packet goes in numbered parts.
/// The hello also reports each networked mod's definitions digest after the module list, and the welcome names the
/// mods withheld over a mismatch after its epoch (<see cref="DefinitionAdmission"/>); a peer without them reads
/// neither and ignores the extra bytes.
/// </remarks>
internal static class GameplayNet
{
    internal const string LoaderModule = "modstoke";
    private const byte Protocol = 1;
    private const byte Hello = 1, Welcome = 2, Value = 3, Ack = 4, Intent = 5, Answer = 6;
    private const int PartBytes = 600, Limit = 768;
    private const long ResendMs = 500, HelloMs = 3000, QuietHelloMs = 30000, SweepMs = 1000;
    private const int JoinSyncBudget = 16384, PacketsPerTick = 12;
    private const double IntentsPerSecond = 4, IntentBurst = 8;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly Dictionary<(IntPtr, uint), Peer> Peers = new();
    private static readonly Dictionary<string, Parts> Incoming = new(StringComparer.Ordinal);
    private static readonly HashSet<string> Ignored = new(StringComparer.Ordinal);
    // The other side names what goes in these, so each stops growing, and its log lines stop, at a bound.
    private const int IgnoredBound = 256, RefusalsLoggedBound = 32;
    private static Channel _channel;
    private static Guid _epoch, _nonce, _serverEpoch;
    private static IntPtr _server;
    private static uint _serverConnection;
    private static long _nextHello, _nextSweep, _nextSend;
    private static int _hellos;
    private static bool _welcomed, _warmed;
    // Each kind's part of a received packet, by its byte, for captures.
    private static readonly string[] KindScopes = { "Gameplay.Net.Other", "Gameplay.Net.Hello", "Gameplay.Net.Welcome",
        "Gameplay.Net.Value", "Gameplay.Net.Ack", "Gameplay.Net.Intent", "Gameplay.Net.Answer" };

    private sealed class Peer(BoltConnection connection, PlayerKey key, ServerSession session)
    {
        internal readonly BoltConnection Connection = connection;
        internal readonly PlayerKey Key = key;
        internal readonly ServerSession Session = session;
        internal readonly HashSet<string> Modules = new(StringComparer.Ordinal);
        internal readonly Dictionary<string, NetRefusal> Withheld = new(StringComparer.Ordinal);
        // Mod, server and client versions already logged for this connection, kept across its hellos.
        internal HashSet<string> RefusalsLogged = new(StringComparer.Ordinal);
        internal readonly Dictionary<string, uint> Acked = new(StringComparer.Ordinal);
        internal readonly Dictionary<string, long> SentAt = new(StringComparer.Ordinal);
        internal Guid Nonce;
        internal double Tokens = IntentBurst;
        internal long Refilled = Environment.TickCount64, HelloAt;
        internal bool Synced;
    }

    private sealed class Parts(uint version, int count)
    {
        internal readonly uint Version = version;
        internal readonly byte[][] Chunks = new byte[count][];
        internal int Received;
    }

    internal static bool Welcomed => _welcomed && CurrentServer();

    internal static int PeerCount => Peers.Count;

    /// <summary>On a server: this player's client said hello with the module, so its keys reach them.</summary>
    internal static bool Hears(PlayerKey player, string module)
    {
        foreach (var peer in Peers.Values)
            if (peer.Key == player && peer.Modules.Contains(module) && Live(peer.Connection)) return true;
        return false;
    }

    internal static bool ValidId(string value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 64) return false;
        foreach (var c in value)
            if (!(c is >= 'a' and <= 'z' or >= '0' and <= '9' or '.' or '_' or '-')) return false;
        return true;
    }

    internal static void Initialize()
    {
        if (_channel != null || !SdkPackets.SupportsClientRelayPolicy) return;
        _channel = new Channel();
        SdkPackets.Register(_channel);
    }

    internal static void Tick(long now)
    {
        if (_channel == null) return;
        if (!BoltNetwork.isRunning)
        {
            if (_epoch != Guid.Empty || _welcomed || Peers.Count > 0) Reset();
            return;
        }
        if (BoltNetwork.isServer) ServerTick(now);
        else ClientTick(now);
    }

    internal static void Reset()
    {
        Peers.Clear();
        Incoming.Clear();
        _epoch = _serverEpoch = Guid.Empty;
        _welcomed = _warmed = false;
        _hellos = 0;
        _nextHello = 0;
        _server = IntPtr.Zero;
        foreach (var key in NetState.Keys) key.Reset();
        DefinitionAdmission.Clear();
    }

    internal static IEnumerable<string> Lines()
    {
        yield return BoltNetwork.isRunning
            ? BoltNetwork.isServer ? "server, " + Peers.Count + " Modstoke peer(s)" : Welcomed ? "client, welcomed" : "client, not welcomed"
            : "offline";
        foreach (var key in NetState.Keys) yield return "key " + key.Id + " " + key.Scope;
        foreach (var peer in Peers.Values)
            yield return "peer " + peer.Connection.ConnectionId + " " + peer.Key + " modules " + string.Join(",", peer.Modules)
                + " acked " + peer.Acked.Count + (peer.Withheld.Count > 0 ? " withheld " + string.Join(",", peer.Withheld.Keys) : "");
        foreach (var refusal in DefinitionAdmission.Refusals.Values) yield return "withheld by the server: " + DefinitionAdmission.Describe(refusal);
    }

    internal static bool SendIntent(Guid id, string intent, byte[] payload)
    {
        if (!Welcomed) return false;
        Send(null, writer =>
        {
            Head(writer, Intent);
            writer.Write(_serverEpoch.ToByteArray());
            writer.Write(id.ToByteArray());
            writer.Write(intent);
            Bytes(writer, payload);
        });
        return true;
    }

    private static void ClientTick(long now)
    {
        if (!CurrentServer())
        {
            var server = BoltNetwork.server;
            if (server == null || server.WasCollected) return;
            // A new server: start over, with nothing received from the last one.
            Reset();
            _server = server.Pointer;
            _serverConnection = server.ConnectionId;
            _nonce = Guid.NewGuid();
        }
        if (_welcomed || now < _nextHello || !ServerNotices.ClientReady) return;
        _nextHello = now + (++_hellos > 3 ? QuietHelloMs : HelloMs);
        // As many modules as fit one packet: 2 head bytes, 16 for the nonce, 1 for the count, then each id, with room
        // kept for the definitions reports after them.
        var reports = DefinitionAdmission.Local();
        var modules = new List<string>();
        var bytes = 19 + DefinitionAdmission.Size(reports);
        foreach (var module in NetState.Keys.Select(k => k.ModId).Concat(NetIntents.Intents.Values.Select(i => i.ModId))
                     .Distinct(StringComparer.Ordinal))
        {
            var size = 1 + Utf8.GetByteCount(module);
            if (bytes + size > Limit || modules.Count == byte.MaxValue)
            {
                if (_hellos == 1) RuntimeEntryPoint.LogSource?.LogWarning("NetState: " + module + " and later modules don't fit the hello; they receive nothing.");
                break;
            }
            modules.Add(module);
            bytes += size;
        }
        Send(null, writer =>
        {
            Head(writer, Hello);
            writer.Write(_nonce.ToByteArray());
            writer.Write((byte)modules.Count);
            foreach (var module in modules) writer.Write(module);
            DefinitionAdmission.Write(writer, reports);
        });
    }

    private static void ServerTick(long now)
    {
        if (_epoch == Guid.Empty) _epoch = Guid.NewGuid();
        if (!_warmed) Warm();
        if (now >= _nextSweep)
        {
            _nextSweep = now + SweepMs;
            foreach (var gone in Peers.Where(p => !Live(p.Value.Connection)).Select(p => p.Key).ToArray()) Peers.Remove(gone);
        }
        if (now < _nextSend) return;
        _nextSend = now + 200;
        foreach (var peer in Peers.Values)
        {
            var sent = 0;
            var syncBytes = 0;
            foreach (var key in NetState.Keys)
            {
                if (!peer.Modules.Contains(key.ModId) || !key.TryEncoded(peer.Key, out var version, out var payload)) continue;
                if (peer.Acked.TryGetValue(key.Id, out var acked) && acked >= version) continue;
                if (peer.SentAt.TryGetValue(key.Id, out var at) && now - at < ResendMs) continue;
                var parts = Math.Max(1, (payload.Length + PartBytes - 1) / PartBytes);
                if (sent > 0 && sent + parts > PacketsPerTick) break;
                for (var part = 0; part < parts; part++)
                {
                    var offset = part * PartBytes;
                    var length = Math.Min(PartBytes, payload.Length - offset);
                    SendValue(peer, key.Id, version, part, parts, payload.AsSpan(offset, length));
                }
                sent += parts;
                syncBytes += payload.Length;
                peer.SentAt[key.Id] = now;
            }
            if (!peer.Synced && syncBytes > JoinSyncBudget)
                RuntimeEntryPoint.LogSource?.LogWarning("NetState: the join sync for " + peer.Key + " was " + syncBytes
                    + " bytes, over the " + JoinSyncBudget + " budget.");
            peer.Synced = true;
        }
    }

    // A server's first hello and first request each paid at once for the mods' definition digests, this code and each
    // request's decoding: 5.5-6.9 ms in the frame a player connected to the rig server, 3.1-3.2 ms at his first request.
    // Taken in the server's first tick instead, with nobody on yet (a listen host's is under its loading screen).
    private static void Warm()
    {
        _warmed = true;
        if (Peers.Count > 0) return;
        using var timing = Timings.MeasureCapture("Gameplay.Net.Warm");
        try
        {
            Definitions.ModDigests();
            Warmup.Prepare(typeof(GameplayNet), typeof(DefinitionAdmission));
            foreach (var intent in NetIntents.Intents.Values) intent.Warm();
        }
        catch (Exception error) { GameplayRuntime.ReportHandler("net warm", error); }
    }

    private static void SendValue(Peer peer, string id, uint version, int part, int parts, ReadOnlySpan<byte> bytes)
    {
        var copy = bytes.ToArray();
        Send(peer.Connection, writer =>
        {
            Head(writer, Value);
            writer.Write(_epoch.ToByteArray());
            writer.Write(id);
            writer.Write(version);
            writer.Write((ushort)part);
            writer.Write((ushort)parts);
            Bytes(writer, copy);
        });
    }

    private static void ReceiveServer(BoltConnection connection, BinaryReader reader, byte kind)
    {
        var address = (connection.Pointer, connection.ConnectionId);
        if (kind == Hello)
        {
            var now = Environment.TickCount64;
            // An honest client repeats its hello no sooner than every three seconds; a known peer's faster ones are
            // dropped unread, so a flood can't buy digest checks, warnings or welcomes.
            if (Peers.TryGetValue(address, out var peer) && now - peer.HelloAt < HelloMs / 2) return;
            var nonce = new Guid(reader.ReadBytes(16));
            var count = reader.ReadByte();
            var modules = new string[count];
            for (var i = 0; i < count; i++) modules[i] = reader.ReadString();
            var refusals = DefinitionAdmission.Check(DefinitionAdmission.Read(reader), modules);
            var session = ServerSessions.ResolveSource(connection);
            if (!GameplayAuthority.TryGetKey(session, out var key))
            {
                // Session tracking can be off; the game's own registration still names the account.
                if (!GameServerManager.GetRegisteredClient(connection, out var steam) || steam.m_SteamID == 0) return;
                key = new PlayerKey(steam.m_SteamID);
            }
            if (peer == null)
                Peers[address] = peer = new Peer(connection, key, session) { Nonce = nonce };
            else if (peer.Nonce != nonce)
            {
                // A real client only restarts its hello on a new connection, which is a new address. On the same one a
                // new nonce is ignored for a while, and never resets the request allowance it still owes or the
                // refusals already logged for it.
                if (now - peer.HelloAt < HelloMs) return;
                Peers[address] = peer = new Peer(connection, key, session)
                {
                    Nonce = nonce, Tokens = peer.Tokens, Refilled = peer.Refilled, RefusalsLogged = peer.RefusalsLogged
                };
            }
            peer.HelloAt = now;
            peer.Modules.Clear();
            foreach (var refusal in refusals)
                if (FirstOf(peer.RefusalsLogged, refusal.ModId + " " + refusal.ServerVersion + " " + refusal.ClientVersion,
                    RefusalsLoggedBound, "Gameplay: player " + key + "'s mod version differences"))
                    RuntimeEntryPoint.LogSource?.LogWarning("Gameplay: player " + key + ": " + DefinitionAdmission.Describe(refusal)
                        + " That mod's state and requests are withheld from them; they stay in the world.");
            peer.Withheld.Clear();
            foreach (var refusal in refusals) peer.Withheld[refusal.ModId] = refusal;
            foreach (var module in modules) if (ValidId(module) && !peer.Withheld.ContainsKey(module)) peer.Modules.Add(module);
            Send(connection, writer =>
            {
                Head(writer, Welcome);
                writer.Write(nonce.ToByteArray());
                writer.Write(_epoch.ToByteArray());
                DefinitionAdmission.WriteRefusals(writer, refusals);
            });
            return;
        }
        if (!Peers.TryGetValue(address, out var known) || new Guid(reader.ReadBytes(16)) != _epoch) return;
        if (kind == Ack)
        {
            var id = reader.ReadString();
            var version = reader.ReadUInt32();
            // Only values this server sends the peer are kept, so a client naming made-up ids can't grow the table.
            var key = NetState.Find(id);
            if (key == null || !known.Modules.Contains(key.ModId)) return;
            if (!known.Acked.TryGetValue(id, out var acked) || version > acked) known.Acked[id] = version;
        }
        else if (kind == Intent)
        {
            var requestId = new Guid(reader.ReadBytes(16));
            var name = reader.ReadString();
            var payload = Bytes(reader);
            IntentVerdict verdict;
            if (!TakeIntent(known)) verdict = IntentVerdict.Reject("Too many requests; wait a moment and try again.");
            else if (!NetIntents.Intents.TryGetValue(name, out var intent))
                verdict = IntentVerdict.Reject("This server doesn't run " + name.Split('/')[0] + ".");
            else if (known.Withheld.TryGetValue(intent.ModId, out var withheld)) verdict = IntentVerdict.Reject(DefinitionAdmission.Describe(withheld));
            else
                using (Timings.MeasureCapture(intent.Scope))
                    verdict = intent.Run(known.Key, connection.ConnectionId, known.Session, payload);
            Send(connection, writer =>
            {
                Head(writer, Answer);
                writer.Write(_epoch.ToByteArray());
                writer.Write(requestId.ToByteArray());
                writer.Write(name);
                writer.Write(verdict.Accepted);
                writer.Write(verdict.Reason ?? "");
            });
        }
    }

    private static void ReceiveClient(BinaryReader reader, byte kind)
    {
        if (kind == Welcome)
        {
            if (new Guid(reader.ReadBytes(16)) != _nonce) return;
            var epoch = new Guid(reader.ReadBytes(16));
            DefinitionAdmission.ReadRefusals(reader);
            if (epoch != _serverEpoch)
            {
                foreach (var key in NetState.Keys) key.Reset();
                Incoming.Clear();
            }
            _serverEpoch = epoch;
            _welcomed = true;
            return;
        }
        if (!_welcomed || new Guid(reader.ReadBytes(16)) != _serverEpoch) return;
        if (kind == Value)
        {
            var id = reader.ReadString();
            var version = reader.ReadUInt32();
            var part = reader.ReadUInt16();
            var parts = reader.ReadUInt16();
            var bytes = Bytes(reader);
            if (parts == 0 || part >= parts || parts * PartBytes > NetState.MaxValueBytes + PartBytes) return;
            // Every value is acknowledged, applied or not: one this side can't use (a newer server's key, a value that
            // won't decode) or already has would otherwise be resent for the whole session.
            var key = NetState.Find(id);
            if (key == null)
            {
                if (FirstOf(Ignored, id, IgnoredBound, "NetState: values from the server")) RuntimeEntryPoint.LogSource?.LogInfo("NetState: the server sends " + id + ", which this side doesn't know.");
                Acknowledge(id, version);
                return;
            }
            if (key.HasReceived && version <= key.ReceivedVersion)
            {
                Acknowledge(id, version);
                return;
            }
            if (!Incoming.TryGetValue(id, out var assembly) || assembly.Version != version || assembly.Chunks.Length != parts)
                Incoming[id] = assembly = new Parts(version, parts);
            if (assembly.Chunks[part] == null)
            {
                assembly.Chunks[part] = bytes;
                assembly.Received++;
            }
            if (assembly.Received < parts) return;
            Incoming.Remove(id);
            // Receive isolates its handlers, so only the codec or the framing can throw here, whatever it throws.
            try { key.Receive(version, assembly.Chunks.SelectMany(p => p).ToArray()); }
            catch (Exception error)
            {
                if (FirstOf(Ignored, id, IgnoredBound, "NetState: values from the server")) RuntimeEntryPoint.LogSource?.LogWarning("NetState: " + id + " v" + version + " could not be read ("
                    + error.GetType().Name + "); it is skipped.");
            }
            Acknowledge(id, version);
        }
        else if (kind == Answer)
        {
            var id = new Guid(reader.ReadBytes(16));
            var name = reader.ReadString();
            var accepted = reader.ReadBoolean();
            var reason = reader.ReadString();
            var slash = name.IndexOf('/');
            NetIntents.Answer(new IntentAnswer(slash > 0 ? name[..slash] : name, slash > 0 ? name[(slash + 1)..] : "", id,
                accepted, reason.Length == 0 ? null : reason));
        }
    }

    private static bool FirstOf(HashSet<string> seen, string key, int bound, string what)
    {
        if (seen.Count >= bound || !seen.Add(key)) return false;
        if (seen.Count == bound)
            RuntimeEntryPoint.LogSource?.LogInfo(what + ": " + bound + " different ones logged; any more are not.");
        return true;
    }

    private static void Acknowledge(string id, uint version) => Send(null, writer =>
    {
        Head(writer, Ack);
        writer.Write(_serverEpoch.ToByteArray());
        writer.Write(id);
        writer.Write(version);
    });

    private static bool TakeIntent(Peer peer)
    {
        var now = Environment.TickCount64;
        peer.Tokens = Math.Min(IntentBurst, peer.Tokens + (now - peer.Refilled) / 1000.0 * IntentsPerSecond);
        peer.Refilled = now;
        if (peer.Tokens < 1) return false;
        peer.Tokens--;
        return true;
    }

    private static bool CurrentServer()
    {
        if (!BoltNetwork.isRunning || BoltNetwork.isServer) return false;
        var server = BoltNetwork.server;
        return server != null && !server.WasCollected && server.Pointer == _server && server.ConnectionId == _serverConnection;
    }

    private static bool Live(BoltConnection connection)
    {
        if (connection == null || connection.WasCollected) return false;
        var found = false;
        BoltNetwork.clients.ForEach((Action<BoltConnection>)(client =>
        {
            if (client != null && !client.WasCollected && client.Pointer == connection.Pointer
                && client.ConnectionId == connection.ConnectionId) found = true;
        }));
        return found;
    }

    private static void Head(BinaryWriter writer, byte kind)
    {
        writer.Write(Protocol);
        writer.Write(kind);
    }

    private static void Bytes(BinaryWriter writer, byte[] bytes)
    {
        writer.Write((ushort)bytes.Length);
        writer.Write(bytes);
    }

    private static byte[] Bytes(BinaryReader reader)
    {
        var length = reader.ReadUInt16();
        if (length > Limit) throw new InvalidDataException();
        var bytes = reader.ReadBytes(length);
        return bytes.Length == length ? bytes : throw new EndOfStreamException();
    }

    // A null connection means the server this client is joined to.
    private static void Send(BoltConnection connection, Action<BinaryWriter> write)
    {
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, Utf8, true)) write(writer);
        if (stream.Length > Limit) throw new InvalidDataException("Gameplay packet exceeds its bound.");
        _channel.Emit(connection, stream.ToArray());
    }

    private sealed class Channel : SdkPackets.NetEvent
    {
        public override string Id => "modstoke.gameplay.v1";
        public override bool AllowClientRelay => false;

        public override void Read(UdpPacket packet, BoltConnection fromConnection)
        {
            if (!BoltNetwork.isRunning || fromConnection == null || fromConnection.WasCollected || packet == null || packet.WasCollected) return;
            var server = BoltNetwork.isServer;
            if (!server && (fromConnection.Pointer != _server || fromConnection.ConnectionId != _serverConnection)) return;
            try
            {
                var envelope = server ? 7 : 11;
                if (packet.Size < (envelope + 4) * 8 || packet.Size > (envelope + Limit + 2) * 8) return;
                var size = packet.ReadUShort();
                if (size < 2 || size > Limit || packet.Size != (envelope + 2 + size) * 8) return;
                var bytes = new byte[size];
                PacketPayloads.Read(packet, bytes);
                using var stream = new MemoryStream(bytes, false);
                using var reader = new BinaryReader(stream, Utf8);
                if (reader.ReadByte() != Protocol) return;
                var kind = reader.ReadByte();
                using (Timings.MeasureCapture("Gameplay.Net"))
                using (Timings.MeasureCapture(KindScopes[kind < KindScopes.Length ? kind : 0]))
                {
                    if (server) ReceiveServer(fromConnection, reader, kind);
                    else ReceiveClient(reader, kind);
                }
            }
            catch (Exception error) when (error is IOException or InvalidDataException or ArgumentException or OverflowException
                or DecoderFallbackException)
            {
                // A malformed packet is dropped; it never touches native state or other mods.
            }
            catch (Exception error) { GameplayRuntime.ReportHandler("net", error); }
        }

        internal void Emit(BoltConnection connection, byte[] bytes)
        {
            var packet = connection == null ? NewPacket(bytes.Length + 2, Bolt.GlobalTargets.OnlyServer)
                : NewPacket(bytes.Length + 2, connection.ConnectionId);
            packet.Packet.WriteUShort((ushort)bytes.Length);
            PacketPayloads.Write(packet.Packet, bytes);
            Send(packet);
        }
    }
}
