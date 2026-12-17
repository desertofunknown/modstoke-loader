// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using Modstoke.Loader;

namespace Modstoke.Sons
{
    /// <summary>
    /// Modstoke's network ban list, for a server that opts in. Moderators on modstoke.com issue the bans; a server with
    /// a key from a Modstoke admin refuses listed players at join, and with reports on it can send cases about players
    /// its anti-cheat blocked. Nothing happens without a key. docs/NETWORK_BANS.md has the setup.
    /// </summary>
    public static partial class NetworkBans
    {
        private const string SettingsFileName = "network-bans.json";
        private const string AppealPage = "https://modstoke.com/bans/appeal/#";
        private static readonly Uri Site = new("https://modstoke.com");
        private static readonly Regex SteamIdPattern = new(@"^7656119\d{10}$", RegexOptions.CultureInvariant);
        private static readonly JsonDocumentOptions Lenient = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

        private static Settings _settings = Settings.Off;
        private static IReadOnlySet<ulong> _allowed = new HashSet<ulong>();
        private static readonly HashSet<Guid> Handled = new();
        private static int _checkedVersion;
        private static bool _expiryLogged;
        private static bool _initialized;

        // The owner's override list is read with these but kept apart, since the console changes it while the worker runs.
        private sealed record Settings(string Key, bool Follow, bool Reports, IReadOnlySet<ulong> Allowed, Uri Site,
            IReadOnlyDictionary<string, byte[]> TestKeys)
        {
            internal static readonly Settings Off = new(null, false, false, new HashSet<ulong>(), NetworkBans.Site,
                new Dictionary<string, byte[]>());
            internal bool Following => Key != null && Follow;
            internal bool Reporting => Key != null && Reports;
        }

        internal static string SettingsPath => Path.Combine(LoaderPaths.UserDataDirectory, SettingsFileName);

        /// <summary>Whether this server refuses listed players right now: it follows the list and holds one that has not expired.</summary>
        public static bool Enforcing => Volatile.Read(ref _settings).Following && Current is { } list && !list.Expired;

        /// <summary>The ban in force for a player on the current list, ignoring the owner's override. False while not enforcing.</summary>
        public static bool TryFind(ulong steamId, out NetworkBan ban)
        {
            ban = null;
            return Enforcing && Current.Bans.TryGetValue(steamId, out ban) && ban.InForce;
        }

        /// <summary>Whether the server's owner lets this player in even while the list bans them.</summary>
        public static bool IsAllowed(ulong steamId) => Volatile.Read(ref _allowed).Contains(steamId);

        internal static void Initialize()
        {
            if (_initialized) return;
            _initialized = true;
            ServerSessions.Opened += Check;
            ServerSessions.RegistrationChanged += Check;
            RegisterCommands();
            Apply(ReadSettings(out var problem));
            if (problem != null) RuntimeEntryPoint.LogSource?.LogWarning("Network bans are off: " + problem);
        }

        private static void Apply(Settings settings)
        {
            Volatile.Write(ref _settings, settings);
            Volatile.Write(ref _allowed, settings.Allowed);
            if (settings.Following) LoadCachedList(settings);
            else Volatile.Write(ref _current, null);
            Interlocked.Increment(ref _listVersion);
            Restart(settings);
            if (settings.Key != null)
                RuntimeEntryPoint.LogSource?.LogInfo("Network bans: following the list " + (settings.Follow ? "on" : "off")
                    + ", sending cases " + (settings.Reports ? "on" : "off") + ", " + settings.Allowed.Count
                    + " player(s) let in by the owner" + (settings.Site == Site ? "." : ", test site " + settings.Site + "."));
        }

        // Game thread, through the Sons tick: a changed list, or a changed override, is checked against everyone already here.
        internal static void Tick()
        {
            var version = Volatile.Read(ref _listVersion);
            if (version != _checkedVersion)
            {
                _checkedVersion = version;
                _expiryLogged = false;
                Handled.Clear();
                foreach (var session in ServerSessions.Sessions) Check(session);
            }
            if (!_expiryLogged && Current is { Expired: true } list && Volatile.Read(ref _settings).Following)
            {
                _expiryLogged = true;
                RuntimeEntryPoint.LogSource?.LogWarning("Network bans: the list expired at " + Utc(list.Expires)
                    + " without a fresh one, so nobody is refused for it until the next list arrives.");
            }
        }

