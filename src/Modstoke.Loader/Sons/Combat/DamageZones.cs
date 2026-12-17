// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using Modstoke.Loader;
using Modstoke.Sons.Gameplay;
using Modstoke.Sons.Npc;
using global::Sons.Ai.Vail;
using global::Sons.Weapon;
using global::Sons.Wearable.Armour;
using TheForest.Utils;

namespace Modstoke.Sons.Combat;

/// <summary>Where on a body a hit landed, from the actor's damage node.</summary>
public enum DamageZone : byte
{
    Unknown,
    Head,
    Neck,
    UpperTorso,
    LowerTorso,
    Arm,
    Leg,
    Armour
}

/// <summary>What a zone does to a player's hit.</summary>
/// <param name="Projectile">Factor on the node's own projectile multiplier (the game's, after blunt for non-lethal rounds and
/// sharp for spears); 0 or 1 keeps the game's damage.</param>
/// <param name="Stagger">Scale on the damage the actor's stagger locations count.</param>
/// <param name="Limp">Seconds of the Injured status a projectile hit adds; 0 for none.</param>
/// <param name="Knockdown">Heavy rounds (slug, rifle, spear, bolt) knock the actor down.</param>
/// <param name="PopArmour">A projectile on this zone's armour plate breaks it off at once.</param>
public readonly record struct ZoneEffect(float Projectile, float Stagger = 1, float Limp = 0, bool Knockdown = false, bool PopArmour = false);

internal enum RemoteZones : byte
{
    None,
    Applies,
    Grace
}

/// <summary>One family of actors: which damage nodes are which zone, and what each zone does.</summary>
/// <param name="Actors">The game's actor type ids (VailActorTypeId) the table covers.</param>
/// <param name="Nodes">Exact node names from the survey; these win over <paramref name="Match"/>.</param>
/// <param name="Match">Case-insensitive name fragments in order; the first that a node name contains decides.</param>
public sealed record ZoneTable(string Id, IReadOnlyList<int> Actors, IReadOnlyDictionary<DamageZone, ZoneEffect> Zones,
    IReadOnlyDictionary<string, DamageZone> Nodes, IReadOnlyList<KeyValuePair<string, DamageZone>> Match);

/// <summary>Damage zones per actor type and node, as mods describe them, and the survey that names the nodes.</summary>
/// <remarks>
/// A node no table names, a zone a table names but doesn't describe, and every node of an actor type no table covers
/// keep the game's own multipliers: mutants stay native until their nodes are surveyed. Armour plates are the Armour zone
/// whatever their name. Zone factors apply to this machine's own shots while <see cref="Enabled"/>, which the owning mod
/// sets from its world rule (on a joined client only once the server has accepted its zone tables). The authority prices a
/// remote shot with the zone only for a connection it marked with <see cref="SetRemote"/>; every other sender is priced
/// at the game's own multiplier. Game thread only.
/// </remarks>
public static class DamageZones
{
    /// <summary>
    /// The actor type a zone table names for players' bodies. Another player's shot prices the nodes of a joined player's
    /// copy with it, which is how the game prices that shot before it sends the hit to the player it struck.
    /// </summary>
    public const int PlayerActor = -1;
    internal const string SurveyFile = "combat-zones-survey.txt";
    private const int CacheLimit = 4096;
    private static readonly Dictionary<string, ZoneTable[]> ByOwner = new(StringComparer.Ordinal);
    private static readonly Dictionary<int, ZoneTable> ByActor = new();
    // Node instance id to its zone; filled on a node's first hit, so later hits don't read its name.
    private static readonly Dictionary<int, Resolved> Nodes = new();
    // Joined players whose game applies the zones, by connection; a withdrawn one keeps a grace period, so shots already
    // on their way when the rule changes are not taken for inflated ones.
    private static readonly Dictionary<uint, long> Remote = new();
    private const long GraceMs = 3000;
    private static bool _enabled;

    private readonly struct Resolved(int typeId, DamageZone zone, ZoneEffect effect, bool covered)
    {
        internal readonly int TypeId = typeId;
        internal readonly DamageZone Zone = zone;
        internal readonly ZoneEffect Effect = effect;
        internal readonly bool Covered = covered;
    }

