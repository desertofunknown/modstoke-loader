// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Ballistics;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using Modstoke.Loader;
using Sons.Items.Core;
using TheForest.Utils;
using UnityEngine;
using GameMaterial = Ballistics.BallisticMaterial;
using Object = UnityEngine.Object;

namespace Modstoke.Sons.Combat;

/// <summary>How a round flies, in real units.</summary>
/// <param name="MuzzleSpeed">Metres a second leaving the muzzle.</param>
/// <param name="SpeedAt100">Metres a second 100 m out. With the muzzle speed it sets the drag, as the game flies it: the
/// speed falls by e^-kx over x metres.</param>
/// <param name="Mass">Kilograms; for buckshot, one pellet.</param>
/// <param name="Diameter">Metres.</param>
public readonly record struct RoundBallistics(float MuzzleSpeed, float SpeedAt100, float Mass, float Diameter)
{
    internal bool Valid => float.IsFinite(MuzzleSpeed) && MuzzleSpeed > 0 && float.IsFinite(SpeedAt100) && SpeedAt100 > 0
        && SpeedAt100 <= MuzzleSpeed && float.IsFinite(Mass) && Mass > 0 && float.IsFinite(Diameter) && Diameter > 0;
}

/// <summary>What a surface does to a round that enters it.</summary>
/// <param name="Resistance">Joules a metre it takes from a round of a 9 mm's frontal area; a round of another calibre
/// loses in proportion to its own area, so how far it gets in goes with its mass over its area and its speed squared.
/// Infinity stops every round at the surface, and then it never glances off: the game rolls for a ricochet only on a
/// surface a round has failed to pass through, so a hard one that should throw rounds off takes a huge finite value.</param>
/// <param name="RicochetHeadOn">The chance of glancing off when the round meets the surface square on.</param>
/// <param name="RicochetGrazing">The chance when it skims the surface; between the two it rises with the square of the
/// angle, as the game has it, times the round's own ricochet scale (none for buckshot).</param>
public readonly record struct SurfaceBallistics(float Resistance, float RicochetHeadOn = 0, float RicochetGrazing = 0)
{
    internal bool Valid => !float.IsNaN(Resistance) && Resistance >= 0 && Chance(RicochetHeadOn) && Chance(RicochetGrazing);

    private static bool Chance(float value) => float.IsFinite(value) && value is >= 0 and <= 1;
}

/// <summary>
/// The game's own bullet simulation with honest numbers: each round's speed, drag and penetration, each surface's
/// resistance and ricochet, and damage that follows the speed a round still has when it lands.
/// </summary>
/// <remarks>
/// The game flies rounds with the Bullet Ballistics package (<c>BulletHandler</c>): drag of air density x the round's
/// <c>precalculatedDrag</c> x speed squared, gravity, and inside a surface a loss of the material's
/// <c>energyLossPerUnit</c> a metre from the round's half m v squared, stopping it at none. As shipped every solid
/// surface stops every round and drag is a twelfth of a real rifle bullet's. One owner holds a claim; its rounds and
/// surfaces are written to the game's own assets and the values they had are put back when it clears or lets go, so
/// a vanilla rule is one call away. Each machine flies its own player's rounds, so every player's game applies the
/// claim of the world's rule; a dedicated server applies it too, so what it reads of a round (ServerWorld's ballistic
/// snapshots) is what players fly. Game thread only.
/// </remarks>
public static class BallisticTuning
{
    // A 9 mm round's frontal area: the surfaces' resistance is given for it.
    private const float ReferenceArea = MathF.PI * .009f * .009f / 4;
    // The game's own drag constant: precalculatedDrag = pi/8 x diameter squared x drag coefficient / weight.
    private const float DragShape = MathF.PI / 8;
    // A round does all its damage while it keeps nine tenths of its muzzle speed, so a hit at fighting range takes what
    // the game tuned its creatures and walls to (one round still breaks what one round broke); beyond, its share follows
    // the speed it kept, down to a tenth.
    private const float DamageFullSpeed = .9f, DamageFloor = .1f;
    // While a round the claim sets has no item yet (a mod adds it later), the claim looks again this often.
    private const float RetrySeconds = 2;
    // How far ahead of a local round, in its own flight time, surfaces without a material are looked for: a fresh round
    // from the muzzle, and each frame twice the frame (whether the game's step comes before or after ours).
    private const float FirstLook = .1f, FramesAhead = 2;
    // Colliders already looked at are skipped until this many have been, then looked at afresh.
    private const int CheckedLimit = 4096;

    private sealed class RoundBefore
    {
        internal BulletInfo Info = null!;
        internal float Speed, Weight, Diameter, Drag, Precalculated;
    }

    private sealed class SurfaceBefore
    {
        internal GameMaterial Material = null!;
        internal float Loss, Min, Max;
        internal bool Stop;
    }

    private struct Flight
    {
        internal Vector3 Position, Velocity, Muzzle;
    }

    private static readonly Dictionary<IntPtr, RoundBefore> Rounds = new();
    // The rounds the held gun's barrel speeds up or slows, with the speed each had before; and that gun.
    private static readonly List<(BulletInfo Info, float Speed)> Barrel = new();
    private static int _barrelGun;
    private static readonly Queue<string> Followed = new();
    private static readonly Il2CppStructArray<RaycastHit> Between = new(16);
    private static List<Flight> _flights = new(), _flightsNext = new();
    private static bool[] _matched = new bool[16];
    private static float _followUntil;
    private static readonly Dictionary<IntPtr, SurfaceBefore> Surfaces = new();
    // The claim's own materials for surfaces the game leaves without one, the colliders given them and those already
    // looked at.
    private static readonly Dictionary<string, GameMaterial> Made = new(StringComparer.Ordinal);
    private static readonly List<BallisticObject> Tagged = new();
    // What rounds meet where the game gives a trigger volume no material of its own (OpenTriggers).
    private const string OpenKind = "open";
    private static readonly HashSet<IntPtr> Checked = new();
    private static readonly Il2CppStructArray<RaycastHit> Ahead = new(16);
    private static BallisticClaim _claim;
    private static IntPtr _handler, _items;
    private static float _retryAt = float.PositiveInfinity;
    private static bool _commandRegistered, _trace;
    private static float _lastMuzzle;
    private static int _lastAmmo;

    /// <summary>The claim's owner, or null when the game's own numbers fly.</summary>
    public static string Owner => _claim?.Name;

    /// <summary>Whether shots of the local player do less damage once they have slowed (<see cref="DamageShare"/>).</summary>
    public static bool DamageBySpeed => _claim is { DamageBySpeed: true, Active: true };

