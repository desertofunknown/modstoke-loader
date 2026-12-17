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
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Modstoke.Loader;

namespace Modstoke.Sons
{
    public static partial class NetworkBans
    {
        private const string CasesFileName = "network-bans.cases.json";
        // The site's limits for one case.
        private const int EventsPerCase = 200, NoteChars = 2000, RuleChars = 48, DetailChars = 200, MostRepeats = 1_000_000;
        private const int PlayersTracked = 256;
        private static readonly TimeSpan EvidenceKept = TimeSpan.FromHours(24);
        private static readonly TimeSpan OutcomeChecks = TimeSpan.FromHours(1);
        private static readonly Regex SteamIdInText = new(@"7656119\d{10}", RegexOptions.CultureInvariant);
        private static readonly object CaseLock = new();
        private static readonly Dictionary<ulong, List<CaseEvent>> Blocks = new();
        private static readonly List<CaseSend> Outbox = new();
        private static List<OpenCase> _openCases = new();

        private sealed class CaseEvent
        {
            internal long At, Last;
            internal string Rule, Detail;
            internal int Count;
        }

        private sealed class CaseSend
        {
            internal ulong SteamId;
            internal BanCategory Category;
            internal string Note;
            internal CaseEvent[] Events;
            internal DateTimeOffset Queued, Due;
            internal TimeSpan Backoff = TimeSpan.FromMinutes(1);
        }

        private sealed record OpenCase(long Number, ulong SteamId, DateTimeOffset Opened)
        {
            internal DateTimeOffset NextCheck { get; set; }
        }

        /// <summary>
        /// Records an action this server's anti-cheat blocked, as evidence for the player's next <see cref="Report"/>.
        /// Only for actions that were actually refused: a passive or uncertain observation is never evidence.
        /// </summary>
        /// <remarks>Ignored unless the server sends cases. Steam ids in the detail are replaced, so other players stay out of it.</remarks>
        public static void Blocked(ulong steamId, string rule, string detail = null)
        {
            if (!Volatile.Read(ref _settings).Reporting || !IsSteamId(steamId)) return;
            rule = Clean(rule, RuleChars);
            if (rule.Length == 0) return;
            detail = Clean(SteamIdInText.Replace(detail ?? "", "[player]"), DetailChars);
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            lock (CaseLock)
            {
                if (!Blocks.TryGetValue(steamId, out var events))
                {
                    if (Blocks.Count >= PlayersTracked)
                        foreach (var stale in Blocks.Where(pair => now - pair.Value[^1].Last > EvidenceKept.TotalMilliseconds).Select(pair => pair.Key).ToList())
                            Blocks.Remove(stale);
                    if (Blocks.Count >= PlayersTracked) return;
                    Blocks[steamId] = events = new List<CaseEvent>();
                }
                // The same refusal again within a minute is one event with a count.
                if (events.Count > 0 && events[^1] is var last && last.Rule == rule && last.Detail == detail && now - last.Last < 60_000
                    && last.Count < MostRepeats)
                {
                    last.Count++;
                    last.Last = now;
                    return;
                }
                if (events.Count >= EventsPerCase) events.RemoveAt(0);
                events.Add(new CaseEvent { At = now, Last = now, Rule = rule, Detail = detail, Count = 1 });
            }
        }

        /// <summary>
        /// Sends Modstoke's moderators a case about a player, with the blocked actions recorded for them since the last
        /// report. Call it when the anti-cheat escalates (a jail after repeated blocks), not for each block. A case is a
        /// report for a person to review, never a ban.
        /// </summary>
        /// <remarks>Sending happens in the background; the server log says how it went. More from the same server
        /// about a player whose case is still open joins that case.</remarks>
        public static CaseReport Report(ulong steamId, BanCategory category, string note = null)
        {
            if (!Volatile.Read(ref _settings).Reporting) return CaseReport.ReportsOff;
            if (!IsSteamId(steamId) || !Enum.IsDefined(category)) return CaseReport.Invalid;
            var since = (DateTimeOffset.UtcNow - EvidenceKept).ToUnixTimeMilliseconds();
            lock (CaseLock)
            {
                if (!Blocks.Remove(steamId, out var recorded)) return CaseReport.NothingBlocked;
                var events = recorded.Where(e => e.Last >= since).ToArray();
                if (events.Length == 0) return CaseReport.NothingBlocked;
                var now = DateTimeOffset.UtcNow;
                Outbox.Add(new CaseSend { SteamId = steamId, Category = category, Note = Clean(note, NoteChars), Events = events, Queued = now, Due = now });
            }
            Wake.Release();
            return CaseReport.Queued;
        }