    /// <summary>Whether zone damage applies to this machine's own projectile hits and to the authority's judgement.</summary>
    public static bool Enabled
    {
        get => _enabled;
        set
        {
            if (_enabled == value) return;
            _enabled = value;
            if (value) CombatHooks.InstallAttacker();
        }
    }

    public static int TableCount => ByActor.Count;

    /// <summary>Marks a joined player's connection as applying (or no longer applying) the zones to its own shots. Authority.</summary>
    public static void SetRemote(uint connection, bool applies)
    {
        if (connection == 0) return;
        if (applies) Remote[connection] = long.MaxValue;
        else if (Remote.ContainsKey(connection)) Remote[connection] = Math.Min(Remote[connection], Environment.TickCount64 + GraceMs);
    }

    /// <summary>Withdraws every joined player's zones, as when the rule or the tables change. Authority.</summary>
    public static void ClearRemote()
    {
        var until = Environment.TickCount64 + GraceMs;
        foreach (var connection in new List<uint>(Remote.Keys))
            if (Remote[connection] > until) Remote[connection] = until;
    }

    // How a remote shot is priced: with the zone for a marked connection, with the larger of zone and game while one is
    // being withdrawn, else as the game prices it.
    internal static RemoteZones ForRemote(uint connection)
    {
        if (!Remote.TryGetValue(connection, out var until)) return RemoteZones.None;
        if (until == long.MaxValue) return RemoteZones.Applies;
        if (Environment.TickCount64 < until) return RemoteZones.Grace;
        Remote.Remove(connection);
        return RemoteZones.None;
    }

    // Drops connections that are gone; the live set comes from the once-a-second sweep.
    internal static void Retain(HashSet<uint> live)
    {
        if (Remote.Count == 0) return;
        foreach (var connection in new List<uint>(Remote.Keys))
            if (!live.Contains(connection)) Remote.Remove(connection);
    }

    internal static void ResetRemote() => Remote.Clear();

    /// <summary>Replaces the tables an owner set before. Fails, changing nothing, when an actor type is another owner's.</summary>
    public static bool TrySet(string owner, IReadOnlyList<ZoneTable> tables, out string problem)
    {
        ArgumentNullException.ThrowIfNull(tables);
        problem = null;
        if (string.IsNullOrWhiteSpace(owner)) throw new ArgumentException("Zone tables need an owner.", nameof(owner));
        foreach (var table in tables)
            foreach (var actor in table.Actors)
                if (ByActor.TryGetValue(actor, out var other) && !Owns(owner, other))
                {
                    problem = "actor type " + actor + " already has the zone table " + other.Id;
                    return false;
                }
        ByOwner[owner] = [.. tables];
        Rebuild();
        return true;
    }

    public static void Clear(string owner)
    {
        if (ByOwner.Remove(owner)) Rebuild();
    }

    /// <summary>The zone a node name has for an actor type; false when no table covers the type or none names the node.</summary>
    public static bool TryFind(int actorTypeId, string nodeName, out DamageZone zone, out ZoneEffect effect)
    {
        zone = DamageZone.Unknown;
        effect = default;
        if (!ByActor.TryGetValue(actorTypeId, out var table)) return false;
        var named = Classify(table, nodeName);
        if (named == DamageZone.Unknown || !table.Zones.TryGetValue(named, out effect)) return false;
        zone = named;
        return true;
    }

    public static DamageZone Classify(ZoneTable table, string nodeName)
    {
        if (string.IsNullOrEmpty(nodeName)) return DamageZone.Unknown;
        if (table.Nodes.TryGetValue(nodeName, out var exact)) return exact;
        foreach (var (fragment, zone) in table.Match)
            if (nodeName.Contains(fragment, StringComparison.OrdinalIgnoreCase)) return zone;
        return DamageZone.Unknown;
    }