    public static bool TryClaim(string owner, out BallisticClaim claim, out string status)
    {
        claim = null;
        if (string.IsNullOrWhiteSpace(owner)) { status = "Name the owner."; return false; }
        if (_claim != null) { status = "The ballistics are claimed by " + _claim.Name + "."; return false; }
        claim = _claim = new BallisticClaim(owner);
        WeaponHandling.ShotFired += OnShot;
        status = "claimed";
        return true;
    }

    /// <summary>How a round of an ammunition item flies now, as the game has it: its muzzle speed and its drag per metre
    /// (speed falls by e^-kx over x metres). False before the item database or the world's settings are loaded.</summary>
    public static bool TryGetFlight(int ammoItemId, out float muzzleSpeed, out float dragPerMetre)
    {
        muzzleSpeed = dragPerMetre = 0;
        var info = Projectile(ammoItemId);
        var settings = Settings();
        if (info == null || settings == null || !(info.maxSpeed > 0)) return false;
        muzzleSpeed = info.maxSpeed;
        dragPerMetre = settings.BulletDrag ? info.precalculatedDrag * settings.AirDensity : 0;
        return true;
    }

    // The local player fired: the round's muzzle speed is what its landing speed is measured against.
    private static void OnShot(WeaponShot shot)
    {
        Fired(WeaponHandling.Held.AmmoItemId);
        // The game adds a round when the gun fires and moves it later in the frame: what it meets first is tagged now.
        if (_claim is { Active: true, Scouts: true }) ScoutRounds(WeaponHandling.HeldRangedWeapon, FirstLook);
    }

    private static void Fired(int ammoItemId)
    {
        if (ammoItemId == _lastAmmo && _lastMuzzle > 0) return;
        _lastAmmo = ammoItemId;
        _lastMuzzle = TryGetFlight(ammoItemId, out var speed, out _) ? speed : 0;
    }

    /// <summary>The share of its damage a local round does on landing at a speed: all of it while the round keeps nine
    /// tenths of its muzzle speed, beyond that the speed it kept over that, down to a tenth, as Arma scales a hit by speed.
    /// The 9 mm keeps all of it to about 55 m and 92 % at 100, buckshot all to 20 m and 84 % at 50, the .308 all to 90 m
    /// and 78 % at 300. One without a known muzzle speed keeps all.</summary>
    public static float DamageShare(float impactSpeed)
    {
        var muzzle = _lastMuzzle;
        if (!(muzzle > 0) || !float.IsFinite(impactSpeed) || impactSpeed <= 0) return 1;
        var share = Math.Clamp(impactSpeed / (muzzle * DamageFullSpeed), DamageFloor, 1);
        // By energy the share goes with the speed squared: the 9 mm keeps 85 % at 100 m and the .308 61 % at 300.
        return _claim is { DamageByEnergy: true } ? Math.Max(DamageFloor, share * share) : share;
    }

    internal static bool Tracing => _trace;

    // Once a frame from the weapon pose: the held gun's rounds leave at its barrel's speeds, surfaces ahead of them get
    // the claim's materials, and they are followed while asked.
    internal static void Track(Ballistics.Weapon weapon)
    {
        HoldBarrel(WeaponHandling.Held.ItemId);
        if (_claim is { Active: true, Scouts: true }) ScoutRounds(weapon, Math.Max(Time.deltaTime, 1f / 30) * FramesAhead);
        Follow(weapon);
    }

    // The game reads a round's speed from its item as the gun fires, and one item serves every gun of its calibre: while
    // a gun is in hand its rounds carry its speeds, and those of the gun before go back. Only when the gun changes, or
    // when Apply has written the tables again.
    private static void HoldBarrel(int gun)
    {
        if (gun == _barrelGun || _claim is not { Active: true } claim) return;
        PutBarrelBack();
        _barrelGun = gun;
        foreach (var ((weapon, ammo), speed) in claim.SpeedsSet)
        {
            if (weapon != gun || Projectile(ammo) is not { } info) continue;
            Barrel.Add((info, info.maxSpeed));
            info.maxSpeed = speed;
        }
        _lastMuzzle = 0;
    }

    private static void PutBarrelBack()
    {
        foreach (var (info, speed) in Barrel)
            if (info is { WasCollected: false }) info.maxSpeed = speed;
        Barrel.Clear();
        _barrelGun = 0;
    }

    private static void ScoutRounds(Ballistics.Weapon weapon, float seconds)
    {
        var handler = BulletHandler._instance;
        if (!Live(handler) || !Live(weapon)) return;
        var list = handler.Bullets;
        if (list is null || list.WasCollected || list.Count == 0) return;
        var info = Projectile(_lastAmmo);
        var mask = info != null ? info.hitMask.value : Physics.DefaultRaycastLayers;
        var settings = handler.ballisticSettings;
        var triggers = Live(settings) ? settings.TriggerInteraction : QueryTriggerInteraction.UseGlobal;
        for (var i = 0; i < list.Count; i++)
        {
            var bullet = list[i];
            if (bullet.weapon is null || bullet.weapon.WasCollected || bullet.weapon.Pointer != weapon.Pointer) continue;
            Scout(bullet.position, bullet.velocity, seconds, mask, triggers);
        }
    }

    // What lies along a round's next stretch with no ballistic object gets the claim's material for its kind, by its
    // collider's name, before the game's step reaches it; a trigger volume of no kind lets rounds through when the claim
    // opens them. The game's own ballistic objects keep theirs: a village wall's damage box stops a round and breaks the
    // wall as the game has it. Only colliders without a rigidbody: the game reads the material from the rigidbody's
    // object where there is one, and those are creatures and loose things.
    private static void Scout(Vector3 from, Vector3 velocity, float seconds, int mask, QueryTriggerInteraction triggers)
    {
        var speed = velocity.magnitude;
        if (speed < 1 || _claim is not { } claim) return;
        var count = Physics.RaycastNonAlloc(new Ray(from, velocity / speed), Ahead, speed * seconds + .5f, mask, triggers);
        if (Checked.Count > CheckedLimit) Checked.Clear();
        for (var i = 0; i < count && i < Ahead.Length; i++)
        {
            var collider = Ahead[i].collider;
            if (collider is null || collider.WasCollected || !Checked.Add(collider.Pointer) || collider.attachedRigidbody != null) continue;
            var where = collider.transform;
            if (Live(where.GetComponent<BallisticObject>())) continue;
            var material = Classify(collider.name, where.root.name)
                ?? (collider.isTrigger && claim.OpenTriggers && Made.TryGetValue(OpenKind, out var open) && Live(open) ? open : null);
            if (material == null) continue;
            var tag = where.gameObject.AddComponent<BallisticObject>();
            tag.ballisticMaterial = material;
            Tagged.Add(tag);
        }
    }

