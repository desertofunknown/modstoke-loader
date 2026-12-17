// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Globalization;
using Construction;
using Construction.Utils;
using Endnight.Utilities;
using global::Sons.Atmosphere;
using global::Sons.Physics;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using TheForest.Utils;
using TheForest.World;
using UnityEngine;

namespace Modstoke.Sons.Gameplay;

/// <summary>What shelters a player from the weather.</summary>
public enum PlayerShelter : byte
{
    Open,
    /// <summary>A closed, roofed room of the player's base, as the game's own room check finds it.</summary>
    Room,
    /// <summary>A cave, where the game also counts the player as indoors.</summary>
    Cave,
    /// <summary>A mod's sealed climate, such as the spacecraft cabin (local players only).</summary>
    Sealed
}

/// <summary>Answers on the authority for a joined player the server itself knows to be in a climate of the mod's, such as
/// a pressurized cabin it simulates; false when the mod has nothing to say.</summary>
/// <remarks>Only what the server's own state shows, never the player's word: a client can't claim a warm room.</remarks>
public delegate bool ServerClimateSource(PlayerKey player, out ThermalClimate climate);

/// <summary>A player's surroundings as the authority sees them.</summary>
public readonly record struct PlayerEnvironment
{
    /// <summary>°C at the player's place, with the game's elevation and indoor rules.</summary>
    public float Ambient { get; init; }
    /// <summary>°C with heat sources: a fire's or a heater's air once the player is in it, or a mod's sealed climate.</summary>
    public float Air { get; init; }
    public bool NearHeat { get; init; }
    /// <summary>The weather's wind, 0 (still) to 1 (storm).</summary>
    public float Wind { get; init; }
    /// <summary>How open the player is to wind and rain, 0 (sheltered) to 1 (outside).</summary>
    public float Exposure { get; init; }
    /// <summary>The weather's rain wetness, 0 to 1, as it reaches the player (0 when sheltered).</summary>
    public float Rain { get; init; }
    public bool Snowing { get; init; }
    /// <summary>Wading or swimming. This machine's player as the game's own water sensor has it; a joined player swimming
    /// as their game reports, or standing at least <see cref="ServerPlayerEnvironment.WadingMetres"/> deep.</summary>
    public bool InWater { get; init; }
    /// <summary>How far under the water's surface the player's feet are, in metres; 0 out of the water.</summary>
    public float WaterDepth { get; init; }
    public bool Underwater { get; init; }
    /// <summary>Standing or sitting on a raft, as the game's own movement state has it.</summary>
    public bool OnRaft { get; init; }
    public bool OnFire { get; init; }
    /// <summary>The player holds something lit: a burning torch or weapon, a lighter, a flashlight in the hand.</summary>
    public bool Lit { get; init; }
    /// <summary>The item in the right hand; 0 for an empty hand.</summary>
    public int HeldItem { get; init; }
    /// <summary>A weapon is in hand: anything the game swings as one or fires. A light, a tool that is no weapon, food
    /// or an empty hand is not.</summary>
    public bool Armed { get; init; }
    public PlayerShelter Shelter { get; init; }
    /// <summary>The thermal provider whose climate the player is in, or null.</summary>
    public string Climate { get; init; }
    /// <summary>The game's cold and freeze thresholds for the player's body, °C.</summary>
    public float ColdAt { get; init; }
    public float FreezeAt { get; init; }
    public System.Numerics.Vector3 Position { get; init; }
    /// <summary>The player is this machine's own (single player or the listen host), read from the game directly.</summary>
    public bool Local { get; init; }
}

/// <summary>Each player's surroundings, sampled on the authority without the player's own machine.</summary>
/// <remarks>
/// Game thread only; single player and servers. The local player (single player, listen host) is read from the game's
/// own temperature fields, so heat volumes and rooms are exactly the game's. A joined player is read from the server's
/// copy: position, cave mask and swimming from the replicated state, wading from the water's depth where they stand
/// (the game replicates no wading), the temperature from the game's ambient rule at that
/// place, heat volumes by overlap, and rooms through the base's own room database once a second. What a joined
/// player's mods do on their own machine (a sealed cabin) isn't seen here.
/// </remarks>
public static class ServerPlayerEnvironment
{
    /// <summary>Water this deep or more is in water for a joined player who is not swimming. The game replicates only
    /// swimming, while this machine's player is in water from the first step into it.</summary>
    public const float WadingMetres = 0.05f;

