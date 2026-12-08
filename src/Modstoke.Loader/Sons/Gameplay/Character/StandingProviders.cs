// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Modstoke.Loader;
using Modstoke.Localization;

namespace Modstoke.Sons.Gameplay;

/// <summary>Whose standing a reading is: the player's own, or one value everyone in the world shares.</summary>
public enum StandingScope : byte { Player, SharedWorld }

/// <summary>One standing as its provider reads it now.</summary>
/// <param name="BandKey">A key in the provider mod's text naming the band the value falls in, such as "steady".</param>
public readonly record struct StandingReading(float Value, float Min, float Max, string BandKey, StandingScope Scope);

/// <summary>A standing a mod keeps for players, such as Kelvin's trust.</summary>
/// <param name="Id">"mod:name", unique across mods.</param>
/// <param name="NameKey">A key in the provider mod's text.</param>
/// <param name="Read">Authority only; null when there is nothing to show for that player.</param>
/// <param name="Nudge">Authority only: (player, delta, sourceId), applied once per source by the provider.</param>
public sealed record StandingProvider(string Id, string ModId, string NameKey, int Order,
    Func<PlayerKey, StandingReading?> Read,
    Func<PlayerKey, float, string, bool> Nudge = null);

/// <summary>One standing as this machine's player sees it.</summary>
public readonly record struct StandingEntry(string Id, string ModId, string NameKey, int Order, StandingReading Reading);

/// <summary>Standings mods keep for each player, read on the authority and sent to each Modstoke player as their own.</summary>
/// <remarks>
/// Game thread only. Providers may be registered on any side; their callbacks run only on the authority (single player,
/// a listen host, a dedicated server), which reads them for every player in the world once a second, and at the next
/// tick for a player a provider marked changed. A player is sent their entries only when one changed, so steady
/// standings cost no traffic; vanilla players are read but receive nothing. Texts are keys in the provider mod's text.
/// </remarks>
public static partial class StandingProviders
{
    internal const int MaxEntries = 16, MaxIdLength = 64;
    private const float PassSeconds = 1f;
    // Smaller changes than this wait until they add up, so a value that drifts every second isn't resent every second.
    private const float ValueStep = 0.01f;
    private static readonly List<StandingProvider> Providers = new();
    private static readonly HashSet<string> Failed = new(StringComparer.Ordinal);
    private static readonly Dictionary<PlayerKey, Seen> Players = new();
    private static readonly HashSet<PlayerKey> Marked = new();
    private static readonly List<PlayerKey> Due = new();
    private static readonly List<StandingEntry> Local = new();
    private static bool _installed, _allMarked;
    private static float _next;

    // What a player was last sent, and a list to read into that becomes it when something changed. Kept while they are
    // away, as NetState keeps their value, so a rejoin is compared with what its join sync delivers.
    private sealed class Seen
    {
        internal List<StandingEntry> Sent = new();
        internal List<StandingEntry> Reading = new();
        internal bool Published;
    }

    /// <summary>The local player's entries changed: read again with <see cref="CopyLocal"/>.</summary>
    public static event Action Changed;

    /// <summary>Adds a provider; false when one with its id is there, or it lacks an id, mod, name or reader.</summary>
    /// <remarks>Any side may register; the callbacks run only on the authority.</remarks>
    public static bool TryRegister(StandingProvider provider)
    {
        if (provider == null || provider.Read == null || !DefId.TryParse(provider.Id, out _) || provider.Id.Length > MaxIdLength
            || string.IsNullOrWhiteSpace(provider.ModId) || provider.ModId.Length > MaxIdLength
            || string.IsNullOrWhiteSpace(provider.NameKey) || provider.NameKey.Length > MaxIdLength) return false;
        foreach (var existing in Providers)
            if (existing.Id == provider.Id) return false;
        var index = Providers.FindIndex(other => other.Order > provider.Order
            || other.Order == provider.Order && string.CompareOrdinal(other.Id, provider.Id) > 0);
        Providers.Insert(index < 0 ? Providers.Count : index, provider);
        Failed.Remove(provider.Id);
        _allMarked = true;
        return true;
    }

    public static bool Remove(string id)
    {
        if (Providers.RemoveAll(provider => provider.Id == id) == 0) return false;
        _allMarked = true;
        return true;
    }

    /// <summary>A provider's value for this player changed: it is read at the next tick and sent if it differs.</summary>
    public static void MarkChanged(PlayerKey player)
    {
        if (player.IsValid && GameplayAuthority.IsAuthority) Marked.Add(player);
    }

