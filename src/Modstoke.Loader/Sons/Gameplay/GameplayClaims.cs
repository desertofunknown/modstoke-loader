// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Modstoke.Loader;

namespace Modstoke.Sons.Gameplay;

/// <summary>A server mod's terms for one kind of claim: how many a player may claim a minute and a game hour, and the
/// largest amount one claim may carry (0 for no opinion). With several mods the most generous rates and the strictest
/// amount cap apply.</summary>
public readonly record struct ClaimTerms(int PerMinute, int PerGameHour, float MaxAmount = 0);

/// <summary>What a joined player's own machine reports because the server can't see it: crafting, eating, chopping,
/// carrying. The server checks each claim and publishes those it takes as <see cref="Trust.ClientClaim"/> events.</summary>
/// <remarks>
/// Game thread only. A mod names the kinds it wants with <see cref="Accept"/> on every side. A client sends its own
/// events of those kinds at most once every two seconds, only the kinds the server takes now, and none while its gate
/// holds it. The server takes a claim only from a joined player whose gate is open, of a kind it accepted and doesn't
/// observe itself, within the per-minute rate and the per-game-hour cap for that player and kind; the event carries the
/// server's own position for the player. Claims arriving while the gate holds the player are only counted; anything
/// else not taken is counted and logged with the account, as evidence. A claim never grants anything by itself: each
/// consumer decides what one is worth, and may ignore them.
/// </remarks>
public static class GameplayClaims
{
    internal const string IntentName = "claims";
    private const byte Format = 1;
    private const long SendMs = 2000, LogMs = 10000;
    private const int MaxEntries = 12, MaxBuffered = 48, MaxKeyLength = 24, PayloadBytes = 560, RefusalKinds = 32, LogLength = 800;
    private const string OtherKinds = "kinds this server doesn't take";
    private static readonly List<Registration> Registrations = new();
    private static readonly Dictionary<(GameplayEventKind Kind, int Item, string Key), Entry> Buffer = new();
    private static readonly Dictionary<PlayerKey, Ledger> Ledgers = new();
    private static readonly HashSet<GameplayEventKind> ServerKinds = new();
    private static NetStateKey<string> _taken;
    private static IDisposable _listening;
    private static bool _changed;
    private static long _nextSend;
    private static long _sent, _dropped;

    private sealed class Registration(GameplayEventKind kind, ClaimTerms terms) : IDisposable
    {
        internal readonly GameplayEventKind Kind = kind;
        internal readonly ClaimTerms Terms = terms;

        public void Dispose() => _changed |= Registrations.Remove(this);
    }

    private sealed class Entry
    {
        internal float Amount;
        internal int Count;
    }

    private sealed class Bucket
    {
        internal double Tokens;
        internal long Refilled;
        internal long Hour = -1;
        internal int InHour;
    }

    private sealed class Ledger
    {
        internal readonly Dictionary<GameplayEventKind, Bucket> Buckets = new();
        internal readonly SortedDictionary<string, int> Refused = new(StringComparer.Ordinal);
        // Held while the gate is closed (creative, down, loading): honest play, so counted but never logged as evidence.
        internal long Taken, RefusedTotal, Held, LoggedAt;
    }

    /// <summary>One claim on the wire.</summary>
    internal readonly record struct Claim(GameplayEventKind Kind, int ItemId, float Amount, byte Count, string Key);

    /// <summary>False for kinds a server observes for joined players itself (trees, hits, builds, pickups, movement, sleep,
    /// days, deaths, revives, Kelvin's orders): those are never claimed, so nothing counts twice.</summary>
    public static bool IsClaimable(GameplayEventKind kind) => !GameplayDedupe.ServerObserves(kind);

    /// <summary>Takes claims of this kind on a server, and sends this side's own on a client. Dispose to stop.</summary>
    /// <exception cref="ArgumentException">The kind isn't claimable, or the terms aren't positive.</exception>
    public static IDisposable Accept(GameplayEventKind kind, ClaimTerms terms)
    {
        if (!IsClaimable(kind)) throw new ArgumentException("A server sees " + kind + " itself; it is never claimed.", nameof(kind));
        if (terms.PerMinute < 1 || terms.PerGameHour < 1 || !(terms.MaxAmount >= 0)) throw new ArgumentException("Claim terms need positive limits.", nameof(terms));
        var registration = new Registration(kind, terms);
        Registrations.Add(registration);
        _changed = true;
        _listening ??= GameplayEvents.SubscribeAll(Gather, EventSide.Local);
        return registration;
    }

