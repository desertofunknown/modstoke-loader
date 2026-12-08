// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Globalization;
using Modstoke.Loader;
using Modstoke.Sons.Combat;
using Modstoke.Sons.Gameplay;
using global::Sons.Ai.Vail;
using global::Sons.Weapon;
using UnityEngine;

namespace Modstoke.Sons.Npc;

/// <summary>What one throw carries instead of the thrower's own spear or rock: the same projectile with other numbers.</summary>
/// <param name="Name">What it is called in logs and replies, such as "dart".</param>
/// <param name="Damage">Damage as it leaves the hand; NaN keeps the projectile's own.</param>
/// <param name="Speed">Metres a second as it leaves the hand; NaN keeps its own.</param>
/// <param name="Drag">The drag coefficient; NaN keeps its own.</param>
public readonly record struct NpcLoad(string Name, float Damage = float.NaN, float Speed = float.NaN, float Drag = float.NaN);

/// <summary>A throw an action started.</summary>
/// <param name="Load">What it carried: the load's name, or "spear" or "rock" for the thrower's own.</param>
/// <param name="Metres">To the target when it was asked.</param>
/// <param name="WaterDepth">How deep the thrower stood, in metres.</param>
/// <param name="GameTime">The AI's clock (Time.time) when it was asked.</param>
/// <param name="TargetNpcId">The NPC it was thrown at; 0 for a player.</param>
/// <param name="Player">The player it was meant for, when it was thrown at one.</param>
public readonly record struct NpcThrow(int NpcId, int FamilyId, string Load, float Metres, float WaterDepth, float GameTime, int TargetNpcId,
    PlayerKey Player);

/// <summary>Something a throw started by an action hit.</summary>
/// <param name="VictimNpcId">The NPC it hit; 0 for this machine's own player.</param>
/// <param name="Damage">Health it took (for the player, the damage the hit carried).</param>
/// <param name="Metres">From where the thrower stood to the victim when it landed.</param>
/// <param name="Seconds">After the throw was asked.</param>
public readonly record struct NpcThrowHit(NpcThrow Throw, int VictimNpcId, float Damage, float Metres, float Seconds);

// Loads: a throw's projectile numbers swapped for a copy with other ones. The thrower's own weapon fires it, so the
// throw, its aim, what flies and its replication are the game's; only the numbers are ours, and they live on the
// authority. Only the numbers: an AI throw flies the object in the thrower's hand whatever the ammunition names, so
// the game's lit molotov put in as a spear's ammunition left the hand as a spear and burned nothing. A load is held as
// long as an aim and then given back, since the weapon belongs to a pooled actor. Every throw an action starts is kept
// with the depth its thrower stood at, matched to what it hit, and followed through the air to where it came down.
//
// The game's flight (Ballistics.BulletHandler) slows a projectile by its worked-out drag times the air's density (1.22)
// times the square of its speed, so a long throw falls ever more steeply: a spear (drag 0.15) has to leave 26 degrees
// up to reach 24 m, and no aim carries one much past 25 m. The weapon's lifetime (6 s for a spear) never cuts a throw
// short.
public static partial class NpcActions
{
    private const int MaximumThrows = 32, MaximumThrowHits = 16, MaximumFlying = 12, MaximumFlights = 16;
    private const float HitSeconds = 6f, HitMetres = 10f, FlightSeconds = 8f;
    // Terrain and the default layer: the ground a projectile comes down on.
    private const int GroundLayers = 1 << 26 | 1;
    private static readonly Dictionary<(IntPtr Source, NpcLoad Load), AmmoProperties> LoadCopies = new();
    private static readonly List<HeldLoad> HeldLoads = new();
    private static readonly NpcThrow[] ThrowsMade = new NpcThrow[MaximumThrows];
    private static readonly NpcThrowHit[] ThrowsLanded = new NpcThrowHit[MaximumThrowHits];
    // Throws in the air: where the thrower stood, the damage its projectile carries and the damage of the thrower's own
    // (NaN when they could not be read).
    private static readonly List<(NpcThrow Throw, Vector3 From, float Damage, float Own)> Flying = new();
    private static readonly List<NpcThrowHit> LandedQueue = new();
    private static readonly List<Flight> Flights = new();
    private static readonly string[] FlightsFlown = new string[MaximumFlights];
    private static int _throwsMade, _throwsLanded, _flightsFlown;
    private static float _deepestThrow;
    private static bool _watchingHits;