    // The area mask bits the game's temperature update treats as indoors (caves), from PlayerStats.UpdateTemperature.
    private const int IndoorAreas = 0x7E0020;
    // The player prefab's thresholds (S4); a joined player's own aren't replicated.
    private const float ColdAtDefault = 0f, FreezeAtDefault = -10f;
    private const float SampleSeconds = 0.5f, RoomSeconds = 1f;
    private const int HitCapacity = 64, LighterItem = 413, FlashlightItem = 471;
    // The game's own items that fire or are thrown to kill: pistol, revolver, shotgun, rifle, crossbow, both bows, stun gun,
    // slingshot, grenade, molotov and time bomb.
    private static readonly int[] Ranged = { 355, 386, 358, 361, 365, 443, 360, 353, 459, 381, 388, 417 };
    private static readonly Dictionary<PlayerKey, Sample> Samples = new();
    private static int _armedItem = -1;
    private static bool _armed, _warmed;
    private static readonly List<Source> Sources = new();
    private static Il2CppStructArray<RaycastHit> _hits;
    private static Il2CppReferenceArray<Collider> _overlaps;

    private sealed class Source(string id, int priority, ServerClimateSource ask) : IDisposable
    {
        internal readonly string Id = id;
        internal readonly int Priority = priority;
        internal readonly ServerClimateSource Ask = ask;

        public void Dispose() => Sources.Remove(this);
    }

    private sealed class Sample
    {
        internal PlayerEnvironment Environment;
        internal float At = float.NegativeInfinity, RoomAt = float.NegativeInfinity;
        internal bool Room, Valid;
        internal readonly List<int> Clothing = new(), Armour = new();
    }

    /// <summary>Adds a server-side climate for joined players until the handle is disposed; the highest priority that
    /// answers counts. The local player's climate comes from <see cref="ThermalProviders"/> instead.</summary>
    /// <param name="id">Unique; start it with the mod's id.</param>
    public static IDisposable RegisterClimate(string id, int priority, ServerClimateSource source)
    {
        if (string.IsNullOrWhiteSpace(id)) throw new ArgumentException("A climate needs an id.", nameof(id));
        ArgumentNullException.ThrowIfNull(source);
        if (Sources.Exists(other => other.Id == id)) throw new ArgumentException(id + " is already registered.", nameof(id));
        var registered = new Source(id, priority, source);
        var index = Sources.FindIndex(other => other.Priority < priority);
        Sources.Insert(index < 0 ? Sources.Count : index, registered);
        return registered;
    }

    /// <summary>The player's surroundings, sampled at most twice a second. Authority only.</summary>
    public static bool TryRead(PlayerKey player, out PlayerEnvironment environment)
    {
        environment = default;
        if (!GameplayAuthority.IsAuthority || !player.IsValid || !GameRuntime.IsWorldLoaded) return false;
        var sample = Refresh(player);
        environment = sample?.Environment ?? default;
        return sample is { Valid: true };
    }

    /// <summary>Adds the players in the world now: this machine's own, and on a server every joined one.</summary>
    public static void CopyPlayers(List<PlayerKey> into)
    {
        if (into == null || !GameplayAuthority.IsAuthority) return;
        if (GameplayAuthority.TryGetLocalKey(out var local) && !into.Contains(local)) into.Add(local);
        if (!BoltNetwork.isRunning || !BoltNetwork.isServer) return;
        foreach (var joined in ServerSessions.Players)
            if (GameplayAuthority.TryGetKey(joined.Session, out var key) && !into.Contains(key)) into.Add(key);
    }

    /// <summary>Copies the clothing and armour item ids the player wears, one armour id per worn piece, with the dive gear
    /// (<see cref="Diving.WornGear"/>) among the clothing. Authority only.</summary>
    /// <remarks>A joined player's are what their game shows everyone else, as the server keeps them.</remarks>
    public static bool TryCopyWorn(PlayerKey player, List<int> clothing, List<int> armour)
    {
        ArgumentNullException.ThrowIfNull(clothing);
        ArgumentNullException.ThrowIfNull(armour);
        clothing.Clear();
        armour.Clear();
        if (!GameplayAuthority.IsAuthority || !player.IsValid || !GameRuntime.IsWorldLoaded) return false;
        var sample = Refresh(player);
        if (sample is not { Valid: true }) return false;
        clothing.AddRange(sample.Clothing);
        armour.AddRange(sample.Armour);
        Diving.AddWorn(player, clothing);
        return true;
    }