        // Worker thread. Returns when it next has something to do.
        private static async Task<DateTimeOffset> SendCases(Settings settings, CancellationToken stop)
        {
            var now = DateTimeOffset.UtcNow;
            CaseSend[] due;
            OpenCase[] checks;
            lock (CaseLock)
            {
                due = Outbox.Where(send => send.Due <= now).ToArray();
                checks = _openCases.Where(open => open.NextCheck <= now).ToArray();
            }
            foreach (var send in due)
            {
                var retry = await Send(settings, send, stop);
                lock (CaseLock)
                {
                    if (retry == null) Outbox.Remove(send);
                    else if (DateTimeOffset.UtcNow + retry.Value - send.Queued > EvidenceKept)
                    {
                        Outbox.Remove(send);
                        RuntimeEntryPoint.LogSource?.LogWarning("Network bans: gave up on the case about " + send.SteamId
                            + " after a day of trying; its evidence is dropped.");
                    }
                    else send.Due = DateTimeOffset.UtcNow + retry.Value;
                }
            }
            foreach (var open in checks) await CheckOutcome(settings, open, stop);

            lock (CaseLock)
                return Outbox.Select(send => send.Due).Concat(_openCases.Select(open => open.NextCheck)).DefaultIfEmpty(DateTimeOffset.MaxValue).Min();
        }

        // Null when the case is done with, sent or refused for good; otherwise the wait before trying again.
        private static async Task<TimeSpan?> Send(Settings settings, CaseSend send, CancellationToken stop)
        {
            var body = new JsonObject
            {
                ["steam"] = send.SteamId.ToString(CultureInfo.InvariantCulture),
                ["category"] = Wire(send.Category),
                ["note"] = send.Note,
                ["events"] = new JsonArray(send.Events.Select(e => (JsonNode)new JsonObject
                {
                    ["at"] = e.At,
                    ["rule"] = e.Rule,
                    ["count"] = e.Count,
                    ["detail"] = e.Detail
                }).ToArray())
            };
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(settings.Site, "/api/bans/v1/cases"))
            {
                Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.Key);
            var about = "the case about " + send.SteamId + " (" + Wire(send.Category) + ", " + send.Events.Length + " event(s))";
            HttpResponseMessage response;
            try
            {
                response = await Http.SendAsync(request, stop);
            }
            catch (Exception error) when (error is HttpRequestException or TaskCanceledException && !stop.IsCancellationRequested)
            {
                NetworkFailures.Report("Network ban cases", "the site could not be reached (" + error.Message + ")");
                return Backoff(send);
            }

            using (response)
            {
                var reply = await response.Content.ReadAsStringAsync(stop);
                switch ((int)response.StatusCode)
                {
                    case 200 or 201:
                        if (!TryNumber(reply, "case", out var number))
                        {
                            RuntimeEntryPoint.LogSource?.LogWarning("Network bans: the site took " + about + " but its answer had no case number.");
                            return null;
                        }
                        RuntimeEntryPoint.LogSource?.LogInfo("Network bans: sent " + about + (response.StatusCode == HttpStatusCode.Created
                            ? "; it opened case " + number + "." : "; it joined open case " + number + "."));
                        Track(number, send.SteamId);
                        return null;
                    case 429:
                        RuntimeEntryPoint.LogSource?.LogWarning("Network bans: this server has sent all the cases the site takes from it "
                            + "today; " + about + " waits an hour.");
                        return TimeSpan.FromHours(1);
                    case 400 or 401 or 403 or 404 or 413:
                        RuntimeEntryPoint.LogSource?.LogWarning("Network bans: the site refused " + about + " (" + (int)response.StatusCode
                            + Refusal(reply) + ").");
                        return null;
                    default:
                        NetworkFailures.Report("Network ban cases", "the site answered " + (int)response.StatusCode);
                        return Backoff(send);
                }
            }
        }

        private static TimeSpan Backoff(CaseSend send)
        {
            var wait = send.Backoff;
            send.Backoff = TimeSpan.FromTicks(Math.Min(wait.Ticks * 2, LongestBackoff.Ticks));
            return wait;
        }

