// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using Modstoke.Sons;
using UnityEngine;

namespace Modstoke.Loader
{
    /// <summary>
    /// How the last runs of the game ended, and the safe start that follows two bad ones. Each start writes
    /// Runtime/openacai-last-run.json before any mod loads, adds the mods that loaded, and marks it when the player
    /// has been in a world for a minute, when the game quits and when a crash report is written. The next start can
    /// then tell a quit from a crash, name the mod a crash came from, and count starts that ended before anyone got
    /// to play. After two of those in a row, the start leaves out the mods added or changed since the last start that
    /// got going (all of them if none changed), and the title offers to turn them off. Game clients and servers both
    /// keep the record; only clients hold mods back, as a server's mod list is part of what its players agree to.
    /// </summary>
    internal static class HostRun
    {
        internal const string FileName = "openacai-last-run.json";
        internal const string HeldDetail = "Left out by the safe start: the last two starts closed before anyone could play.";
        private const int BadStartsForSafeStart = 2;
        private const float PlayedSeconds = 60;
        private static readonly object Sync = new object();
        private static RunRecord _current;
        private static bool _begun, _off;
        private static float _worldSince = -1, _nextCheck;

        /// <summary>How the run before this one ended; <see cref="RunEnding.None"/> on a first start.</summary>
        internal static RunEnding Previous { get; private set; } = RunEnding.None;

        /// <summary>True when this start left mods out.</summary>
        internal static bool SafeStart { get; private set; }

        private static string RecordPath => Path.Combine(LoaderPaths.RuntimeDirectory, FileName);

        /// <summary>From the Loader's start, before any mod loads.</summary>
        internal static void Begin()
        {
            if (_begun)
                return;
            _begun = true;
            var last = Read();
            if (last != null && last.Ended == null && StillRunning(last))
            {
                // A second copy of the game: the first one keeps the record.
                _off = true;
                return;
            }
            Previous = Judge(last);
            var bad = Previous.Kind is "crash" or "native" or "unclosed";
            var record = new RunRecord
            {
                Schema = 2,
                Pid = Environment.ProcessId,
                StartedUtc = Host.StartedUtc,
                Loader = RuntimeEntryPoint.Version,
                Mods = Array.Empty<RunMod>(),
                BadStarts = bad && last?.Played != true ? (last?.BadStarts ?? 0) + 1 : 0,
                GoodMods = last == null ? null : last.Played ? last.Mods : last.GoodMods,
                Held = Array.Empty<string>()
            };

            // A safe start carries on until the player answers it on the title.
            var held = last?.Held is { Length: > 0 } ? last.Held : null;
            if (held == null && record.BadStarts >= BadStartsForSafeStart)
                held = Changed(last.Mods, record.GoodMods);
            if (held != null && !Host.IsServer && Environment.GetEnvironmentVariable("MODSTOKE_SAFE_START") != "0")
            {
                record.Held = held;
                SafeStart = true;
                Warn(record.BadStarts + " starts in a row closed before anyone could play, so this start leaves out "
                    + (held.Contains("*") ? "every mod." : string.Join(", ", held) + "."));
            }
            else if (record.BadStarts >= BadStartsForSafeStart)
                Warn(record.BadStarts + " starts in a row closed before anyone could play.");
            lock (Sync)
                _current = record;
            Write(record);
        }

        /// <summary>Whether the safe start leaves out the mod with this id.</summary>
        internal static bool Holds(string id)
        {
            if (!SafeStart || string.IsNullOrWhiteSpace(id))
                return false;
            lock (Sync)
                return _current?.Held is { } held && (held.Contains("*") || held.Contains(id.Trim(), StringComparer.OrdinalIgnoreCase));
        }

        /// <summary>The mods this start left out, as their loads were recorded.</summary>
        internal static HostModLoad[] HeldLoads => HostMods.LoadResults
            .Where(load => load.Status == "skipped" && load.Error == HeldDetail).ToArray();

        // From Host.Initialize on the game thread, once the mods have loaded.
        internal static void Initialize()
        {
            Begin();
            // Here rather than at the start, so a mod is named as its manifest names it.
            switch (Previous.Kind)
            {
                case "crash":
                    Warn("The last run ended in a crash" + (Previous.ModName == null ? "" : " from " + Previous.ModName)
                        + (Previous.Report == null ? "." : ". Crash report: " + Previous.Report));
                    break;
                case "native":
                    Warn("The game crashed last time with no managed error to blame; Unity's crash files are in " + Previous.Report + ".");
                    break;
                case "unclosed":
                    Warn("The last run did not close normally: it was stopped, hung or lost power.");
                    break;
            }
            Update(record => record.Mods = HostMods.LoadResults.Where(load => load.Ok)
                .Select(load => new RunMod { Id = load.Id, Version = load.Version, Loader = load.Loader }).ToArray());
        }