    // The zone of a node on an actor of the given type, from the cache after its first hit. Covered is false for a node
    // whose actor type no table covers.
    internal static DamageZone Of(DamageNode node, int typeId, out ZoneEffect effect, out bool covered)
    {
        var key = node.GetInstanceID();
        if (!Nodes.TryGetValue(key, out var found) || found.TypeId != typeId)
        {
            if (Nodes.Count >= CacheLimit) Nodes.Clear();
            found = Resolve(node, typeId);
            Nodes[key] = found;
        }
        effect = found.Effect;
        covered = found.Covered;
        return found.Zone;
    }

    // The attacker's side knows the node, not the actor: its actor is found once per node and kept with the zone. A node
    // under another player's copy is a player's.
    internal static DamageZone OfLocal(DamageNode node, out ZoneEffect effect, out int typeId)
    {
        var key = node.GetInstanceID();
        if (!Nodes.TryGetValue(key, out var found))
        {
            if (Nodes.Count >= CacheLimit) Nodes.Clear();
            var actor = node.GetComponentInParent<VailActor>();
            found = Resolve(node, actor is null || actor.WasCollected || !actor ? OfPlayer(node) : (int)actor._id);
            Nodes[key] = found;
        }
        effect = found.Effect;
        typeId = found.TypeId;
        return found.Zone;
    }

    private static int OfPlayer(DamageNode node)
    {
        var setup = node.GetComponentInParent<BoltPlayerSetup>();
        return setup is null || setup.WasCollected || !setup ? 0 : PlayerActor;
    }

    // A player's zone is the limb the round entered, not the node it struck: every node of a player is one Body.
    internal static DamageZone OfPlayerAt(DamageNode node, UnityEngine.Vector3 point, UnityEngine.Vector3 path, out ZoneEffect effect)
    {
        effect = default;
        if (!ByActor.TryGetValue(PlayerActor, out var table)) return DamageZone.Unknown;
        var zone = PlayerBodyZones.At(node.GetComponentInParent<BoltPlayerSetup>(), point, path);
        if (zone != DamageZone.Unknown && table.Zones.TryGetValue(zone, out effect)) return zone;
        effect = default;
        return DamageZone.Unknown;
    }

    // A zone the table names but doesn't describe stays native, as an unnamed node does.
    private static Resolved Resolve(DamageNode node, int typeId)
    {
        if (!ByActor.TryGetValue(typeId, out var table)) return new Resolved(typeId, DamageZone.Unknown, default, false);
        var zone = node._isArmour ? DamageZone.Armour : Classify(table, node._name);
        return zone != DamageZone.Unknown && table.Zones.TryGetValue(zone, out var effect)
            ? new Resolved(typeId, zone, effect, true)
            : new Resolved(typeId, DamageZone.Unknown, default, true);
    }

    private static bool Owns(string owner, ZoneTable table)
        => ByOwner.TryGetValue(owner, out var tables) && Array.IndexOf(tables, table) >= 0;

    private static void Rebuild()
    {
        ByActor.Clear();
        Nodes.Clear();
        foreach (var tables in ByOwner.Values)
            foreach (var table in tables)
                foreach (var actor in table.Actors)
                    ByActor[actor] = table;
    }

    internal static ServerHostReply Command(string[] args)
    {
        if (args.Length > 0 && args[0] == "survey") return Survey();
        if (args.Length > 0 && args[0] == "body") return Bodies();
        if (args.Length > 0 && args[0] == "armour") return Dress(args);
        if (args.Length > 0 && args[0] != "list") return ServerHostReply.Fail("invalid-arguments", "combat.zones [list | survey | body | armour <npc id> [tier 0-4]]");
        var lines = new List<string> { "zones " + (_enabled ? "on" : "off") + ", " + ByActor.Count + " actor types covered, " + Nodes.Count + " nodes seen, "
            + Remote.Count + " joined player(s) applying them" };
        foreach (var (owner, tables) in ByOwner)
            foreach (var table in tables)
                lines.Add(owner + " " + table.Id + ": actors " + string.Join(",", table.Actors) + "; " + string.Join(", ",
                    EnumerateZones(table)));
        return ServerHostReply.Ok(null, string.Join("\n", lines));
    }