    internal static void Initialize()
    {
        _taken = NetState.Register(GameplayNet.LoaderModule, IntentName, NetScope.World, NetCodecs.Text);
        _taken.Changed += OnTaken;
        NetIntents.Handle(GameplayNet.LoaderModule, IntentName, new BatchCodec(), Receive);
    }

    // A scene change inside one server's session keeps its value (already acknowledged, so never sent again); the kinds
    // are read back from it. A new server resets the key itself.
    internal static void Reset()
    {
        Buffer.Clear();
        Ledgers.Clear();
        ServerKinds.Clear();
        if (!GameplayAuthority.IsAuthority && _taken != null && _taken.TryGet(out var text)) OnTaken(text);
    }

    internal static void Tick(long now)
    {
        if (GameplayAuthority.IsAuthority)
        {
            Buffer.Clear();
            Publish();
            LogRefusals(now);
            return;
        }
        if (!NetState.IsConnected)
        {
            Buffer.Clear();
            ServerKinds.Clear();
            return;
        }
        if (Buffer.Count == 0 || now < _nextSend) return;
        _nextSend = now + SendMs;
        var batch = new List<Claim>();
        var bytes = 2;
        foreach (var key in Buffer.Keys.Where(k => !ServerKinds.Contains(k.Kind)).ToList()) Buffer.Remove(key);
        foreach (var (key, entry) in Buffer)
        {
            var size = 12 + Encoding.UTF8.GetByteCount(key.Key ?? "") + 1;
            if (batch.Count == MaxEntries || bytes + size > PayloadBytes) break;
            batch.Add(new Claim(key.Kind, key.Item, entry.Amount, (byte)entry.Count, key.Key));
            bytes += size;
        }
        foreach (var claim in batch) Buffer.Remove((claim.Kind, claim.ItemId, claim.Key));
        if (NetIntents.TrySend(GameplayNet.LoaderModule, IntentName, batch, out _)) _sent += batch.Count;
    }

    /// <summary>A development check: sends claims no honest client sends, which the server must refuse and log.</summary>
    internal static bool SendForged()
    {
        if (GameplayAuthority.IsAuthority || !NetState.IsConnected) return false;
        var forged = new List<Claim>
        {
            new(GameplayEventKind.TreeFelled, 0, 1, 20, null),
            new(GameplayEventKind.NpcKilled, 0, 1, 20, "melee"),
            new(GameplayEventKind.ItemCrafted, 0, 1e9f, 255, null),
            new((GameplayEventKind)999, 0, 1, 10, null)
        };
        return NetIntents.TrySend(GameplayNet.LoaderModule, IntentName, forged, out _);
    }

    internal static IEnumerable<string> Lines()
    {
        var local = Registrations.Select(r => r.Kind).Distinct().OrderBy(k => k).ToArray();
        yield return "accepted here: " + (local.Length == 0 ? "none" : string.Join(", ", local.Select(k => k + " " + Describe(Terms(k)))));
        if (!GameplayAuthority.IsAuthority)
        {
            yield return "the server takes: " + (ServerKinds.Count == 0 ? "none" : string.Join(", ", ServerKinds.OrderBy(k => k)))
                + "; " + _sent + " sent, " + _dropped + " dropped, " + Buffer.Count + " waiting";
            yield break;
        }
        foreach (var (player, ledger) in Ledgers)
            yield return player + ": " + ledger.Taken + " taken, " + ledger.Held + " held by the gate, " + ledger.RefusedTotal + " refused";
    }

