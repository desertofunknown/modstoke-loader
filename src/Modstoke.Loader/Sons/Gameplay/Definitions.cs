// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Modstoke.Loader;

namespace Modstoke.Sons.Gameplay;

/// <summary>A definition's id: its mod and its name, written "mod:name".</summary>
public readonly record struct DefId(string Mod, string Name)
{
    public override string ToString() => Mod + ":" + Name;

    public static bool TryParse(string text, out DefId id)
    {
        id = default;
        var colon = text?.IndexOf(':') ?? -1;
        if (colon <= 0 || colon == text.Length - 1) return false;
        id = new DefId(text[..colon], text[(colon + 1)..]);
        return true;
    }
}

/// <summary>Reads one definition. Return false with a short reason to reject it; the others still load.</summary>
public delegate bool DefinitionParser<T>(DefId id, JsonElement json, out T value, out string error);

/// <summary>A file or definition that didn't load, as shown in Mods > Diagnostics.</summary>
public sealed record DefinitionProblem(string File, string Kind, string Id, string Reason)
{
    public override string ToString() => File + (Id != null ? " (" + Id + ")" : "") + ": " + Reason;
}

public readonly record struct DefinitionsReloaded(int Loaded, int Problems);

/// <summary>Data a mod ships as JSON in its <c>defs</c> folder, read once, validated, and reloadable in development.</summary>
/// <remarks>
/// Each file under <c>&lt;mod folder&gt;/defs</c> holds one kind:
/// <c>{ "kind": "progression.skill", "schema": 1, "definitions": [ { "id": "woodcraft", ... } ] }</c>.
/// Ids belong to the mod whose folder holds the file. Text in a definition is a localization key, never prose.
/// A bad file or definition is reported with its file and reason and skipped; everything else loads.
/// </remarks>
public static class Definitions
{
    private const int MaxFileBytes = 1048576;
    private static readonly Dictionary<string, Kind> Kinds = new(StringComparer.Ordinal);
    private static List<DefinitionProblem> _fileProblems = new();
    private static List<Raw> _raw;
    private static string _digest;
    private static IReadOnlyDictionary<string, string> _modDigests;
    private static int _scannedHost;
    private static float _nextHostCheck;
    private static PendingScan _pending;

    private sealed record Raw(string File, string Mod, string Kind, int Schema, string Name, JsonElement Json);

    // Read holds what the kinds that parse on a worker made of the entries, by kind.
    private sealed record Scanned(List<Raw> Entries, List<DefinitionProblem> Problems, Dictionary<Kind, object> Read = null);

    private sealed record PendingScan(int Signature, Task<Scanned> Task, Stopwatch Watch);

    private abstract class Kind(string name, int schema, bool networked, bool onWorker)
    {
        internal string Name { get; } = name;
        internal int Schema { get; } = schema;
        internal bool Networked { get; } = networked;
        internal bool OnWorker { get; } = onWorker;
        internal readonly List<DefinitionProblem> Problems = new();
        internal abstract int Count { get; }

        // Read touches nothing the kind holds, so a kind that parses on a worker reads there and takes the result here.
        internal abstract object Read(IEnumerable<Raw> entries);
        internal abstract void Take(object read);
        internal void Parse(IEnumerable<Raw> entries) => Take(Read(entries));
    }

    private sealed class Kind<T>(string name, int schema, bool networked, bool onWorker, DefinitionParser<T> parse)
        : Kind(name, schema, networked, onWorker)
    {
        internal Dictionary<DefId, T> ById = new();
        internal T[] Ordered = Array.Empty<T>();
        internal override int Count => ById.Count;

        private sealed record Parsed(Dictionary<DefId, T> ById, T[] Ordered, List<DefinitionProblem> Problems);

        internal override void Take(object read)
        {
            var parsed = (Parsed)read;
            ById = parsed.ById;
            Ordered = parsed.Ordered;
            Problems.Clear();
            Problems.AddRange(parsed.Problems);
        }

        internal override object Read(IEnumerable<Raw> entries)
        {
            var byId = new Dictionary<DefId, T>();
            var problems = new List<DefinitionProblem>();
            var ordered = new List<T>();
            foreach (var raw in entries)
            {
                var id = new DefId(raw.Mod, raw.Name);
                if (raw.Schema != Schema)
                {
                    problems.Add(new DefinitionProblem(raw.File, Name, id.ToString(),
                        "schema " + raw.Schema + " is not the " + Schema + " this build reads"));
                    continue;
                }
                if (byId.ContainsKey(id))
                {
                    problems.Add(new DefinitionProblem(raw.File, Name, id.ToString(), "the id is defined twice"));
                    continue;
                }
                bool ok;
                T value;
                string error;
                try { ok = parse(id, raw.Json, out value, out error); }
                catch (Exception failure) when (failure is JsonException or InvalidOperationException or FormatException
                    or KeyNotFoundException or ArgumentException)
                {
                    ok = false;
                    value = default;
                    error = failure.Message;
                }
                if (!ok)
                {
                    problems.Add(new DefinitionProblem(raw.File, Name, id.ToString(), error ?? "rejected by its kind"));
                    continue;
                }
                byId[id] = value;
                ordered.Add(value);
            }
            return new Parsed(byId, ordered.ToArray(), problems);
        }
    }