    private sealed class HeldLoad
    {
        internal RangedWeapon.Ammo Ammo;
        internal AmmoProperties Own;
        internal float Until;
    }

    // A throw followed through the air. The game makes a new projectile for every throw, so the first one the thrower's
    // weapon fires after the ask is this throw's.
    private sealed class Flight
    {
        internal NpcThrow Throw;
        internal RangedWeapon Weapon;
        internal int Before;
        internal Ballistics.Bullet Projectile;
        // Where the thrower and the target stood when it was asked, and where the projectile was last seen.
        internal Vector3 From, Target, Last;
        internal float Left, Passed = float.NaN, Wide;
    }

    /// <summary>A throw an action started hit something (authority; raised on the next NPC tick).</summary>
    public static event Action<NpcThrowHit> ThrowHit;

    /// <summary>The last throws actions started, oldest first.</summary>
    public static IReadOnlyList<NpcThrow> RecentThrows => InOrder(ThrowsMade, _throwsMade);

    /// <summary>The last hits of those throws, oldest first.</summary>
    public static IReadOnlyList<NpcThrowHit> RecentThrowHits => InOrder(ThrowsLanded, _throwsLanded);

    /// <summary>The deepest any thrower stood when an action started its throw, since the world loaded.</summary>
    public static float DeepestThrow => _deepestThrow;

    // The load goes into the weapon the throw fires; what went wrong, or null.
    private static string Load(VailActor actor, int item, NpcLoad load)
    {
        var weapon = HeldWeapon(actor, item);
        var ammo = weapon?._ammo;
        if (ammo is null || ammo.WasCollected) return "it holds nothing that fires a load";
        GiveBack(ammo);
        var own = ammo._properties;
        if (own is null || own.WasCollected || !own) return "its weapon has no projectile of its own";
        var carried = Copy(own, load);
        if (carried == null) return "a copy of " + own.name + " would share its numbers";
        HeldLoads.Add(new HeldLoad { Ammo = ammo, Own = own, Until = Time.unscaledTime + AimHoldSeconds });
        ammo._properties = carried;
        return null;
    }

    private static AmmoProperties Copy(AmmoProperties source, NpcLoad load)
    {
        var key = (source.Pointer, load);
        if (LoadCopies.TryGetValue(key, out var copy) && copy is not null && !copy.WasCollected && copy) return copy;
        using var capture = Timings.MeasureCapture("Npc.Actions.Load");
        copy = UnityEngine.Object.Instantiate(source);
        copy.name = source.name + " (" + load.Name + ")";
        // Kept across the asset sweeps scene loads run: nothing in a scene refers to it.
        copy.hideFlags = HideFlags.HideAndDontSave;
        var info = copy.ProjectileInfo;
        var theirs = source.ProjectileInfo;
        if (info is null || info.WasCollected || theirs is not null && info.Pointer == theirs.Pointer)
        {
            UnityEngine.Object.Destroy(copy);
            return null;
        }
        if (!float.IsNaN(load.Damage)) info.muzzleDamage = Math.Clamp(load.Damage, 0, 500);
        if (!float.IsNaN(load.Speed)) info.maxSpeed = Math.Clamp(load.Speed, 1, 200);
        if (!float.IsNaN(load.Drag) && info.dragCoefficient > 0)
        {
            // The drag the flight uses is worked out once from the coefficient; it follows it in proportion.
            var drag = Math.Clamp(load.Drag, 0, 5);
            info.precalculatedDrag *= drag / info.dragCoefficient;
            info.dragCoefficient = drag;
        }
        LoadCopies[key] = copy;
        return copy;
    }

