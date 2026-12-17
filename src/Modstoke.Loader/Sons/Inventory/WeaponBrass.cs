// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using HarmonyLib;
using Modstoke.Loader;
using global::Sons.Utilities;
using global::Sons.Weapon;
using TheForest.Items.Inventory;
using TheForest.Utils;
using UnityEngine;

namespace Modstoke.Sons
{
    /// <summary>
    /// Spent cases as brass to bring home. A round given a brass item leaves the case its gun throws lying for minutes
    /// instead of seconds, and a player who crouches still over cases picks up a handful into the pockets as that item.
    /// </summary>
    /// <remarks>
    /// The cases are the game's own, thrown as it throws them (local, other players' and armed NPCs' guns alike); only
    /// how long they stay is changed, and a picked-up case goes as the game removes one. The game's revolvers, pump guns
    /// and bolt rifles throw none: the local player's revolver drops the cases it fired from its chambers at the
    /// ejector's stroke, and a pump gun or bolt rifle throws each one out of its port as the hand runs the action back.
    /// A brass item given its own case models (<see cref="TrySetCases"/>) shows them in place of the game's case. The
    /// game's cases land silently; these sound as they strike the ground, by what the ground is (<see cref="TrySetSounds"/>).
    /// At most <see cref="MostKept"/> lie at once, the oldest going first. Picking up is single player and on a host.
    /// </remarks>
    public static class WeaponBrass
    {
        /// <summary>How many thrown cases lie at once.</summary>
        public const int MostKept = 64;

        /// <summary>
        /// Where in the revolver's reload intro (its normalised time) the spent cases fall: the game's own ejection, and
        /// the palm's stroke on the ejector rod when a speedloader goes in.
        /// </summary>
        public const float EjectAt = 0.36f, EjectAtWithLoader = 0.449f;

        // Seconds a revolver's cases wait for the intro before falling anyway, and a pump or bolt gun's case for its rack.
        private const float EjectWait = 4f, CycleWait = 2.5f;

        // Where the game's hands run a pump or bolt back, by the upper body layer's state (its full path hash) and its
        // normalised time; the game's own guns move no part of their action. The pump racked after a shot from the hip, an
        // aimed one and a cooled one, and the rifle's bolt.
        private static readonly (int State, string Name, float At)[] Racks =
        {
            (-1924665529, "shotgunFire", .5f), (1233992139, "shotgunAimFire", .5f), (411782850, "shotgunReload", .5f),
            (542417240, "shotgunReloadCool", .5f), (-101244301, "RifleAimReload", .44f),
        };
        // The revolver's reload intro.
        private const int RevolverIntro = -1030712774;

        // The parts of the game's guns that hold the bolt and lay out the receiver (x right, y up, z to the muzzle).
        private static readonly string[] Bolts = { "ShotgunHammerMesh", "RifleBolt" };
        private static readonly string[] Receivers = { "ShotgunBodyMesh", "Rifle 1", "Rifle" };
        // The cylinder's rear face behind its spin node, and the chambers' circle about it (the 686's).
        private const float RearFace = 0.010f, Chambers = 0.0155f;

        private const float KeepSeconds = 240f, Reach = 1.4f, Stillness = 0.45f, Resting = 1.2f;
        private const int Handful = 12;

        // A case strikes the ground where its speed jolts (m/s) beyond what gravity gave it in the frame: from Jolt it is
        // heard, from Loud at full level. Strikes sound at least Apart seconds apart and at most Rings times a case, while it
        // is between Launched and Ringing seconds old (its throw is not a strike). Soft ground (sand, earth, grass, snow)
        // gives only the first strike, at SoftLevel; wood dulls it to WoodLevel.
        private const float Jolt = 0.45f, Loud = 3f, Apart = 0.07f, Launched = 0.1f, Ringing = 3f, SoftLevel = 0.3f, WoodLevel = 0.7f,
            Least = 0.15f;
        private const int Rings = 4;
        private static readonly Vector3 Fall = new(0f, -9.81f, 0f);

        // Brass without sounds of its own lands as the game's 9 mm rounds do (the game sounds a dropped item's landing with
        // its mouse-over sound), with a coin's click for each bounce, and a case into water splashes.
        private const string RoundsLanding = "event:/SotF Events/player sounds/Inv/MouseOvers/mouseover_9mmAmmo",
            Click = "event:/SotF Events/player sounds/Inv/MouseOvers/mouseover_Coins", Splash = "event:/physics/water/water_impact_small";

        private sealed class Lying
        {
            internal DestroyAfter Timer;
            internal GameObject Case;
            internal Transform Place;
            internal Rigidbody Body;
            internal Vector3 Moving;
            internal int Brass, Hits;
            internal float At, Rang = -1f;
            internal bool Moved;
        }

        private struct Thrown
        {
            internal string Prefab;
            internal Vector3 From;
            internal int Brass, Frame;
        }