    /// <summary>The digest of every networked kind, for admission checks. Equal on both sides when the data matches.</summary>
    public static string NetworkDigest => _digest ??= Digest();

    /// <summary>Everything that didn't load: bad files, unknown kinds and rejected definitions.</summary>
    public static IReadOnlyList<DefinitionProblem> Problems
    {
        get
        {
            var problems = new List<DefinitionProblem>(_fileProblems);
            foreach (var kind in Kinds.Values) problems.AddRange(kind.Problems);
            foreach (var group in (_raw ?? new List<Raw>()).Where(r => !Kinds.ContainsKey(r.Kind)).GroupBy(r => r.File))
                problems.Add(new DefinitionProblem(group.Key, group.First().Kind, null,
                    "no installed mod reads the kind \"" + group.First().Kind + "\""));
            return problems;
        }
    }

    public static event Action<DefinitionsReloaded> Reloaded;

    /// <summary>Registers a kind and reads its definitions. Networked kinds join the admission digest.</summary>
    public static bool TryRegisterKind<T>(string kind, int schema, DefinitionParser<T> parse, bool networked = false)
        => TryRegisterKind(kind, schema, parse, networked, parseOnWorker: false);

    /// <summary>
    /// Registers a kind as above. With <paramref name="parseOnWorker"/> its definitions are parsed on a worker thread when
    /// the mods' files are read again, off the game thread: only for a parser that reads its JSON and touches no game or
    /// Unity object and no shared state.
    /// </summary>
    public static bool TryRegisterKind<T>(string kind, int schema, DefinitionParser<T> parse, bool networked, bool parseOnWorker)
    {
        if (string.IsNullOrWhiteSpace(kind) || parse == null || schema < 1 || Kinds.ContainsKey(kind)) return false;
        var registered = new Kind<T>(kind, schema, networked, parseOnWorker, parse);
        Kinds[kind] = registered;
        // A host list that changed since the last scan is left to Watch, which reads everything again and tells every
        // kind's mod through Reloaded; rescanning here would move the signature on and leave the others unaware.
        if (_raw == null) Rescan();
        else registered.Parse(_raw.Where(r => r.Kind == kind));
        _digest = null;
        _modDigests = null;
        return true;
    }

    // Mods register their kinds while the host is still settling its list of mods and their folders, so a scan made
    // then can miss files. The list is checked now and then, and a change reads every mod's files again. The files are
    // read on a worker (that took 0.6 s on the game thread right after the title appeared); the kinds parse them here.
    internal static void Watch(float now)
    {
        if (_pending != null)
        {
            if (_pending.Task.IsCompleted) Finish(_pending);
            return;
        }
        if (Kinds.Count == 0 || now < _nextHostCheck) return;
        _nextHostCheck = now + 2f;
        var candidates = ModHost.GetCandidates();
        var signature = Signature(candidates);
        if (signature == _scannedHost) return;
        var onWorker = Kinds.Values.Where(k => k.OnWorker).ToArray();
        _pending = new PendingScan(signature, Task.Run(() => Scan(candidates, onWorker)), Stopwatch.StartNew());
    }

    private static void Finish(PendingScan pending)
    {
        _pending = null;
        if (pending.Task.IsFaulted)
        {
            RuntimeEntryPoint.LogSource?.LogWarning("Gameplay definitions: reading the files on a worker failed ("
                + pending.Task.Exception?.GetBaseException().Message + "); reading them here instead.");
            Reload();
            return;
        }
        // The list moved on while the files were read: the next check reads them again for the new one.
        if (pending.Signature != Signature(ModHost.GetCandidates())) return;
        var read = pending.Watch.ElapsedMilliseconds;
        var applied = Stopwatch.StartNew();
        _scannedHost = pending.Signature;
        Apply(pending.Task.Result);
        var result = Announce();
        RuntimeEntryPoint.LogSource?.LogInfo("Gameplay definitions: the mod list changed, so every mod's files were read again ("
            + result.Loaded + " definitions; read and " + pending.Task.Result.Read.Count + " kind(s) parsed in " + read
            + " ms on a worker, the rest applied in " + applied.ElapsedMilliseconds + " ms).");
    }