    internal static void Reset()
    {
        Samples.Clear();
        _hits = null;
        _overlaps = null;
        _warmed = false;
    }

    // Once a world, as it comes up where players can join, so the frame a player joins in does not pay for his first
    // read (2.3 ms on the rig server). A dedicated server's first loaded frame with nobody on yet takes it whole: the
    // read's code compiled two calls deep (about 270 ms) and its game calls made once where they find nothing. A listen
    // host and a server someone is already on make only the game calls. Single player runs without Bolt and skips it.
    internal static void Warm()
    {
        if (_warmed || !BoltNetwork.isRunning || !BoltNetwork.isServer
            || !GameRuntime.IsWorldStarting && !(GameplayAuthority.IsDedicated && GameRuntime.IsWorldLoaded)) return;
        _warmed = true;
        var whole = GameplayAuthority.IsDedicated && ServerSessions.Sessions.Count == 0;
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        using var timing = Modstoke.Loader.Timings.MeasureCapture("Gameplay.PlayerEnvironment.Warm");
        try
        {
            if (whole)
            {
                Warmup.Prepare(typeof(ServerPlayerEnvironment));
                foreach (var source in Sources) Warmup.Listeners(source.Ask);
            }
            var nowhere = new Vector3(0, -1000f, 0);
            InRoom(nowhere);
            HeatAt(nowhere);
            Depth(nowhere, false);
            var manager = TemperatureManager._Instance_k__BackingField;
            if (Live(manager)) manager.GetAmbientTemperature(nowhere, false);
            Weather(default);
            Modstoke.Loader.RuntimeEntryPoint.LogSource?.LogInfo("Joined players' surroundings warmed " + (whole ? "whole, with nobody on yet," : "in the game's calls only,")
                + " in " + System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds.ToString("0.0", CultureInfo.InvariantCulture) + " ms");
        }
        catch (Exception error) { GameplayRuntime.ReportHandler("player environment warm", error); }
    }

    // Every player in the world sampled now, unless sampled within the last half second.
    internal static IEnumerable<string> Lines()
    {
        var players = new List<PlayerKey>();
        CopyPlayers(players);
        foreach (var player in players) TryRead(player, out _);
        foreach (var (player, sample) in Samples)
            if (sample.Valid) yield return player + " " + Describe(sample.Environment) + ", clothing " + string.Join(",", sample.Clothing)
                + ", armour " + string.Join(",", sample.Armour);
    }

    internal static string Describe(in PlayerEnvironment e) => e.Shelter.ToString().ToLowerInvariant()
        + (e.Climate != null ? " (" + e.Climate + ")" : "") + ", ambient " + C(e.Ambient) + ", air " + C(e.Air)
        + (e.NearHeat ? " near heat" : "") + ", wind " + P(e.Wind) + " exposure " + P(e.Exposure) + ", rain " + P(e.Rain)
        + (e.Snowing ? ", snowing" : "") + (e.Underwater ? ", underwater" : e.InWater ? ", in water" : "")
        + (e.WaterDepth > 0 ? ", feet " + P(e.WaterDepth) + " m under water" : "") + (e.OnRaft ? ", on a raft" : "") + (e.OnFire ? ", on fire" : "") + (e.Lit ? ", holding a light" : "")
        + (e.Armed ? ", armed (item " + e.HeldItem + ")" : e.HeldItem > 0 ? ", holding item " + e.HeldItem : "");

    private static Sample Refresh(PlayerKey player)
    {
        var now = Time.unscaledTime;
        if (!Samples.TryGetValue(player, out var sample)) Samples[player] = sample = new Sample();
        if (now - sample.At < SampleSeconds && now >= sample.At) return sample;
        sample.At = now;
        using var timing = Modstoke.Loader.Timings.MeasureCapture("Gameplay.PlayerEnvironment");
        try
        {
            sample.Valid = GameplayAuthority.TryGetLocalKey(out var local) && local == player
                ? ReadLocal(sample) : ReadJoined(player, sample, now);
        }
        catch (Exception error)
        {
            sample.Valid = false;
            GameplayRuntime.ReportHandler("player environment", error);
        }
        return sample;
    }

