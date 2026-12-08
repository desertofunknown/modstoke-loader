// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json.Nodes;
using Construction;
using Modstoke.Loader;
using UnityEngine;

namespace Modstoke.Sons.Npc;

// Structure fixtures for tests on the authority. A fixture is a file in the game's own construction save format (what
// a save keeps under Constructions), loaded the way a save loads its structures, so walls, palisades and their supports
// come out as ordinary player-built pieces with their own climb places, path cuts and health. The file is laid out
// around its origin at ground level and is moved to a place and turned on the way in. Files live in
// UserData\Structures, by name, since console arguments cannot carry a path with spaces.
internal static partial class AiCommands
{
    private const float ExportMetres = 12f, FixtureMetres = 30f;

    private static string FixturePath(string name) =>
        Path.Combine(LoaderPaths.UserDataDirectory, "Structures", Path.GetFileNameWithoutExtension(name) + ".json");

    // import <name> [here|x y z] [yaw]: the place's ground is the file's y = 0.
    private static ServerHostReply ImportFixture(string[] args)
    {
        if (args.Length < 2) return ServerHostReply.Fail("invalid-arguments", "import <name> [here|x y z] [yaw]");
        var path = FixturePath(args[1]);
        if (!File.Exists(path)) return ServerHostReply.Fail("unavailable", "no fixture " + path);
        var at = 2;
        if (!Where(args, ref at, out var place, out var facing)) return ServerHostReply.Fail("unavailable", "no place given and no local player");
        var yaw = args.Length > at && TryNumber(args[at], out var turned) ? turned : facing;
        var origin = new UnityEngine.Vector3(place.X, place.Y, place.Z);
        // The terrain under the place: a cast would meet the player standing there.
        var ground = global::Sons.Ai.AiUtilities.GetStaticGroundHeight(origin + UnityEngine.Vector3.up * 2f, 30f);
        if (float.IsFinite(ground) && Math.Abs(ground - origin.y) < 20f) origin.y = ground;
        var root = JsonNode.Parse(File.ReadAllText(path));
        if (root?["Structures"] is not JsonArray lists) return ServerHostReply.Fail("invalid-arguments", args[1] + " has no Structures");
        var turn = Quaternion.Euler(0, yaw, 0);
        var count = 0;
        foreach (var list in lists)
        {
            if (list is not JsonArray structures) continue;
            foreach (var structure in structures)
            {
                if (structure is not JsonObject piece) continue;
                Move(piece, turn, origin);
                if (piece["Elements"] is JsonArray elements)
                    foreach (var element in elements)
                        if (element is JsonObject part) Move(part, turn, origin);
                count++;
            }
        }
        var before = new HashSet<IntPtr>();
        foreach (var structure in StructuresNear(origin, FixtureMetres, out _)) before.Add(structure.Pointer);
        RuntimeStructureDatabase.ImportFromSaveData(root.ToJsonString());
        // The save loader leaves the climb places and path cuts to the post-load pass; a fixture gets the ones a wall
        // gets when it is built.
        var refreshed = 0;
        foreach (var structure in StructuresNear(origin, FixtureMetres, out _))
        {
            if (before.Contains(structure.Pointer)) continue;
            if (structure.TryCast<WallStructure>() is { } wall) wall.RefreshStimuli();
            else if (structure.TryCast<DefensiveWallStructure>() is { } palisade) palisade.RefreshStimuli();
            else continue;
            refreshed++;
        }
        return ServerHostReply.Ok(null, "imported " + count + " structure(s) of " + args[1] + " at " + At(new System.Numerics.Vector3(origin.x, origin.y, origin.z))
            + " facing " + yaw.ToString("0", CultureInfo.InvariantCulture) + ", " + refreshed + " wall(s) and palisade(s) given their climb places and path cuts");
    }