    // Only which mods there are and where their files live: the host becoming ready with the same list reads nothing new,
    // and reading every file again then cost a third of a second or more on the first frame.
    private static int Signature(IReadOnlyList<ModCandidateSnapshot> candidates)
    {
        var hash = new HashCode();
        foreach (var mod in candidates)
        {
            hash.Add(mod.ModId, StringComparer.Ordinal);
            hash.Add(mod.PackagePath, StringComparer.OrdinalIgnoreCase);
        }
        return hash.ToHashCode();
    }

    private static void Rescan()
    {
        var candidates = ModHost.GetCandidates();
        _scannedHost = Signature(candidates);
        Apply(Scan(candidates));
    }

    private static void Apply(Scanned scanned)
    {
        _raw = scanned.Entries;
        _fileProblems = scanned.Problems;
        foreach (var known in Kinds.Values)
        {
            // A kind registered while the worker read is parsed here.
            if (scanned.Read != null && scanned.Read.TryGetValue(known, out var read)) known.Take(read);
            else known.Parse(_raw.Where(r => r.Kind == known.Name));
        }
        if (_fileProblems.Count > 0)
            RuntimeEntryPoint.LogSource?.LogWarning("Gameplay definitions: " + _fileProblems.Count
                + " file(s) did not load; Mods > Diagnostics lists each with its reason.");
    }

    public static bool TryGet<T>(DefId id, out T def)
    {
        foreach (var kind in Kinds.Values)
            if (kind is Kind<T> typed && typed.ById.TryGetValue(id, out def)) return true;
        def = default;
        return false;
    }

    /// <summary>Every loaded definition of the kinds that read <typeparamref name="T"/>, in file order.</summary>
    public static IReadOnlyList<T> All<T>()
    {
        T[] single = null;
        List<T> many = null;
        foreach (var kind in Kinds.Values)
        {
            if (kind is not Kind<T> typed) continue;
            if (single == null) single = typed.Ordered;
            else (many ??= new List<T>(single)).AddRange(typed.Ordered);
        }
        return many ?? (IReadOnlyList<T>)single ?? Array.Empty<T>();
    }

    /// <summary>Reads every mod's files again and re-parses each kind. Development use: it reads disk.</summary>
    public static DefinitionsReloaded Reload()
    {
        Rescan();
        return Announce();
    }

    private static DefinitionsReloaded Announce()
    {
        _digest = null;
        _modDigests = null;
        var result = new DefinitionsReloaded(Kinds.Values.Sum(k => k.Count), Problems.Count);
        var handlers = Reloaded;
        if (handlers != null)
            foreach (var handler in Delegate.EnumerateInvocationList(handlers))
            {
                try { ((Action<DefinitionsReloaded>)handler)(result); }
                catch (Exception error) { GameplayRuntime.ReportHandler("definitions", error); }
            }
        return result;
    }

    internal static IEnumerable<string> Lines()
    {
        foreach (var kind in Kinds.Values.OrderBy(k => k.Name))
            yield return kind.Name + " schema " + kind.Schema + ": " + kind.Count + " loaded"
                + (kind.Networked ? ", networked" : "") + (kind.Problems.Count > 0 ? ", " + kind.Problems.Count + " rejected" : "");
        foreach (var problem in Problems) yield return "problem: " + problem;
        yield return "digest " + NetworkDigest;
        foreach (var (mod, digest) in ModDigests()) yield return "digest " + mod + " " + digest;
    }