    /// <summary>Asks a provider to move a player's standing, as a background does. Authority only, and logged.</summary>
    /// <remarks>Applying a source once is the provider's job, so asking again with the same source is harmless.</remarks>
    public static bool TryNudge(PlayerKey player, string providerId, float delta, string sourceId)
    {
        if (!GameplayAuthority.IsAuthority || !player.IsValid || !float.IsFinite(delta) || string.IsNullOrWhiteSpace(sourceId)) return false;
        var provider = Find(providerId);
        bool applied;
        if (provider?.Nudge == null) applied = false;
        else
        {
            try { applied = provider.Nudge(player, delta, sourceId); }
            catch (Exception error)
            {
                GameplayRuntime.ReportHandler("standing " + providerId, error);
                applied = false;
            }
        }
        RuntimeEntryPoint.LogSource?.LogInfo("Standing: " + (providerId ?? "?") + " " + delta.ToString("+0.##;-0.##", CultureInfo.InvariantCulture)
            + " for " + player + " from " + sourceId + ": " + (provider == null ? "no such provider here" : provider.Nudge == null
                ? "the provider takes no nudges" : applied ? "applied" : "not applied (the provider's answer)") + ".");
        if (applied) MarkChanged(player);
        return applied;
    }

    /// <summary>This machine's player's entries: read here on the authority, as the server sent them on a client.</summary>
    public static int CopyLocal(List<StandingEntry> into)
    {
        ArgumentNullException.ThrowIfNull(into);
        into.Clear();
        into.AddRange(Local);
        return into.Count;
    }

    /// <summary>An entry's name in the player's language: the provider mod's text, else the Loader's standing text.</summary>
    public static string Name(in StandingEntry entry) => Text(entry.ModId, entry.NameKey);

    /// <summary>The name of the band an entry's value falls in, found the same way as <see cref="Name"/>.</summary>
    public static string Band(in StandingEntry entry) => Text(entry.ModId, entry.Reading.BandKey);

    internal static void Install(HarmonyLib.Harmony harmony, Action<string> warning)
    {
        if (_installed) return;
        _installed = true;
        PlayerModifiers.InstallScalars(harmony, warning);
        RegisterView();
        ServerHosting.RegisterCommand("gameplay.standing", "gameplay.standing [steamId]: the standing providers, and a player's standings as "
            + "the authority reads them now (this machine's player by default; a client shows what the server sent).", Command);
    }

    // Every player in the world once a second; a player marked changed at the next tick.
    internal static void Tick(float now)
    {
        if (!GameplayAuthority.IsAuthority || GameplayStore.Route != StoreRoute.WorldRecords || (GameplayGate.World & GateReason.Loading) != 0)
        {
            Marked.Clear();
            return;
        }
        var full = now >= _next || _allMarked;
        if (!full && Marked.Count == 0) return;
        using (Timings.MeasureCapture("Sons.Standing"))
        {
            if (full)
            {
                _next = now + PassSeconds;
                _allMarked = false;
                if (GameplayAuthority.TryGetLocalKey(out var local)) Due.Add(local);
                var joined = ServerSessions.Players;
                for (var i = 0; i < joined.Count; i++)
                    if (joined[i].Session.Status != ServerSessionStatus.Closed && GameplayAuthority.TryGetKey(joined[i].Session, out var key)) Due.Add(key);
            }
            else
                foreach (var player in Marked)
                    if (Online(player)) Due.Add(player);
            Marked.Clear();
            foreach (var player in Due) Read(player);
            Due.Clear();
        }
    }

    internal static void Reset()
    {
        Players.Clear();
        Marked.Clear();
        Due.Clear();
        _next = 0;
        if (Local.Count == 0) return;
        Local.Clear();
        Raise();
    }

    private static void Read(PlayerKey player)
    {
        if (!Players.TryGetValue(player, out var seen)) Players[player] = seen = new Seen();
        var reading = seen.Reading;
        reading.Clear();
        for (var i = 0; i < Providers.Count && reading.Count < MaxEntries; i++)
        {
            var provider = Providers[i];
            if (Failed.Contains(provider.Id)) continue;
            StandingReading? read;
            try { read = provider.Read(player); }
            catch (Exception error)
            {
                // A provider that throws is left out from then on, until it is registered again.
                Failed.Add(provider.Id);
                GameplayRuntime.ReportHandler("standing " + provider.Id, error);
                continue;
            }
            if (read is not { } value || !float.IsFinite(value.Value) || !float.IsFinite(value.Min) || !float.IsFinite(value.Max)
                || !(value.Max > value.Min) || !Enum.IsDefined(value.Scope)
                || value.BandKey is { Length: > MaxIdLength }) continue;
            reading.Add(new StandingEntry(provider.Id, provider.ModId, provider.NameKey, provider.Order,
                value with { Value = Math.Clamp(value.Value, value.Min, value.Max), BandKey = value.BandKey ?? "" }));
        }
        // Nothing to show and nothing shown yet: no packet for it.
        if (seen.Published ? Same(reading, seen.Sent) : reading.Count == 0) return;
        (seen.Sent, seen.Reading) = (reading, seen.Sent);
        seen.Published = Publish(player, seen.Sent);
    }

