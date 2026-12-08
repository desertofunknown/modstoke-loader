// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using Modstoke.Loader;

namespace Modstoke.Sons.Gameplay;

public enum NetScope : byte
{
    /// <summary>One value every Modstoke player in the world receives.</summary>
    World,
    /// <summary>Reserved for teams; not available yet.</summary>
    Team,
    /// <summary>One value per player, sent only to that player.</summary>
    Owner
}

/// <summary>Writes and reads one value type on the wire. Read throws on malformed input; the packet is then dropped.</summary>
public interface INetCodec<T>
{
    void Write(BinaryWriter writer, in T value);
    T Read(BinaryReader reader);
}

/// <summary>Ready-made codecs.</summary>
public static class NetCodecs
{
    public static INetCodec<string> Text { get; } = new TextCodec();
    public static INetCodec<int> Int32 { get; } = new Int32Codec();
    public static INetCodec<byte[]> Bytes { get; } = new BytesCodec();

    /// <summary>System.Text.Json with public fields included. Compact enough for rules and small views.</summary>
    public static INetCodec<T> Json<T>() => new JsonCodec<T>();

    private sealed class TextCodec : INetCodec<string>
    {
        public void Write(BinaryWriter writer, in string value) => writer.Write(value ?? "");
        public string Read(BinaryReader reader) => reader.ReadString();
    }

    private sealed class Int32Codec : INetCodec<int>
    {
        public void Write(BinaryWriter writer, in int value) => writer.Write(value);
        public int Read(BinaryReader reader) => reader.ReadInt32();
    }

    private sealed class BytesCodec : INetCodec<byte[]>
    {
        public void Write(BinaryWriter writer, in byte[] value)
        {
            writer.Write(value?.Length ?? 0);
            if (value != null) writer.Write(value);
        }

        public byte[] Read(BinaryReader reader)
        {
            var length = reader.ReadInt32();
            if (length < 0 || length > NetState.MaxValueBytes) throw new InvalidDataException();
            var bytes = reader.ReadBytes(length);
            return bytes.Length == length ? bytes : throw new EndOfStreamException();
        }
    }

    private sealed class JsonCodec<T> : INetCodec<T>
    {
        public void Write(BinaryWriter writer, in T value) => writer.Write(JsonSerializer.Serialize(value, GameplayStore.Json));
        public T Read(BinaryReader reader) => JsonSerializer.Deserialize<T>(reader.ReadString(), GameplayStore.Json);
    }
}

/// <summary>Values the authority owns and Modstoke players receive: versioned, resent until acknowledged, chunked when large.</summary>
/// <remarks>
/// Game thread only. Only the authority sets values; clients read them. A key reaches a client only after that client
/// announced the key's mod when it joined, so vanilla players and players without the mod never receive anything, and
/// a joining player gets the current values at once. Keep values small: the whole join sync is meant to stay under
/// 16 KB, and one value may not exceed <see cref="MaxValueBytes"/>.
/// </remarks>
public static class NetState
{
    public const int MaxValueBytes = 32768;
    internal static readonly List<NetKey> Keys = new();

    /// <summary>On a client: this server runs Modstoke gameplay and answered our hello. Always true on an authority.</summary>
    public static bool IsConnected => GameplayAuthority.IsAuthority || GameplayNet.Welcomed;

    /// <summary>On a client: the server withholds this mod's keys and intents because its networked definitions differ.</summary>
    public static bool TryGetRefusal(string modId, out NetRefusal refusal) =>
        DefinitionAdmission.Refusals.TryGetValue(modId ?? "", out refusal) && GameplayNet.Welcomed;

    /// <summary>Registers a key on every side. Mods register the same keys on server and client.</summary>
    /// <exception cref="ArgumentException">The ids are invalid, the key exists, or the scope is Team.</exception>
    public static NetStateKey<T> Register<T>(string modId, string key, NetScope scope, INetCodec<T> codec)
    {
        ArgumentNullException.ThrowIfNull(codec);
        if (scope == NetScope.Team) throw new ArgumentException("Team scope is not available yet.", nameof(scope));
        if (!GameplayNet.ValidId(modId) || !GameplayNet.ValidId(key)) throw new ArgumentException("Net ids are 1-64 lowercase letters, digits, '.', '_' or '-'.");
        var registered = new NetStateKey<T>(modId, key, scope, codec);
        foreach (var existing in Keys)
            if (existing.Id == registered.Id) throw new ArgumentException(registered.Id + " is already registered.");
        Keys.Add(registered);
        return registered;
    }

    internal static NetKey Find(string id)
    {
        foreach (var key in Keys)
            if (key.Id == id) return key;
        return null;
    }
}

/// <summary>A registered key, whatever its value type.</summary>
public abstract class NetKey
{
    private protected NetKey(string modId, string key, NetScope scope)
    {
        ModId = modId;
        Key = key;
        Scope = scope;
        Id = modId + "/" + key;
    }

    public string ModId { get; }
    public string Key { get; }
    public NetScope Scope { get; }
    /// <summary>"mod/key", as on the wire and in diagnostics.</summary>
    public string Id { get; }