    // A throw that started, as it was asked, with the damage of what it carries (a load's copy or the weapon's own) and
    // of the weapon's own.
    private static void Thrown(VailActor actor, int item, string load, float metres, int target, PlayerKey player)
    {
        var thrown = new NpcThrow(actor._worldSimUniqueId, actor.FamilyId, load, metres, actor.DepthInWater(), Time.time, target, player);
        ThrowsMade[_throwsMade++ % MaximumThrows] = thrown;
        _deepestThrow = Math.Max(_deepestThrow, thrown.WaterDepth);
        if (Flying.Count >= MaximumFlying) Flying.RemoveAt(0);
        var weapon = HeldWeapon(actor, item);
        var ammo = weapon?._ammo;
        var from = actor.transform.position;
        var own = HeldLoads.Find(held => held.Ammo.Pointer == ammo?.Pointer)?.Own ?? ammo?._properties;
        Flying.Add((thrown, from, Damage(ammo?._properties), Damage(own)));
        Vector3? aimed = target != 0 ? NpcDirectory.FindActor(target)?.transform.position : Player(player)?.Position;
        if (weapon != null && aimed is { } at)
        {
            if (Flights.Count >= MaximumFlying) Flights.RemoveAt(0);
            var last = weapon._lastFiredProjectile;
            Flights.Add(new Flight { Throw = thrown, Weapon = weapon, Before = last is null || last.WasCollected || !last ? -1 : last.Id, From = from, Target = at });
        }
        if (_watchingHits) return;
        _watchingHits = true;
        NpcFights.HurtByNpc += OnThrowHitNpc;
        if (!GameplayAuthority.IsDedicated) CombatFeedback.Hurt += OnThrowHitPlayer;
    }

    private static float Damage(AmmoProperties properties)
    {
        var info = properties is null || properties.WasCollected ? null : properties.ProjectileInfo;
        return info is null || info.WasCollected ? float.NaN : info.muzzleDamage;
    }

    private static void OnThrowHitNpc(NpcHit hit)
    {
        if (hit.How != "ranged") return;
        var now = Time.time;
        for (var i = Flying.Count - 1; i >= 0; i--)
        {
            var thrown = Flying[i].Throw;
            if (thrown.NpcId != hit.AttackerId || now - thrown.GameTime > HitSeconds || now < thrown.GameTime) continue;
            Flying.RemoveAt(i);
            Landed(new NpcThrowHit(thrown, hit.VictimId, hit.Amount, hit.Metres, now - thrown.GameTime));
            return;
        }
    }

    // This machine's player was hit by a projectile. Only a throw that carried that damage can be it (a dart 35, a spear
    // 30): of those, the one that left from nearest where the hit came from, or, when the game gives the projectile's own
    // place for that, the oldest in the air. One whose damage could not be read counts only while it is the only throw
    // at a player in the air. A world that scales what enemies deal matches no damage at all, not even a thrower's own
    // spear's: there the place alone decides. Anything else is another thrower's, by the game's own choice, and no throw
    // of ours: a spear's 30 while only darts of ours are in the air is a spear the game threw.
    private static void OnThrowHitPlayer(IncomingHit hit)
    {
        if (hit.Impact != ImpactType.Projectile || Flying.Count == 0) return;
        var now = Time.time;
        var from = new Vector3(hit.From.X, hit.From.Y, hit.From.Z);
        int best = -1, oldest = -1, unread = -1, placed = -1, open = 0;
        float nearest = HitMetres, nearestAny = HitMetres;
        var scaled = true;
        for (var i = 0; i < Flying.Count; i++)
        {
            var (thrown, at, damage, own) = Flying[i];
            if (thrown.TargetNpcId != 0 || now - thrown.GameTime > HitSeconds || now < thrown.GameTime) continue;
            open++;
            var metres = Vector3.Distance(at, from);
            if (metres < nearestAny) (nearestAny, placed) = (metres, i);
            if (float.IsNaN(damage))
            {
                unread = i;
                continue;
            }
            if (Math.Abs(damage - hit.Damage) >= 0.5f)
            {
                if (Math.Abs(own - hit.Damage) < 0.5f) scaled = false;
                continue;
            }
            scaled = false;
            if (oldest < 0) oldest = i;
            if (metres >= nearest) continue;
            nearest = metres;
            best = i;
        }
        var how = "by where it left";
        if (best < 0 && oldest >= 0) (best, how) = (oldest, "by its damage, the oldest in the air");
        if (best < 0 && scaled && placed >= 0) (best, how) = (placed, "by where it left; no throw in the air carried " + F(hit.Damage));
        if (best < 0 && open == 1 && unread >= 0) (best, how) = (unread, "as the only throw at a player in the air");
        if (best < 0)
        {
            if (open > 0) RuntimeEntryPoint.LogSource?.LogInfo("[Npc] the player took " + F(hit.Damage) + " from a projectile none of the " + open + " throw(s) of ours in the air carried");
            return;
        }
        var (made, place, _, _) = Flying[best];
        Flying.RemoveAt(best);
        var player = TheForest.Utils.LocalPlayer.Transform;
        var metresTo = player is { WasCollected: false } && player ? Vector3.Distance(place, player.position) : made.Metres;
        Landed(new NpcThrowHit(made, 0, hit.Damage, metresTo, now - made.GameTime), how);
    }

