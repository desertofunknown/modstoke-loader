// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Globalization;
using Construction.Utils;
using Endnight.Utilities;
using global::Sons.Physics;
using TheForest.Utils;
using UnityEngine;

namespace Modstoke.Sons.Gameplay;

/// <summary>What kind of water a player or a point is in.</summary>
public enum WaterBody : byte
{
    None,
    Ocean,
    Lake,
    River,
    /// <summary>Water in a cave, where the game leaves the sea out.</summary>
    Cave,
    Lava,
    /// <summary>Water whose volume doesn't say what it is.</summary>
    Unknown
}

/// <summary>Where a reading's surface height came from.</summary>
public enum WaterSurface : byte
{
    None,
    /// <summary>The Crest ocean with its waves, as the game's water sensor or the Loader's ocean read samples it.</summary>
    Crest,
    /// <summary>The flat sea level, where the waves can't be read.</summary>
    SeaLevel,
    /// <summary>A lake, river or cave volume's surface.</summary>
    Volume
}

/// <summary>A player's or a point's water.</summary>
public readonly record struct WaterReading
{
    /// <summary>Wading or swimming, as the game has it.</summary>
    public bool InWater { get; init; }
    /// <summary>The game's own underwater state: its waterline point is under the surface.</summary>
    public bool HeadUnder { get; init; }
    /// <summary>Metres the waterline point is under the surface; negative above it, NaN with no surface.</summary>
    public float Depth { get; init; }
    /// <summary>Metres from the waterline point down to the bottom; NaN when nothing lies under it within 500 m.</summary>
    public float BottomDepth { get; init; }
    /// <summary>The surface's world height; NaN with no water.</summary>
    public float SurfaceHeight { get; init; }
    public WaterSurface Surface { get; init; }
    public WaterBody Body { get; init; }
    /// <summary>The waterline point: the animator root plus the game's underwater offset (1.5 m), or the point read.</summary>
    public System.Numerics.Vector3 Point { get; init; }
    public int Frame { get; init; }
}

/// <summary>Each player's water: in it, head under, depth, the bottom and the kind of water.</summary>
/// <remarks>
/// Game thread only. This machine's player is read from the game's own water sensor and underwater state once a frame,
/// with one bottom ray at most five times a second. A joined player is read on the authority twice a second from what
/// the game replicates (in water, head under) and the game's water queries at their waterline. A cave the player's game
/// reports is taken only below the island's ground. Nothing here changes the game's water state.
/// </remarks>
public static class PlayerWater
{
    /// <summary>The flat sea level of the game's ocean, used where the waves can't be read.</summary>
    public const float SeaLevel = 14f;

    private const float BottomReach = 500f, BottomSeconds = 0.2f, BottomStaleSeconds = 1f, BottomMove = 0.5f;
    private const float JoinedSeconds = 0.5f, WaterlineOffset = 1.5f;
    // How far under its surface the server must see a joined player's waterline point to call the head under when the
    // player's game says it isn't: little for a lake's exact surface, more for the sea, whose waves the server can't
    // read in the game and whose flat level a swimmer in a trough drops below.
    private const float VolumeMargin = 0.2f, SeaMargin = 1f;
    private const int RebreatherItem = 444;
    // The area mask bits the game's temperature update treats as indoors (caves), as ServerPlayerEnvironment reads them.
    private const int IndoorAreas = 0x7E0020;
    private static readonly Dictionary<int, WaterBody> Volumes = new();
    private static readonly Dictionary<PlayerKey, Joined> JoinedReadings = new();
    private static readonly List<PlayerKey> JoinedKeys = new();
    private static WaterReading _local;
    private static int _localFrame = -1;
    private static bool _localValid, _announced;
    private static WaterReading _announcedLocal;
    private static float _bottomY = float.NaN, _bottomAt = float.NegativeInfinity, _nextJoined;
    private static Vector3 _bottomFrom;
    private static int _bottomCasts;
    private static string _localVolume;

    private sealed class Joined
    {
        internal WaterReading Reading, LastAnnounced;
        internal float At = float.NegativeInfinity;
        internal bool Valid, Announced, Seen, Claimed, Rebreather, Dying;
        internal int SeenRun, CavesRefused;
        internal System.Numerics.Vector3 Position;
        internal string Name;
    }