    private static bool ReadLocal(Sample sample)
    {
        var stats = LocalPlayer._Stats_k__BackingField;
        var vitals = LocalPlayer._Vitals_k__BackingField;
        var transform = LocalPlayer._Transform_k__BackingField;
        if (!Live(stats) || !Live(vitals) || !Live(transform)) return false;
        // The thermal update puts its climate back after each frame, so outside it these are the game's own values; the
        // heat-source air keeps what the update last worked out, a provider's air included.
        var shelter = vitals._temperature is { WasCollected: false } temperature && temperature._interiorSpaceWarmth ? PlayerShelter.Room
            : (PlayerLocation.GetLocalPlayerAreaMask() & IndoorAreas) != 0 ? PlayerShelter.Cave : PlayerShelter.Open;
        var exposure = shelter == PlayerShelter.Open ? 1f : 0f;
        string climate = null;
        if (ThermalProviders.TryGetActive(out var provider, out var provided))
        {
            climate = provider;
            exposure = Math.Min(exposure, provided.WindExposure);
            if (provided.Sealed) shelter = PlayerShelter.Sealed;
            else if (provided.Interior && shelter == PlayerShelter.Open) shelter = PlayerShelter.Room;
        }
        var position = transform.position;
        sample.Environment = Weather(new PlayerEnvironment
        {
            Ambient = stats._ambientAirTemperature,
            Air = stats._airTemperatureFromHeatSource,
            NearHeat = stats._insideTemperatureModifierVolume || stats._currentModifiedTemperatureBlendDelta > 0.05f,
            Exposure = exposure,
            InWater = LocalPlayer.InWater,
            WaterDepth = Depth(position, shelter == PlayerShelter.Cave),
            Underwater = LocalPlayer.IsUnderwater,
            OnRaft = LocalPlayer._FpCharacter_k__BackingField is { WasCollected: false } character && character && character.standingOnRaft
                || LocalPlayer._AnimControl_k__BackingField is { WasCollected: false } animation && animation && animation.onRaft,
            OnFire = stats._isOnFire,
            Lit = LocalLit(),
            HeldItem = GameplayFeeders.HeldItem(),
            Armed = LocalArmed(),
            Shelter = shelter,
            Climate = climate,
            ColdAt = stats._coldAtTemperature,
            FreezeAt = stats._freezeAtTemperature,
            Position = new System.Numerics.Vector3(position.x, position.y, position.z),
            Local = true
        });
        sample.Clothing.Clear();
        var clothing = LocalPlayer._ClothingSystem_k__BackingField;
        var worn = Live(clothing) ? clothing.GetCurrentClothingIds() : null;
        if (worn != null)
            for (var i = 0; i < worn.Count; i++)
                if (worn[i] > 0) sample.Clothing.Add(worn[i]);
        sample.Armour.Clear();
        var slots = Live(stats._armourSystem) ? stats._armourSystem._armourSlotData : null;
        if (slots != null)
            for (var i = 0; i < slots.Count; i++)
                if (slots[i]?.ArmourPiece is { WasCollected: false } piece && piece._itemId > 0) sample.Armour.Add(piece._itemId);
        return true;
    }

    private static bool ReadJoined(PlayerKey player, Sample sample, float now)
    {
        if (!BoltNetwork.isRunning || !BoltNetwork.isServer) return false;
        PlayerHandle binding = null;
        foreach (var joined in ServerSessions.Players)
            if (GameplayAuthority.TryGetKey(joined.Session, out var key) && key == player)
            {
                binding = joined.Binding;
                break;
            }
        var entity = binding is { IsRetired: false } ? binding.Player : null;
        if (!Live(entity)) return false;
        var state = entity.GetState<IPlayerState>();
        if (state == null || state.WasCollected) return false;
        var position = entity.transform.position;
        var cave = (state.caveMask & IndoorAreas) != 0;
        if (now - sample.RoomAt >= RoomSeconds || now < sample.RoomAt)
        {
            sample.RoomAt = now;
            sample.Room = !cave && InRoom(position);
        }
        var shelter = cave ? PlayerShelter.Cave : sample.Room ? PlayerShelter.Room : PlayerShelter.Open;
        var manager = TemperatureManager._Instance_k__BackingField;
        var ambient = Live(manager) ? manager.GetAmbientTemperature(position, shelter != PlayerShelter.Open) : float.NaN;
        if (!float.IsFinite(ambient)) return false;
        var heat = HeatAt(position);
        var depth = Depth(position, cave);
        var environment = new PlayerEnvironment
        {
            Ambient = ambient,
            Air = heat ?? ambient,
            NearHeat = heat.HasValue,
            Exposure = shelter == PlayerShelter.Open ? 1f : 0f,
            InWater = state.inWater || depth >= WadingMetres,
            WaterDepth = depth,
            Underwater = state.HeadIsUnderwater,
            OnRaft = ServerWorld.TryReadPlayerMovement(binding, out var movement, out _) && movement.OnRaft,
            Lit = state.RightHandItemIsLit,
            HeldItem = state.RightHandHeldItemId,
            Armed = JoinedArmed(entity, state.RightHandHeldItemId),
            Shelter = shelter,
            ColdAt = ColdAtDefault,
            FreezeAt = FreezeAtDefault,
            Position = new System.Numerics.Vector3(position.x, position.y, position.z)
        };
        if (Climate(player, out var id, out var climate))
            environment = environment with
            {
                Air = climate.AirTemperature ?? environment.Air,
                NearHeat = false,
                Exposure = Math.Min(environment.Exposure, climate.WindExposure),
                Shelter = climate.Sealed ? PlayerShelter.Sealed : climate.Interior ? PlayerShelter.Room : environment.Shelter,
                Climate = id
            };
        sample.Environment = Weather(environment);
        sample.Clothing.Clear();
        var ids = state.PlayerClothingIds;
        if (ids != null && !ids.WasCollected)
            for (var i = 0; i < ids.Length; i++)
                if (ids[i] > 0) sample.Clothing.Add(ids[i]);
        sample.Armour.Clear();
        var armour = state.PlayerArmourIds;
        if (armour != null && !armour.WasCollected)
            for (var i = 0; i < armour.Length; i++)
                if (armour[i] > 0) sample.Armour.Add(armour[i]);
        return true;
    }