        // A brass item's case models, each mesh with its material, taken in turn.
        private sealed class Look
        {
            internal readonly List<Mesh> Meshes = new();
            internal readonly List<Material> Materials = new();
            internal int Next;
        }

        // A pump or bolt gun's fired case, thrown as the hand runs its action back.
        private sealed class Cycling
        {
            internal RangedWeaponController Gun;
            internal Transform Receiver, Bolt;
            internal int Brass;
            internal float Since;
            internal bool Racking;
        }

        // A revolver's spent cases still to fall.
        private sealed class Ejecting
        {
            internal RangedWeaponController Gun;
            internal int Brass, Left, Thrown;
            internal float Since, Mark;
        }

        private static readonly Dictionary<int, int> ByRound = new();
        private static readonly Dictionary<int, string> Owners = new();
        private static readonly Dictionary<int, Func<GameObject>> Sources = new();
        private static readonly Dictionary<int, Look> Looks = new();
        private static readonly Dictionary<int, (string Landing, string Bounce)> Sounds = new();
        private static readonly Dictionary<int, int> Fired = new();
        private static readonly List<Cycling> Cycles = new();
        private static readonly List<Thrown> Pending = new();
        private static readonly List<Lying> Kept = new();
        private static readonly List<Ejecting> Ejects = new();
        private static readonly System.Random Dice = new();
        private static GameObject _anyCase;
        private static bool _hooked, _commandAdded, _warned, _noCase;
        private static float _still, _last;
        private static string _lastPickup = "none yet", _lastCycle = "none yet", _lastRing = "none yet";

        /// <summary>
        /// Gives a round a brass item: the case a gun throws when it fires <paramref name="roundItemId"/> lies for minutes
        /// and is picked up as one <paramref name="brassItemId"/>.
        /// </summary>
        public static bool TryAdd(string modId, int roundItemId, int brassItemId, out string problem)
        {
            problem = null;
            if (string.IsNullOrWhiteSpace(modId) || roundItemId <= 0 || brassItemId <= 0)
                problem = "A mod id, a round and a brass item are needed.";
            else if (ByRound.TryGetValue(roundItemId, out var known) && known != brassItemId)
                problem = "Item " + roundItemId + " already leaves brass item " + known + " from " + Owners[roundItemId] + ".";
            if (problem != null) return false;
            ByRound[roundItemId] = brassItemId;
            Owners[roundItemId] = modId;
            Hook();
            return true;
        }

        /// <summary>The brass item a round leaves, or 0.</summary>
        public static int BrassOf(int roundItemId) => ByRound.TryGetValue(roundItemId, out var brass) ? brass : 0;

        /// <summary>
        /// Gives a brass item its own fired cases: each mesh under the renderers of what <paramref name="source"/> returns
        /// (asked once, when a case of that brass is first thrown) is one case model with its material, in metres, and the
        /// thrown cases take them in turn in place of the game's case. Not on a dedicated server.
        /// </summary>
        public static bool TrySetCases(string modId, int brassItemId, Func<GameObject> source, out string problem)
        {
            problem = null;
            if (string.IsNullOrWhiteSpace(modId) || brassItemId <= 0 || source == null)
                problem = "A mod id, a brass item and its case models are needed.";
            else if (Sources.ContainsKey(brassItemId))
                problem = "Brass item " + brassItemId + " already has its cases.";
            if (problem != null) return false;
            Sources[brassItemId] = source;
            return true;
        }

        /// <summary>
        /// How a brass item's thrown cases sound as they strike the ground: <paramref name="landing"/>, the path of one of the
        /// game's sound events, for the first strike, and <paramref name="bounce"/> for the lighter ones after it (null for
        /// none), each at a level by how hard the case struck. On soft ground only the first strike is heard, quietly, and
        /// into water a case splashes. Brass without sounds of its own lands as the game's 9 mm rounds do, with a small
        /// click for each bounce. Heard on this machine only.
        /// </summary>
        public static bool TrySetSounds(string modId, int brassItemId, string landing, string bounce, out string problem)
        {
            problem = null;
            if (string.IsNullOrWhiteSpace(modId) || brassItemId <= 0 || string.IsNullOrWhiteSpace(landing))
                problem = "A mod id, a brass item and a landing sound are needed.";
            else if (Sounds.ContainsKey(brassItemId))
                problem = "Brass item " + brassItemId + " already has its sounds.";
            if (problem != null) return false;
            Sounds[brassItemId] = (landing, bounce);
            return true;
        }

        /// <summary>
        /// Drops the local player's held revolver's spent cases from its chambers now instead of at
        /// <see cref="EjectAt"/>, for an animation of its own that knows its ejector's stroke; the cases dropped.
        /// </summary>
        public static int Eject()
        {
            var count = 0;
            for (var i = Ejects.Count - 1; i >= 0; i--)
            {
                count += Drop(Ejects[i]);
                Ejects.RemoveAt(i);
            }
            return count;
        }