    /// <summary>A joined player as the authority sees it for its breathing clock.</summary>
    /// <param name="HeadUnder">The server's own call: the player's game says so, or the server sees the waterline point
    /// under the surface by its margin on two samples running.</param>
    /// <param name="Rebreather">The game's replicated equipment holds a rebreather.</param>
    /// <param name="Dying">The game's replicated dying flag.</param>
    internal readonly record struct JoinedView(WaterReading Water, bool HeadUnder, bool Claimed, bool Rebreather, bool Dying,
        System.Numerics.Vector3 Position, string Name);

    /// <summary>Raised on the game thread when a player's in-water, head-under or body changes: this machine's player as
    /// it happens, joined players on the authority within half a second.</summary>
    public static event Action<PlayerKey, WaterReading> Changed;

    /// <summary>This machine's player's water, read once a frame; false with no player in the world and always on a
    /// dedicated server, whose game points its local player at a joined one.</summary>
    public static bool TryReadLocal(out WaterReading reading)
    {
        if (GameRuntime.Environment.IsDedicatedServer)
        {
            reading = default;
            return false;
        }
        var frame = Time.frameCount;
        if (frame != _localFrame)
        {
            _localFrame = frame;
            _localValid = false;
            if (GameRuntime.IsWorldLoaded)
                try { _localValid = ReadLocal(frame, out _local); }
                catch (Exception error) { GameplayRuntime.ReportHandler("water reading", error); }
        }
        reading = _local;
        return _localValid;
    }

    /// <summary>A player's water on the authority: this machine's player as <see cref="TryReadLocal"/>, a joined one as
    /// sampled within the last half second.</summary>
    public static bool TryRead(PlayerKey player, out WaterReading reading)
    {
        reading = default;
        if (!player.IsValid) return false;
        if (GameplayAuthority.TryGetLocalKey(out var local) && local == player) return TryReadLocal(out reading);
        if (!GameplayAuthority.IsAuthority || !GameRuntime.IsWorldLoaded) return false;
        var joined = Sample(player, Time.unscaledTime);
        reading = joined?.Reading ?? default;
        return joined is { Valid: true };
    }

    /// <summary>The water at a point as the game's own water queries see it, with the Crest waves where the Loader can read
    /// them. In water means the point is under a surface; the head is the point itself.</summary>
    /// <remarks>Not cached: a sphere overlap, the game's depth queries and one ray. Caves are not known at a bare point.</remarks>
    public static WaterReading At(System.Numerics.Vector3 point)
    {
        var at = new Vector3(point.X, point.Y, point.Z);
        return ReadPoint(at, at, false);
    }

    /// <summary>A joined player's latest sample (authority), taken at most half a second ago.</summary>
    internal static bool TryReadView(PlayerKey player, out JoinedView view)
    {
        view = default;
        if (!player.IsValid || !GameplayAuthority.IsAuthority || !GameRuntime.IsWorldLoaded) return false;
        var joined = Sample(player, Time.unscaledTime);
        if (joined is not { Valid: true }) return false;
        view = new JoinedView(joined.Reading, joined.Seen, joined.Claimed, joined.Rebreather, joined.Dying, joined.Position, joined.Name);
        return true;
    }

    /// <summary>Where the server's copy of a joined player stands now (authority).</summary>
    internal static bool TryReadPosition(PlayerKey player, out System.Numerics.Vector3 position)
    {
        position = default;
        var entity = Entity(player, out _);
        if (!Live(entity)) return false;
        var at = entity.transform.position;
        position = new System.Numerics.Vector3(at.x, at.y, at.z);
        return true;
    }

    internal static void Tick(float now)
    {
        if (!GameRuntime.IsWorldLoaded) return;
        if (TryReadLocal(out var local) && GameplayAuthority.TryGetLocalKey(out var key))
        {
            if (!_announced || Differs(_announcedLocal, local)) Raise(key, local);
            _announced = true;
            _announcedLocal = local;
        }
        if (now < _nextJoined || !GameplayAuthority.IsAuthority || !BoltNetwork.isRunning || !BoltNetwork.isServer) return;
        _nextJoined = now + JoinedSeconds;
        JoinedKeys.Clear();
        foreach (var player in ServerSessions.Players)
            if (GameplayAuthority.TryGetKey(player.Session, out var joinedKey)) JoinedKeys.Add(joinedKey);
        foreach (var joinedKey in JoinedKeys) Sample(joinedKey, now);
    }