    private static GameMaterial Classify(string part, string root)
    {
        if (_claim is not { } claim) return null;
        foreach (var (name, unmarked) in claim.UnmarkedSet)
        {
            if (!Made.TryGetValue(name, out var material) || !Live(material)) continue;
            foreach (var pattern in unmarked.Patterns)
                if ((pattern.Root.Length == 0 || root.Contains(pattern.Root, StringComparison.Ordinal))
                    && (pattern.Part.Length == 0 || part.Contains(pattern.Part, StringComparison.Ordinal)))
                    return material;
        }
        return null;
    }


    // While following, each frame from the weapon pose: the local weapon's rounds in the game's flight, matched to last
    // frame's along their line. A round slowed past what drag takes passed through something, and what lies along that
    // stretch is named; one no longer flying ended, and what is just ahead of it is named.
    private static void Follow(Ballistics.Weapon weapon)
    {
        if (_followUntil <= 0) return;
        if (Time.unscaledTime > _followUntil)
        {
            _followUntil = 0;
            _flights.Clear();
            Note("follow ended");
            return;
        }
        var handler = BulletHandler._instance;
        if (!Live(handler) || !Live(weapon)) return;
        var list = handler.Bullets;
        if (list is null || list.WasCollected) return;
        var k = TryGetFlight(_lastAmmo, out _, out var drag) ? drag : 0;
        if (_matched.Length < _flights.Count) _matched = new bool[_flights.Count * 2];
        Array.Clear(_matched, 0, _flights.Count);
        _flightsNext.Clear();
        for (var i = 0; i < list.Count; i++)
        {
            var bullet = list[i];
            if (bullet.weapon is null || bullet.weapon.WasCollected || bullet.weapon.Pointer != weapon.Pointer) continue;
            Vector3 position = bullet.position, velocity = bullet.velocity;
            var best = -1;
            var nearest = float.MaxValue;
            for (var j = 0; j < _flights.Count; j++)
            {
                if (_matched[j]) continue;
                var before = _flights[j];
                var moved = position - before.Position;
                var along = before.Velocity.sqrMagnitude > 1 ? Vector3.Dot(moved, before.Velocity.normalized) : 0;
                var aside = Mathf.Sqrt(Mathf.Max(0, moved.sqrMagnitude - along * along));
                if (along >= -.05f && aside <= .1f + along * .02f && aside < nearest) (nearest, best) = (aside, j);
            }
            var flight = new Flight { Position = position, Velocity = velocity, Muzzle = position };
            if (best < 0)
                Note(string.Format(CultureInfo.InvariantCulture, "round read at {0} m/s, {1} deg off the view", F(velocity.magnitude), F(OffView(velocity))));
            else
            {
                _matched[best] = true;
                var before = _flights[best];
                flight.Muzzle = before.Muzzle;
                var flown = Vector3.Distance(before.Position, position);
                var expected = before.Velocity.magnitude * MathF.Exp(-k * flown);
                if (velocity.magnitude < expected * .97f)
                    Note(string.Format(CultureInfo.InvariantCulture, "slowed from {0} to {1} m/s ({2} by drag) {3} m out, through {4}", F(before.Velocity.magnitude),
                        F(velocity.magnitude), F(expected), F(Vector3.Distance(flight.Muzzle, position)), Along(before.Position, position)));
            }
            _flightsNext.Add(flight);
        }
        for (var j = 0; j < _flights.Count; j++)
        {
            if (_matched[j]) continue;
            var ended = _flights[j];
            var step = ended.Velocity * Math.Max(Time.deltaTime, .02f) * 2;
            Note(string.Format(CultureInfo.InvariantCulture, "ended {0} m out, last read at {1} m/s at {2}; ahead: {3}", F(Vector3.Distance(ended.Muzzle, ended.Position)),
                F(ended.Velocity.magnitude), ended.Position, Along(ended.Position, ended.Position + step)));
        }
        (_flights, _flightsNext) = (_flightsNext, _flights);
    }

    // Degrees between a direction and the local player's view.
    private static float OffView(Vector3 direction)
    {
        var view = LocalPlayer.MainCamTr;
        if (!Live(view) || direction.sqrMagnitude < 1e-6f) return float.NaN;
        var cos = Vector3.Dot(view.forward.normalized, direction.normalized);
        return MathF.Acos(Math.Clamp(cos, -1, 1)) * 180 / MathF.PI;
    }

    // What lies between two points, nearest first, with each surface's material.
    private static string Along(Vector3 from, Vector3 to)
    {
        var line = to - from;
        var length = line.magnitude;
        if (length < .001f) return "nothing";
        var settings = Settings();
        var count = Physics.RaycastNonAlloc(new Ray(from, line / length), Between, length, Physics.DefaultRaycastLayers,
            settings != null ? settings.TriggerInteraction : QueryTriggerInteraction.Ignore);
        if (count == 0) return "nothing";
        var hits = new List<(float Distance, string Name)>();
        for (var i = 0; i < count && i < Between.Length; i++)
        {
            var hit = Between[i];
            var surface = hit.transform != null ? hit.transform.GetComponent<BallisticObject>() : null;
            hits.Add((hit.distance, Short(hit.collider.name) + " in " + Short(hit.transform.root.name) + " [" + (Live(surface) ? Name(surface.ballisticMaterial) : "none")
                + "] at " + hit.distance.ToString("0.00", CultureInfo.InvariantCulture)));
        }
        return string.Join("; ", hits.OrderBy(h => h.Distance).Select(h => h.Name));
    }