        private static void Hook()
        {
            if (!_commandAdded)
                _commandAdded = ServerHosting.RegisterCommand("weapon.brass", "weapon.brass [gather]: the rounds that leave brass, the cases lying near, the last pump or bolt gun's throw, the last case heard landing and the last pick-up; gather picks up what lies within reach as crouching does", Command);
            if (_hooked || GameBuild.IsDedicatedServer) return;
            _hooked = true;
            try
            {
                var harmony = new HarmonyLib.Harmony(RuntimeEntryPoint.PluginGuid + ".sons-weapon-brass");
                harmony.Patch(AccessTools.Method(typeof(RangedWeaponController), nameof(RangedWeaponController.SpawnCasing), Type.EmptyTypes),
                    prefix: new HarmonyMethod(typeof(WeaponBrass), nameof(BeforeThrow)));
                harmony.Patch(AccessTools.Method(typeof(DestroyAfter), nameof(DestroyAfter.InvokeDestroy), Type.EmptyTypes),
                    prefix: new HarmonyMethod(typeof(WeaponBrass), nameof(BeforeTimer)));
                harmony.Patch(AccessTools.Method(typeof(RangedWeaponController), "SetIsReloading", new[] { typeof(bool) }),
                    prefix: new HarmonyMethod(typeof(WeaponBrass), nameof(BeforeReloading)));
                Combat.WeaponHandling.ShotFired += OnShot;
            }
            catch (Exception error)
            {
                RuntimeEntryPoint.LogSource?.LogWarning("Spent cases go as quickly as the game's: " + error.Message);
            }
        }

        // The gun is about to throw its case: what it fired and from where, for the case's timer to find.
        private static void BeforeThrow(RangedWeaponController __instance)
        {
            try
            {
                if (__instance == null || !__instance) return;
                var weapon = __instance._rangedWeapon;
                var ammo = weapon != null && weapon ? weapon._ammo : null;
                if (ammo == null || ammo.WasCollected || !ByRound.TryGetValue(ammo._type, out var brass)) return;
                var prefab = __instance._ammoSpawn;
                var from = __instance._ammoEmpty;
                if (prefab == null || !prefab || from == null || !from) return;
                _anyCase = prefab;
                if (Pending.Count >= 16) Pending.RemoveAt(0);
                Pending.Add(new Thrown { Prefab = prefab.name, From = from.transform.position, Brass = brass, Frame = Time.frameCount });
            }
            catch (Exception error)
            {
                WarnOnce(error);
            }
        }

        // A thrown case starts its timer the frame after: it is given minutes, and kept for picking up.
        private static void BeforeTimer(DestroyAfter __instance)
        {
            if (Pending.Count == 0) return;
            try
            {
                var frame = Time.frameCount;
                for (var i = Pending.Count - 1; i >= 0; i--)
                    if (frame - Pending[i].Frame > 10) Pending.RemoveAt(i);
                if (Pending.Count == 0 || __instance == null || !__instance) return;
                var thrown = __instance.gameObject;
                var name = thrown.name;
                var place = thrown.transform;
                var at = -1;
                for (var i = 0; i < Pending.Count && at < 0; i++)
                    if (name.StartsWith(Pending[i].Prefab, StringComparison.Ordinal) && (place.position - Pending[i].From).sqrMagnitude < 1f)
                        at = i;
                if (at < 0) return;
                var brass = Pending[at].Brass;
                Pending.RemoveAt(at);
                __instance._destroyTime = KeepSeconds;
                __instance._randomizeDelayTime = false;
                __instance._useUnscaledTime = false;
                __instance._destroyDistance = 0f;
                Dress(thrown, brass);
                // A case this small, swept as the game sweeps it, falls through the ground between two physics steps.
                var body = thrown.GetComponent<Rigidbody>();
                if (Alive(body)) body.collisionDetectionMode = CollisionDetectionMode.Continuous;
                Kept.Add(new Lying { Timer = __instance, Case = thrown, Place = place, Body = body, Brass = brass, At = Time.time });
                while (Kept.Count > MostKept)
                {
                    Remove(Kept[0]);
                    Kept.RemoveAt(0);
                }
            }
            catch (Exception error)
            {
                WarnOnce(error);
            }
        }

