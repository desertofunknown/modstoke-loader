// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Modstoke.Loader;

namespace Modstoke.Sons.Gameplay;

/// <summary>A mod whose networked definitions differ between the server and this player. ClientVersion is empty when the
/// player's build predates the check.</summary>
public readonly record struct NetRefusal(string ModId, string ServerVersion, string ClientVersion);

/// <summary>Compares a joining Modstoke player's networked definitions with the server's, mod by mod.</summary>
/// <remarks>
/// The hello carries the version and definitions digest of each mod that ships networked definitions. Where a mod both
/// sides run differs, the server withholds that mod's replicated state and requests from the player, logs it, and names
/// the mod and both versions in its welcome, which the player's Loader logs and the mod can show. The game never
/// refuses anyone over it: the player keeps playing as one without the mod, and the server goes on keeping what it
/// observes of them. Vanilla players send no hello and are never checked.
/// </remarks>
internal static class DefinitionAdmission
{
    private const int MaxReports = 16, MaxText = 64;
    private static readonly Dictionary<string, NetRefusal> Received = new(StringComparer.Ordinal);
    // The server's reports already logged this session; a server swapping them on every welcome logs each once, up to a bound.
    private static readonly HashSet<NetRefusal> Logged = new();
    private const int LoggedBound = 4 * MaxReports;
    private static readonly Dictionary<string, string> Versions = new(StringComparer.Ordinal);

    internal readonly record struct Report(string ModId, string Version, string Digest);

    internal static IReadOnlyDictionary<string, NetRefusal> Refusals => Received;

    /// <summary>This side's networked mods, as the hello reports them.</summary>
    internal static List<Report> Local() => Definitions.ModDigests().Take(MaxReports)
        .Select(digest => new Report(digest.Key, Version(digest.Key), digest.Value)).ToList();

    internal static int Size(IReadOnlyList<Report> reports) =>
        1 + reports.Sum(r => 3 + System.Text.Encoding.UTF8.GetByteCount(r.ModId + r.Version + r.Digest));

    internal static void Write(BinaryWriter writer, IReadOnlyList<Report> reports)
    {
        writer.Write((byte)reports.Count);
        foreach (var report in reports)
        {
            writer.Write(report.ModId);
            writer.Write(report.Version);
            writer.Write(report.Digest);
        }
    }

    /// <summary>The reports after the module list, or null from a client that predates them.</summary>
    internal static List<Report> Read(BinaryReader reader)
    {
        if (reader.BaseStream.Position >= reader.BaseStream.Length) return null;
        var count = reader.ReadByte();
        if (count > MaxReports) throw new InvalidDataException();
        var reports = new List<Report>(count);
        for (var i = 0; i < count; i++) reports.Add(new Report(Text(reader), Text(reader), Text(reader)));
        return reports;
    }

    /// <summary>The mods to withhold from a player: reported with other data, or announced by a build without the check.</summary>
    internal static List<NetRefusal> Check(IReadOnlyList<Report> reports, ICollection<string> announced)
    {
        var refusals = new List<NetRefusal>();
        foreach (var (mod, digest) in Definitions.ModDigests())
        {
            Report? found = null;
            foreach (var report in reports ?? (IReadOnlyList<Report>)Array.Empty<Report>())
                if (report.ModId == mod) found = report;
            if (found is { } client)
            {
                if (client.Digest != digest) refusals.Add(new NetRefusal(mod, Version(mod), client.Version));
            }
            else if (announced.Contains(mod)) refusals.Add(new NetRefusal(mod, Version(mod), ""));
        }
        return refusals;
    }

    internal static void WriteRefusals(BinaryWriter writer, IReadOnlyList<NetRefusal> refusals)
    {
        writer.Write((byte)refusals.Count);
        foreach (var refusal in refusals)
        {
            writer.Write(refusal.ModId);
            writer.Write(refusal.ServerVersion);
            writer.Write(refusal.ClientVersion);
        }
    }

    /// <summary>A welcome's refusals, replacing the last server's. An older server's welcome has none.</summary>
    internal static void ReadRefusals(BinaryReader reader)
    {
        var before = new Dictionary<string, NetRefusal>(Received, StringComparer.Ordinal);
        Received.Clear();
        if (reader.BaseStream.Position >= reader.BaseStream.Length) return;
        var count = reader.ReadByte();
        if (count > MaxReports) throw new InvalidDataException();
        for (var i = 0; i < count; i++)
        {
            var refusal = new NetRefusal(Text(reader), Text(reader), Text(reader));
            Received[refusal.ModId] = refusal;
            if (!before.ContainsKey(refusal.ModId) && Logged.Count < LoggedBound && Logged.Add(refusal))
                RuntimeEntryPoint.LogSource?.LogWarning("Gameplay: " + Describe(refusal) + " The server keeps this mod's state for you, "
                    + "but sends none of it until the versions match.");
        }
    }

    internal static void Clear()
    {
        Received.Clear();
        Logged.Clear();
    }

    internal static string Describe(NetRefusal refusal) => DisplayName(refusal.ModId) + " differs from the server's: it runs "
        + refusal.ServerVersion + " and this player " + (refusal.ClientVersion.Length > 0 ? refusal.ClientVersion : "an older build") + ".";

    internal static string Version(string modId)
    {
        if (Versions.TryGetValue(modId, out var version)) return version;
        version = ModHost.GetCandidates().FirstOrDefault(m => m.ModId == modId)?.Version ?? "";
        if (ModHost.Ready) Versions[modId] = version;
        return version;
    }

    private static string DisplayName(string modId) =>
        ModHost.GetCandidates().FirstOrDefault(m => m.ModId == modId) is { DisplayName.Length: > 0 } mod ? mod.DisplayName : modId;

    private static string Text(BinaryReader reader)
    {
        var text = reader.ReadString();
        return text.Length <= MaxText ? text : throw new InvalidDataException();
    }
}