        private static void Check(ServerSession session)
        {
            if (!session.IsCurrent || session.GameSteamId is not { } steamId || Handled.Contains(session.SessionId)
                || !TryFind(steamId, out var ban)) return;
            Handled.Add(session.SessionId);
            if (IsAllowed(steamId))
            {
                RuntimeEntryPoint.LogSource?.LogInfo("Network bans: let in " + steamId + ", banned on the list (" + ban.Id + ", "
                    + Wire(ban.Category) + "), because the owner allows them.");
                return;
            }
            var notice = Notice(ban);
            var told = ServerSessions.DisconnectWithNotice(session, notice);
            if (told != DisconnectResult.Requested) ServerSessions.Disconnect(session);
            RuntimeEntryPoint.LogSource?.LogInfo("Network bans: refused " + steamId + " on connection " + session.ConnectionId
                + ", banned on the list (" + ban.Id + ", " + Wire(ban.Category) + ", "
                + (ban.Until is { } until ? "until " + Utc(until) : "permanent") + ")."
                + (told == DisconnectResult.Requested ? " Told the player: " + notice : " The notice could not be sent (" + told + ")."));
            ServerHosting.Emit("bans.refused", new Dictionary<string, object>
            {
                ["steamId"] = steamId.ToString(CultureInfo.InvariantCulture),
                ["ban"] = ban.Id,
                ["category"] = Wire(ban.Category)
            });
        }

        // In this server's language, as every refusal is: the notice travels in the disconnect token. The link comes last
        // and is never cut, so the sentence gives way when a translation runs long.
        private static string Notice(NetworkBan ban)
        {
            var text = LocalizationStartup.Text;
            var ends = ban.Until is { } until ? text.Get("bans.until", ("date", until.UtcDateTime)) : text.Get("bans.permanent");
            var sentence = text.Get("bans.refused", ("category", text.Get("bans.category." + Wire(ban.Category))),
                ("ends", ends));
            var link = " " + AppealPage + ban.Id;
            var room = ServerSessions.MaxDisconnectMessageKeyBytes - link.Length;
            if (Encoding.UTF8.GetByteCount(sentence) > room)
            {
                var length = sentence.Length;
                while (length > 0 && Encoding.UTF8.GetByteCount(sentence.AsSpan(0, length)) + 3 > room)
                    length -= length > 1 && char.IsHighSurrogate(sentence[length - 2]) ? 2 : 1;
                sentence = sentence[..length].TrimEnd() + "...";
            }
            return sentence + link;
        }

        /// <summary>Whether a server's kick text is a network ban refusal: it ends with the appeal link for a ban id.</summary>
        internal static bool IsNotice(string text)
        {
            var at = text.LastIndexOf(" " + AppealPage, StringComparison.Ordinal);
            return at >= 0 && BanIdPattern.IsMatch(text.AsSpan(at + 1 + AppealPage.Length));
        }