        // The case thrown shows the brass's own model, at the model's size, its collider fitted to it.
        private static void Dress(GameObject thrown, int brass)
        {
            if (LookOf(brass) is not { } look || look.Meshes.Count == 0) return;
            var filter = thrown.GetComponent<MeshFilter>();
            var renderer = thrown.GetComponent<MeshRenderer>();
            if (filter == null || !filter || renderer == null || !renderer) return;
            var at = look.Next++ % look.Meshes.Count;
            var mesh = look.Meshes[at];
            filter.sharedMesh = mesh;
            renderer.sharedMaterial = look.Materials[at];
            var place = thrown.transform;
            var scale = place.lossyScale;
            if (scale.x > 1e-4f && scale.y > 1e-4f && scale.z > 1e-4f)
            {
                var own = place.localScale;
                place.localScale = new Vector3(own.x / scale.x, own.y / scale.y, own.z / scale.z);
            }
            if (thrown.GetComponent<BoxCollider>() is { } box && box)
            {
                box.center = mesh.bounds.center;
                box.size = mesh.bounds.size;
            }
        }

        private static Look LookOf(int brass)
        {
            if (Looks.TryGetValue(brass, out var look)) return look;
            Looks[brass] = look = new Look();
            if (!Sources.TryGetValue(brass, out var source)) return look;
            var models = source();
            if (models == null || !models) return look;
            foreach (var filter in models.GetComponentsInChildren<MeshFilter>(true))
            {
                var renderer = filter.GetComponent<MeshRenderer>();
                if (filter.sharedMesh == null || renderer == null || renderer.sharedMaterial == null) continue;
                look.Meshes.Add(filter.sharedMesh);
                look.Materials.Add(renderer.sharedMaterial);
            }
            return look;
        }

        // A shot of the local player's: counted for a revolver's reload, and a gun that throws no case of its own (a pump gun,
        // a bolt rifle) has its action watched until it opens.
        private static void OnShot(Combat.WeaponShot shot)
        {
            Fired[shot.ItemId] = Fired.TryGetValue(shot.ItemId, out var fired) ? fired + 1 : 1;
            try
            {
                var inventory = LocalPlayer.Inventory;
                var held = inventory != null && inventory ? inventory.RightHandItem : null;
                if (held == null || held.WasCollected || held._itemID != shot.ItemId || held.ItemObject is not { } item || !item) return;
                var gun = item.GetComponentInChildren<RangedWeaponController>(true);
                if (!Alive(gun) || Alive(gun._ammoSpawn) || gun.TryCast<RevolverWeaponController>() != null) return;
                var weapon = gun._rangedWeapon;
                var ammo = Alive(weapon) ? weapon._ammo : null;
                if (ammo == null || ammo.WasCollected || !ByRound.TryGetValue(ammo._type, out var brass)) return;
                for (var i = Cycles.Count - 1; i >= 0; i--)
                    if (Cycles[i].Gun == null || Cycles[i].Gun.Pointer == gun.Pointer)
                    {
                        Cycle(Cycles[i], "fired again first");
                        Cycles.RemoveAt(i);
                    }
                var root = Alive(weapon) ? weapon.transform : gun.transform;
                Cycles.Add(new Cycling
                {
                    Gun = gun, Receiver = PartOf(root, Receivers) ?? root, Bolt = PartOf(root, Bolts), Brass = brass, Since = Time.time
                });
            }
            catch (Exception error)
            {
                WarnOnce(error);
            }
        }

        private static Transform PartOf(Transform root, string[] names)
        {
            foreach (var name in names)
                foreach (var part in root.GetComponentsInChildren<Transform>(true))
                    if (part.name == name) return part;
            return null;
        }

        // The case out of the port beside the bolt, flung to the right and up as an ejector throws it.
        private static void Cycle(Cycling cycling, string how)
        {
            if (!Alive(cycling.Receiver)) return;
            var receiver = cycling.Receiver;
            Vector3 forward = receiver.forward, right = receiver.right, up = receiver.up;
            var from = (Alive(cycling.Bolt) ? cycling.Bolt.position : receiver.position) + forward * 0.03f + right * 0.015f;
            _lastCycle = how + ", " + (Time.time - cycling.Since).ToString("0.00", CultureInfo.InvariantCulture) + " s after the shot";
            var thrown = Spawn(cycling.Gun, cycling.Brass, from, Quaternion.LookRotation(forward, up), -forward);
            if (thrown != null && thrown.GetComponent<Rigidbody>() is { } body && body)
            {
                body.velocity = right * (1.6f + Spread(0.4f)) + up * (1.1f + Spread(0.3f)) - forward * 0.3f;
                body.angularVelocity = new Vector3(Spread(12f), Spread(12f), Spread(12f));
            }
        }

        // How far the player's animator is through a rack (current state, or the one it blends into), or -1.
        private static float Rack(out string name)
        {
            name = null;
            var animator = LocalPlayer._Animator_k__BackingField;
            if (!Alive(animator)) return -1f;
            for (var layer = 0; layer < animator.layerCount; layer++)
            {
                var state = animator.GetCurrentAnimatorStateInfo(layer);
                var at = RackOf(state.m_FullPath);
                if (at < 0 && animator.IsInTransition(layer))
                {
                    state = animator.GetNextAnimatorStateInfo(layer);
                    at = RackOf(state.m_FullPath);
                }
                if (at < 0) continue;
                name = Racks[at].Name;
                return state.m_NormalizedTime;
            }
            return -1f;
        }

