// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Modstoke.Loader;

namespace Modstoke.Sons
{
    public static partial class NetworkBans
    {
        private const string CacheFileName = "network-bans.list.json";
        // The site signs a fresh list every five minutes, each good for a day.
        private static readonly TimeSpan Refresh = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan AfterRefusal = TimeSpan.FromHours(1);
        private static readonly TimeSpan LongestBackoff = TimeSpan.FromHours(1);
        private static readonly Regex BanIdPattern = new(@"^b_[A-Za-z0-9_-]{22}$", RegexOptions.CultureInvariant);
        private static readonly long LatestMilliseconds = DateTimeOffset.MaxValue.ToUnixTimeMilliseconds();

        // The site's signing keys by id, from /api/bans/v1/keys. A new key comes with a new id and goes in beside the old
        // ones, which stay until every list they signed has expired.
        private static readonly IReadOnlyDictionary<string, string> SigningKeys = new Dictionary<string, string>
        {
            ["2026-12-17"] = "bzuaBdAccLqlKvFrDhDq9a1wwCLZ8omiaKSVSFhkhk0="
        };

        private static HttpClient _http;
        private static readonly SemaphoreSlim Wake = new(0);
        private static BanList _current;
        private static int _listVersion;
        private static CancellationTokenSource _worker;
        private static int _fetchNow;
        private static string _lastFetch = "not fetched yet";
        private static string _lastProblem;

        private sealed record BanList(string KeyId, DateTimeOffset Issued, DateTimeOffset Expires, IReadOnlyDictionary<ulong, NetworkBan> Bans)
        {
            internal bool Expired => DateTimeOffset.UtcNow >= Expires;
        }

        private static BanList Current => Volatile.Read(ref _current);

        private static string CachePath => Path.Combine(LoaderPaths.UserDataDirectory, CacheFileName);

