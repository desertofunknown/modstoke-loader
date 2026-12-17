// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using Modstoke.Loader;
using Steamworks;

namespace Modstoke.Sons
{
    /// <summary>
    /// The Modstoke details a dedicated server publishes as Steam server rules, so the server browser can show
    /// them before a join: the Loader version, the mod content fingerprint, the join negotiation label, whether
    /// vanilla players are let in, the world's ruleset, and the listed mods with their versions.
    /// </summary>
    internal sealed class ServerDetails
    {
        internal const string FormatKey = "ms_format";
        private const string LoaderKey = "ms_loader", ContentKey = "ms_content", VanillaKey = "ms_vanilla";
        private const string NegotiationKey = "ms_negotiation", RulesKey = "ms_rules";
        private const string ModCountKey = "ms_mods", ModChunkKey = "ms_mod", ChunkCountKey = "ms_modchunks";
        private const string Format = "1";
        // Rule values are kept short so they survive every Steam rules reply.
        private const int MaxValueChars = 120;
        private const int MaxChunks = 16;

        // How a Modstoke server's name reads in the game's server list: "[MODDED] name", or "name [MODDED] note" for one
        // that turns away players without Modstoke. Every Loader finds a Modstoke server by the [MODDED] in its name.
        internal const string Marked = "<color=red>[MODDED]</color> ";
        internal const string NoteMark = " <#F00>[MODDED] ";

        internal sealed record Mod(string Id, string Version, string Client);

        internal string Loader { get; private init; } = "";
        internal string Content { get; private init; } = "";
        /// <summary>
        /// The server's <see cref="ContentAgreement.NegotiationLabel"/>, or null when its rules carry none: an older
        /// Loader, or an empty label, since Steam drops a rule set to "".
        /// </summary>
        internal string Negotiation { get; private init; }
        internal bool AllowsVanilla { get; private init; }
        /// <summary>The world rules' preset (Vanilla, Story, Standard, Hard, Hardcore or Custom), or "" from an older Loader.</summary>
        internal string Rules { get; private init; } = "";
        internal IReadOnlyList<Mod> Mods { get; private init; } = Array.Empty<Mod>();
        /// <summary>How many mods the server has; more than <see cref="Mods"/> when the list did not fit.</summary>
        internal int ModCount { get; private init; }

        internal static ServerDetails Local()
        {
            var mods = LocalMods();
            return new ServerDetails
            {
                Loader = ShortVersion(RuntimeEntryPoint.Version),
                Content = ContentAgreement.Fingerprint,
                Negotiation = ContentAgreement.NegotiationLabel,
                AllowsVanilla = ContentAgreement.AllowsVanilla,
                Rules = Preset(),
                Mods = mods,
                ModCount = mods.Count
            };
        }

        private static IReadOnlyList<Mod> _localMods;

        // Read on each publish: the host may move the world to another preset in play.
        private static string Preset()
        {
            try { return Gameplay.WorldRules.Preset.ToString(); }
            catch (Exception) { return ""; }
        }

        internal static IReadOnlyList<Mod> LocalMods()
        {
            if (_localMods != null) return _localMods;
            var inventory = LoaderState.CurrentInventory;
            var mods = HostMods.ListedMods().Select(mod => new Mod(Clean(mod.Id), Clean(mod.Version), mod.Client))
                .Where(mod => mod.Id.Length > 0).OrderBy(mod => mod.Id, StringComparer.OrdinalIgnoreCase).ToArray();
            // The list is final once discovery finished; until then it is rebuilt on each call.
            if (inventory?.DiscoveryComplete == true) _localMods = mods;
            return mods;
        }

        /// <summary>A listed server name as Modstoke players see it: a note for players without Modstoke goes back to "[MODDED] name".</summary>
        internal static string WithoutNote(string listed)
        {
            var note = listed?.IndexOf(NoteMark, StringComparison.Ordinal) ?? -1;
            return note < 0 ? listed : Marked + listed.Substring(0, note);
        }

        internal static string ShortVersion(string version)
        {
            var text = version ?? "";
            var build = text.IndexOf('+');
            return build < 0 ? text : text.Substring(0, build);
        }