        private static int RackOf(int state)
        {
            for (var i = 0; i < Racks.Length; i++)
                if (Racks[i].State == state) return i;
            return -1;
        }

        private static float RackAt(string name)
        {
            foreach (var rack in Racks)
                if (rack.Name == name) return rack.At;
            return 1f;
        }

        // A revolver of the local player's starting its reload: the cases it fired fall from the cylinder at the
        // ejector's stroke, as the round in it leaves brass.
        private static void BeforeReloading(RangedWeaponController __instance, bool __0)
        {
            try
            {
                if (!__0 || __instance == null || !__instance || __instance._isReloading
                    || __instance.TryCast<RevolverWeaponController>() == null || !__instance.IsLocalPlayer()) return;
                var inventory = LocalPlayer.Inventory;
                var held = inventory != null && inventory ? inventory.RightHandItem : null;
                var ammo = __instance._rangedWeapon != null && __instance._rangedWeapon ? __instance._rangedWeapon._ammo : null;
                if (held == null || held.WasCollected || ammo == null || ammo.WasCollected) return;
                var gun = held._itemID;
                var fired = Fired.TryGetValue(gun, out var count) ? Math.Min(count, Math.Max(ammo._maxCount, 0)) : 0;
                Fired[gun] = 0;
                if (fired == 0 || !ByRound.TryGetValue(ammo._type, out var brass)) return;
                Ejects.RemoveAll(ejecting => ejecting.Gun == null || ejecting.Gun.Pointer == __instance.Pointer);
                Ejects.Add(new Ejecting
                {
                    Gun = __instance, Brass = brass, Left = fired, Since = Time.time,
                    Mark = WeaponMagazines.WillSwap(__instance._rangedWeapon) ? EjectAtWithLoader : EjectAt
                });
            }
            catch (Exception error)
            {
                WarnOnce(error);
            }
        }

        // Each frame while cases wait: a pump or bolt gun's flies once its action has run back and turns home, a revolver's
        // fall as its reload intro passes the ejector's stroke.
        internal static void Frame()
        {
            Ring();
            if (Cycles.Count > 0)
                try
                {
                    var rack = Rack(out var name);
                    for (var i = Cycles.Count - 1; i >= 0; i--)
                    {
                        var cycling = Cycles[i];
                        if (!Alive(cycling.Gun) || !cycling.Gun.isActiveAndEnabled || !Alive(cycling.Receiver))
                        {
                            Cycles.RemoveAt(i);
                            continue;
                        }
                        // The rack seen short of its stroke first, so a rack still ending as the shot goes off throws nothing.
                        string how = null;
                        if (rack >= 0 && rack < RackAt(name)) cycling.Racking = true;
                        if (cycling.Racking && rack >= RackAt(name))
                            how = name + " at " + rack.ToString("0.00", CultureInfo.InvariantCulture);
                        else if (cycling.Racking && rack < 0)
                            how = "the rack left early";
                        else if (Time.time - cycling.Since > CycleWait)
                            how = "no rack seen";
                        if (how == null) continue;
                        Cycle(cycling, how);
                        Cycles.RemoveAt(i);
                    }
                }
                catch (Exception error)
                {
                    Cycles.Clear();
                    WarnOnce(error);
                }
            if (Ejects.Count == 0) return;
            try
            {
                var animator = LocalPlayer._Animator_k__BackingField;
                var shown = -1f;
                if (Alive(animator))
                    for (var layer = 0; layer < animator.layerCount && shown < 0; layer++)
                    {
                        var state = animator.GetCurrentAnimatorStateInfo(layer);
                        if (state.m_FullPath == RevolverIntro) shown = state.m_NormalizedTime;
                    }
                for (var i = Ejects.Count - 1; i >= 0; i--)
                {
                    var ejecting = Ejects[i];
                    if (!Alive(ejecting.Gun) || !ejecting.Gun.isActiveAndEnabled) Ejects.RemoveAt(i);
                    else if (shown >= ejecting.Mark || Time.time - ejecting.Since > EjectWait)
                    {
                        Drop(ejecting);
                        Ejects.RemoveAt(i);
                    }
                }
            }
            catch (Exception error)
            {
                Ejects.Clear();
                WarnOnce(error);
            }
        }

