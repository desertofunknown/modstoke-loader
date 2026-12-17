// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Diagnostics;
using System.Globalization;
using Ballistics;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using global::Sons.Ai.Vail;
using global::Sons.Items.Core;
using global::Sons.Weapon;
using TheForest.Utils;
using UnityEngine;

namespace Modstoke.Sons.Combat;

// What the local player's own rounds do where they land, from their AmmunitionRound, while the ballistics claim flies
// them by their energy (BallisticTuning.DamageBySpeed): a TASER probe lands only within its wire's reach, a round that
// opens up stops in an armour plate and a hard one breaks the plate and goes on, and a solid round with energy left goes
// on through a body to whatever stands behind it on its line. The shooter's machine prices its own hits, so a joined
// player's rounds do the same and the server takes their damage as it takes any shot's.
internal static partial class CombatHooks
{
    // A solid round spends about 750 J a metre in flesh at a 9 mm's area (the claim's weights are masses at that area):
    // a 124 gr 9 mm ball round, 490 J at the muzzle, goes some 65 cm into ordnance gelatine and out of the far side of a
    // man's chest with half its energy. A body is looked through for at most ThroughMetres, and a round that comes out
    // slower than SpentSpeed has nothing left to do.
    private const float FleshJoulesPerMetre = 750f, ThroughMetres = 1.5f, SpentSpeed = 40f, OnSeconds = 1.5f, PastExit = .02f;
    // A hard round breaks a plate of bone or bark and spends part of its damage doing it, the less the harder it is:
    // three tenths at a solid round's Penetration, so the M61 AP keeps 85 %, the hard cast 79 % and M80 ball 75 %.
    private const float PlateLoss = .3f;

    private static readonly Il2CppStructArray<RaycastHit> Behind = new(16);
    // The local round whose receivers are being told: its round data, what fired it, and the body it struck.
    private static AmmunitionRound _round;
    private static BulletInfo _roundInfo;
    private static Ballistics.Weapon _roundWeapon;
    private static Transform _roundRoot;
    private static int _roundUid;
    private static DamageNode _struck;
    // The share of its energy the round still has in that body: less than all of it behind a plate it broke.
    private static float _struckKeeps = 1f;
    // The ammunition item last asked about and the game's round data for it.
    private static int _knownAmmo;
    private static IntPtr _knownInfo;
    // Where the local player's last shot left the muzzle, and when.
    private static Vector3 _muzzle = new(float.NaN, 0, 0);
    private static float _muzzleAt;
    // A plate the local round is in, its own figures to put back, and the raw damage the node behind it takes.
    private static DamageNode _plate;
    private static float _plateAbsorbs, _plateBreaks, _behindPlate;
    private static bool _platePasses;

    private static bool Honest => BallisticTuning.DamageBySpeed;

    // The shot's rounds are added as the gun fires: the newest of the held weapon's is at its muzzle.
    private static void Fired(WeaponShot shot)
    {
        var handler = BulletHandler._instance;
        var weapon = WeaponHandling.HeldRangedWeapon;
        var list = handler is null || handler.WasCollected || weapon is null || weapon.WasCollected ? null : handler.Bullets;
        if (list is null || list.WasCollected) return;
        for (var i = list.Count - 1; i >= 0; i--)
        {
            var bullet = list[i];
            if (bullet.weapon is null || bullet.weapon.WasCollected || bullet.weapon.Pointer != weapon.Pointer) continue;
            _muzzle = bullet.position;
            _muzzleAt = Time.time;
            return;
        }
    }

    // Whether what landed is the local player's round from the held weapon, as its loaded ammunition's own data; if so,
    // which round it is and what fired it.
    private static bool Ours(SurfaceImpactInfo impact)
    {
        var weapon = impact.weapon;
        var held = WeaponHandling.HeldRangedWeapon;
        var info = impact.bulletInfo;
        if (weapon is null || held is null || info is null || held.WasCollected || weapon.Pointer != held.Pointer) return false;
        var ammo = WeaponHandling.Held.AmmoItemId;
        if (ammo != _knownAmmo) (_knownAmmo, _knownInfo) = (ammo, RoundData(ammo));
        if (_knownInfo == IntPtr.Zero || _knownInfo != info.Pointer) return false;
        _round = WeaponRounds.RoundOf(ammo);
        (_roundInfo, _roundWeapon, _roundRoot, _roundUid) = (info, weapon, impact.weaponRootTransform, impact.scatterShotUid);
        return true;
    }