    private static bool Same(List<StandingEntry> a, List<StandingEntry> b)
    {
        if (a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
        {
            var x = a[i];
            var y = b[i];
            if (x.Id != y.Id || x.Reading.BandKey != y.Reading.BandKey || x.Reading.Scope != y.Reading.Scope
                || x.Reading.Min != y.Reading.Min || x.Reading.Max != y.Reading.Max
                || Math.Abs(x.Reading.Value - y.Reading.Value) >= ValueStep) return false;
        }
        return true;
    }

    private static bool Online(PlayerKey player)
    {
        if (GameplayAuthority.TryGetLocalKey(out var local) && local == player) return true;
        var joined = ServerSessions.Players;
        for (var i = 0; i < joined.Count; i++)
            if (GameplayAuthority.TryGetKey(joined[i].Session, out var key) && key == player) return true;
        return false;
    }

    private static StandingProvider Find(string id)
    {
        foreach (var provider in Providers)
            if (provider.Id == id) return provider;
        return null;
    }

    // This machine's player's entries arrived: set here on the authority, from the server on a client.
    private static void Received(StandingEntry[] entries)
    {
        Local.Clear();
        if (entries != null) Local.AddRange(entries);
        Raise();
    }

    private static void Raise()
    {
        var handlers = Changed;
        if (handlers == null) return;
        foreach (var handler in Delegate.EnumerateInvocationList(handlers))
        {
            try { handler(); }
            catch (Exception error) { GameplayRuntime.ReportHandler("standing", error); }
        }
    }

    // A provider mod without text of its own (Virginia has none yet) falls back to the Loader's "standing" section.
    private static string Text(string modId, string key)
    {
        if (string.IsNullOrEmpty(key)) return "";
        if (!string.IsNullOrEmpty(modId))
        {
            var text = Strings.For(modId);
            if (text.Has(key)) return text[key];
        }
        var loader = LocalizationStartup.Text;
        return loader.Has("standing." + key) ? loader["standing." + key] : key;
    }

    private static ServerHostReply Command(ServerHostRequest request)
    {
        var argument = request.Arguments.Trim();
        var lines = new List<string>
        {
            Providers.Count + " provider(s)" + (Providers.Count == 0 ? "" : ": " + string.Join(", ", Providers.Select(p => p.Id + " (order "
                + p.Order + (p.Nudge != null ? ", takes nudges" : "") + (Failed.Contains(p.Id) ? ", failed" : "") + ")")))
        };
        PlayerKey player;
        if (argument.Length > 0)
        {
            if (!PlayerKey.TryParse(argument, out player)) return ServerHostReply.Fail("invalid-arguments", "gameplay.standing [steamId]");
        }
        else if (!GameplayAuthority.TryGetLocalKey(out player))
            return ServerHostReply.Ok(null, string.Join("\n", lines.Append("Name a player's Steam ID on a dedicated server.")));
        if (!GameplayAuthority.IsAuthority)
        {
            lines.Add(player + ", as the server sent them:");
            foreach (var entry in Local) lines.Add("  " + Describe(entry));
            if (Local.Count == 0) lines.Add("  none");
            return ServerHostReply.Ok(null, string.Join("\n", lines));
        }
        lines.Add(player + ", read now" + (Players.TryGetValue(player, out var seen) ? ", " + seen.Sent.Count + " last sent" : ", not online") + ":");
        var any = false;
        foreach (var provider in Providers)
        {
            StandingReading? read;
            try { read = provider.Read(player); }
            catch (Exception error) { read = null; lines.Add("  " + provider.Id + ": failed (" + error.GetType().Name + ")"); }
            if (read is not { } value) continue;
            any = true;
            lines.Add("  " + Describe(new StandingEntry(provider.Id, provider.ModId, provider.NameKey, provider.Order, value)));
        }
        if (!any) lines.Add("  none");
        return ServerHostReply.Ok(null, string.Join("\n", lines));
    }

    private static string Describe(in StandingEntry entry) => entry.Id + " " + F(entry.Reading.Value) + " (" + F(entry.Reading.Min) + " to "
        + F(entry.Reading.Max) + "), band " + (string.IsNullOrEmpty(entry.Reading.BandKey) ? "-" : entry.Reading.BandKey)
        + (entry.Reading.Scope == StandingScope.SharedWorld ? ", shared by the world" : "") + " \"" + Name(entry) + "\"";

    private static string F(float value) => value.ToString("0.##", CultureInfo.InvariantCulture);
}