    private static IEnumerable<string> EnumerateZones(ZoneTable table)
    {
        foreach (var (zone, effect) in table.Zones)
            yield return zone + " x" + (effect.Projectile > 0 ? F(effect.Projectile) : "1") + (effect.Stagger != 1 ? " stagger x" + F(effect.Stagger) : "")
                + (effect.Limp > 0 ? " limp " + F(effect.Limp) + "s" : "") + (effect.Knockdown ? " knockdown" : "") + (effect.PopArmour ? " pops" : "");
    }

    // The player bodies this machine can read, limb by limb, as another player's shot is zoned on them.
    private static ServerHostReply Bodies()
    {
        var text = new StringBuilder();
        var local = LocalPlayer.Transform;
        if (local is not null && !local.WasCollected && local) PlayerBodyZones.Describe(text, "this machine's own body", local);
        var copies = 0;
        foreach (var player in AiPlayers.All)
        {
            var setup = player.Setup;
            if (setup is null || setup.WasCollected || !setup) continue;
            PlayerBodyZones.Describe(text, "joined player copy " + ++copies, setup);
        }
        if (text.Length == 0) return ServerHostReply.Fail("unavailable", "No player body is loaded.");
        text.Insert(0, ByActor.ContainsKey(PlayerActor) ? "player zone table loaded\n" : "no player zone table, so player hits keep the game's damage\n");
        return ServerHostReply.Ok(null, text.ToString().TrimEnd());
    }