    private static IntPtr RoundData(int ammoItemId)
    {
        var item = ammoItemId > 0 ? ItemDatabaseManager.ItemById(ammoItemId) : null;
        var rounds = item == null ? null : item._ammoProperties;
        var info = rounds == null ? null : rounds.ProjectileInfo;
        return info is null || info.WasCollected ? IntPtr.Zero : info.Pointer;
    }

    // A tethered probe stops where its wire runs out: one that lands further than its round's Reach from the muzzle never
    // reaches what it struck, so nothing there is told of it.
    private static bool Landed(SurfaceImpactInfo impact)
    {
        _round = null;
        _struck = null;
        if (impact is null || !Honest || !Ours(impact) || !(_round.Reach > 0) || float.IsNaN(_receiversPoint.x)) return true;
        // A probe lands within a fraction of a second; a muzzle older than a round's flight is another shot's.
        var from = Time.time - _muzzleAt <= OnSeconds ? _muzzle : new Vector3(float.NaN, 0, 0);
        if (float.IsNaN(from.x))
        {
            var view = LocalPlayer.MainCamTr;
            if (view is null || view.WasCollected) return true;
            from = view.position;
        }
        var metres = Vector3.Distance(from, _receiversPoint);
        var lands = metres <= _round.Reach;
        if (BallisticTuning.Tracing)
            BallisticTuning.Trace(string.Format(CultureInfo.InvariantCulture, "a probe struck {0} {1:0.00} m out on its wire's {2:0.##} m: {3}",
                impact.rayHit.collider is { WasCollected: false } struck && struck ? struck.name : "something", metres, _round.Reach,
                lands ? "it lands" : "it never lands"));
        if (!lands) _round = null;
        return lands;
    }

    // The intact plate the local round met first. A round that opens up (Penetration under 1) spends itself in it: the
    // plate soaks up the whole hit, nothing counts against the body or reaches it, and the plate breaks by its own strength
    // or the zone's rule. A hard one (over 1) leaves the plate nothing to soak up or hold: the game breaks it off and
    // passes the round on, which goes into the body behind with the share it keeps. A solid round meets it as the game has it.
    private static void MeetPlate(DamageNode plate, IImpactData data)
    {
        if (!Honest || _round is not { } round || round.Penetration == 1f || !plate._isArmour || !plate._useBreak || plate._isBroken) return;
        if (_impactProjectile is not (ImpactProjectileType.Bullet or ImpactProjectileType.HeavyBullet or ImpactProjectileType.ShotgunBuckshot
            or ImpactProjectileType.ShotgunSlug))
            return;
        _plate = plate;
        _plateAbsorbs = plate._damageAbsorptionAmount;
        _plateBreaks = plate._breakAmount;
        _platePasses = plate._updateImpactDamage;
        if (round.Penetration < 1f)
        {
            // What the plate soaks up is taken off what passes on only where the plate updates the hit.
            plate._damageAbsorptionAmount = float.MaxValue;
            plate._updateImpactDamage = true;
            return;
        }
        plate._damageAbsorptionAmount = 0;
        plate._breakAmount = plate._currentAppliedNodeDamage;
        _behindPlate = data.RemainingRawDamage * (1 - PlateLoss / round.Penetration);
    }

    // The node behind the plate a hard round broke: it takes what the round kept.
    private static void BehindPlate(IImpactData data)
    {
        if (_behindPlate <= 0) return;
        if (BallisticTuning.Tracing)
            BallisticTuning.Trace(string.Format(CultureInfo.InvariantCulture, "a {0:0.##} penetration round broke the plate and goes on with {1:0.##} of {2:0.##} raw",
                _round?.Penetration ?? 1f, _behindPlate, data.RemainingRawDamage));
        data.SetRemainingRawDamage(_behindPlate);
        _behindPlate = 0;
    }

    private static void LeavePlate()
    {
        var plate = _plate;
        _plate = null;
        _behindPlate = 0;
        if (plate is null || plate.WasCollected) return;
        if (BallisticTuning.Tracing)
            BallisticTuning.Trace(string.Format(CultureInfo.InvariantCulture, "plate {0}: {1:0.##} of {2:0.##} taken, {3}", plate._name,
                plate._currentAppliedNodeDamage, _plateBreaks, plate._isBroken ? "broken" : "holding"));
        // A hard round that broke the plate is in the body behind it with what it kept.
        if (_round is { Penetration: > 1f } round && plate._isBroken && plate._parentDamageNode is { WasCollected: false } behind)
            (_struck, _struckKeeps) = (behind, 1 - PlateLoss / round.Penetration);
        plate._damageAbsorptionAmount = _plateAbsorbs;
        plate._breakAmount = _plateBreaks;
        plate._updateImpactDamage = _platePasses;
    }