    internal static void Reset()
    {
        Volumes.Clear();
        JoinedReadings.Clear();
        _localFrame = -1;
        _localValid = _announced = false;
        _bottomY = float.NaN;
        _bottomAt = float.NegativeInfinity;
        _localVolume = null;
    }

    internal static IEnumerable<string> Lines()
    {
        if (GameRuntime.Environment.IsDedicatedServer) yield return "local: none (dedicated server)";
        else if (!TryReadLocal(out var local)) yield return "local: no player in the world";
        else yield return "local: " + Describe(local) + (_localVolume != null ? ", volume " + _localVolume : "")
            + ", bottom rays " + _bottomCasts;
        foreach (var (player, joined) in JoinedReadings)
            if (joined.Valid)
                yield return player + ": " + Describe(joined.Reading) + "; head under for the server: " + (joined.Seen ? "yes" : "no")
                    + " (the player's game says " + (joined.Claimed ? "under" : "out") + ")" + (joined.Rebreather ? ", rebreather worn" : "")
                    + (joined.Dying ? ", dying" : "") + (joined.CavesRefused > 0 ? ", " + joined.CavesRefused + " cave reports above ground not taken" : "");
    }

    internal static string Describe(in WaterReading r) => (r.InWater ? "in water" : "dry") + (r.HeadUnder ? ", head under" : "")
        + ", body " + r.Body.ToString().ToLowerInvariant() + ", surface " + M(r.SurfaceHeight) + " (" + r.Surface.ToString().ToLowerInvariant()
        + "), depth " + M(r.Depth) + ", bottom " + M(r.BottomDepth) + " under the waterline point (" + M(r.Point.X) + ", "
        + M(r.Point.Y) + ", " + M(r.Point.Z) + ")";

    private static bool ReadLocal(int frame, out WaterReading reading)
    {
        reading = default;
        var animation = LocalPlayer._AnimControl_k__BackingField;
        var sensor = LocalPlayer._WaterLevelSensor_k__BackingField;
        if (!Live(animation) || !Live(sensor)) return false;
        // The game's own head point: the animator's cached root plus its underwater offset, as its swim update compares it.
        var root = animation._rootPosition;
        var point = new Vector3(root.x, root.y + animation._underWaterOffset, root.z);
        var sensed = sensor._isInWater;
        var ocean = sensed && sensor._isInOcean;
        var surface = sensed ? sensor._cachedWaterHeight : float.NaN;
        if (!float.IsFinite(surface)) surface = float.NaN;
        var cave = sensor._inCave || (PlayerLocation.GetLocalPlayerAreaMask() & IndoorAreas) != 0;
        var collider = sensed && !ocean ? sensor._lastWaterCollider : null;
        _localVolume = Live(collider) ? collider.name : null;
        var inWater = LocalPlayer.InWater || sensed && !float.IsNaN(surface) && surface > root.y;
        reading = new WaterReading
        {
            InWater = inWater,
            HeadUnder = animation._isUnderwater,
            Depth = surface - point.y,
            BottomDepth = Bottom(point, Time.unscaledTime),
            SurfaceHeight = surface,
            Surface = float.IsNaN(surface) ? WaterSurface.None : ocean ? WaterSurface.Crest : WaterSurface.Volume,
            Body = !inWater && !sensed ? WaterBody.None : ocean && !cave ? WaterBody.Ocean : Classify(collider, cave),
            Point = new System.Numerics.Vector3(point.x, point.y, point.z),
            Frame = frame
        };
        return true;
    }

    private static Joined Sample(PlayerKey player, float now)
    {
        if (!JoinedReadings.TryGetValue(player, out var joined)) JoinedReadings[player] = joined = new Joined();
        if (now - joined.At < JoinedSeconds && now >= joined.At) return joined;
        joined.At = now;
        try { joined.Valid = ReadJoined(player, joined); }
        catch (Exception error)
        {
            joined.Valid = false;
            GameplayRuntime.ReportHandler("joined water reading", error);
        }
        if (joined.Valid && (!joined.Announced || Differs(joined.LastAnnounced, joined.Reading)))
        {
            joined.Announced = true;
            joined.LastAnnounced = joined.Reading;
            Raise(player, joined.Reading);
        }
        return joined;
    }