    // What the game itself replicates for a joined player as "the right hand item is lit", read for this machine's own.
    // What the game itself treats as a weapon in the hand: its melee flag for the AI, or a held object that fires.
    private static bool LocalArmed()
    {
        var inventory = LocalPlayer._Inventory_k__BackingField;
        if (!Live(inventory)) return false;
        var held = inventory.RightHandItem;
        if (held is null || held.WasCollected) return false;
        var id = held._itemID;
        if (id != _armedItem)
        {
            _armedItem = id;
            var item = held.ItemObject;
            _armed = Live(item) && (Live(item.GetComponentInChildren<global::Sons.Weapon.RangedWeaponController>(true))
                || Live(item.GetComponentInChildren<global::Sons.Weapon.GenericMeleeWeaponController>(true)));
        }
        if (_armed) return true;
        var stimuli = LocalPlayer.PlayerStimuli;
        return Live(stimuli) && stimuli.HasMeleeWeapon();
    }

    // A joined player's copy carries the game's own melee flag; what fires is known by the game's item ids, a weapon
    // item by its donor's.
    private static bool JoinedArmed(BoltEntity entity, int held)
    {
        if (WeaponItems.TryGetEntry(held, out var weapon)) held = weapon.DonorId;
        if (held > 0 && Array.IndexOf(Ranged, held) >= 0) return true;
        var setup = entity.GetComponent<global::BoltPlayerSetup>();
        var stimuli = Live(setup) ? setup._playerStimuli : null;
        return Live(stimuli) && stimuli.HasMeleeWeapon();
    }

    // The game's own depth of the sea or a lake at a place, as its AI reads its actors' (VailActor.CalcDepthInWater);
    // in a cave the sea is left out, as there.
    private static float Depth(Vector3 position, bool cave)
    {
        var depth = WaterUtilities.WorldPositionDepthInWater(position, cave);
        return float.IsFinite(depth) && depth > 0 ? depth : 0;
    }

    private static bool LocalLit()
    {
        var inventory = LocalPlayer._Inventory_k__BackingField;
        if (!Live(inventory)) return false;
        return inventory.IsWeaponBurning || GameplayFeeders.HeldItem() is LighterItem or FlashlightItem;
    }

    private static PlayerEnvironment Weather(PlayerEnvironment environment)
    {
        var weather = WeatherSystem.Instance;
        if (!Live(weather)) return environment;
        var wind = weather._windIntensity;
        var rain = weather._wetnessCurrent;
        // The weather's wetness also rises in snow; snow soaks by its own rule, so it isn't rain then.
        var snowing = weather._isSnowing;
        return environment with
        {
            Wind = float.IsFinite(wind) ? Math.Clamp(wind, 0f, 1f) : 0f,
            Rain = !snowing && float.IsFinite(rain) ? Math.Clamp(rain, 0f, 1f) * environment.Exposure : 0f,
            Snowing = snowing && environment.Exposure > 0f
        };
    }