    // export <name> [radius]: every structure with a part within the radius of the player, as the game saves them.
    private static ServerHostReply ExportFixture(string[] args)
    {
        if (args.Length < 2) return ServerHostReply.Fail("invalid-arguments", "export <name> [radius]");
        var radius = args.Length > 2 && TryNumber(args[2], out var r) ? Math.Clamp(r, 1f, 60f) : ExportMetres;
        var near = StructuresNear(radius, out var why);
        if (why != null) return ServerHostReply.Fail("unavailable", why);
        var list = new Il2CppSystem.Collections.Generic.List<Structure>();
        foreach (var structure in near) list.Add(structure);
        if (list.Count == 0) return ServerHostReply.Ok(null, "no structures within " + radius.ToString("0", CultureInfo.InvariantCulture) + " m");
        var path = FixturePath(args[1]);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, RuntimeStructureDatabase.ExportToSaveData(list));
        return ServerHostReply.Ok(null, "exported " + list.Count + " structure(s) within " + radius.ToString("0", CultureInfo.InvariantCulture) + " m to " + path);
    }

    // clear [radius]: every structure with a part within the radius of the player taken down, as the game destroys one.
    private static ServerHostReply ClearFixture(string[] args)
    {
        var radius = args.Length > 1 && TryNumber(args[1], out var r) ? Math.Clamp(r, 1f, 30f) : ExportMetres;
        var doomed = StructuresNear(radius, out var why);
        if (why != null) return ServerHostReply.Fail("unavailable", why);
        foreach (var structure in doomed)
            if (!structure.WasCollected && structure) RuntimeStructureDatabase.DestroyStructure(structure);
        return ServerHostReply.Ok(null, "took down " + doomed.Count + " structure(s) within " + radius.ToString("0", CultureInfo.InvariantCulture) + " m");
    }

    // gate <ref|last> [end] [x y z]: the game's own change of a palisade into a gate, made from the side you stand on (or
    // the place given) and hung from its first post (or its last).
    private static ServerHostReply GateFixture(string[] args)
    {
        if (!TryRef(args, 1, out var key)) return ServerHostReply.Fail("invalid-arguments", "gate <type:instance|last> [end] [x y z]");
        var atLast = Array.IndexOf(args, "end") > 0;
        var at = atLast ? 3 : 2;
        System.Numerics.Vector3 from;
        if (args.Length >= at + 3 && TryNumber(args[at], out var x) && TryNumber(args[at + 1], out var y) && TryNumber(args[at + 2], out var z)) from = new(x, y, z);
        else
        {
            var player = TheForest.Utils.LocalPlayer.Transform;
            if (player is null || player.WasCollected || !player) return ServerHostReply.Fail("unavailable", "no place given and no local player");
            from = new System.Numerics.Vector3(player.position.x, player.position.y, player.position.z);
        }
        var result = NpcBuild.Gate(key, from, atLast);
        if (result.Structure.IsValid) _last = result.Structure;
        return ServerHostReply.Ok(null, "gate " + key + " -> " + result);
    }

    // refresh [radius] [load]: the climb places, path cuts and break targets the game gives walls and palisades, set again;
    // with load, first what the game runs on every structure after a save loads.
    private static ServerHostReply RefreshFixture(string[] args)
    {
        var radius = args.Length > 1 && TryNumber(args[1], out var r) ? Math.Clamp(r, 1f, 60f) : ExportMetres;
        var near = StructuresNear(radius, out var why);
        if (why != null) return ServerHostReply.Fail("unavailable", why);
        int walls = 0, palisades = 0;
        var load = Array.IndexOf(args, "load") > 0;
        foreach (var structure in near)
        {
            if (load) structure.OnPostLoad();
            if (structure.TryCast<WallStructure>() is { } wall) { wall.RefreshStimuli(); walls++; }
            else if (structure.TryCast<DefensiveWallStructure>() is { } palisade) { palisade.RefreshStimuli(); palisades++; }
        }
        return ServerHostReply.Ok(null, "refreshed " + walls + " wall(s) and " + palisades + " palisade(s)");
    }

    // Every structure the game's database holds with its origin within the radius of the player.
    private static List<Structure> StructuresNear(float radius, out string why)
    {
        why = null;
        var player = TheForest.Utils.LocalPlayer.Transform;
        if (player is null || player.WasCollected || !player) { why = "no local player"; return new List<Structure>(); }
        return StructuresNear(player.position, radius, out why);
    }

    private static List<Structure> StructuresNear(UnityEngine.Vector3 at, float radius, out string why)
    {
        why = null;
        var found = new List<Structure>();
        var database = RuntimeStructureDatabase._instance;
        var lists = database is null || database.WasCollected || !database ? null : database._structureLists;
        if (lists is null || lists.WasCollected) { why = "the game's structure database is not up"; return found; }
        for (var i = 0; i < lists.Length; i++)
        {
            if (lists[i] is not { WasCollected: false } list) continue;
            for (var k = 0; k < list.Count; k++)
                if (list[k] is { WasCollected: false } structure && structure && (structure.transform.position - at).sqrMagnitude <= radius * radius)
                    found.Add(structure);
        }
        return found;
    }

    // What the game gave a wall or palisade for NPCs: its pieces, whether it cuts their paths, its climb place and window.
    private static string Stimuli(StructureRef key)
    {
        if (!StructureEvents.TryFind(key, out var structure)) return "";
        var climb = structure.GetComponentInChildren<global::Sons.Ai.Vail.StimuliTypes.WallStimuli>();
        var window = structure.GetComponentInChildren<global::Sons.Ai.Vail.StimuliTypes.WindowStimuli>();
        var blocks = structure.TryCast<WallStructure>() is { } wall ? wall.BlocksNav() ? ", cuts paths" : ", cuts no path" : "";
        return "; " + structure.CountElements() + " piece(s)" + blocks + (climb is not null && !climb.WasCollected && climb ? ", a climb place" : ", no climb place")
            + (window is not null && !window.WasCollected && window ? ", a window" : "") + Posts(structure);
    }

    // How a palisade's or gate's upright logs stand on the ground under each, from their meshes: their tops and feet
    // above it, lowest and highest.
    private static string Posts(Structure structure)
    {
        if (structure.TryCast<DefensiveWallStructure>() == null) return "";
        float lowTop = float.MaxValue, highTop = float.MinValue, lowFoot = float.MaxValue, highFoot = float.MinValue;
        var posts = 0;
        foreach (var element in structure.GetComponentsInChildren<StructureElement>())
        {
            var mesh = element.GetComponentInChildren<Renderer>();
            if (mesh is null || mesh.WasCollected || !mesh) continue;
            var bounds = mesh.bounds;
            if (bounds.size.y < Math.Max(bounds.size.x, bounds.size.z)) continue;
            var ground = global::Sons.Ai.AiUtilities.GetStaticGroundHeight(new UnityEngine.Vector3(bounds.center.x, bounds.max.y + 2f, bounds.center.z), 30f);
            if (!float.IsFinite(ground)) continue;
            posts++;
            lowTop = Math.Min(lowTop, bounds.max.y - ground);
            highTop = Math.Max(highTop, bounds.max.y - ground);
            lowFoot = Math.Min(lowFoot, bounds.min.y - ground);
            highFoot = Math.Max(highFoot, bounds.min.y - ground);
        }
        static string M(float metres) => metres.ToString("0.##", CultureInfo.InvariantCulture);
        return posts == 0 ? "" : "; " + posts + " upright log(s), tops " + M(lowTop) + " to " + M(highTop) + " m and feet " + M(lowFoot) + " to " + M(highFoot)
            + " m above the ground under them";
    }

    private static void Move(JsonObject node, Quaternion turn, UnityEngine.Vector3 origin)
    {
        if (node["Position"] is JsonObject position)
        {
            var moved = turn * new UnityEngine.Vector3(Read(position, "x"), Read(position, "y"), Read(position, "z")) + origin;
            Write(position, "x", moved.x);
            Write(position, "y", moved.y);
            Write(position, "z", moved.z);
        }
        if (node["Rotation"] is JsonObject rotation)
        {
            var turned = turn * new Quaternion(Read(rotation, "x"), Read(rotation, "y"), Read(rotation, "z"), Read(rotation, "w"));
            Write(rotation, "x", turned.x);
            Write(rotation, "y", turned.y);
            Write(rotation, "z", turned.z);
            Write(rotation, "w", turned.w);
        }
    }

    // The game leaves zero components out of what it saves.
    private static float Read(JsonObject node, string key) => node[key] is JsonValue value && value.TryGetValue<double>(out var number) ? (float)number : 0f;

    private static void Write(JsonObject node, string key, float value) => node[key] = JsonValue.Create(value);
}