        // Each case in its first seconds sounds as it strikes the ground. The list runs in throwing order, so the newest are
        // at its end and the walk stops at the first one too old.
        private static void Ring()
        {
            if (Kept.Count == 0) return;
            var now = Time.time;
            var step = Time.deltaTime;
            if (!(step > 0f)) return;
            try
            {
                for (var i = Kept.Count - 1; i >= 0; i--)
                {
                    var lying = Kept[i];
                    if (now - lying.At > Ringing) break;
                    if (lying.Hits >= Rings || !Alive(lying.Body)) continue;
                    var moving = lying.Body.velocity;
                    var was = lying.Moving;
                    lying.Moving = moving;
                    if (!lying.Moved || now - lying.At < Launched)
                    {
                        lying.Moved = true;
                        continue;
                    }
                    var jolt = (moving - (was + Fall * step)).magnitude;
                    if (jolt < Jolt || now - lying.Rang < Apart) continue;
                    lying.Rang = now;
                    Strike(lying, jolt);
                }
            }
            catch (Exception error)
            {
                WarnOnce(error);
            }
        }

        private static void Strike(Lying lying, float jolt)
        {
            var place = lying.Body.position;
            var ground = Ground(lying, place);
            var first = lying.Hits++ == 0;
            var level = Mathf.Max(Least, Mathf.Clamp01((jolt - Jolt) / (Loud - Jolt)));
            var (landing, bounce) = Sounds.TryGetValue(lying.Brass, out var own) ? own : (RoundsLanding, Click);
            string path;
            switch (ground)
            {
                case UnderfootSurfaceDetector.SurfaceType.Water:
                    path = Splash;
                    level *= SoftLevel;
                    lying.Hits = Rings;
                    break;
                case UnderfootSurfaceDetector.SurfaceType.Sand or UnderfootSurfaceDetector.SurfaceType.Dirt
                    or UnderfootSurfaceDetector.SurfaceType.Grass or UnderfootSurfaceDetector.SurfaceType.Leaves
                    or UnderfootSurfaceDetector.SurfaceType.Mud or UnderfootSurfaceDetector.SurfaceType.Snow
                    or UnderfootSurfaceDetector.SurfaceType.Carpet or UnderfootSurfaceDetector.SurfaceType.PlasticBed
                    or UnderfootSurfaceDetector.SurfaceType.Spittle:
                    path = first ? landing : null;
                    level *= SoftLevel;
                    lying.Hits = Rings;
                    break;
                case UnderfootSurfaceDetector.SurfaceType.Wood:
                    path = first ? landing : bounce;
                    level *= WoodLevel;
                    break;
                default:
                    path = first ? landing : bounce;
                    break;
            }
            if (path == null) return;
            var played = GameSounds.TryPlay(path, place, level);
            _lastRing = path.Substring(path.LastIndexOf('/') + 1) + " on " + ground + " at " + level.ToString("0.00", CultureInfo.InvariantCulture)
                + ", jolt " + jolt.ToString("0.0", CultureInfo.InvariantCulture) + " m/s" + (played ? "" : " (not played)");
        }

        // The ground under a case as the player's footsteps read it, the case itself kept out of the trace; where the trace
        // finds nothing tagged (the terrain), what the footsteps take from the terrain's layers there.
        private static UnderfootSurfaceDetector.SurfaceType Ground(Lying lying, Vector3 place)
        {
            var steps = global::Sons.Gameplay.FootstepManager._instance;
            if (!Alive(steps)) return UnderfootSurfaceDetector.SurfaceType.Default;
            var own = lying.Case.GetComponent<Collider>();
            var shut = Alive(own) && own.enabled;
            if (shut) own.enabled = false;
            try
            {
                var surface = steps.TraceUnderfootSurface(place + Vector3.up * 0.1f, out var snow);
                return surface != UnderfootSurfaceDetector.SurfaceType.None ? surface : steps.GetUnderfootSurface(place, false, snow);
            }
            finally
            {
                if (shut) own.enabled = true;
            }
        }

        // All the revolver's spent cases out of its chambers at once, pushed back off the rear face.
        private static int Drop(Ejecting ejecting)
        {
            var dropped = 0;
            while (ejecting.Left > 0 && ThrowOne(ejecting))
            {
                ejecting.Left--;
                ejecting.Thrown++;
                dropped++;
            }
            return dropped;
        }

        private static bool ThrowOne(Ejecting ejecting)
        {
            var gun = ejecting.Gun;
            var cylinder = Cylinder(gun);
            Vector3 from, back;
            Quaternion facing;
            if (cylinder != null)
            {
                var turn = ejecting.Thrown * MathF.PI / 3f;
                back = -cylinder.forward;
                from = cylinder.position + back * RearFace + (cylinder.right * MathF.Cos(turn) + cylinder.up * MathF.Sin(turn)) * Chambers;
                facing = cylinder.rotation;
            }
            else
            {
                var mount = Alive(gun._ammoEmpty) ? gun._ammoEmpty.transform : gun.transform;
                back = -mount.forward;
                from = mount.position + mount.right * ((ejecting.Thrown % 2 == 0 ? -1f : 1f) * 0.02f);
                facing = mount.rotation;
            }
            var thrown = Spawn(gun, ejecting.Brass, from, facing, back);
            if (thrown == null) return false;
            if (thrown.GetComponent<Rigidbody>() is { } body && body)
            {
                body.velocity = back * 0.5f + new Vector3(Spread(0.15f), Spread(0.15f), Spread(0.15f));
                body.angularVelocity = new Vector3(Spread(4f), Spread(4f), Spread(4f));
            }
            return true;
        }