        internal IEnumerable<KeyValuePair<string, string>> ToRules()
        {
            yield return new(FormatKey, Format);
            yield return new(LoaderKey, Fit(Loader));
            yield return new(ContentKey, Content);
            yield return new(NegotiationKey, Negotiation ?? "");
            yield return new(VanillaKey, AllowsVanilla ? "1" : "0");
            if (Rules.Length > 0) yield return new(RulesKey, Rules);
            yield return new(ModCountKey, ModCount.ToString());
            var chunks = new List<string>();
            var chunk = new StringBuilder();
            foreach (var mod in Mods)
            {
                var entry = mod.Id + "," + mod.Version + "," + Flag(mod.Client);
                if (entry.Length > MaxValueChars) continue;
                if (chunk.Length > 0 && chunk.Length + 1 + entry.Length > MaxValueChars)
                {
                    if (chunks.Count + 1 >= MaxChunks) break;
                    chunks.Add(chunk.ToString());
                    chunk.Clear();
                }
                if (chunk.Length > 0) chunk.Append(';');
                chunk.Append(entry);
            }
            if (chunk.Length > 0) chunks.Add(chunk.ToString());
            yield return new(ChunkCountKey, chunks.Count.ToString());
            for (var i = 0; i < chunks.Count; i++)
                yield return new(ModChunkKey + i, chunks[i]);
        }

        /// <summary>Reads published rules, or null when the server does not publish Modstoke details.</summary>
        internal static ServerDetails FromRules(IReadOnlyDictionary<string, string> rules)
        {
            if (rules == null || !rules.TryGetValue(FormatKey, out var format) || format != Format) return null;
            var mods = new List<Mod>();
            var chunks = int.TryParse(Get(rules, ChunkCountKey), out var count) ? Math.Clamp(count, 0, MaxChunks) : 0;
            // Any listed server writes these. Values are cut to the size this Loader publishes, so a server can't make
            // thousands of mod records, and no tag in them restyles the browser's text.
            for (var i = 0; i < chunks; i++)
                foreach (var entry in Fit(Get(rules, ModChunkKey + i)).Split(';', StringSplitOptions.RemoveEmptyEntries))
                {
                    var fields = entry.Split(',');
                    if (fields.Length >= 2 && Plain(fields[0]).Length > 0)
                        mods.Add(new Mod(Plain(fields[0]), Plain(fields[1]), fields.Length > 2 ? Client(fields[2]) : "unknown"));
                }
            return new ServerDetails
            {
                Loader = Plain(Get(rules, LoaderKey)),
                Content = Plain(Get(rules, ContentKey)),
                Negotiation = rules.TryGetValue(NegotiationKey, out var negotiation) ? Plain(negotiation) : null,
                AllowsVanilla = Get(rules, VanillaKey) == "1",
                Rules = Plain(Clean(Get(rules, RulesKey))),
                Mods = mods,
                ModCount = int.TryParse(Get(rules, ModCountKey), out var modCount) ? Math.Max(modCount, mods.Count) : mods.Count
            };
        }

        private static string Get(IReadOnlyDictionary<string, string> rules, string key)
            => rules.TryGetValue(key, out var value) ? value ?? "" : "";

        private static string Flag(string client) => client switch
        {
            "required" => "r",
            "server" => "s",
            "optional" => "o",
            _ => "u"
        };

        private static string Client(string flag) => flag switch
        {
            "r" => "required",
            "s" => "server",
            "o" => "optional",
            _ => "unknown"
        };

        // Separators are reserved by the rule format.
        private static string Clean(string text)
            => new string((text ?? "").Where(c => c != ',' && c != ';' && !char.IsControl(c)).ToArray()).Trim();

        private static string Fit(string text) => text.Length <= MaxValueChars ? text : text.Substring(0, MaxValueChars);

        private static string Plain(string text)
            => new string(Fit(text ?? "").Where(c => c != '<' && c != '>' && !char.IsControl(c)).ToArray()).Trim();
    }

    /// <summary>Publishes this dedicated server's <see cref="ServerDetails"/> as Steam server rules, and the name it lists under.</summary>
    internal static class ServerDetailsPublisher
    {
        private const double RepublishSeconds = 60;
        // Steam keeps 63 bytes of a server's name (k_cbMaxGameServerName, less the terminator).
        private const int NameBytes = 63;
        private const string NoteKey = "serverListNote";
        private static double _next, _refresh;
        private static bool _published, _failed;
        private static int _errors;
        private static string _negotiation, _gameName, _listedName, _tooLong;
        private static readonly HashSet<string> Keys = new(StringComparer.Ordinal);