        private static async Task CheckOutcome(Settings settings, OpenCase open, CancellationToken stop)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get,
                new Uri(settings.Site, "/api/bans/v1/cases/" + open.Number.ToString(CultureInfo.InvariantCulture)));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.Key);
            open.NextCheck = DateTimeOffset.UtcNow + OutcomeChecks;
            try
            {
                using var response = await Http.SendAsync(request, stop);
                var reply = await response.Content.ReadAsStringAsync(stop);
                if (response.StatusCode == HttpStatusCode.NotFound)
                    Close(open, "is no longer on the site");
                else if (response.StatusCode == HttpStatusCode.OK)
                {
                    using var document = JsonDocument.Parse(reply);
                    var root = document.RootElement;
                    if (root.GetProperty("state").GetString() == "closed")
                        Close(open, root.GetProperty("banned").GetBoolean() ? "was closed with a network ban" : "was closed without a ban");
                }
            }
            catch (Exception error) when (error is HttpRequestException or JsonException or KeyNotFoundException or InvalidOperationException
                || error is TaskCanceledException && !stop.IsCancellationRequested)
            {
                NetworkFailures.Report("Network ban cases", "case " + open.Number + " could not be checked (" + error.Message + ")");
            }
        }

        private static void Track(long number, ulong steamId)
        {
            lock (CaseLock)
            {
                if (_openCases.Any(open => open.Number == number)) return;
                var now = DateTimeOffset.UtcNow;
                _openCases.Add(new OpenCase(number, steamId, now) { NextCheck = now + OutcomeChecks });
                SaveOpenCases();
            }
        }

        private static void Close(OpenCase open, string outcome)
        {
            lock (CaseLock)
            {
                _openCases.Remove(open);
                SaveOpenCases();
            }
            RuntimeEntryPoint.LogSource?.LogInfo("Network bans: case " + open.Number + " about " + open.SteamId + " " + outcome + ".");
        }

        // Only the case numbers this server opened, so their outcomes still show after a restart. Unsent cases are not kept.
        private static void LoadOpenCases()
        {
            var path = Path.Combine(LoaderPaths.UserDataDirectory, CasesFileName);
            var loaded = new List<OpenCase>();
            try
            {
                if (File.Exists(path))
                {
                    using var document = JsonDocument.Parse(File.ReadAllBytes(path));
                    foreach (var entry in document.RootElement.EnumerateArray())
                        if (TrySteamId(entry.GetProperty("steam").GetString(), out var steamId))
                            loaded.Add(new OpenCase(entry.GetProperty("case").GetInt64(), steamId,
                                DateTimeOffset.FromUnixTimeMilliseconds(entry.GetProperty("opened").GetInt64())) { NextCheck = DateTimeOffset.UtcNow });
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException
                or InvalidOperationException or ArgumentOutOfRangeException)
            {
                NetworkFailures.Report("Network ban cases", CasesFileName + " could not be read: " + error.Message);
            }
            lock (CaseLock) _openCases = loaded;
        }

        private static void SaveOpenCases()
        {
            var path = Path.Combine(LoaderPaths.UserDataDirectory, CasesFileName);
            try
            {
                var cases = new JsonArray(_openCases.Select(open => (JsonNode)new JsonObject
                {
                    ["case"] = open.Number,
                    ["steam"] = open.SteamId.ToString(CultureInfo.InvariantCulture),
                    ["opened"] = open.Opened.ToUnixTimeMilliseconds()
                }).ToArray());
                File.WriteAllText(path + ".new", cases.ToJsonString(), new UTF8Encoding(false));
                File.Move(path + ".new", path, true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                NetworkFailures.Report("Network ban cases", CasesFileName + " could not be written: " + error.Message);
            }
        }

        private static bool TryNumber(string json, string name, out long number)
        {
            number = 0;
            try
            {
                using var document = JsonDocument.Parse(json);
                return document.RootElement.TryGetProperty(name, out var value) && value.TryGetInt64(out number);
            }
            catch (JsonException)
            {
                return false;
            }
        }

        // The site says why in {"error": "..."}; it names fields, never the key.
        private static string Refusal(string json)
        {
            try
            {
                using var document = JsonDocument.Parse(json);
                return document.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String
                    ? ": " + Clean(error.GetString(), 200) : "";
            }
            catch (JsonException)
            {
                return "";
            }
        }

        private static string Clean(string text, int limit)
        {
            if (string.IsNullOrWhiteSpace(text)) return "";
            var kept = new StringBuilder(Math.Min(text.Length, limit));
            foreach (var character in text.Trim())
            {
                if (kept.Length >= limit) break;
                kept.Append(char.IsControl(character) ? ' ' : character);
            }
            // Cutting can leave half a surrogate pair, which JSON can't carry.
            if (kept.Length > 0 && char.IsHighSurrogate(kept[^1])) kept.Length--;
            return kept.ToString();
        }

        private static bool IsSteamId(ulong steamId) => steamId is >= 76561190000000000UL and <= 76561199999999999UL;

        private static string Wire(BanCategory category) => category.ToString().ToLowerInvariant();
    }

    /// <summary>What <see cref="NetworkBans.Report"/> did with a case.</summary>
    public enum CaseReport
    {
        /// <summary>It goes to the site in the background.</summary>
        Queued,
        /// <summary>This server doesn't send cases: no key, or reports are off.</summary>
        ReportsOff,
        /// <summary>Nothing was blocked for the player in the last day, so there is no evidence to send.</summary>
        NothingBlocked,
        /// <summary>The Steam id or category isn't one the site takes.</summary>
        Invalid
    }
}