        // A case for a gun that throws none of its own: the brass's own model where it has one, else the game's case.
        private static GameObject Spawn(RangedWeaponController gun, int brass, Vector3 from, Quaternion facing, Vector3 back)
        {
            if (LookOf(brass) is { Meshes.Count: > 0 } look) return MakeCase(look, brass, from, facing, back);
            if ((Alive(gun) && Alive(gun._ammoSpawn) ? gun._ammoSpawn : CaseFromAnyGun()) is { } prefab)
            {
                if (Pending.Count >= 16) Pending.RemoveAt(0);
                Pending.Add(new Thrown { Prefab = prefab.name, From = from, Brass = brass, Frame = Time.frameCount });
                return UnityEngine.Object.Instantiate(prefab, from, facing);
            }
            if (!_noCase) RuntimeEntryPoint.LogSource?.LogInfo("Spent cases: no case to throw for brass " + brass + ", so the gun drops none.");
            _noCase = true;
            return null;
        }

        // The revolver's cylinder (its spin node), found once per gun.
        private static readonly Dictionary<IntPtr, Transform> Cylinders = new();

        private static Transform Cylinder(RangedWeaponController gun)
        {
            if (Cylinders.TryGetValue(gun.Pointer, out var found) && Alive(found)) return found;
            Transform spin = null;
            foreach (var part in gun.GetComponentsInChildren<Transform>(true))
                if (part.name == "CylinderSpin")
                {
                    spin = part;
                    break;
                }
            if (spin == null && gun._rangedWeapon != null && gun._rangedWeapon)
                foreach (var part in gun._rangedWeapon.GetComponentsInChildren<Transform>(true))
                    if (part.name == "CylinderSpin")
                    {
                        spin = part;
                        break;
                    }
            if (spin != null) Cylinders[gun.Pointer] = spin;
            return spin;
        }

        // A case of the brass's own: its mesh and material, a box to land on and a light body, kept as the game's are.
        private static GameObject MakeCase(Look look, int brass, Vector3 from, Quaternion facing, Vector3 back)
        {
            var at = look.Next++ % look.Meshes.Count;
            var mesh = look.Meshes[at];
            var thrown = new GameObject("Modstoke spent case");
            var place = thrown.transform;
            // The case lies along the chamber, its middle half its length behind the rear face.
            var size = mesh.bounds.size;
            var along = size.z >= size.x && size.z >= size.y ? Quaternion.identity
                : size.y >= size.x ? Quaternion.Euler(90f, 0f, 0f) : Quaternion.Euler(0f, -90f, 0f);
            place.rotation = facing * along;
            place.position = from + back * (Math.Max(size.x, Math.Max(size.y, size.z)) * 0.5f) - place.rotation * mesh.bounds.center;
            thrown.AddComponent<MeshFilter>().sharedMesh = mesh;
            thrown.AddComponent<MeshRenderer>().sharedMaterial = look.Materials[at];
            var box = thrown.AddComponent<BoxCollider>();
            box.center = mesh.bounds.center;
            box.size = mesh.bounds.size;
            var body = thrown.AddComponent<Rigidbody>();
            body.mass = 0.012f;
            body.collisionDetectionMode = CollisionDetectionMode.Continuous;
            Kept.Add(new Lying { Case = thrown, Place = place, Body = body, Brass = brass, At = Time.time });
            while (Kept.Count > MostKept)
            {
                Remove(Kept[0]);
                Kept.RemoveAt(0);
            }
            return thrown;
        }

        // The game's case, from a gun that has thrown one or the first carried gun that has one.
        private static GameObject CaseFromAnyGun()
        {
            if (Alive(_anyCase)) return _anyCase;
            var player = LocalPlayer.Transform;
            if (!Alive(player)) return null;
            foreach (var gun in player.GetComponentsInChildren<RangedWeaponController>(true))
                if (Alive(gun._ammoSpawn)) return _anyCase = gun._ammoSpawn;
            return null;
        }

        private static float Spread(float most) => (float)(Dice.NextDouble() * 2 - 1) * most;