    /// <summary>The authority's current encoded value for a recipient, or null when there is none.</summary>
    internal abstract bool TryEncoded(PlayerKey recipient, out uint version, out byte[] payload);
    internal abstract void Receive(uint version, byte[] payload);
    /// <summary>On a client, whether a value arrived since the last reset, and its version.</summary>
    internal abstract bool HasReceived { get; }
    internal abstract uint ReceivedVersion { get; }
    internal abstract void Reset();
}

public sealed class NetStateKey<T> : NetKey
{
    private readonly INetCodec<T> _codec;
    private readonly Dictionary<PlayerKey, Slot> _owners = new();
    private Slot _world = new();
    private Slot _received = new();
    private bool _tooLargeLogged;

    private sealed class Slot
    {
        internal T Value;
        internal bool Has;
        internal uint Version;
        internal byte[] Encoded;
    }

    internal NetStateKey(string modId, string key, NetScope scope, INetCodec<T> codec) : base(modId, key, scope) => _codec = codec;

    /// <summary>The newest version this side holds: set on the authority, received on a client.</summary>
    public uint Version => GameplayAuthority.IsAuthority ? Scope == NetScope.World ? _world.Version : 0 : _received.Version;

    /// <summary>Raised when the value this side reads changes: set on the authority, received on a client.</summary>
    public event Action<T> Changed;

    /// <summary>On the authority, raised for every owner whose value was set.</summary>
    public event Action<PlayerKey, T> OwnerChanged;

    /// <summary>Sets the world value. Authority only; false for an Owner key or a value over the size limit.</summary>
    public bool TrySet(in T value)
    {
        if (Scope != NetScope.World || !GameplayAuthority.IsAuthority || !Encode(value, out var bytes)) return false;
        _world.Value = value;
        _world.Has = true;
        _world.Version++;
        _world.Encoded = bytes;
        Raise(value);
        return true;
    }

    /// <summary>Sets one player's value. Authority only; the value goes to that player alone.</summary>
    public bool TrySet(PlayerKey owner, in T value)
    {
        if (Scope != NetScope.Owner || !owner.IsValid || !GameplayAuthority.IsAuthority || !Encode(value, out var bytes)) return false;
        if (!_owners.TryGetValue(owner, out var slot)) _owners[owner] = slot = new Slot();
        slot.Value = value;
        slot.Has = true;
        slot.Version++;
        slot.Encoded = bytes;
        foreach (var handler in Handlers(OwnerChanged))
        {
            try { ((Action<PlayerKey, T>)handler)(owner, value); }
            catch (Exception error) { GameplayRuntime.ReportHandler("net " + Id, error); }
        }
        if (GameplayAuthority.TryGetLocalKey(out var local) && local == owner) Raise(value);
        return true;
    }

    /// <summary>The world value, or for an Owner key this player's own value.</summary>
    public bool TryGet(out T value)
    {
        if (!GameplayAuthority.IsAuthority)
        {
            value = _received.Value;
            return _received.Has;
        }
        if (Scope == NetScope.World)
        {
            value = _world.Value;
            return _world.Has;
        }
        value = default;
        return GameplayAuthority.TryGetLocalKey(out var local) && TryGet(local, out value);
    }

    /// <summary>One player's value. On a client only the player's own key answers.</summary>
    public bool TryGet(PlayerKey owner, out T value)
    {
        value = default;
        if (!GameplayAuthority.IsAuthority)
            return GameplayAuthority.TryGetLocalKey(out var local) && local == owner && TryGet(out value);
        if (Scope == NetScope.World) return TryGet(out value);
        if (!_owners.TryGetValue(owner, out var slot) || !slot.Has) return false;
        value = slot.Value;
        return true;
    }

    internal override bool TryEncoded(PlayerKey recipient, out uint version, out byte[] payload)
    {
        var slot = Scope == NetScope.World ? _world : _owners.GetValueOrDefault(recipient);
        version = slot?.Version ?? 0;
        payload = slot?.Encoded;
        return slot is { Has: true };
    }

    internal override bool HasReceived => _received.Has;
    internal override uint ReceivedVersion => _received.Version;

    internal override void Receive(uint version, byte[] payload)
    {
        using var stream = new MemoryStream(payload, false);
        using var reader = new BinaryReader(stream, Encoding.UTF8);
        var value = _codec.Read(reader);
        if (stream.Position != stream.Length) throw new InvalidDataException();
        _received = new Slot { Value = value, Has = true, Version = version, Encoded = payload };
        Raise(value);
    }

    internal override void Reset()
    {
        _world = new Slot();
        _received = new Slot();
        _owners.Clear();
    }

    private bool Encode(in T value, out byte[] bytes)
    {
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, Encoding.UTF8, true)) _codec.Write(writer, value);
        bytes = stream.ToArray();
        if (bytes.Length <= NetState.MaxValueBytes) return true;
        if (!_tooLargeLogged)
        {
            _tooLargeLogged = true;
            RuntimeEntryPoint.LogSource?.LogWarning("NetState " + Id + ": a value of " + bytes.Length + " bytes is over the "
                + NetState.MaxValueBytes + " limit and was not set.");
        }
        return false;
    }

    private void Raise(T value)
    {
        foreach (var handler in Handlers(Changed))
        {
            try { ((Action<T>)handler)(value); }
            catch (Exception error) { GameplayRuntime.ReportHandler("net " + Id, error); }
        }
    }

    private static Delegate[] Handlers(Delegate handlers) => handlers?.GetInvocationList() ?? Array.Empty<Delegate>();
}