    private static BoltEntity Entity(PlayerKey player, out PlayerHandle binding)
    {
        binding = null;
        if (!BoltNetwork.isRunning || !BoltNetwork.isServer) return null;
        foreach (var joined in ServerSessions.Players)
            if (GameplayAuthority.TryGetKey(joined.Session, out var key) && key == player)
            {
                binding = joined.Binding;
                break;
            }
        return binding is { IsRetired: false } ? binding.Player : null;
    }

    private static bool ReadJoined(PlayerKey player, Joined joined)
    {
        var entity = Entity(player, out var binding);
        if (!Live(entity)) return false;
        var state = entity.GetState<IPlayerState>();
        if (state == null || state.WasCollected) return false;
        var position = entity.transform.position;
        var point = ServerWorld.TryReadPlayerWaterline(binding, out var line, out _)
            ? new Vector3(line.Position.X, line.Position.Y, line.Position.Z) : position + Vector3.up * WaterlineOffset;
        var cave = (state.caveMask & IndoorAreas) != 0;
        // The caves lie under the island's ground, and the game leaves the sea out in them: a cave reported above the
        // ground would only hide the sea from the server.
        if (cave && ServerWorld.TryReadTerrainHeight(new System.Numerics.Vector3(point.x, point.y, point.z), out var ground, out _)
            && ground.Height < point.y)
        {
            cave = false;
            joined.CavesRefused++;
        }
        var water = ReadPoint(point, position, cave);
        var margin = water.Surface == WaterSurface.Volume ? VolumeMargin : SeaMargin;
        joined.SeenRun = water.Body != WaterBody.None && water.Depth > margin ? joined.SeenRun + 1 : 0;
        joined.Claimed = state.HeadIsUnderwater;
        // A player's game saying its head is under only costs that player air, so it is taken as it comes.
        joined.Seen = joined.Claimed || joined.SeenRun >= 2;
        joined.Dying = state.Dying != 0;
        joined.Rebreather = Holds(state.HeldItems, RebreatherItem);
        joined.Position = new System.Numerics.Vector3(position.x, position.y, position.z);
        joined.Name = state.name;
        joined.Reading = water with
        {
            // The game replicates swimming and the head; wading shows only as water over the feet.
            InWater = state.inWater || water.SurfaceHeight > position.y,
            HeadUnder = state.HeadIsUnderwater
        };
        return true;
    }

    // HeldItems is the game's packed set of equipped ids, the chest slot's rebreather among them.
    private static bool Holds(Bolt.NetworkArray_Integer items, int id)
    {
        if (items == null || items.WasCollected) return false;
        for (var i = 0; i < items.Length; i++)
            if (items[i] == id) return true;
        return false;
    }

    // The water is asked for at the query point (a joined player's feet, so a swimmer with his head out is in it) and
    // measured against the waterline point.
    private static WaterReading ReadPoint(Vector3 point, Vector3 query, bool cave)
    {
        // The game's own depth queries, as its AI reads its actors': with the sea and without it, so a lake under the sea
        // level is told apart from the sea.
        var all = WaterUtilities.WorldPositionDepthInWater(query, cave);
        var volume = WaterUtilities.WorldPositionDepthInWater(query, true);
        all = float.IsFinite(all) && all > 0 ? all : 0f;
        volume = float.IsFinite(volume) && volume > 0 ? volume : 0f;
        var surface = float.NaN;
        var from = WaterSurface.None;
        var body = WaterBody.None;
        if (volume > 0)
        {
            surface = query.y + volume;
            from = WaterSurface.Volume;
            body = Classify(VolumeAt(query), cave);
        }
        else if (all > 0)
        {
            body = WaterBody.Ocean;
            if (ServerWorld.TryReadOceanHeight(new System.Numerics.Vector3(query.x, query.y, query.z), 0f, out var wave, out _))
            {
                surface = wave.Height;
                from = WaterSurface.Crest;
            }
            else
            {
                var sea = WaterUtilities.GetSeaLevel();
                surface = float.IsFinite(sea) && sea > -1000f ? sea : SeaLevel;
                from = WaterSurface.SeaLevel;
            }
        }
        var bottom = Physics.Raycast(point, Vector3.down, out var hit, BottomReach, GroundMask, QueryTriggerInteraction.Ignore)
            ? point.y - hit.point.y : float.NaN;
        return new WaterReading
        {
            InWater = body != WaterBody.None,
            HeadUnder = body != WaterBody.None && surface > point.y,
            Depth = surface - point.y,
            BottomDepth = bottom,
            SurfaceHeight = surface,
            Surface = from,
            Body = body,
            Point = new System.Numerics.Vector3(point.x, point.y, point.z),
            Frame = Time.frameCount
        };
    }