    // A solid round that struck a body goes on out of its far side with the energy the flesh left it, and may strike the
    // next body on its line: rifle ball and AP, the .338, hard cast and slugs. Hollow and soft points stay in it, as do
    // pellets and bean bags.
    private static void PassOn()
    {
        var node = _struck;
        var keeps = _struckKeeps;
        _struck = null;
        _struckKeeps = 1f;
        if (node is null || node.WasCollected || !Honest || _round is not { Penetration: >= 1f } || _roundInfo is null || _roundInfo.WasCollected) return;
        if (_impactProjectile is not (ImpactProjectileType.Bullet or ImpactProjectileType.HeavyBullet or ImpactProjectileType.ShotgunSlug)) return;
        var speed = _receiversPath.magnitude;
        var handler = BulletHandler._instance;
        if (float.IsNaN(_receiversPoint.x) || !(speed > SpentSpeed) || handler is null || handler.WasCollected) return;
        // Bushes and other things that take hits have nodes too; only a creature's body is gone through.
        if (node.GetComponentInParent<VailActor>() == null) return;
        var started = Stopwatch.GetTimestamp();
        var path = _receiversPath / speed;
        var settings = handler.ballisticSettings;
        var triggers = settings is null || settings.WasCollected ? QueryTriggerInteraction.UseGlobal : settings.TriggerInteraction;
        var depth = Depth(node.transform.root, _receiversPoint, path, _roundInfo.hitMask.value, triggers);
        speed *= MathF.Sqrt(keeps);
        var energy = .5f * _roundInfo.weight * speed * speed;
        var spent = FleshJoulesPerMetre * depth;
        var exit = depth > 0 && energy > spent ? speed * MathF.Sqrt(1 - spent / energy) : 0;
        var goes = exit > SpentSpeed && GoOn(handler, _receiversPoint + path * (depth + PastExit), path, exit);
        if (BallisticTuning.Tracing)
            BallisticTuning.Trace(string.Format(CultureInfo.InvariantCulture, "through {0}: {1:0.##} m of it at {2:0.#} m/s, {3:0} J against {4:0} J, {5} ({6:0} us)",
                node._name, depth, speed, energy, spent, goes ? "goes on at " + exit.ToString("0.#", CultureInfo.InvariantCulture) + " m/s"
                    : exit > SpentSpeed ? "has no bullet to go on as" : "stays in", (Stopwatch.GetTimestamp() - started) * 1e6 / Stopwatch.Frequency));
    }

    // The game reads a landing round's own bullet object, so the round going on takes one from the gun's pool as a fired
    // one does; the handler puts it back when the round stops.
    private static bool GoOn(BulletHandler handler, Vector3 start, Vector3 path, float speed)
    {
        var prefab = _roundWeapon is { WasCollected: false } weapon ? weapon.bulletPrefab : null;
        var pool = PoolingManager.instance;
        var shown = prefab == null || pool == null ? null : pool.Get(prefab.gameObject, start);
        var visual = shown == null ? null : shown.GetComponent<Bullet>();
        if (visual == null) return false;
        var data = new BulletData(_roundInfo, start, path, OnSeconds, visual, _roundWeapon, _roundUid, 0f);
        data.velocity = path * speed;
        data.weaponRootTransform = _roundRoot;
        data.completedInitialRayCheck = true;
        handler.AddBullet(data);
        return true;
    }

    // How far a line that went into a body runs inside it: to the far side of the last of that actor's damage colliders
    // it crosses within ThroughMetres, found by looking back along it. 0 when none is found.
    private static float Depth(Transform actor, Vector3 entry, Vector3 path, int mask, QueryTriggerInteraction triggers)
    {
        var count = Physics.RaycastNonAlloc(new Ray(entry + path * ThroughMetres, -path), Behind, ThroughMetres, mask, triggers);
        var depth = 0f;
        for (var i = 0; i < count && i < Behind.Length; i++)
        {
            var hit = Behind[i];
            var collider = hit.collider;
            if (collider is null || collider.WasCollected || collider.transform.root.Pointer != actor.Pointer || collider.GetComponent<DamageNode>() == null) continue;
            depth = Math.Max(depth, ThroughMetres - hit.distance);
        }
        return depth;
    }
}