        private static Settings ReadSettings(out string problem)
        {
            problem = null;
            var path = SettingsPath;
            if (!File.Exists(path)) return Settings.Off;
            try
            {
                using var document = JsonDocument.Parse(File.ReadAllBytes(path), Lenient);
                var root = document.RootElement;
                var key = root.TryGetProperty("key", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString().Trim() : "";
                if (key.Length == 0) return Settings.Off;
                if (key.Length > 256 || key.Any(c => c is <= ' ' or > '~'))
                {
                    problem = SettingsFileName + " has a key that isn't one a Modstoke admin hands out.";
                    return Settings.Off;
                }

                var allowed = new HashSet<ulong>();
                if (root.TryGetProperty("allowed", out value) && value.ValueKind == JsonValueKind.Array)
                    foreach (var entry in value.EnumerateArray())
                        if (TrySteamId(entry.ValueKind == JsonValueKind.String ? entry.GetString() : entry.GetRawText(), out var steamId))
                            allowed.Add(steamId);

                // Another site is only for testing against a stub on this machine, and only there are its own signing keys taken.
                var site = Site;
                var testKeys = new Dictionary<string, byte[]>(StringComparer.Ordinal);
                if (root.TryGetProperty("site", out value) && value.ValueKind == JsonValueKind.String
                    && Uri.TryCreate(value.GetString(), UriKind.Absolute, out var other) && other != Site)
                {
                    if (!other.IsLoopback || other.Scheme is not ("http" or "https"))
                    {
                        problem = SettingsFileName + " names a site other than modstoke.com; only one on this machine can stand in for it.";
                        return Settings.Off;
                    }
                    site = other;
                    if (root.TryGetProperty("testKeys", out value) && value.ValueKind == JsonValueKind.Object)
                        foreach (var entry in value.EnumerateObject())
                            if (entry.Value.ValueKind == JsonValueKind.String && TryKey(entry.Value.GetString(), out var bytes))
                                testKeys[entry.Name] = bytes;
                }

                return new Settings(key, Flag(root, "follow", true), Flag(root, "reports", false), allowed, site, testKeys);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
            {
                problem = SettingsFileName + " could not be read: " + error.Message;
                return Settings.Off;
            }
        }

        private static bool Flag(JsonElement root, string name, bool fallback)
            => root.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? value.GetBoolean() : fallback;

        private static bool TrySteamId(string text, out ulong steamId)
        {
            steamId = 0;
            text = text?.Trim();
            return text != null && SteamIdPattern.IsMatch(text) && ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out steamId);
        }

        private static bool TryKey(string base64, out byte[] key)
        {
            key = null;
            try { key = Convert.FromBase64String(base64 ?? ""); }
            catch (FormatException) { return false; }
            return key.Length == 32;
        }

        // The owner's override list is rewritten in place; the rest of the file stays as it was, apart from comments.
        private static bool WriteAllowed(ulong steamId, bool allow, out string problem)
        {
            problem = null;
            try
            {
                var path = SettingsPath;
                var root = File.Exists(path)
                    ? JsonNode.Parse(File.ReadAllText(path), documentOptions: Lenient) as JsonObject : new JsonObject();
                if (root == null)
                {
                    problem = SettingsFileName + " doesn't hold a JSON object.";
                    return false;
                }
                var allowed = new SortedSet<ulong>(Volatile.Read(ref _allowed));
                if (root["allowed"] is JsonArray listed)
                    foreach (var entry in listed)
                        if (TrySteamId(entry?.ToString(), out var id)) allowed.Add(id);
                if (allow) allowed.Add(steamId);
                else allowed.Remove(steamId);
                root["allowed"] = new JsonArray(allowed.Select(id => (JsonNode)id.ToString(CultureInfo.InvariantCulture)).ToArray());

                var written = path + ".new";
                File.WriteAllText(written, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
                File.Move(written, path, true);
                Volatile.Write(ref _allowed, new HashSet<ulong>(allowed));
                Interlocked.Increment(ref _listVersion);
                return true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
            {
                problem = SettingsFileName + " could not be written: " + error.Message;
                return false;
            }
        }

        private static void RegisterCommands()
        {
            ServerHosting.RegisterCommand("bans.status", "bans.status: whether this server follows Modstoke's network ban list and "
                + "sends cases, the list it holds and how the last fetch went.", _ => ServerHostReply.Ok(null, string.Join("\n", StatusLines())));
            ServerHosting.RegisterCommand("bans.check", "bans.check <steamId>: whether the network ban list bans a player, and "
                + "whether the owner lets them in anyway.", CheckCommand);
            ServerHosting.RegisterCommand("bans.allow", "bans.allow <steamId>: let a player in even while the network ban list "
                + "bans them (server console).", request => OverrideCommand(request, true));
            ServerHosting.RegisterCommand("bans.disallow", "bans.disallow <steamId>: stop letting a listed player in (server console).",
                request => OverrideCommand(request, false));
            ServerHosting.RegisterCommand("bans.reload", "bans.reload: read " + SettingsFileName + " again (server console).", request =>
            {
                if (!FromConsole(request)) return OwnerOnly();
                Apply(ReadSettings(out var problem));
                return problem == null ? ServerHostReply.Ok(null, string.Join("\n", StatusLines()))
                    : ServerHostReply.Fail("failed", "Network bans are off: " + problem);
            });
            ServerHosting.RegisterCommand("bans.refresh", "bans.refresh: fetch the network ban list now (server console).", request =>
            {
                if (!FromConsole(request)) return OwnerOnly();
                if (!Volatile.Read(ref _settings).Following) return ServerHostReply.Fail("unavailable", "This server doesn't follow the list.");
                Interlocked.Exchange(ref _fetchNow, 1);
                Wake.Release();
                return ServerHostReply.Ok(null, "Fetching the list now; bans.status shows how it went.");
            });
        }

        // The server host's console and the desktop console carry the owner's rights; a player's in-game console does not.
        private static bool FromConsole(ServerHostRequest request) => request.Origin is "stdin" or "tcp" or "pipe";

        private static ServerHostReply OwnerOnly() => ServerHostReply.Fail("refused", "Only the server's own console can change network bans.");

        private static ServerHostReply CheckCommand(ServerHostRequest request)
        {
            if (!TrySteamId(request.Arguments, out var steamId)) return ServerHostReply.Fail("invalid-arguments", "bans.check <steamId>");
            var listed = Current is { } list && list.Bans.TryGetValue(steamId, out var ban) && ban.InForce ? ban : null;
            return ServerHostReply.Ok(null, steamId + (listed == null ? " is not on the list" : " is banned on the list: " + listed.Id + ", "
                + Wire(listed.Category) + ", " + (listed.Until is { } until ? "until " + Utc(until) : "permanent"))
                + (IsAllowed(steamId) ? "; the owner lets them in" : "") + (Enforcing ? "." : ". This server isn't enforcing the list now."));
        }

        private static ServerHostReply OverrideCommand(ServerHostRequest request, bool allow)
        {
            if (!FromConsole(request)) return OwnerOnly();
            if (!TrySteamId(request.Arguments, out var steamId))
                return ServerHostReply.Fail("invalid-arguments", (allow ? "bans.allow" : "bans.disallow") + " <steamId>");
            if (!WriteAllowed(steamId, allow, out var problem)) return ServerHostReply.Fail("failed", problem);
            RuntimeEntryPoint.LogSource?.LogInfo("Network bans: the owner " + (allow ? "lets in " : "no longer lets in ") + steamId + ".");
            return ServerHostReply.Ok(null, allow ? steamId + " can join even while the list bans them."
                : steamId + " is refused again if the list bans them.");
        }

        private static IEnumerable<string> StatusLines()
        {
            var settings = Volatile.Read(ref _settings);
            if (settings.Key == null)
            {
                yield return "No key in " + SettingsPath + ", so this server neither follows Modstoke's network ban list nor sends cases.";
                yield break;
            }
            yield return "Key set. Following the list " + (settings.Follow ? "on" : "off") + ", sending cases " + (settings.Reports ? "on" : "off")
                + (settings.Site == Site ? "." : ", test site " + settings.Site + ".");
            var list = Current;
            yield return list == null ? "No list held." : "List of " + list.Bans.Count + " ban(s) signed " + Utc(list.Issued) + " with key "
                + list.KeyId + ", good until " + Utc(list.Expires) + (Enforcing ? "; enforcing." : list.Expired ? "; expired, not enforcing." : ".");
            if (settings.Follow) yield return "Last fetch: " + Volatile.Read(ref _lastFetch) + ".";
            yield return "The owner lets in " + Volatile.Read(ref _allowed).Count + " player(s) the list bans.";
            if (!settings.Reports) yield break;
            int players, waiting, open;
            lock (CaseLock) (players, waiting, open) = (Blocks.Count, Outbox.Count, _openCases.Count);
            yield return "Cases: blocked actions recorded for " + players + " player(s), " + waiting + " case(s) waiting to send, "
                + open + " open on the site.";
        }
    }

    /// <summary>A ban on Modstoke's network ban list.</summary>
    public sealed class NetworkBan
    {
        internal NetworkBan(string id, ulong steamId, BanCategory category, DateTimeOffset? until)
        {
            Id = id;
            SteamId = steamId;
            Category = category;
            Until = until;
        }

        /// <summary>The public ban id, as in the appeal link. It says nothing about the player.</summary>
        public string Id { get; }
        public ulong SteamId { get; }
        public BanCategory Category { get; }
        /// <summary>When the ban ends, or null for a permanent one.</summary>
        public DateTimeOffset? Until { get; }

        internal bool InForce => Until is not { } until || until > DateTimeOffset.UtcNow;
    }

    /// <summary>What a network ban or case is about, as modstoke.com names it.</summary>
    public enum BanCategory { Movement, Damage, Items, Building, Evasion, Other }
}