        // Every frame: a minute in a world means this start got going.
        internal static void Tick()
        {
            if (_off || _current == null || _current.Played || Time.unscaledTime < _nextCheck)
                return;
            _nextCheck = Time.unscaledTime + 1;
            if (!GameRuntime.IsWorldLoaded)
            {
                _worldSince = -1;
                return;
            }
            if (_worldSince < 0)
                _worldSince = Time.unscaledTime;
            else if (Time.unscaledTime - _worldSince >= PlayedSeconds)
                Update(record => record.Played = true);
        }

        /// <summary>The game is quitting normally.</summary>
        internal static void Quit() => End("quit", null, null);

        /// <summary>A crash report was written; from the crashing thread.</summary>
        internal static void Crashed(string report, string modId) => End("crash", report, modId);

        /// <summary>
        /// The player's answer to the safe start. Turning the mods off renames them as the Manager does (a package
        /// folder to "&lt;folder&gt;.disabled", a single assembly to "&lt;file&gt;.disabled"); keeping them loads them
        /// again from the next start. Returns the names that could not be turned off.
        /// </summary>
        internal static string[] Answer(bool turnOff)
        {
            if (!SafeStart)
                return Array.Empty<string>();
            var failed = new List<string>();
            if (turnOff)
                foreach (var load in HeldLoads)
                    if (!TurnOff(load))
                        failed.Add(load.Name ?? load.Id);
            Update(record =>
            {
                record.Held = Array.Empty<string>();
                record.BadStarts = 0;
            });
            SafeStart = false;
            return failed.ToArray();
        }

        /// <summary>The <c>safestart</c> console command: the last run's ending and the safe start, or its answer.</summary>
        internal static string RunCommand(string arguments)
        {
            var word = (arguments ?? "").Trim().ToLowerInvariant();
            if (word is "off" or "keep")
            {
                if (!SafeStart)
                    return "This start left no mods out.";
                var failed = Answer(word == "off");
                return word == "keep" ? "The mods the safe start left out load again from the next start."
                    : failed.Length == 0 ? "Turned off the mods the safe start left out."
                    : "Could not turn off " + string.Join(", ", failed) + "; the others are off.";
            }
            if (word.Length > 0)
                return "safestart [off|keep]: show how the last run ended, or answer the safe start.";
            int badStarts;
            lock (Sync)
                badStarts = _current?.BadStarts ?? 0;
            return "The last run: " + Previous.Kind + (Previous.ModName == null ? "" : ", from " + Previous.ModName)
                + (Previous.Report == null ? "" : " (" + Previous.Report + ")") + ". Starts in a row that closed before anyone played: "
                + badStarts + ". " + (SafeStart
                    ? "This start left out " + string.Join(", ", HeldLoads.Select(load => load.Name ?? load.Id)) + "; \"safestart off\" turns them off, \"safestart keep\" loads them next start."
                    : "No mods were left out.");
        }

        private static bool TurnOff(HostModLoad load)
        {
            try
            {
                var assembly = load.AssemblyPath;
                if (string.IsNullOrEmpty(assembly) || !File.Exists(assembly))
                    return false;
                if (load.Loader == "modstoke")
                {
                    // A native package is its folder, with the manifest beside the assembly.
                    var package = Path.GetDirectoryName(assembly);
                    if (package == null || !File.Exists(Path.Combine(package, "openacai.mod.json")) || Directory.Exists(package + ".disabled"))
                        return false;
                    Directory.Move(package, package + ".disabled");
                }
                else
                {
                    if (File.Exists(assembly + ".disabled"))
                        return false;
                    File.Move(assembly, assembly + ".disabled");
                }
                Info("Turned off " + (load.Name ?? load.Id) + " after the safe start.");
                return true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Warn("Could not turn off " + (load.Name ?? load.Id) + ": " + error.Message);
                return false;
            }
        }

        // The mods of the bad start that the last good start did not have at the same version; all when none differ.
        private static string[] Changed(RunMod[] bad, RunMod[] good)
        {
            if (bad == null || bad.Length == 0 || good == null)
                return new[] { "*" };
            var known = new HashSet<string>(good.Select(Key), StringComparer.OrdinalIgnoreCase);
            var changed = bad.Where(mod => !known.Contains(Key(mod))).Select(mod => mod.Id).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            return changed.Length > 0 ? changed : new[] { "*" };
            static string Key(RunMod mod) => mod.Id + "\n" + mod.Version;
        }