    // The first server-side climate that answers for the player; one that throws is logged and dropped.
    private static bool Climate(PlayerKey player, out string id, out ThermalClimate climate)
    {
        id = null;
        climate = default;
        for (var i = 0; i < Sources.Count; i++)
        {
            var source = Sources[i];
            bool answered;
            try { answered = source.Ask(player, out climate); }
            catch (Exception error)
            {
                GameplayRuntime.ReportHandler("server climate " + source.Id, error);
                Sources.RemoveAt(i--);
                continue;
            }
            if (!answered) continue;
            id = source.Id;
            climate = climate with { WindExposure = Math.Clamp(float.IsFinite(climate.WindExposure) ? climate.WindExposure : 1f, 0f, 1f) };
            return true;
        }
        climate = default;
        return false;
    }

    // Whether the player stands in a warm room, in the order ConstructionWarmthProbe.LookupRoomAndWarmth looks: the
    // support the game's own cast picks under the player and its base's room database, then the structures and fake
    // inside volumes the player stands in. Read only: a fake volume's own SetIsInside is never called.
    private static bool InRoom(Vector3 position)
    {
        _hits ??= new Il2CppStructArray<RaycastHit>(HitCapacity);
        var down = new Ray(position, Vector3.down);
        var hits = Physics.SphereCastNonAlloc(down, 0.05f, _hits, 8f, Layers.PropMask, QueryTriggerInteraction.Ignore);
        if (hits > 0 && hits < HitCapacity
            && CastUtils.TryFindSupportFromHits(hits, _hits, out var index, CastUtils.Filters.StartedInsideAndForwardHits, down, null)
            && index >= 0 && index < hits && Live(_hits[index].collider)
            && RoomAt(_hits[index].collider.gameObject, position, out var warm)) return warm;
        _overlaps ??= new Il2CppReferenceArray<Collider>(HitCapacity);
        var count = Math.Min(Physics.OverlapSphereNonAlloc(position, 0.01f, _overlaps, Layers.BasicColliderMask, QueryTriggerInteraction.Collide),
            HitCapacity);
        try
        {
            for (var i = 0; i < count; i++)
            {
                var collider = _overlaps[i];
                if (!Live(collider)) continue;
                if (RoomAt(collider.gameObject, position, out warm)) return warm;
                var volume = collider.GetComponent<FakeInsideConstructionVolume>();
                if (Live(volume)) return volume._IsWarm_k__BackingField;
            }
            return false;
        }
        finally
        {
            for (var i = 0; i < count; i++) _overlaps[i] = null;
        }
    }

    // A structure's room at the position, warm when its ceiling is closed and it is sealed; false when there is none.
    private static bool RoomAt(GameObject candidate, Vector3 position, out bool warm)
    {
        warm = false;
        if (!TryGetComponentExtensions.TryGetComponentInParent<Structure>(candidate, out var structure) || !Live(structure)) return false;
        var building = structure.SuperStructure;
        if (building == null || building.WasCollected || !building.IsWithinAnyRoom(position, out var room) || room == null) return false;
        warm = room.ClosedCeiling && room.IsSealed;
        return true;
    }

    // The warmest heat volume the player stands in, as the game's temperature volumes report themselves.
    private static float? HeatAt(Vector3 position)
    {
        _overlaps ??= new Il2CppReferenceArray<Collider>(HitCapacity);
        var count = Physics.OverlapSphereNonAlloc(position + Vector3.up, 0.5f, _overlaps, Physics.AllLayers, QueryTriggerInteraction.Collide);
        float? warmest = null;
        for (var i = 0; i < Math.Min(count, HitCapacity); i++)
        {
            var collider = _overlaps[i];
            _overlaps[i] = null;
            if (!Live(collider) || !collider.isTrigger) continue;
            var volume = collider.GetComponent<TemperatureModifierVolume>();
            if (!Live(volume) || !volume.isActiveAndEnabled) continue;
            var temperature = volume._temperature;
            if (float.IsFinite(temperature) && (warmest == null || temperature > warmest)) warmest = temperature;
        }
        return warmest;
    }

    private static string C(float value) => value.ToString("0.0", CultureInfo.InvariantCulture) + " °C";

    private static string P(float value) => value.ToString("0.##", CultureInfo.InvariantCulture);

    private static bool Live(UnityEngine.Object value) => value is not null && !value.WasCollected && value;
}