    // Touches nothing shared, so it can run on a worker, with the kinds that parse there.
    private static Scanned Scan(IReadOnlyList<ModCandidateSnapshot> candidates, Kind[] onWorker = null)
    {
        var problems = new List<DefinitionProblem>();
        var entries = new List<Raw>();
        foreach (var mod in candidates)
        {
            if (string.IsNullOrEmpty(mod.PackagePath) || string.IsNullOrEmpty(mod.ModId)) continue;
            var folder = Path.Combine(mod.PackagePath, "defs");
            string[] files;
            try { files = Directory.Exists(folder) ? Directory.GetFiles(folder, "*.json", SearchOption.AllDirectories) : Array.Empty<string>(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                problems.Add(new DefinitionProblem(folder, null, null, "the folder could not be read (" + error.Message + ")"));
                continue;
            }
            Array.Sort(files, StringComparer.OrdinalIgnoreCase);
            foreach (var file in files)
                Read(mod.ModId, Path.GetFileName(mod.PackagePath) + "/" + Path.GetRelativePath(mod.PackagePath, file).Replace('\\', '/'),
                    file, entries, problems);
        }
        var read = new Dictionary<Kind, object>();
        foreach (var kind in onWorker ?? Array.Empty<Kind>())
        {
            // A parser that fails here gets its turn on the game thread, as before.
            try { read[kind] = kind.Read(entries.Where(r => r.Kind == kind.Name)); }
            catch (Exception) { }
        }
        return new Scanned(entries, problems, read);
    }

    private static void Read(string mod, string shown, string file, List<Raw> entries, List<DefinitionProblem> problems)
    {
        try
        {
            var info = new FileInfo(file);
            if (info.Length > MaxFileBytes) throw new InvalidDataException("it is larger than 1 MiB");
            using var document = JsonDocument.Parse(File.ReadAllText(file), new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true, MaxDepth = 32
            });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException("the file is not a JSON object");
            var kind = root.TryGetProperty("kind", out var k) && k.ValueKind == JsonValueKind.String ? k.GetString() : null;
            if (string.IsNullOrWhiteSpace(kind)) throw new InvalidDataException("it has no \"kind\"");
            var schema = root.TryGetProperty("schema", out var s) && s.TryGetInt32(out var n) ? n : 0;
            if (schema < 1) throw new InvalidDataException("it has no \"schema\" number");
            if (!root.TryGetProperty("definitions", out var list) || list.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("it has no \"definitions\" list");
            var index = 0;
            foreach (var item in list.EnumerateArray())
            {
                index++;
                var name = item.ValueKind == JsonValueKind.Object && item.TryGetProperty("id", out var id)
                    && id.ValueKind == JsonValueKind.String ? id.GetString() : null;
                if (string.IsNullOrWhiteSpace(name) || name.Contains(':'))
                {
                    problems.Add(new DefinitionProblem(shown, kind, "#" + index, "a definition needs an \"id\" without ':'"));
                    continue;
                }
                entries.Add(new Raw(shown, mod, kind, schema, name, item.Clone()));
            }
        }
        catch (Exception error) when (error is JsonException or InvalidDataException or IOException or UnauthorizedAccessException)
        {
            problems.Add(new DefinitionProblem(shown, null, null, error is JsonException json
                ? "it is not valid JSON (line " + (json.LineNumber + 1) + ": " + json.Message.Split(" LineNumber")[0].TrimEnd('.') + ")"
                : error.Message));
        }
    }

    private static string Digest() => Hash(null);

    /// <summary>One digest per mod that ships networked definitions, so a mismatch can be named by its mod.</summary>
    internal static IReadOnlyDictionary<string, string> ModDigests()
    {
        if (_modDigests != null) return _modDigests;
        var digests = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var mod in (_raw ?? new List<Raw>()).Where(r => Kinds.TryGetValue(r.Kind, out var kind) && kind.Networked)
                     .Select(r => r.Mod).Distinct())
            digests[mod] = Hash(mod);
        return _modDigests = digests;
    }

    // Every networked kind's schema and definitions, in a fixed order. With a mod named, only the kinds it ships and
    // its own definitions of them, so another mod's data never changes its digest. Definitions are hashed as compact
    // JSON, so spacing, line endings and comments in a file never make two installs differ.
    private static string Hash(string mod)
    {
        var builder = new StringBuilder();
        foreach (var kind in Kinds.Values.Where(k => k.Networked).OrderBy(k => k.Name, StringComparer.Ordinal))
        {
            var entries = (_raw ?? new List<Raw>()).Where(r => r.Kind == kind.Name && (mod == null || r.Mod == mod)).ToList();
            if (mod != null && entries.Count == 0) continue;
            builder.Append(kind.Name).Append('@').Append(kind.Schema).Append('\n');
            foreach (var raw in entries.OrderBy(r => r.Mod, StringComparer.Ordinal).ThenBy(r => r.Name, StringComparer.Ordinal))
                builder.Append(raw.Mod).Append(':').Append(raw.Name).Append('=').Append(JsonSerializer.Serialize(raw.Json)).Append('\n');
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())))[..16].ToLowerInvariant();
    }
}