    private static void Landed(NpcThrowHit hit, string how = null)
    {
        ThrowsLanded[_throwsLanded++ % MaximumThrowHits] = hit;
        RuntimeEntryPoint.LogSource?.LogInfo("[Npc] npc " + hit.Throw.NpcId + "'s " + hit.Throw.Load + " hit " + (hit.VictimNpcId == 0 ? "the player" : "npc " + hit.VictimNpcId)
            + " for " + F(hit.Damage) + " at " + F(hit.Metres) + " m, " + F(hit.Seconds) + " s after it was asked (thrown from " + F(hit.Throw.Metres)
            + " m, standing " + Depth(hit.Throw.WaterDepth) + " m deep" + (how != null ? "; matched " + how : "") + ")");
        if (ThrowHit != null && LandedQueue.Count < MaximumThrowHits) LandedQueue.Add(hit);
    }

    // Every frame: loads given back once their hold is up, throws followed in the air, hits told outside the hooks that
    // saw them.
    private static void SweepLoads()
    {
        if (Flights.Count > 0) Follow();
        if (HeldLoads.Count > 0)
        {
            var now = Time.unscaledTime;
            for (var i = HeldLoads.Count - 1; i >= 0; i--)
            {
                if (now < HeldLoads[i].Until) continue;
                Restore(HeldLoads[i]);
                HeldLoads.RemoveAt(i);
            }
        }
        if (LandedQueue.Count == 0) return;
        var hits = LandedQueue.ToArray();
        LandedQueue.Clear();
        foreach (var hit in hits)
        {
            var handlers = ThrowHit;
            if (handlers == null) return;
            foreach (var handler in handlers.GetInvocationList())
            {
                try { ((Action<NpcThrowHit>)handler)(hit); }
                catch (Exception error) { GameplayRuntime.ReportHandler("npc throw hit", error); }
            }
        }
    }

    private static void GiveBack(RangedWeapon.Ammo ammo)
    {
        for (var i = HeldLoads.Count - 1; i >= 0; i--)
        {
            if (HeldLoads[i].Ammo.Pointer != ammo.Pointer) continue;
            Restore(HeldLoads[i]);
            HeldLoads.RemoveAt(i);
        }
    }

    private static void Restore(HeldLoad held)
    {
        var ammo = held.Ammo;
        if (ammo is null || ammo.WasCollected || held.Own is null || held.Own.WasCollected) return;
        ammo._properties = held.Own;
    }