    private static void Note(string line)
    {
        RuntimeEntryPoint.LogSource?.LogInfo("Ballistics: " + line);
        Followed.Enqueue(DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture) + " " + line);
        while (Followed.Count > 60) Followed.Dequeue();
    }

    internal static void Trace(string message)
    {
        if (_trace) RuntimeEntryPoint.LogSource?.LogInfo("Ballistics: " + message);
    }

    // The claim's values, written into the game's assets. Once per change, when a new world brings its own handler or
    // item database, and again while a round it sets has no item yet. A dedicated server may have no handler: the rounds
    // still go into its items, at sea-level air.
    internal static void Apply(BallisticClaim claim, bool force)
    {
        if (!ReferenceEquals(claim, _claim)) return;
        var handler = BulletHandler._instance;
        var pointer = Live(handler) ? handler.Pointer : IntPtr.Zero;
        var cache = ItemDatabaseManager._itemsCache;
        var items = cache is null || cache.WasCollected ? IntPtr.Zero : cache.Pointer;
        if (!force && pointer == _handler && items == _items && Time.unscaledTime < _retryAt) return;
        PutBarrelBack();
        _handler = pointer;
        _items = items;
        _retryAt = float.PositiveInfinity;
        if (!claim.Active || pointer == IntPtr.Zero && items == IntPtr.Zero) return;
        var settings = Live(handler) ? handler.ballisticSettings : null;
        var density = Live(settings) && settings.AirDensity > 0 ? settings.AirDensity : 1.22f;
        foreach (var (ammo, round) in claim.RoundsSet)
        {
            var info = Projectile(ammo);
            if (info == null)
            {
                _retryAt = Time.unscaledTime + RetrySeconds;
                continue;
            }
            if (!Rounds.ContainsKey(info.Pointer))
                Rounds[info.Pointer] = new RoundBefore
                {
                    Info = info, Speed = info.maxSpeed, Weight = info.weight, Diameter = info.diameter, Drag = info.dragCoefficient,
                    Precalculated = info.precalculatedDrag
                };
            // The surfaces' loss is set for a 9 mm's area; a round's weight here is its mass at that area, so its depth
            // in a surface goes with its sectional density. Nothing else in the simulation reads the weight but the
            // drag, which is given outright and carried into the coefficient so a recalculation gives the same. A round
            // that opens up in a surface reaches its share of that depth (AmmunitionRound.Penetration).
            var area = MathF.PI * round.Diameter * round.Diameter / 4;
            var weight = round.Mass * ReferenceArea / area * WeaponRounds.RoundOf(ammo).Penetration;
            var k = MathF.Log(round.MuzzleSpeed / round.SpeedAt100) / 100;
            var precalculated = k / density;
            info.maxSpeed = round.MuzzleSpeed;
            info.weight = weight;
            info.diameter = round.Diameter;
            info.precalculatedDrag = precalculated;
            info.dragCoefficient = precalculated * weight / (DragShape * round.Diameter * round.Diameter);
        }
        if (claim.SurfacesSet.Count > 0)
        {
            foreach (var material in Resources.FindObjectsOfTypeAll<GameMaterial>())
            {
                if (!Live(material) || !claim.SurfacesSet.TryGetValue(material.name, out var surface)) continue;
                if (!Surfaces.ContainsKey(material.Pointer))
                    Surfaces[material.Pointer] = new SurfaceBefore
                    {
                        Material = material, Loss = material.energyLossPerUnit, Stop = material.stopOnImpact,
                        Min = material.ricochetProbabilityMin, Max = material.ricochetProbabilityMax
                    };
                Set(material, surface);
            }
        }
        // The claim's own materials are copies of a material of the game's, so a hit looks as one there does (the
        // default's unless the kind names another; none for a kind that leaves no mark), named for their kind.
        var fallback = Live(settings) ? settings.DefaultBallisticMaterial : null;
        if (claim.Scouts && !Live(fallback)) _retryAt = Time.unscaledTime + RetrySeconds;
        else if (claim.Scouts)
        {
            var looks = new Dictionary<string, GameMaterial>(StringComparer.Ordinal);
            foreach (var material in Resources.FindObjectsOfTypeAll<GameMaterial>())
                if (Live(material) && !material.name.StartsWith("modstoke:", StringComparison.Ordinal)) looks.TryAdd(material.name, material);
            foreach (var (name, unmarked) in claim.UnmarkedSet)
                Make(name, unmarked.Surface, unmarked.Look is { Length: > 0 } look && looks.TryGetValue(look, out var like) ? like : fallback,
                    unmarked.Look is "");
            if (claim.OpenTriggers) Make(OpenKind, new SurfaceBallistics(0), fallback, true);
        }
        // A world that went took its tagged colliders with it.
        Tagged.RemoveAll(tag => !Live(tag));
        Checked.Clear();
        _lastMuzzle = 0;
        _lastAmmo = 0;
    }

    private static void Make(string kind, SurfaceBallistics surface, GameMaterial like, bool unmarked)
    {
        if (!Made.TryGetValue(kind, out var made) || !Live(made))
        {
            made = Made[kind] = Object.Instantiate(like);
            made.name = "modstoke:" + kind;
            made.hideFlags |= HideFlags.DontUnloadUnusedAsset;
        }
        made.doNotTriggerSpawningOfProjectileImpactObjects = unmarked || like.doNotTriggerSpawningOfProjectileImpactObjects;
        Set(made, surface);
    }

    private static void Set(GameMaterial material, SurfaceBallistics surface)
    {
        var stops = float.IsPositiveInfinity(surface.Resistance);
        material.stopOnImpact = stops;
        material.energyLossPerUnit = stops ? 1e6f : surface.Resistance;
        material.ricochetProbabilityMin = surface.RicochetHeadOn;
        material.ricochetProbabilityMax = surface.RicochetGrazing;
    }

    // Every value the claim changed goes back as the game had it.
    internal static void Restore()
    {
        PutBarrelBack();
        foreach (var round in Rounds.Values)
        {
            var info = round.Info;
            if (info is null || info.WasCollected) continue;
            info.maxSpeed = round.Speed;
            info.weight = round.Weight;
            info.diameter = round.Diameter;
            info.dragCoefficient = round.Drag;
            info.precalculatedDrag = round.Precalculated;
        }
        foreach (var surface in Surfaces.Values)
        {
            var material = surface.Material;
            if (!Live(material)) continue;
            material.energyLossPerUnit = surface.Loss;
            material.stopOnImpact = surface.Stop;
            material.ricochetProbabilityMin = surface.Min;
            material.ricochetProbabilityMax = surface.Max;
        }
        foreach (var tag in Tagged)
            if (Live(tag)) Object.Destroy(tag);
        Tagged.Clear();
        Checked.Clear();
        Rounds.Clear();
        Surfaces.Clear();
        _handler = _items = IntPtr.Zero;
        _retryAt = float.PositiveInfinity;
        _lastMuzzle = 0;
        _lastAmmo = 0;
    }

    internal static void Release(BallisticClaim claim)
    {
        if (!ReferenceEquals(claim, _claim)) return;
        WeaponHandling.ShotFired -= OnShot;
        Restore();
        _claim = null;
    }

    private static BulletInfo Projectile(int ammoItemId)
    {
        if (ammoItemId <= 0) return null;
        var items = ItemDatabaseManager._itemsCache;
        if (items is null || items.WasCollected || !items.TryGetValue(ammoItemId, out var data) || !Live(data)) return null;
        var properties = data._ammoProperties;
        if (!Live(properties)) return null;
        var info = properties.ProjectileInfo;
        return info is null || info.WasCollected ? null : info;
    }

    private static BallisticSettings Settings()
    {
        var handler = BulletHandler._instance;
        if (!Live(handler)) return null;
        var settings = handler.ballisticSettings;
        return Live(settings) ? settings : null;
    }

    private static bool Live(Object value) => value is not null && !value.WasCollected && value;

    internal static void RegisterCommand()
    {
        if (_commandRegistered) return;
        _commandRegistered = ServerHosting.RegisterCommand("combat.ballistics", "combat.ballistics [status | rounds | barrels | tracers | flash | surfaces | census | probe [metres] | "
            + "line x y z [metres] | trace on|off | follow [seconds] | last [n]]: the game's bullet flight as it is now. rounds lists every "
            + "ammunition's speed, drag, weight and damage; barrels the speeds each gun gives its rounds where its barrel differs from their tables'; tracers what the last frame drew of tracer rounds (tracers test [seconds] [metres] draws one that far ahead of the view); flash the last muzzle flash's lights and particles (flash <share> fires the next flashes at a round's share, flash <light> <fireball> [fog] at those shares of each, flash off by their rounds again); surfaces every ballistic material; census the world's ballistic objects by material; "
            + "probe casts rays round the player (default 60 m) and names what each hits and its material; line names everything a round from "
            + "the eye through a point meets, in order, out to a range (default 30 m); trace logs each of the local player's shots that lands "
            + "on an NPC with its speed and damage share; follow watches the held weapon's rounds (default 30 s) and logs what each passes "
            + "through, how much speed it loses and where it ends; last prints the last n lines of that (default 20).", Command);
    }

    private static ServerHostReply Command(ServerHostRequest request)
    {
        var words = request.Arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var first = words.Length > 0 ? words[0].ToLowerInvariant() : "status";
        try
        {
            switch (first)
            {
                case "status": return ServerHostReply.Ok(message: Status());
                case "rounds": return ServerHostReply.Ok(message: RoundsText());
                case "barrels": return ServerHostReply.Ok(message: BarrelsText());
                case "tracers" when words.Length == 1: return ServerHostReply.Ok(message: Tracers.Status());
                case "tracers" when words.Length >= 2 && words[1] == "test":
                    var shown = words.Length > 2 && float.TryParse(words[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var t) ? t : 20;
                    var ahead = words.Length > 3 && float.TryParse(words[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var a) ? a : 15;
                    return ServerHostReply.Ok(message: Tracers.Test(Math.Clamp(shown, 1, 600), Math.Clamp(ahead, 1, 500)));
                case "flash" when words.Length == 1: return ServerHostReply.Ok(message: MuzzleFlashes.Status());
                case "flash" when words[1].Equals("off", StringComparison.OrdinalIgnoreCase): return ServerHostReply.Ok(message: MuzzleFlashes.Test(null));
                case "flash":
                    var shares = new float[Math.Min(words.Length - 1, 3)];
                    for (var i = 0; i < shares.Length; i++)
                        if (!float.TryParse(words[i + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out shares[i]) || !(shares[i] >= 0) || shares[i] > 16)
                            return ServerHostReply.Fail("usage", "Usage: combat.ballistics flash [off | <share> | <light> <fireball> [fog]], each share 0 to 16");
                    if (shares.Length == 1 && shares[0] <= 0) return ServerHostReply.Fail("usage", "A round's share is above 0.");
                    return ServerHostReply.Ok(message: MuzzleFlashes.Test(shares.Length == 1
                        ? MuzzleFlashes.Parts(shares[0])
                        : (shares[0], shares[1], shares.Length > 2 ? shares[2] : 1)));
                case "surfaces": return ServerHostReply.Ok(message: SurfacesText());
                case "census": return ServerHostReply.Ok(message: Census());
                case "probe":
                    var metres = words.Length > 1 && float.TryParse(words[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var m) ? m : 60;
                    return ServerHostReply.Ok(message: Probe(Math.Clamp(metres, 2, 500)));
                case "line" when words.Length >= 4:
                    var point = new float[3];
                    for (var i = 0; i < 3; i++)
                        if (!float.TryParse(words[i + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out point[i]))
                            return ServerHostReply.Fail("usage", "Usage: combat.ballistics line x y z [metres]");
                    var reach = words.Length > 4 && float.TryParse(words[4], NumberStyles.Float, CultureInfo.InvariantCulture, out var r) ? r : 30;
                    return ServerHostReply.Ok(message: Line(new Vector3(point[0], point[1], point[2]), Math.Clamp(reach, 1, 500)));
                case "follow":
                    var seconds = words.Length > 1 && float.TryParse(words[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var s) ? s : 30;
                    _followUntil = Time.unscaledTime + Math.Clamp(seconds, 1, 600);
                    _flights.Clear();
                    WeaponHandling.ShotFired -= OnShot;
                    WeaponHandling.ShotFired += OnShot;
                    return ServerHostReply.Ok(message: "Following the held weapon's rounds for " + F(seconds) + " s; combat.ballistics last prints them.");
                case "last":
                    var n = words.Length > 1 && int.TryParse(words[1], out var c) ? Math.Clamp(c, 1, 60) : 20;
                    return ServerHostReply.Ok(message: Followed.Count == 0 ? "Nothing followed yet." : string.Join("\n", Followed.Skip(Math.Max(0, Followed.Count - n))));
                case "trace" when words.Length == 2 && words[1] is "on" or "off":
                    _trace = words[1] == "on";
                    if (_trace) CombatHooks.InstallAttacker();
                    return ServerHostReply.Ok(message: "Ballistics trace " + words[1] + ": each local shot that lands on an NPC goes to the log.");
                default:
                    return ServerHostReply.Fail("usage", "Usage: combat.ballistics [status | rounds | barrels | tracers | flash | surfaces | census | probe [metres] | line x y z [metres] | trace on|off | follow [seconds] | last [n]]");
            }
        }
        catch (Exception error)
        {
            return ServerHostReply.Fail("failed", error.GetType().Name + ": " + error.Message);
        }
    }

    private static string F(float value) => value.ToString("0.#####", CultureInfo.InvariantCulture);

    private static string Status()
    {
        var text = new StringBuilder("combat.ballistics: ").Append(_claim == null ? "the game's own numbers" : "claimed by " + _claim.Name
            + (_claim.Active ? "" : " (off)") + ", " + _claim.RoundsSet.Count + " rounds, " + _claim.SurfacesSet.Count + " surfaces, "
            + _claim.UnmarkedSet.Count + " kinds of unmarked surface, triggers " + (_claim.OpenTriggers ? "open" : "as the game has them")
            + ", damage by " + (!_claim.DamageBySpeed ? "the game" : _claim.DamageByEnergy ? "energy" : "speed")).Append("; ")
            .Append(Rounds.Count).Append(" round assets and ").Append(Surfaces.Count).Append(" materials changed, ").Append(Tagged.Count)
            .Append(" colliders given a material");
        var settings = Settings();
        if (settings == null) return text.Append("; no world handler").ToString();
        text.Append("; drop ").Append(settings.BulletDrop).Append(", drag ").Append(settings.BulletDrag).Append(", materials ")
            .Append(settings.BallisticMaterials).Append(", air ").Append(F(settings.AirDensity)).Append(", wind ").Append(settings.WindVelocity)
            .Append(", step ").Append(F(settings.MaximumDeltaTime)).Append(" s, visual speed / ").Append(F(settings.VisualToPhysicalSpeed))
            .Append(", triggers ").Append(settings.TriggerInteraction).Append(", default ").Append(Name(settings.DefaultBallisticMaterial))
            .Append(", passthrough ").Append(Name(settings.PassthroughBallisticMaterial)).Append("; last muzzle ").Append(F(_lastMuzzle))
            .Append(" m/s (item ").Append(_lastAmmo).Append(')');
        var handler = BulletHandler._instance;
        if (Live(handler) && handler.Bullets is { WasCollected: false } bullets) text.Append("; ").Append(bullets.Count).Append(" in flight");
        return text.ToString();
    }

    private static string Name(Object value) => Live(value) ? value.name : "none";

    private static string RoundsText()
    {
        var items = ItemDatabaseManager._itemsCache;
        if (items is null || items.WasCollected) return "No item database.";
        var held = WeaponHandling.Held;
        var text = new StringBuilder("rounds (id name: speed m/s, weight kg, diameter m, drag coefficient, precalculated, the game's formula, "
            + "damage, scatter, ricochet x):");
        var ids = new List<int>();
        foreach (var pair in items) if (Live(pair.Value) && Live(pair.Value._ammoProperties)) ids.Add(pair.Key);
        ids.Sort();
        foreach (var id in ids)
        {
            var data = items[id];
            var properties = data._ammoProperties;
            var info = properties.ProjectileInfo;
            text.Append("\n  ").Append(id).Append(' ').Append(data.name);
            if (info is null || info.WasCollected) { text.Append(": no projectile"); continue; }
            var formula = info.weight > 0 ? DragShape * info.diameter * info.diameter * info.dragCoefficient / info.weight : 0;
            text.Append(": ").Append(F(info.maxSpeed)).Append(", ").Append(F(info.weight)).Append(", ").Append(F(info.diameter)).Append(", ")
                .Append(F(info.dragCoefficient)).Append(", ").Append(F(info.precalculatedDrag)).Append(", ").Append(F(formula)).Append(", ")
                .Append(F(info.muzzleDamage)).Append(", ").Append(properties.ScatterShot ? properties.ScatterShotCount + " in " + F(properties.ScatterShotConeAngleDegrees) + " deg" : "single")
                .Append(", ").Append(F(info.ricochetProbabilityMultiplier)).Append(", mask ").Append(info.hitMask.value);
            if (Rounds.ContainsKey(info.Pointer)) text.Append(" (tuned)");
            if (held.IsHeld && held.AmmoItemId == id) text.Append(" (in the held weapon)");
        }
        return text.ToString();
    }

    private static string BarrelsText()
    {
        if (_claim is not { } claim || claim.SpeedsSet.Count == 0) return "No gun speeds: every gun fires its rounds at their tables' speeds.";
        var text = new StringBuilder("gun speeds (gun: item m/s, table m/s):");
        foreach (var gun in claim.SpeedsSet.Keys.Select(key => key.Gun).Distinct().OrderBy(id => id))
        {
            text.Append("\n  ").Append(gun).Append(gun == _barrelGun ? " (in hand)" : "").Append(':');
            foreach (var ((weapon, ammo), speed) in claim.SpeedsSet.OrderBy(pair => pair.Key.Ammo))
                if (weapon == gun)
                    text.Append(' ').Append(ammo).Append(' ').Append(speed.ToString("0.0", CultureInfo.InvariantCulture))
                        .Append(claim.RoundsSet.TryGetValue(ammo, out var round) ? ", " + round.MuzzleSpeed.ToString("0.0", CultureInfo.InvariantCulture) : "").Append(';');
            text.Length--;
        }
        return text.ToString();
    }

    private static string SurfacesText()
    {
        var text = new StringBuilder("surfaces (name: loss a metre, stops, ricochet head on .. grazing, spread, ricochet spread, bounce, liquid):");
        foreach (var material in Resources.FindObjectsOfTypeAll<GameMaterial>().OrderBy(m => m.name))
        {
            if (!Live(material)) continue;
            text.Append("\n  ").Append(material.name).Append(": ").Append(F(material.energyLossPerUnit)).Append(", ").Append(material.stopOnImpact)
                .Append(", ").Append(F(material.ricochetProbabilityMin)).Append(" .. ").Append(F(material.ricochetProbabilityMax)).Append(", ")
                .Append(F(material.spread)).Append(", ").Append(F(material.spreadRicochet)).Append(", ").Append(F(material.bounciness)).Append(", ")
                .Append(material.isLiquid);
            if (Surfaces.ContainsKey(material.Pointer)) text.Append(" (tuned)");
        }
        return text.ToString();
    }

    // Every ballistic object loaded, by material, with a few of their names.
    private static string Census()
    {
        var objects = Object.FindObjectsOfType<BallisticObject>(true);
        var groups = new Dictionary<string, (int Count, List<string> Names)>();
        foreach (var item in objects)
        {
            if (!Live(item)) continue;
            var key = Name(item.ballisticMaterial);
            if (!groups.TryGetValue(key, out var group)) group = (0, new List<string>());
            var root = Short(item.transform.root.name);
            if (group.Names.Count < 6 && !group.Names.Contains(root)) group.Names.Add(root);
            groups[key] = (group.Count + 1, group.Names);
        }
        var text = new StringBuilder("census: ").Append(objects.Length).Append(" ballistic objects loaded");
        foreach (var (key, group) in groups.OrderByDescending(g => g.Value.Count))
            text.Append("\n  ").Append(key).Append(": ").Append(group.Count).Append(" (").Append(string.Join(", ", group.Names)).Append(')');
        return text.ToString();
    }

    // Rays round the player at chest height and a little down, against what a rifle round hits.
    private static string Probe(float metres)
    {
        var player = LocalPlayer._instance;
        if (!Live(player)) return "No local player.";
        var info = Projectile(387) ?? Projectile(362);
        var mask = info != null ? info.hitMask.value : Physics.DefaultRaycastLayers;
        var settings = Settings();
        var triggers = settings != null ? settings.TriggerInteraction : QueryTriggerInteraction.Ignore;
        var origin = player.transform.position + Vector3.up * 1.5f;
        var groups = new Dictionary<string, (int Count, float Nearest, Vector3 At, Vector3 Size)>();
        var misses = 0;
        foreach (var pitch in new[] { -25f, -8f, 0f, 10f })
        {
            for (var yaw = 0; yaw < 360; yaw += 10)
            {
                var direction = Quaternion.Euler(-pitch, yaw, 0) * Vector3.forward;
                if (!Physics.Raycast(origin, direction, out var hit, metres, mask, triggers)) { misses++; continue; }
                var surface = hit.transform.GetComponent<BallisticObject>();
                var material = Live(surface) ? Name(surface.ballisticMaterial) : "(none)";
                var collider = hit.collider;
                var key = material + " | " + Short(collider.name) + " in " + Short(hit.transform.root.name) + " | "
                    + LayerMask.LayerToName(collider.gameObject.layer) + (collider.isTrigger ? " trigger" : "") + " | " + PhysicName(collider);
                var size = collider.bounds.size;
                groups[key] = !groups.TryGetValue(key, out var group) ? (1, hit.distance, hit.point, size)
                    : hit.distance < group.Nearest ? (group.Count + 1, hit.distance, hit.point, size)
                    : (group.Count + 1, group.Nearest, group.At, group.Size);
            }
        }
        var text = new StringBuilder("probe from ").Append(origin).Append(" to ").Append(F(metres)).Append(" m, mask ").Append(mask).Append(": ")
            .Append(misses).Append(" of 144 rays hit nothing (material | collider in root | layer | physic material: rays, nearest m at, its size)");
        foreach (var (key, group) in groups.OrderByDescending(g => g.Value.Count))
            text.Append("\n  ").Append(key).Append(": ").Append(group.Count).Append(", ").Append(group.Nearest.ToString("0.0", CultureInfo.InvariantCulture))
                .AppendFormat(CultureInfo.InvariantCulture, " at {0:0.0} {1:0.0} {2:0.0}, {3:0.00} x {4:0.00} x {5:0.00}", group.At.x, group.At.y, group.At.z,
                    group.Size.x, group.Size.y, group.Size.z);
        return text.ToString();
    }

    // Everything a round from the eye through a point meets out to a range, nearest first, with the material the game
    // would read for it (the default's name in brackets where it falls back to that).
    private static string Line(Vector3 point, float metres)
    {
        var view = LocalPlayer.MainCamTr;
        if (!Live(view)) return "No view.";
        var from = view.position;
        var direction = point - from;
        if (direction.sqrMagnitude < 1e-4f) return "The point is at the eye.";
        direction.Normalize();
        var info = Projectile(_lastAmmo) ?? Projectile(387) ?? Projectile(362);
        var mask = info != null ? info.hitMask.value : Physics.DefaultRaycastLayers;
        var settings = Settings();
        var triggers = settings != null ? settings.TriggerInteraction : QueryTriggerInteraction.Ignore;
        var fallback = settings != null ? Name(settings.DefaultBallisticMaterial) : "?";
        var hits = new Il2CppStructArray<RaycastHit>(64);
        var count = Math.Min(Physics.RaycastNonAlloc(new Ray(from, direction), hits, metres, mask, triggers), hits.Length);
        var found = new List<RaycastHit>(count);
        for (var i = 0; i < count; i++) found.Add(hits[i]);
        var text = new StringBuilder("line from ").Append(from).Append(" through ").Append(point).Append(" to ").Append(F(metres)).Append(" m: ")
            .Append(count).Append(" colliders (m | material | collider in root | layer | size)");
        foreach (var hit in found.OrderBy(h => h.distance))
        {
            var collider = hit.collider;
            var where = hit.transform;
            var surface = where.GetComponent<BallisticObject>();
            var material = Live(surface) && Live(surface.ballisticMaterial) ? Name(surface.ballisticMaterial) : "[" + fallback + "]";
            var size = collider.bounds.size;
            text.Append("\n  ").Append(hit.distance.ToString("0.00", CultureInfo.InvariantCulture)).Append(" | ").Append(material).Append(" | ")
                .Append(Short(collider.name)).Append(" in ").Append(Short(where.root.name)).Append(" | ").Append(LayerMask.LayerToName(collider.gameObject.layer))
                .Append(collider.isTrigger ? " trigger" : "").Append(collider.attachedRigidbody != null ? " body" : "")
                .AppendFormat(CultureInfo.InvariantCulture, " | {0:0.00} x {1:0.00} x {2:0.00}", size.x, size.y, size.z);
        }
        return text.ToString();
    }

    // The collider's physic material, which the game's footsteps and impacts read for its kind of surface; "" without
    // one or if this build can't read it.
    private static string PhysicName(Collider collider)
    {
        if (_noPhysicNames) return "";
        try
        {
            var physic = collider.sharedMaterial;
            return physic != null ? Short(physic.name.Replace(" (Instance)", "")) : "";
        }
        catch (Exception)
        {
            _noPhysicNames = true;
            return "";
        }
    }

    private static bool _noPhysicNames;

    // A name without the copy marks and numbers the game puts on instances.
    private static string Short(string name)
    {
        if (string.IsNullOrEmpty(name)) return "?";
        var cut = name.Replace("(Clone)", "").Trim();
        var end = cut.Length;
        while (end > 0 && (char.IsDigit(cut[end - 1]) || cut[end - 1] is ' ' or '_' or '(' or ')' or '-')) end--;
        return end > 0 ? cut[..end] : cut;
    }
}

internal sealed record UnmarkedSurface(SurfaceBallistics Surface, (string Root, string Part)[] Patterns, string Look);

/// <summary>One owner's rounds and surfaces for <see cref="BallisticTuning"/>. Set them, then call <see cref="Update"/>
/// once a frame: the values reach the game when it has a world and again in each new one. Turning it off or disposing
/// it puts the game's own numbers back.</summary>
public sealed class BallisticClaim : IDisposable
{
    private readonly Dictionary<int, RoundBallistics> _rounds = new();
    private readonly Dictionary<(int Gun, int Ammo), float> _speeds = new();
    private readonly Dictionary<string, SurfaceBallistics> _surfaces = new(StringComparer.Ordinal);
    private readonly List<KeyValuePair<string, UnmarkedSurface>> _unmarked = new();
    private bool _dirty = true, _disposed, _active = true;

    internal BallisticClaim(string name) => Name = name;

    public string Name { get; }
    internal IReadOnlyDictionary<int, RoundBallistics> RoundsSet => _rounds;
    internal IReadOnlyDictionary<(int Gun, int Ammo), float> SpeedsSet => _speeds;
    internal IReadOnlyDictionary<string, SurfaceBallistics> SurfacesSet => _surfaces;
    // In the order set: the first kind that matches a collider wins.
    internal IReadOnlyList<KeyValuePair<string, UnmarkedSurface>> UnmarkedSet => _unmarked;
    // Whether the local player's rounds look ahead for surfaces to give a material.
    internal bool Scouts => _unmarked.Count > 0 || _openTriggers;

    /// <summary>Whether the claim's values are in the game. Off, the game's own numbers fly and damage is the game's.</summary>
    public bool Active
    {
        get => _active && !_disposed;
        set
        {
            if (_disposed || value == _active) return;
            _active = value;
            if (!value) BallisticTuning.Restore();
            _dirty = true;
        }
    }

    /// <summary>
    /// Whether the local player's shots do less damage once they have slowed (<see cref="BallisticTuning.DamageShare"/>).
    /// It also brings in what rounds do where they land (plates, pass-through, a TASER's reach), whose hooks go in with it.
    /// </summary>
    public bool DamageBySpeed
    {
        get => _damageBySpeed;
        set
        {
            _damageBySpeed = value;
            if (value) CombatHooks.InstallAttacker();
        }
    }

    private bool _damageBySpeed;

    /// <summary>With <see cref="DamageBySpeed"/>, the share follows the energy a round kept rather than its speed: the
    /// speed share squared, so a slowed round loses more.</summary>
    public bool DamageByEnergy { get; set; }

    /// <summary>
    /// Whether rounds go through trigger volumes the game gives no ballistic object (invisible zones) rather than
    /// stopping in mid-air on its default material. They pass without a mark; what is solid behind still stops or slows
    /// them.
    /// </summary>
    public bool OpenTriggers
    {
        get => _openTriggers;
        set
        {
            if (_disposed || value == _openTriggers) return;
            _openTriggers = value;
            _dirty = true;
        }
    }

    private bool _openTriggers;

    /// <summary>How an ammunition item's rounds fly. False for values that can't fly.</summary>
    public bool SetRound(int ammoItemId, RoundBallistics round)
    {
        if (_disposed || ammoItemId <= 0 || !round.Valid) return false;
        _rounds[ammoItemId] = round;
        _dirty = true;
        return true;
    }

    /// <summary>
    /// The muzzle speed, in metres a second, an ammunition item's rounds leave one gun at, where that gun's barrel isn't
    /// the one the round's own speed is for. They slow by the round's own drag. Only the local player's held gun.
    /// </summary>
    public bool SetMuzzleSpeed(int weaponItemId, int ammoItemId, float metresPerSecond)
    {
        if (_disposed || weaponItemId <= 0 || ammoItemId <= 0 || !float.IsFinite(metresPerSecond) || metresPerSecond <= 0) return false;
        _speeds[(weaponItemId, ammoItemId)] = metresPerSecond;
        _dirty = true;
        return true;
    }

    /// <summary>What every surface of a ballistic material (by its asset name) does to a round.</summary>
    public bool SetSurface(string material, SurfaceBallistics surface)
    {
        if (_disposed || string.IsNullOrEmpty(material) || !surface.Valid) return false;
        _surfaces[material] = surface;
        _dirty = true;
        return true;
    }

    /// <summary>
    /// A kind of surface the game gives no ballistic object, so it stops every round on the default material (most of the
    /// world: rock, hut sticks and roofs, some trees), picked out by its colliders' names. Each pattern is part of a collider's name, or "root/part" for one under a root whose name has
    /// the root part ("Villages/StickCollision"; "VailBushPusher/" for every collider under such a root). Matching is
    /// case-sensitive, the first kind set that matches wins (setting a kind again keeps its place), and only colliders
    /// without a rigidbody are given one. A hit looks as one on the game material named by <paramref name="looksLike"/>
    /// does ("WoodBallisticMaterial"), as on the default with null, and leaves no mark with "". The local player's rounds
    /// give each such collider the kind's material as they come up to it.
    /// </summary>
    public bool SetUnmarkedSurface(string kind, SurfaceBallistics surface, string[] patterns, string looksLike = null)
    {
        if (_disposed || string.IsNullOrEmpty(kind) || kind == "open" || !surface.Valid || patterns is not { Length: > 0 }) return false;
        var parsed = new (string Root, string Part)[patterns.Length];
        for (var i = 0; i < patterns.Length; i++)
        {
            var pattern = patterns[i] ?? "";
            var slash = pattern.IndexOf('/');
            parsed[i] = slash < 0 ? ("", pattern) : (pattern[..slash], pattern[(slash + 1)..]);
            if (parsed[i].Root.Length + parsed[i].Part.Length == 0) return false;
        }
        var entry = new KeyValuePair<string, UnmarkedSurface>(kind, new UnmarkedSurface(surface, parsed, looksLike));
        var at = _unmarked.FindIndex(e => e.Key == kind);
        if (at >= 0) _unmarked[at] = entry;
        else _unmarked.Add(entry);
        _dirty = true;
        return true;
    }

    /// <summary>Drops every round, gun speed and surface; the game's own numbers come back.</summary>
    public void Clear()
    {
        if (_disposed) return;
        _rounds.Clear();
        _speeds.Clear();
        _surfaces.Clear();
        _unmarked.Clear();
        BallisticTuning.Restore();
        _dirty = true;
    }

    /// <summary>Once a frame from the owner's update: cheap unless something changed or a world came in.</summary>
    public void Update()
    {
        if (_disposed) return;
        var force = _dirty;
        _dirty = false;
        BallisticTuning.Apply(this, force);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        BallisticTuning.Release(this);
    }
}