    // For a test of rounds against armour: a live creature dressed in one of the game's armour tiers (0 takes it off), as
    // the game dresses one by level and season, on the authority; without a tier, the plates it wears.
    private static ServerHostReply Dress(string[] args)
    {
        var tier = -1;
        if (args.Length is < 2 or > 3 || !int.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out var id)
            || args.Length == 3 && (!int.TryParse(args[2], NumberStyles.None, CultureInfo.InvariantCulture, out tier) || tier > 4))
            return ServerHostReply.Fail("invalid-arguments", "combat.zones armour <npc id> [tier 0-4]");
        if (!GameplayAuthority.IsAuthority) return ServerHostReply.Fail("unavailable", "Armour is dressed on the authority: run it on the host.");
        var actor = NpcDirectory.FindActor(id);
        if (actor is null || actor.WasCollected || !actor) return ServerHostReply.Fail("not-found", "npc " + id + " isn't near a player.");
        var system = actor._armorSystem;
        var armour = system is null || system.WasCollected || !system ? null : system.TryCast<NpcArmourSystem>();
        if (armour is null) return ServerHostReply.Fail("unavailable", "npc " + id + " wears no armour of the game's.");
        // The tier's pieces go on in a later frame, so the plates are listed by a second call.
        if (tier >= 0)
        {
            armour.SetCurrentTier((NpcArmourSystem.Tier)tier, actor._worldSimUniqueId);
            return ServerHostReply.Ok(null, "npc " + id + " is dressed in armour tier " + tier + "; combat.zones armour " + id + " lists its plates.");
        }
        var plates = new List<string>();
        // The plates sit on the armour pieces the tier shows, each over the node it covers.
        foreach (var plate in actor.GetComponentsInChildren<DamageNode>(false))
            if (plate._isArmour)
                plates.Add(plate._name + (plate._parentDamageNode is { WasCollected: false } under && under ? " over " + under._name : "")
                    + " (" + plate._breakAmount.ToString("0.##", CultureInfo.InvariantCulture) + " to break" + (plate._isBroken ? ", broken)" : ")"));
        return ServerHostReply.Ok(null, "npc " + id + " wears armour tier " + (int)armour.CurrentTier + ": " + (plates.Count == 0 ? "no plates" : string.Join(", ", plates)));
    }

    // Every actor type's prefab from the world's pools, then the live actors near players, which carry the armour the
    // game dresses them in. Read once on demand; nothing here runs during play.
    private static ServerHostReply Survey()
    {
        var sim = VailWorldSimulation._instance;
        var pools = sim is null || sim.WasCollected || !sim ? null : sim._actorPools;
        var byType = pools is null || pools.WasCollected || !pools ? null : pools._poolsByType;
        if (byType is null || byType.WasCollected) return ServerHostReply.Fail("unavailable", "No world is loaded, so there are no actors to survey.");
        var text = new StringBuilder();
        text.Append("# Damage nodes per actor type, ").Append(DateTime.UtcNow.ToString("u", CultureInfo.InvariantCulture))
            .Append(". Columns: node id, name, map, multipliers projectile/blunt/sharp/explosive/blocking, absorption, break, flags, ")
            .Append("parent > child, audio, and the zone the loaded tables give it with its factor on the node's projectile multiplier.\n");
        int types = 0, nodes = 0, live = 0;
        for (var i = 0; i < byType.Count; i++)
        {
            var pool = byType[i];
            var prefab = pool is null || pool.WasCollected ? null : pool.prefab;
            if (prefab is null || prefab.WasCollected || !prefab) continue;
            types++;
            text.Append("\n== ").Append(pool.id).Append(" (").Append((int)pool.id).Append(", ").Append(NpcDirectory.KindOf((int)pool.id))
                .Append("), prefab ").Append(prefab.name).Append('\n');
            nodes += Actor(text, prefab, (int)pool.id);
        }
        foreach (var tracked in NpcDirectory.Followed)
        {
            var actor = tracked.Actor;
            if (actor is null || actor.WasCollected || !actor) continue;
            live++;
            CombatEvidence.TryHealth(actor, out var health);
            text.Append("\n== live ").Append((VailActorTypeId)tracked.TypeId).Append(" (").Append(tracked.TypeId).Append("), npc ").Append(tracked.Id)
                .Append(", health ").Append(F(health)).Append(", knockdown ").Append(actor._knockdownEnabled ? "on" : "off").Append('\n');
            nodes += Actor(text, actor, tracked.TypeId);
        }
        // Players: this machine's own body and, on a server, each joined player's copy, which is what another player's
        // shot meets.
        var players = 0;
        var stats = LocalPlayer.Stats;
        if (stats is not null && !stats.WasCollected && stats)
        {
            players++;
            text.Append("\n== player: this machine's own body\n");
            nodes += Player(text, stats._damageController, stats.transform);
        }
        foreach (var player in AiPlayers.All)
        {
            var setup = player.Setup;
            if (setup is null || setup.WasCollected || !setup) continue;
            players++;
            text.Append("\n== player: a joined player's copy\n");
            nodes += Player(text, setup._damageController, setup.transform);
        }
        var path = Path.Combine(LoaderPaths.UserDataDirectory, SurveyFile);
        try
        {
            Directory.CreateDirectory(LoaderPaths.UserDataDirectory);
            File.WriteAllText(path, text.ToString());
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return ServerHostReply.Fail("write-failed", path + ": " + error.Message);
        }
        return ServerHostReply.Ok(null, types + " actor types, " + live + " live actors and " + players + " player bodies, " + nodes
            + " damage nodes written to " + path);
    }

    private static int Actor(StringBuilder text, VailActor actor, int typeId)
    {
        var controller = actor._damageController;
        var list = controller is null || controller.WasCollected || !controller ? null : controller._damageNodes;
        if (list is null || list.WasCollected)
        {
            text.Append("  no damage controller\n");
            return 0;
        }
        for (var i = 0; i < list.Count; i++)
        {
            var node = list[i];
            if (node is null || node.WasCollected || !node) continue;
            Node(text, node, typeId);
            // The plate the game dressed the node in, which the controller's own list leaves out.
            if (node._childDamageNode is { WasCollected: false } plate && plate && plate._isArmour && !list.Contains(plate)) Node(text, plate, typeId);
        }
        var stagger = actor._staggerController;
        var locations = stagger is null || stagger.WasCollected || !stagger ? null : stagger._locations;
        if (locations is not null && !locations.WasCollected)
            for (var i = 0; i < locations.Count; i++)
            {
                var location = locations[i];
                if (location is null || location.WasCollected) continue;
                text.Append("  stagger ").Append(location._name).Append(" at ").Append(F(location._damageToStagger)).Append(':');
                var members = location._damageNodes;
                if (members is not null && !members.WasCollected)
                    for (var m = 0; m < members.Length; m++)
                        text.Append(' ').Append(members[m] is { WasCollected: false } member && member ? member._name : "-");
                text.Append('\n');
            }
        return list.Count;
    }

    // A player's nodes, each with its collider: the kind, the height of its middle above the player's feet and its size.
    private static int Player(StringBuilder text, DamageController controller, UnityEngine.Transform root)
    {
        var list = controller is null || controller.WasCollected || !controller ? null : controller._damageNodes;
        if (list is null || list.WasCollected)
        {
            text.Append("  no damage controller\n");
            return 0;
        }
        var feet = root is null || root.WasCollected || !root ? 0f : root.position.y;
        for (var i = 0; i < list.Count; i++)
        {
            var node = list[i];
            if (node is null || node.WasCollected || !node) continue;
            Node(text, node, PlayerActor);
            var collider = node.GetComponent<UnityEngine.Collider>();
            if (collider is null || collider.WasCollected || !collider)
            {
                text.Append("    no collider on ").Append(node.name).Append('\n');
                continue;
            }
            var bounds = collider.bounds;
            text.Append("    ").Append(collider.GetIl2CppType().Name).Append(" on ").Append(node.name).Append(", ")
                .Append(collider.enabled ? "on" : "off").Append(", middle ").Append(F(bounds.center.y - feet)).Append(" m up, size ")
                .Append(F(bounds.size.x)).Append(" x ").Append(F(bounds.size.y)).Append(" x ").Append(F(bounds.size.z))
                .Append(", layer ").Append(collider.gameObject.layer).Append('\n');
        }
        return list.Count;
    }

    private static void Node(StringBuilder text, DamageNode node, int typeId)
    {
        var map = node._nodeMap;
        var parent = node._parentDamageNode;
        var child = node._childDamageNode;
        var zone = ByActor.TryGetValue(typeId, out var table) ? node._isArmour ? DamageZone.Armour : Classify(table, node._name) : DamageZone.Unknown;
        if (table != null && zone != DamageZone.Unknown && !table.Zones.ContainsKey(zone)) zone = DamageZone.Unknown;
        text.Append("  ").Append(node.GetId()).Append(' ').Append(node._name).Append(" | ").Append(map is { WasCollected: false } m && m ? m.name : "-")
            .Append(" | ").Append(F(node._damageMultiplierProjectile)).Append('/').Append(F(node._damageMultiplierBlunt)).Append('/')
            .Append(F(node._damageMultiplierSharp)).Append('/').Append(F(node._damageMultiplierExplosive)).Append('/').Append(F(node._damageMultiplierBlocking))
            .Append(" | absorb ").Append(F(node._damageAbsorptionAmount))
            .Append(" | break ").Append(node._useBreak ? F(node._breakAmount) + (node._takeDamageAfterBreak ? " then damage" : "") : "-")
            .Append(" |").Append(node._isArmour ? " armour" : "").Append(node._canBlock ? " block" : "").Append(node._isBroken ? " broken" : "")
            .Append(node._updateImpactDamage ? " passes on" : "")
            .Append(" | ").Append(parent is { WasCollected: false } p && p ? p._name : "-").Append(" > ").Append(child is { WasCollected: false } c && c ? c._name : "-")
            .Append(" | ").Append(node._impactAudioMaterial)
            .Append(" | ").Append(table == null ? "native (no table)" : typeId == PlayerActor ? "zoned by the limb the round enters"
                : zone == DamageZone.Unknown ? "native (unnamed)" : zone.ToString());
        if (table != null && zone != DamageZone.Unknown && table.Zones.TryGetValue(zone, out var effect) && effect.Projectile > 0)
            text.Append(" x").Append(F(effect.Projectile)).Append(" of the node's");
        text.Append('\n');
    }

    private static string F(float value) => value.ToString("0.###", CultureInfo.InvariantCulture);
}