    // The bottom's height is kept between rays, so the depth to it follows the player up and down every frame; a new ray
    // is cast after half a metre across (at most five a second) or once a second.
    private static float Bottom(Vector3 point, float now)
    {
        var dx = point.x - _bottomFrom.x;
        var dz = point.z - _bottomFrom.z;
        var moved = dx * dx + dz * dz > BottomMove * BottomMove;
        if (now < _bottomAt || now - _bottomAt >= BottomStaleSeconds || moved && now - _bottomAt >= BottomSeconds)
        {
            _bottomAt = now;
            _bottomFrom = point;
            _bottomCasts++;
            _bottomY = Physics.Raycast(point, Vector3.down, out var hit, BottomReach, GroundMask, QueryTriggerInteraction.Ignore)
                ? hit.point.y : float.NaN;
        }
        return point.y - _bottomY;
    }

    private static int GroundMask => Layers.TerrainMask | Layers.ObjectsAndSceneryMask;

    // The volumes carry no kind of water; their names and their parents' do (_LakePLavaZone_, SwimVolume, stream pieces),
    // so each volume is named once and remembered for the world.
    private static WaterBody Classify(Collider volume, bool cave)
    {
        var named = WaterBody.Unknown;
        if (Live(volume))
        {
            var id = volume.GetInstanceID();
            if (!Volumes.TryGetValue(id, out named)) Volumes[id] = named = Named(volume.transform);
        }
        return named == WaterBody.Lava ? named : cave ? WaterBody.Cave : named;
    }

    private static WaterBody Named(Transform transform)
    {
        for (var level = 0; Live(transform) && level < 4; level++, transform = transform.parent)
        {
            var name = transform.name;
            if (Has(name, "lava")) return WaterBody.Lava;
            if (Has(name, "river") || Has(name, "stream") || Has(name, "creek") || Has(name, "waterfall")) return WaterBody.River;
            if (Has(name, "lake") || Has(name, "pond")) return WaterBody.Lake;
            if (Has(name, "cave")) return WaterBody.Cave;
        }
        return WaterBody.Unknown;
    }

    private static Collider VolumeAt(Vector3 point)
    {
        var hits = Physics.OverlapSphere(point, 0.1f, WaterUtilities.WaterMask, QueryTriggerInteraction.Collide);
        if (hits == null) return null;
        for (var i = 0; i < hits.Length; i++)
            if (Live(hits[i]) && !Live(hits[i].GetComponent<IsOcean>())) return hits[i];
        return null;
    }

    private static bool Differs(in WaterReading a, in WaterReading b) => a.InWater != b.InWater || a.HeadUnder != b.HeadUnder || a.Body != b.Body;

    private static void Raise(PlayerKey player, WaterReading reading)
    {
        var handlers = Changed;
        if (handlers == null) return;
        foreach (Action<PlayerKey, WaterReading> handler in handlers.GetInvocationList())
        {
            try { handler(player, reading); }
            catch (Exception error) { GameplayRuntime.ReportHandler("water changed", error); }
        }
    }

    private static bool Has(string text, string part) => text != null && text.Contains(part, StringComparison.OrdinalIgnoreCase);

    private static string M(float value) => float.IsNaN(value) ? "none" : value.ToString("0.00", CultureInfo.InvariantCulture);

    private static bool Live(UnityEngine.Object value) => value is not null && !value.WasCollected && value;
}