    private static void Follow()
    {
        using var capture = Timings.MeasureCapture("Npc.Actions.Flight");
        var now = Time.time;
        for (var i = Flights.Count - 1; i >= 0; i--)
        {
            var flight = Flights[i];
            var projectile = flight.Projectile;
            if (projectile is null)
            {
                var weapon = flight.Weapon;
                var fired = weapon is null || weapon.WasCollected || !weapon ? null : weapon._lastFiredProjectile;
                if (fired is not null && !fired.WasCollected && fired && fired.Id != flight.Before)
                {
                    (flight.Projectile, flight.Left, flight.Last) = (fired, now, fired.transform.position);
                    continue;
                }
                if (now - flight.Throw.GameTime < HitSeconds) continue;
            }
            else if (!projectile.WasCollected && projectile && projectile.gameObject.activeInHierarchy && now - flight.Left < FlightSeconds)
            {
                // One that has stopped moving has come down and stays where it struck.
                var at = projectile.transform.position;
                if (now - flight.Left < 0.1f || (at - flight.Last).sqrMagnitude > 0.0001f)
                {
                    Sample(flight, at);
                    continue;
                }
            }
            Flown(flight, now);
            Flights.RemoveAt(i);
        }
    }

    // Where it passed the target's distance from the thrower: how high over the target's feet, and how far to one side.
    private static void Sample(Flight flight, Vector3 at)
    {
        var line = Flat(flight.Target - flight.From);
        var target = line.magnitude;
        var was = Flat(flight.Last - flight.From);
        var here = Flat(at - flight.From);
        if (float.IsNaN(flight.Passed) && was.magnitude < target && here.magnitude >= target)
        {
            var share = (target - was.magnitude) / (here.magnitude - was.magnitude);
            flight.Passed = flight.Last.y + (at.y - flight.Last.y) * share - flight.Target.y;
            var side = was + (here - was) * share;
            flight.Wide = Math.Abs(line.x * side.z - line.z * side.x) / target;
        }
        flight.Last = at;
    }

    private static void Flown(Flight flight, float now)
    {
        var thrown = flight.Throw;
        var line = "npc " + thrown.NpcId + "'s " + thrown.Load + " at " + (thrown.TargetNpcId != 0 ? "npc " + thrown.TargetNpcId : "the player") + " from "
            + F(thrown.Metres) + " m ";
        if (flight.Projectile is null) line += "never left the hand";
        else
        {
            var last = flight.Last;
            var ground = Physics.Raycast(last + Vector3.up, Vector3.down, out var hit, 60f, GroundLayers) ? F2(last.y - hit.point.y) + " m above the ground" : "over no ground";
            line += "flew " + F2(now - flight.Left) + " s: " + (float.IsNaN(flight.Passed) ? "fell short; " : "passed " + F2(flight.Passed) + " m over the target's feet, "
                + F2(flight.Wide) + " m to the side; ") + "last seen " + F(Flat(last - flight.From).magnitude) + " m out, " + F2(last.y - flight.Target.y)
                + " m over the target's feet and " + ground;
        }
        FlightsFlown[_flightsFlown++ % MaximumFlights] = line;
        RuntimeEntryPoint.LogSource?.LogInfo("[Npc] " + line);
    }

    private static string F2(float value) => value.ToString("0.00", CultureInfo.InvariantCulture);

    private static void ResetLoads()
    {
        foreach (var held in HeldLoads) Restore(held);
        HeldLoads.Clear();
        foreach (var copy in LoadCopies.Values)
            if (copy is not null && !copy.WasCollected && copy) UnityEngine.Object.Destroy(copy);
        LoadCopies.Clear();
        Flying.Clear();
        Flights.Clear();
        LandedQueue.Clear();
        _throwsMade = _throwsLanded = _flightsFlown = 0;
        _deepestThrow = 0;
    }

