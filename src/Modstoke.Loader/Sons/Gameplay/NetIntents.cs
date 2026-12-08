// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Modstoke.Sons.Gameplay;

/// <summary>The authority's answer to an intent. A refusal carries a reason the player can read.</summary>
public readonly record struct IntentVerdict(bool Accepted, string Reason)
{
    public static IntentVerdict Accept() => new(true, null);
    public static IntentVerdict Reject(string reason) => new(false, reason);
}

/// <summary>One request as the authority sees it.</summary>
/// <param name="Sender">The requesting player: the local player for a local request.</param>
/// <param name="Session">The sender's connection on a server; 0 for a local request.</param>
public readonly record struct IntentContext<T>(PlayerKey Sender, T Request, bool IsLocal, uint Session)
{
    /// <summary>The sender's session on a server, for roles and names; null for a local request.</summary>
    public ServerSession Source { get; init; }
}

/// <summary>An answer delivered back to the side that sent the intent.</summary>
public readonly record struct IntentAnswer(string ModId, string Name, Guid Id, bool Accepted, string Reason);

/// <summary>Requests from a player to the authority, validated there and answered with a readable reason.</summary>
/// <remarks>
/// Game thread only. Register the same intent on every side with <see cref="Handle{TReq}"/>; the handler runs only on
/// the authority. In single player and for a listen host's own requests the handler runs at once, inside
/// <see cref="TrySend{TReq}"/>. Each sender gets 4 intents a second (bursts of 8); more are refused, not queued.
/// </remarks>
public static class NetIntents
{
    internal const int MaxRequestBytes = 600;
    internal static readonly Dictionary<string, Intent> Intents = new(StringComparer.Ordinal);

    public static event Action<IntentAnswer> Answered;

    /// <summary>Registers an intent and the authority's handler. Dispose to stop handling it.</summary>
    /// <exception cref="ArgumentException">The ids are invalid or the intent is already registered.</exception>
    public static IDisposable Handle<TReq>(string modId, string name, INetCodec<TReq> codec,
        Func<IntentContext<TReq>, IntentVerdict> serverHandler)
    {
        ArgumentNullException.ThrowIfNull(codec);
        ArgumentNullException.ThrowIfNull(serverHandler);
        if (!GameplayNet.ValidId(modId) || !GameplayNet.ValidId(name)) throw new ArgumentException("Net ids are 1-64 lowercase letters, digits, '.', '_' or '-'.");
        var intent = new Intent<TReq>(modId, name, codec, serverHandler);
        if (!Intents.TryAdd(intent.Id, intent)) throw new ArgumentException(intent.Id + " is already registered.");
        return intent;
    }

    /// <summary>Sends a request to the authority, or runs it here when this side is the authority.</summary>
    /// <returns>False when the intent isn't registered, the request is too large, or no Modstoke server is reachable.</returns>
    public static bool TrySend<TReq>(string modId, string name, in TReq request, out Guid id)
    {
        id = Guid.NewGuid();
        if (!Intents.TryGetValue(modId + "/" + name, out var registered) || registered is not Intent<TReq> intent) return false;
        if (GameplayAuthority.IsAuthority)
        {
            if (!GameplayAuthority.TryGetLocalKey(out var local)) return false;
            var verdict = intent.Run(new IntentContext<TReq>(local, request, true, 0));
            Answer(new IntentAnswer(modId, name, id, verdict.Accepted, verdict.Reason));
            return true;
        }
        var payload = intent.Encode(request);
        return payload.Length <= MaxRequestBytes && GameplayNet.SendIntent(id, intent.Id, payload);
    }

    internal static void Answer(IntentAnswer answer)
    {
        var handlers = Answered;
        if (handlers == null) return;
        foreach (var handler in Delegate.EnumerateInvocationList(handlers))
        {
            try { handler(answer); }
            catch (Exception error) { GameplayRuntime.ReportHandler("intent " + answer.ModId + "/" + answer.Name, error); }
        }
    }

    internal abstract class Intent(string modId, string name) : IDisposable
    {
        internal string ModId { get; } = modId;
        internal string Name { get; } = name;
        internal string Id { get; } = modId + "/" + name;
        // The capture scope its handling is timed under on a server.
        internal string Scope { get; } = "Gameplay.Net.Intent." + modId + "/" + name;

        /// <summary>Decodes and runs a remote request on the authority.</summary>
        internal abstract IntentVerdict Run(PlayerKey sender, uint session, ServerSession source, byte[] payload);

        /// <summary>Makes the first remote request's decoding and handler ready, without running the handler.</summary>
        internal abstract void Warm();

        public void Dispose()
        {
            if (Intents.TryGetValue(Id, out var current) && ReferenceEquals(current, this)) Intents.Remove(Id);
        }
    }

    private sealed class Intent<TReq>(string modId, string name, INetCodec<TReq> codec,
        Func<IntentContext<TReq>, IntentVerdict> handler) : Intent(modId, name)
    {
        internal byte[] Encode(in TReq request)
        {
            using var stream = new MemoryStream();
            using (var writer = new BinaryWriter(stream, Encoding.UTF8, true)) codec.Write(writer, request);
            return stream.ToArray();
        }

        internal IntentVerdict Run(IntentContext<TReq> context)
        {
            try { return handler(context); }
            catch (Exception error)
            {
                GameplayRuntime.ReportHandler("intent " + Id, error);
                return IntentVerdict.Reject("The server could not handle this request.");
            }
        }

        internal override IntentVerdict Run(PlayerKey sender, uint session, ServerSession source, byte[] payload)
        {
            TReq request;
            using (var stream = new MemoryStream(payload, false))
            using (var reader = new BinaryReader(stream, Encoding.UTF8))
            {
                request = codec.Read(reader);
                if (stream.Position != stream.Length) throw new InvalidDataException();
            }
            return Run(new IntentContext<TReq>(sender, request, false, session) { Source = source });
        }

        // A request type's first read builds its decoder (System.Text.Json's for a Json codec): an empty request is
        // written and read back once. A codec may refuse an empty request; what it set up before that stays. The
        // handler's class is compiled as a listener's would be.
        internal override void Warm()
        {
            try
            {
                using var stream = new MemoryStream();
                using (var writer = new BinaryWriter(stream, Encoding.UTF8, true)) codec.Write(writer, default);
                stream.Position = 0;
                using var reader = new BinaryReader(stream, Encoding.UTF8);
                codec.Read(reader);
            }
            catch (Exception) { }
            Warmup.Listeners(handler);
        }
    }
}