        private static double Now => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;

        /// <summary>
        /// The name this server lists under for the one the game sets. A server that turns away players without Modstoke
        /// says so after its name, in the owner's words or the Loader's: the game's server list shows nothing else of a
        /// server, and its kick popup never shows the reason a server gives.
        /// </summary>
        internal static string ListedName(string name)
        {
            _gameName = name;
            string listed;
            try
            {
                listed = Listed(name);
            }
            catch (Exception error)
            {
                // Inside the game's own call, which must still name the server.
                listed = ServerDetails.Marked + name;
                RuntimeEntryPoint.LogSource?.LogWarning("The server list can't say whether this server needs Modstoke: " + error.Message);
            }
            if (listed != _listedName)
                RuntimeEntryPoint.LogSource?.LogInfo("The server list shows this server as \"" + listed + "\".");
            return _listedName = listed;
        }

        private static string Listed(string name)
        {
            var note = ContentAgreement.RefusesVanilla
                ? RuntimePreferences.ReadText(NoteKey, null) ?? LocalizationStartup.Text.Get("kick.listNote") : null;
            if (note == null || note.Equals("off", StringComparison.OrdinalIgnoreCase)) return ServerDetails.Marked + name;
            var noted = name + ServerDetails.NoteMark + note;
            var bytes = Encoding.UTF8.GetByteCount(noted);
            if (bytes <= NameBytes) return noted;
            if (noted != _tooLong)
            {
                _tooLong = noted;
                RuntimeEntryPoint.LogSource?.LogWarning("The server list can't say this server needs Modstoke: Steam shows "
                    + NameBytes + " bytes of a server's name, and \"" + noted + "\" takes " + bytes
                    + ". Shorten the server name, or " + NoteKey + " in the Loader settings.");
            }
            return ServerDetails.Marked + name;
        }

        internal static void Tick()
        {
            if (_failed || !Host.IsServer || Now < _next) return;
            _next = Now + 2;
            // The negotiation label appears once Bolt has started, and a joiner reads it before connecting, so it is
            // compared on every check; everything else is refreshed once a minute.
            if (_published && Now < _refresh && ContentAgreement.NegotiationLabel == _negotiation) return;
            try
            {
                // The mod list is complete once discovery finished, and Steam takes rules once logged on.
                if (LoaderState.CurrentInventory?.DiscoveryComplete != true || !SteamGameServer.BLoggedOn()) return;
                var details = ServerDetails.Local();
                var rules = details.ToRules().ToList();
                foreach (var stale in Keys.Except(rules.Select(rule => rule.Key)).ToArray())
                {
                    SteamGameServer.SetKeyValue(stale, "");
                    Keys.Remove(stale);
                }
                foreach (var rule in rules)
                {
                    SteamGameServer.SetKeyValue(rule.Key, rule.Value);
                    Keys.Add(rule.Key);
                }
                // The game names the server once, as it starts; whether it turns away vanilla players is certain once
                // Bolt runs, and the owner may change the note. The game's name goes back through ListedName.
                if (_gameName != null && Listed(_gameName) != _listedName) SteamGameServer.SetServerName(_gameName);
                _refresh = Now + RepublishSeconds;
                var negotiationChanged = details.Negotiation != _negotiation;
                _negotiation = details.Negotiation;
                if (!_published)
                {
                    _published = true;
                    RuntimeEntryPoint.LogSource?.LogInfo("Publishing this server's Modstoke details to the server browser ("
                        + rules.Count + " Steam rules, negotiation label " + Label(_negotiation) + ").");
                }
                else if (negotiationChanged)
                    RuntimeEntryPoint.LogSource?.LogInfo("The server browser's negotiation label is now " + Label(_negotiation) + ".");
            }
            catch (InvalidOperationException)
            {
                // Steam's game server starts some seconds after the Loader; it is asked again shortly.
            }
            catch (Exception error)
            {
                if (++_errors < 5)
                {
                    _next = Now + 10;
                    return;
                }
                _failed = true;
                RuntimeEntryPoint.LogSource?.LogWarning("This server's Modstoke details cannot be published to the server browser: "
                    + error.Message);
            }
        }

        private static string Label(string negotiation)
            => string.IsNullOrEmpty(negotiation) ? "none" : "\"" + negotiation + "\"";
    }
}