    // A client's own action of a kind the server takes, held to the next send. Repeats of one action add up. Nothing is
    // gathered while the gate holds this player (creative, down, loading): the server would only hold it too.
    private static void Gather(in GameplayEvent e)
    {
        if (GameplayAuthority.Mode != GameplayMode.Client || e.Trust != Trust.ClientClaim || !ServerKinds.Contains(e.Kind)
            || !Accepted(e.Kind) || (GameplayGate.Local & ~GateReason.PausedInInventory) != GateReason.None) return;
        var key = (e.Kind, e.ItemId, e.Key is { Length: > MaxKeyLength } text ? text[..MaxKeyLength] : e.Key);
        if (!Buffer.TryGetValue(key, out var entry))
        {
            if (Buffer.Count == MaxBuffered)
            {
                _dropped++;
                return;
            }
            Buffer[key] = entry = new Entry();
        }
        if (entry.Count == byte.MaxValue)
        {
            _dropped++;
            return;
        }
        entry.Count++;
        entry.Amount += float.IsFinite(e.Amount) ? e.Amount : 0;
    }

    private static IntentVerdict Receive(IntentContext<List<Claim>> context)
    {
        if (context.IsLocal) return IntentVerdict.Reject("This machine's own actions are seen directly; they are never claimed.");
        var sender = context.Sender;
        if (context.Source?.Player == null) return IntentVerdict.Reject("Claims count once you are in the world.");
        if (!Ledgers.TryGetValue(sender, out var ledger)) Ledgers[sender] = ledger = new Ledger();
        var closed = GameplayGate.Closed(sender);
        var now = Environment.TickCount64;
        var hour = (long)Math.Floor(GameClock.GameHours);
        var position = RemoteFeeders.TryGetPosition(sender, out var at) ? at : default;
        var taken = 0;
        var refused = 0;
        foreach (var claim in context.Request)
        {
            var count = Math.Max(1, (int)claim.Count);
            string reason = null;
            if (GameplayDedupe.ServerObserves(claim.Kind)) reason = claim.Kind + " (seen by the server itself)";
            else if (!Accepted(claim.Kind)) reason = OtherKinds;
            else if (!float.IsFinite(claim.Amount) || claim.Amount < 0) reason = claim.Kind + " (a bad amount)";
            else if (closed != GateReason.None)
            {
                // Honest play reaches here too (a claim sent just before the gate closed), so it isn't evidence.
                ledger.Held += count;
                continue;
            }
            if (reason != null)
            {
                Refuse(ledger, reason, count);
                refused += count;
                continue;
            }
            var terms = Terms(claim.Kind);
            var allowed = Take(ledger, claim.Kind, terms, count, now, hour);
            if (allowed < count)
            {
                Refuse(ledger, claim.Kind + " (over " + terms.PerMinute + " a minute or " + terms.PerGameHour + " a game hour)", count - allowed);
                refused += count - allowed;
            }
            var each = claim.Amount / count;
            if (terms.MaxAmount > 0) each = Math.Min(each, terms.MaxAmount);
            for (var i = 0; i < allowed; i++)
                GameplayEvents.Record(new GameplayEvent
                {
                    Kind = claim.Kind, Actor = sender, Session = context.Session, Trust = Trust.ClientClaim,
                    ItemId = claim.ItemId, Amount = each, Key = claim.Key, Position = position
                });
            taken += allowed;
        }
        ledger.Taken += taken;
        if (refused == 0) return IntentVerdict.Accept();
        LogRefusals(now);
        var text = refused + " of " + (taken + refused) + " claims refused";
        return taken > 0 ? new IntentVerdict(true, text) : IntentVerdict.Reject(text);
    }

    private static int Take(Ledger ledger, GameplayEventKind kind, ClaimTerms terms, int count, long now, long hour)
    {
        if (!ledger.Buckets.TryGetValue(kind, out var bucket))
            ledger.Buckets[kind] = bucket = new Bucket { Tokens = terms.PerMinute, Refilled = now };
        bucket.Tokens = Math.Min(terms.PerMinute, bucket.Tokens + (now - bucket.Refilled) / 60000.0 * terms.PerMinute);
        bucket.Refilled = now;
        if (bucket.Hour != hour)
        {
            bucket.Hour = hour;
            bucket.InHour = 0;
        }
        var allowed = Math.Min(count, Math.Min((int)bucket.Tokens, terms.PerGameHour - bucket.InHour));
        allowed = Math.Max(0, allowed);
        bucket.Tokens -= allowed;
        bucket.InHour += allowed;
        return allowed;
    }