        private static void End(string ending, string report, string modId)
            => Update(record =>
            {
                if (record.Ended != null)
                    return;
                record.Ended = ending;
                record.EndedUtc = DateTimeOffset.UtcNow;
                record.Report = report;
                record.ModId = modId;
            });

        private static void Update(Action<RunRecord> change)
        {
            RunRecord record;
            lock (Sync)
            {
                record = _current;
                if (record == null || _off)
                    return;
                change(record);
            }
            Write(record);
        }

        private static RunEnding Judge(RunRecord last)
        {
            if (last == null)
                return RunEnding.None;
            switch (last.Ended)
            {
                case "quit":
                    return new RunEnding("quit", null, null);
                case "crash":
                    return new RunEnding("crash", last.ModId, last.Report);
            }
            var crashes = UnityCrashFolder();
            var folder = crashes == null || !Directory.Exists(crashes) ? null : Directory.EnumerateDirectories(crashes)
                .Where(path => Directory.GetCreationTimeUtc(path) >= last.StartedUtc.UtcDateTime)
                .OrderByDescending(Directory.GetCreationTimeUtc).FirstOrDefault();
            return folder != null ? new RunEnding("native", null, folder) : new RunEnding("unclosed", null, null);
        }

        private static bool StillRunning(RunRecord last)
        {
            try
            {
                using var process = Process.GetProcessById(last.Pid);
                return Math.Abs((process.StartTime.ToUniversalTime() - last.StartedUtc.UtcDateTime).TotalSeconds) < 5;
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                return false;
            }
        }

        // Unity writes a crash to %TEMP%\<company>\<product>\Crashes; the same two names end the persistent data path.
        private static string UnityCrashFolder()
        {
            try
            {
                var data = Application.persistentDataPath;
                var product = Path.GetFileName(data);
                var company = Path.GetFileName(Path.GetDirectoryName(data));
                return string.IsNullOrEmpty(product) || string.IsNullOrEmpty(company) ? null
                    : Path.Combine(Path.GetTempPath(), company, product, "Crashes");
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static RunRecord Read()
        {
            try
            {
                return File.Exists(RecordPath) ? JsonSerializer.Deserialize<RunRecord>(File.ReadAllBytes(RecordPath), HostOutput.Json) : null;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
            {
                Warn("The last run's record could not be read: " + error.Message);
                return null;
            }
        }

        private static void Write(RunRecord record)
        {
            try
            {
                byte[] bytes;
                lock (Sync)
                    bytes = JsonSerializer.SerializeToUtf8Bytes(record, HostOutput.Json);
                HostOutput.WriteFileAtomic(RecordPath, bytes);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Warn("The run record could not be written: " + error.Message);
            }
        }

        private static void Warn(string message)
        {
            try { RuntimeEntryPoint.LogSource?.LogWarning(message); }
            catch (Exception) { }
        }

        private static void Info(string message)
        {
            try { RuntimeEntryPoint.LogSource?.LogInfo(message); }
            catch (Exception) { }
        }
    }

    /// <summary>How a run ended: quit, crash (a managed crash report), native (Unity's crash handler) or unclosed.</summary>
    internal sealed record RunEnding(string Kind, string ModId, string Report)
    {
        internal static readonly RunEnding None = new RunEnding("none", null, null);

        /// <summary>The mod's name once the mods are known; its id tidied before that.</summary>
        internal string ModName => ModId == null ? null : ModNames.ForId(ModId);
    }

    internal sealed class RunRecord
    {
        public int Schema { get; set; }
        public int Pid { get; set; }
        public DateTimeOffset StartedUtc { get; set; }
        public string Loader { get; set; }
        public RunMod[] Mods { get; set; }
        /// <summary>The player was in a world for a minute.</summary>
        public bool Played { get; set; }
        /// <summary>Starts in a row, this one excluded, that ended badly before anyone could play.</summary>
        public int BadStarts { get; set; }
        /// <summary>The mods of the last start that got going.</summary>
        public RunMod[] GoodMods { get; set; }
        /// <summary>Mod ids the safe start leaves out; "*" for all.</summary>
        public string[] Held { get; set; }
        public string Ended { get; set; }
        public DateTimeOffset? EndedUtc { get; set; }
        public string Report { get; set; }
        public string ModId { get; set; }
    }

    internal sealed class RunMod
    {
        public string Id { get; set; }
        public string Version { get; set; }
        public string Loader { get; set; }
    }
}