        // Made on first use: most games never follow the list.
        private static HttpClient Http => LazyInitializer.EnsureInitialized(ref _http, () =>
        {
            var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30), MaxResponseContentBufferSize = 16 << 20 };
            client.DefaultRequestHeaders.UserAgent.TryParseAdd("ModstokeLoader/" + RuntimeEntryPoint.Version);
            return client;
        });

        private static void Restart(Settings settings)
        {
            Interlocked.Exchange(ref _worker, null)?.Cancel();
            if (!settings.Following && !settings.Reporting) return;
            var stop = new CancellationTokenSource();
            _worker = stop;
            Task.Run(() => Work(settings, stop.Token));
        }

        // One worker per settings: the list on its own clock, cases as they come in.
        private static async Task Work(Settings settings, CancellationToken stop)
        {
            var nextFetch = DateTimeOffset.MinValue;
            var backoff = TimeSpan.FromMinutes(1);
            LoadOpenCases();
            while (true)
            {
                var until = DateTimeOffset.MaxValue;
                try
                {
                    if (settings.Following && (Interlocked.Exchange(ref _fetchNow, 0) == 1 | DateTimeOffset.UtcNow >= nextFetch))
                    {
                        var wait = await Fetch(settings, stop);
                        if (wait == null)
                        {
                            wait = backoff;
                            backoff = TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, LongestBackoff.Ticks));
                        }
                        else backoff = TimeSpan.FromMinutes(1);
                        // A little spread, so servers restarted together don't keep asking in step.
                        nextFetch = DateTimeOffset.UtcNow + wait.Value * (0.9 + Random.Shared.NextDouble() * 0.2);
                    }
                    if (settings.Reporting)
                    {
                        var nextCase = await SendCases(settings, stop);
                        if (nextCase < until) until = nextCase;
                    }
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception error)
                {
                    // Also holds off the next fetch, so a reply that breaks halfway can't turn into a tight loop.
                    NetworkFailures.Report("Network bans", error);
                    until = DateTimeOffset.UtcNow + backoff;
                    if (nextFetch < until) nextFetch = until;
                    backoff = TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, LongestBackoff.Ticks));
                }
                if (settings.Following && nextFetch < until) until = nextFetch;
                var sleep = until - DateTimeOffset.UtcNow;
                try
                {
                    await Wake.WaitAsync(sleep < TimeSpan.Zero ? TimeSpan.Zero : sleep > AfterRefusal ? AfterRefusal : sleep, stop);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }

        // The wait before the next fetch, or null to back off.
        private static async Task<TimeSpan?> Fetch(Settings settings, CancellationToken stop)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(settings.Site, "/api/bans/v1/list"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.Key);
            HttpResponseMessage response;
            try
            {
                response = await Http.SendAsync(request, stop);
            }
            catch (Exception error) when (error is HttpRequestException or TaskCanceledException && !stop.IsCancellationRequested)
            {
                Problem("the site could not be reached (" + error.Message + ")");
                return null;
            }

            using (response)
            {
                switch (response.StatusCode)
                {
                    case HttpStatusCode.Unauthorized:
                        Problem("the site doesn't know this server's key (401). Ask a Modstoke admin for the right one");
                        return AfterRefusal;
                    case HttpStatusCode.Forbidden:
                        Problem("the site has following the list turned off for this server (403)");
                        return AfterRefusal;
                    case not HttpStatusCode.OK:
                        Problem("the site answered " + (int)response.StatusCode);
                        return null;
                }
                var reply = await response.Content.ReadAsByteArrayAsync(stop);
                if (!TryRead(reply, settings, out var list, out var problem))
                {
                    Problem("the list was refused: " + problem);
                    return null;
                }
                Accept(list, reply, settings);
                Volatile.Write(ref _lastFetch, "fetched " + Utc(DateTimeOffset.UtcNow));
                return Refresh;
            }
        }

        private static void Problem(string problem)
        {
            Volatile.Write(ref _lastFetch, "failed " + Utc(DateTimeOffset.UtcNow) + ": " + problem);
            // Logged when it changes, not every retry.
            if (Interlocked.Exchange(ref _lastProblem, problem) != problem)
                RuntimeEntryPoint.LogSource?.LogWarning("Network bans: " + problem + "."
                    + (Current is { Expired: false } list ? " The list from " + Utc(list.Issued) + " stays in force until " + Utc(list.Expires) + "." : ""));
        }

        private static void Accept(BanList list, byte[] reply, Settings settings)
        {
            // A list fetched under settings since replaced is dropped, and never one older than the list in force,
            // which would undo bans issued since.
            var previous = Current;
            if (!ReferenceEquals(Volatile.Read(ref _settings), settings) || previous != null && list.Issued < previous.Issued) return;
            Volatile.Write(ref _current, list);
            var recovered = Interlocked.Exchange(ref _lastProblem, null) != null;
            try
            {
                var written = CachePath + ".new";
                File.WriteAllBytes(written, reply);
                File.Move(written, CachePath, true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                NetworkFailures.Report("Network ban list cache", error.Message);
            }
            if (!recovered && previous != null && !previous.Expired && previous.Bans.Count == list.Bans.Count
                && previous.Bans.Values.All(ban => list.Bans.TryGetValue(ban.SteamId, out var same) && same.Id == ban.Id && same.Until == ban.Until))
                return;
            Interlocked.Increment(ref _listVersion);
            RuntimeEntryPoint.LogSource?.LogInfo("Network bans: list of " + list.Bans.Count + " ban(s) signed " + Utc(list.Issued)
                + " with key " + list.KeyId + ", good until " + Utc(list.Expires) + ".");
        }

        // The cache is the site's signed reply as it came, so it is checked like a fresh one and never trusted for being local.
        private static void LoadCachedList(Settings settings)
        {
            var path = CachePath;
            if (!File.Exists(path)) return;
            try
            {
                if (TryRead(File.ReadAllBytes(path), settings, out var list, out var problem))
                {
                    if (Current == null || list.Issued > Current.Issued) Volatile.Write(ref _current, list);
                    RuntimeEntryPoint.LogSource?.LogInfo("Network bans: kept list of " + list.Bans.Count + " ban(s) from "
                        + Utc(list.Issued) + ", good until " + Utc(list.Expires) + ".");
                    return;
                }
                // An expired or broken list is no use to anyone, and it holds players' ids.
                File.Delete(path);
                RuntimeEntryPoint.LogSource?.LogInfo("Network bans: dropped the kept list: " + problem + ".");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                NetworkFailures.Report("Network ban list cache", error.Message);
            }
        }

        // Checks the signature over the exact signed bytes before reading any of them.
        private static bool TryRead(byte[] reply, Settings settings, out BanList list, out string problem)
        {
            list = null;
            try
            {
                using var outer = JsonDocument.Parse(reply);
                var root = outer.RootElement;
                var keyId = root.GetProperty("key").GetString() ?? "";
                if (!TrySigningKey(keyId, settings, out var key))
                {
                    problem = "it is signed with a key this Loader doesn't know (" + Clip(keyId) + "). A newer Loader may know it";
                    return false;
                }
                var body = Convert.FromBase64String(root.GetProperty("signed").GetString() ?? "");
                if (!Ed25519.Verify(key, body, Convert.FromBase64String(root.GetProperty("sig").GetString() ?? "")))
                {
                    problem = "its signature doesn't match";
                    return false;
                }

                using var signed = JsonDocument.Parse(body);
                var content = signed.RootElement;
                if (content.GetProperty("v").GetInt32() != 1)
                {
                    problem = "it is a list version this Loader can't read. A newer Loader may";
                    return false;
                }
                var issued = DateTimeOffset.FromUnixTimeMilliseconds(content.GetProperty("issued").GetInt64());
                var expires = DateTimeOffset.FromUnixTimeMilliseconds(content.GetProperty("expires").GetInt64());
                if (DateTimeOffset.UtcNow >= expires)
                {
                    problem = "it expired at " + Utc(expires);
                    return false;
                }

                var bans = new Dictionary<ulong, NetworkBan>();
                var skipped = 0;
                foreach (var entry in content.GetProperty("bans").EnumerateArray())
                {
                    if (!TryBan(entry, out var ban)) skipped++;
                    // One player with two bans is held to the longer.
                    else if (!bans.TryGetValue(ban.SteamId, out var other) || other.Until != null && (ban.Until == null || ban.Until > other.Until))
                        bans[ban.SteamId] = ban;
                }
                if (skipped > 0)
                    RuntimeEntryPoint.LogSource?.LogWarning("Network bans: skipped " + skipped + " entr" + (skipped == 1 ? "y" : "ies")
                        + " of the signed list that this Loader can't read.");
                list = new BanList(keyId, issued, expires, bans);
                problem = null;
                return true;
            }
            catch (Exception error) when (error is JsonException or FormatException or KeyNotFoundException or InvalidOperationException
                or ArgumentOutOfRangeException)
            {
                problem = "it isn't a list the site would send (" + error.GetType().Name + ")";
                return false;
            }
        }

        private static bool TryBan(JsonElement entry, out NetworkBan ban)
        {
            ban = null;
            if (entry.ValueKind != JsonValueKind.Object
                || !entry.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String || !BanIdPattern.IsMatch(id.GetString())
                || !entry.TryGetProperty("steam", out var steam) || steam.ValueKind != JsonValueKind.String || !TrySteamId(steam.GetString(), out var steamId))
                return false;
            DateTimeOffset? until = null;
            if (entry.TryGetProperty("until", out var end) && end.ValueKind != JsonValueKind.Null)
            {
                if (!end.TryGetInt64(out var milliseconds) || milliseconds < 0 || milliseconds > LatestMilliseconds) return false;
                until = DateTimeOffset.FromUnixTimeMilliseconds(milliseconds);
            }
            // A category added on the site later still bans; the player reads it as "other".
            var category = entry.TryGetProperty("category", out var named) && named.ValueKind == JsonValueKind.String
                && Enum.TryParse<BanCategory>(named.GetString(), true, out var known) && Enum.IsDefined(known) ? known : BanCategory.Other;
            ban = new NetworkBan(id.GetString(), steamId, category, until);
            return true;
        }

        private static bool TrySigningKey(string id, Settings settings, out byte[] key)
        {
            if (settings.TestKeys.TryGetValue(id, out key)) return true;
            return SigningKeys.TryGetValue(id, out var published) && TryKey(published, out key);
        }

        private static string Clip(string text) => text.Length <= 32 ? text : text[..32] + "...";

        private static string Utc(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);
    }
}