    // Kinds a server doesn't take share one line, and a ledger names a bounded number of reasons, so a client sending
    // every number can't grow the log line.
    private static void Refuse(Ledger ledger, string line, int count)
    {
        if (!ledger.Refused.ContainsKey(line) && ledger.Refused.Count >= RefusalKinds) line = "other";
        ledger.Refused[line] = ledger.Refused.GetValueOrDefault(line) + count;
        ledger.RefusedTotal += count;
    }

    // Refusals are evidence for the server's staff: logged with the account, at most every ten seconds per player.
    private static void LogRefusals(long now)
    {
        foreach (var (player, ledger) in Ledgers)
        {
            if (ledger.Refused.Count == 0 || now - ledger.LoggedAt < LogMs) continue;
            ledger.LoggedAt = now;
            var refused = string.Join(", ", ledger.Refused.Select(r => r.Value + " " + r.Key));
            RuntimeEntryPoint.LogSource?.LogInfo("Gameplay claims: refused from " + player + ": "
                + (refused.Length > LogLength ? refused[..LogLength] + " ..." : refused) + ".");
            ledger.Refused.Clear();
        }
    }

    // The kinds this server takes, for its clients: they send nothing else. A reset network starts the key over.
    private static void Publish()
    {
        if (_taken == null || !_changed && _taken.Version != 0) return;
        _changed = !_taken.TrySet(string.Join(",", Registrations.Select(r => (int)r.Kind).Distinct().OrderBy(k => k)));
    }

    private static void OnTaken(string text)
    {
        if (GameplayAuthority.IsAuthority) return;
        ServerKinds.Clear();
        foreach (var part in (text ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries))
            if (ushort.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var kind)) ServerKinds.Add((GameplayEventKind)kind);
    }

    private static bool Accepted(GameplayEventKind kind)
    {
        foreach (var registration in Registrations)
            if (registration.Kind == kind) return true;
        return false;
    }

    // Several mods can take one kind: the most generous rates apply, and the strictest amount cap, since one mod's cap
    // guards what it reads from the amount. A cap of 0 is no opinion.
    private static ClaimTerms Terms(GameplayEventKind kind)
    {
        int perMinute = 0, perHour = 0;
        var amount = 0f;
        foreach (var registration in Registrations)
        {
            if (registration.Kind != kind) continue;
            var terms = registration.Terms;
            perMinute = Math.Max(perMinute, terms.PerMinute);
            perHour = Math.Max(perHour, terms.PerGameHour);
            if (terms.MaxAmount > 0) amount = amount == 0 ? terms.MaxAmount : Math.Min(amount, terms.MaxAmount);
        }
        return new ClaimTerms(perMinute, perHour, amount);
    }

    private static string Describe(ClaimTerms terms) => "(" + terms.PerMinute + "/min, " + terms.PerGameHour + "/game h"
        + (terms.MaxAmount > 0 ? ", up to " + terms.MaxAmount.ToString("0.##", CultureInfo.InvariantCulture) : "") + ")";

    private sealed class BatchCodec : INetCodec<List<Claim>>
    {
        public void Write(BinaryWriter writer, in List<Claim> value)
        {
            writer.Write(Format);
            writer.Write((byte)value.Count);
            foreach (var claim in value)
            {
                writer.Write((ushort)claim.Kind);
                writer.Write(claim.ItemId);
                writer.Write(claim.Amount);
                writer.Write(claim.Count);
                writer.Write(claim.Key ?? "");
            }
        }

        public List<Claim> Read(BinaryReader reader)
        {
            if (reader.ReadByte() != Format) throw new InvalidDataException();
            var count = reader.ReadByte();
            if (count > MaxEntries) throw new InvalidDataException();
            var claims = new List<Claim>(count);
            for (var i = 0; i < count; i++)
            {
                var kind = (GameplayEventKind)reader.ReadUInt16();
                var item = reader.ReadInt32();
                var amount = reader.ReadSingle();
                var repeat = reader.ReadByte();
                var key = reader.ReadString();
                if (key.Length > MaxKeyLength) throw new InvalidDataException();
                claims.Add(new Claim(kind, item, amount, repeat, key.Length == 0 ? null : key));
            }
            return claims;
        }
    }
}