    internal static void DescribeThrows(List<string> lines, int count)
    {
        lines.Add("throws: " + _throwsMade + " started by actions, " + _throwsLanded + " of them hit; the deepest a thrower stood " + Depth(_deepestThrow)
            + " m; " + HeldLoads.Count + " load(s) held, " + LoadCopies.Count + " made");
        var made = RecentThrows;
        for (var i = Math.Max(0, made.Count - count); i < made.Count; i++)
        {
            var thrown = made[i];
            lines.Add("  " + F(Time.time - thrown.GameTime) + " s ago npc " + thrown.NpcId + " of family " + thrown.FamilyId + ": " + thrown.Load + " at "
                + (thrown.TargetNpcId != 0 ? "npc " + thrown.TargetNpcId : "player " + thrown.Player) + " from " + F(thrown.Metres) + " m, standing "
                + Depth(thrown.WaterDepth) + " m deep");
        }
        var landed = RecentThrowHits;
        for (var i = Math.Max(0, landed.Count - count); i < landed.Count; i++)
        {
            var hit = landed[i];
            lines.Add("  hit: npc " + hit.Throw.NpcId + "'s " + hit.Throw.Load + " on " + (hit.VictimNpcId == 0 ? "the player" : "npc " + hit.VictimNpcId) + ", "
                + F(hit.Damage) + " at " + F(hit.Metres) + " m");
        }
        var flown = InOrder(FlightsFlown, _flightsFlown);
        for (var i = Math.Max(0, flown.Count - count); i < flown.Count; i++) lines.Add("  flight: " + flown[i]);
    }

    internal static string DescribeWeapon(int npcId)
    {
        var actor = NpcDirectory.FindActor(npcId);
        if (actor == null) return "npc " + npcId + " is not a full actor near a player";
        var spears = Spears(actor) > 0 || CanCarrySpears(actor);
        var weapon = HeldWeapon(actor, spears ? SpearItem : RockItem);
        if (weapon == null) return "npc " + npcId + " holds nothing it throws";
        var properties = weapon._ammo?._properties;
        var info = properties is null || properties.WasCollected ? null : properties.ProjectileInfo;
        return "npc " + npcId + " throws " + (properties is null || properties.WasCollected ? "nothing" : properties.name)
            + (info is null || info.WasCollected ? "" : ": damage " + F(info.muzzleDamage) + ", " + F(info.maxSpeed) + " m/s, drag " + info.dragCoefficient.ToString("0.###", CultureInfo.InvariantCulture)
                + " (" + info.precalculatedDrag.ToString("0.#####", CultureInfo.InvariantCulture) + " worked out), " + F(info.weight) + " kg")
            + "; aims " + F(weapon._vailVerticalAdjustAngle) + " deg low and " + weapon._vailVerticalAdjustByDist.ToString("0.###", CultureInfo.InvariantCulture)
            + " a metre, spread " + F(weapon._vailAngleVariation) + ", lead " + weapon._vailShotLeadPerMeter.ToString("0.###", CultureInfo.InvariantCulture)
            + ", turns up to " + F(weapon._vailMaxAngleAdjust) + ", tilts up to " + F(weapon._vailPitchAim) + (weapon._vailForceDrop ? ", drops it" : "")
            + "; flies " + F2(weapon.lifetime) + " s at most" + Air();
    }

    // The flight's own settings: drag is the projectile's worked-out drag times the air's density.
    private static string Air()
    {
        var handler = Ballistics.BulletHandler._instance;
        var settings = handler is null || handler.WasCollected || !handler ? null : handler.ballisticSettings;
        if (settings is null || settings.WasCollected || !settings) return "";
        return ", air density " + settings.AirDensity.ToString("0.###", CultureInfo.InvariantCulture) + (settings.BulletDrag ? "" : ", no drag")
            + (settings.BulletDrop ? "" : ", no drop") + ", gravity " + F2(Physics.gravity.y);
    }

    private static IReadOnlyList<T> InOrder<T>(T[] ring, int written)
    {
        var count = Math.Min(written, ring.Length);
        var list = new T[count];
        for (var i = 0; i < count; i++) list[i] = ring[(written - count + i) % ring.Length];
        return list;
    }

    private static string Depth(float metres) => metres.ToString("0.00", CultureInfo.InvariantCulture);
}