        // From the gameplay beat (10 Hz): a player crouched still for a moment over resting cases picks up a handful.
        internal static void Tick(float now)
        {
            var dt = Math.Min(now - _last, 0.5f);
            _last = now;
            if (Kept.Count == 0) return;
            for (var i = Kept.Count - 1; i >= 0; i--)
            {
                var lying = Kept[i];
                if (lying.Timer == null && Alive(lying.Case) && Time.time - lying.At > KeepSeconds) Remove(lying);
                if (!Alive(lying.Case) || !Alive(lying.Place)) Kept.RemoveAt(i);
            }
            var character = LocalPlayer.FpCharacter;
            var body = LocalPlayer.Rigidbody;
            if (!Alive(character) || !Alive(body) || !character._IsCrouchActive_k__BackingField || !character._isGrounded
                || new Vector2(body.velocity.x, body.velocity.z).magnitude > 0.25f)
            {
                _still = 0;
                return;
            }
            _still += dt;
            if (_still < Stillness) return;
            // Once a handful is up, another needs a longer pause.
            _still = -1f;
            var line = Gather();
            if (line != null) Hud.Toast(new ToastSpec(line, 3f, "weapon-brass"));
        }

        // Up to a handful of the resting cases nearest the feet into the pockets, each as its round's brass; the line for
        // the player, or null with none in reach.
        private static string Gather()
        {
            var inventory = LocalPlayer.Inventory;
            var feet = LocalPlayer.Transform;
            if (inventory == null || !inventory || !Alive(feet) || BoltNetwork.isRunning && !BoltNetwork.isServer
                || PlayerInventoryEnforcement.StrictInventoryArmed)
                return null;
            var here = feet.position;
            var near = new List<(Lying Case, float Distance)>();
            foreach (var lying in Kept)
            {
                if (Time.time - lying.At < Resting) continue;
                var offset = lying.Place.position - here;
                var flat = new Vector2(offset.x, offset.z).magnitude;
                if (flat <= Reach && Math.Abs(offset.y) <= 1f) near.Add((lying, flat));
            }
            if (near.Count == 0) return null;
            near.Sort((a, b) => a.Distance.CompareTo(b.Distance));
            if (near.Count > Handful) near.RemoveRange(Handful, near.Count - Handful);
            var wanted = new Dictionary<int, int>();
            foreach (var (lying, _) in near) wanted[lying.Brass] = wanted.TryGetValue(lying.Brass, out var n) ? n + 1 : 1;
            var taken = 0;
            foreach (var (brass, count) in wanted)
            {
                var before = inventory.AmountOf(brass, true, false);
                inventory.AddItem(brass, count, true, false, null);
                var added = Math.Clamp(inventory.AmountOf(brass, true, false) - before, 0, count);
                // As many of that brass's cases go as went into the pockets, nearest first.
                foreach (var (lying, _) in near)
                {
                    if (added == 0) break;
                    if (lying.Brass != brass || lying.Case == null) continue;
                    Remove(lying);
                    lying.Case = null;
                    added--;
                    taken++;
                }
            }
            Kept.RemoveAll(lying => lying.Case == null);
            var text = LocalizationStartup.Text;
            _lastPickup = taken + " of " + near.Count + " in reach";
            return taken > 0 ? text.Get("hud.brass.gathered", ("count", taken.ToString(CultureInfo.CurrentCulture))) : text["hud.brass.full"];
        }

        private static void Remove(Lying lying)
        {
            try
            {
                if (Alive(lying.Timer)) lying.Timer.DoDestroyInternal(false);
                else if (Alive(lying.Case)) UnityEngine.Object.Destroy(lying.Case);
            }
            catch (Exception error)
            {
                WarnOnce(error);
            }
        }

        private static bool Alive(UnityEngine.Object thing) => thing != null && !thing.WasCollected && thing;

        private static void WarnOnce(Exception error)
        {
            if (_warned) return;
            _warned = true;
            RuntimeEntryPoint.LogSource?.LogWarning("Spent cases: " + error.Message);
        }

        private static ServerHostReply Command(ServerHostRequest request)
        {
            var text = new StringBuilder();
            if (request.Arguments.Trim() == "gather") text.Append(Gather() ?? "nothing in reach").Append('\n');
            var rounds = new SortedDictionary<int, List<int>>();
            foreach (var (round, brass) in ByRound)
            {
                if (!rounds.TryGetValue(brass, out var list)) rounds[brass] = list = new List<int>();
                list.Add(round);
            }
            foreach (var (brass, list) in rounds)
            {
                list.Sort();
                text.Append("brass ").Append(brass).Append(" from rounds ").Append(string.Join(", ", list)).Append('\n');
            }
            var feet = LocalPlayer.Transform;
            var near = 0;
            foreach (var lying in Kept)
                if (Alive(lying.Place) && Alive(feet) && (lying.Place.position - feet.position).magnitude <= Reach) near++;
            return ServerHostReply.Ok(message: text.Append("cases lying: ").Append(Kept.Count).Append(", within reach: ").Append(near)
                .Append("\nlast pump or bolt throw: ").Append(_lastCycle)
                .Append("\nlast case heard: ").Append(_lastRing)
                .Append("\nlast pick-up: ").Append(_lastPickup).ToString());
        }
    }
}
