// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using HarmonyLib;
using Il2CppInterop.Runtime.InteropTypes;
using Modstoke.Loader;
using global::Sons.Weapon;
using TheForest.Utils;
using UnityEngine;
using GameInput = global::Sons.Input.InputSystem;

namespace Modstoke.Sons.Combat
{
    /// <summary>The local player's ranged weapon in the right hand; <see cref="ItemId"/> is 0 when there is none.</summary>
    /// <param name="Ammo">Rounds in the weapon now.</param>
    /// <param name="MaxAmmo">Rounds the weapon holds when full.</param>
    public readonly record struct HeldWeapon(int ItemId, bool Aiming, bool Reloading, int Ammo, int MaxAmmo)
    {
        public bool IsHeld => ItemId != 0;

        /// <summary>The item id of the rounds it takes now, which changes as a shotgun switches shells; 0 when unknown.</summary>
        public int AmmoItemId { get; init; }

        /// <summary>Rounds of that kind in the inventory, outside the weapon.</summary>
        public int Carried { get; init; }

        /// <summary>Whether the weapon holds its rounds in itself, as a gun does; a bow draws each arrow from the inventory.</summary>
        public bool Magazine { get; init; }
    }

    /// <summary>The local player's melee weapon or tool in the right hand; <see cref="ItemId"/> is 0 when there is none.</summary>
    /// <param name="Weight">Its weight from the game's melee data, about 0.5 for a knife to 3 for a heavy axe.</param>
    /// <param name="ChargedSwing">Holding the attack button down starts a charged swing with it.</param>
    /// <param name="CanBlock">It raises a guard with the block button.</param>
    public readonly record struct HeldMelee(int ItemId, float Weight, bool ChargedSwing, bool CanBlock)
    {
        public bool IsHeld => ItemId != 0;

        /// <summary>Seconds the attack button has been held down, 0 while it's up.</summary>
        public float AttackHeld { get; init; }

        /// <summary>The guard is up.</summary>
        public bool Blocking { get; init; }

        public bool Chainsaw { get; init; }

        /// <summary>The chainsaw is switched on and has power left.</summary>
        public bool Running { get; init; }

        /// <summary>The chainsaw's chain from idle (0) to flat out (1).</summary>
        public float Revs { get; init; }

        /// <summary>The chainsaw is cutting a tree.</summary>
        public bool InTree { get; init; }
    }

    /// <summary>One shot from the local player's held weapon.</summary>
    /// <param name="Index">Shots since the weapon was last quiet for <see cref="WeaponHandling.ShotStringSeconds"/>, from 0.</param>
    public readonly record struct WeaponShot(int ItemId, int Index, float SecondsSinceLast, bool Aiming, int Frame);

    /// <summary>What the local player's body is doing: stamina from 0 to 1, stance, and horizontal speed in m/s.</summary>
    /// <remarks>Read every frame while a ranged weapon is in hand, and ten times a second otherwise.</remarks>
    public readonly record struct HandlingBody(float Stamina, bool Crouched, bool Running, bool Grounded, bool Cold, float Speed);

    /// <summary>A rigid offset for both arms and the held weapon, in the camera's frame.</summary>
    /// <param name="Rotation">Degrees about the camera's own axes as Quaternion.Euler takes them; a muzzle-up kick is negative x.</param>
    /// <param name="Offset">Metres along the camera's axes; back toward the eye is negative z.</param>
    public readonly record struct WeaponPose(Vector3 Rotation, Vector3 Offset)
    {
        public bool IsNone => Rotation.x == 0 && Rotation.y == 0 && Rotation.z == 0 && Offset.x == 0 && Offset.y == 0 && Offset.z == 0;
    }

    /// <summary>
    /// Handling for the local player's held ranged weapon: its state, its shots, and one owner's look offsets, weapon pose
    /// and FOV punch. Client only and local: nothing here is sent to other players or the server.
    /// </summary>
    /// <remarks>
    /// Everything runs on the game thread. The state is read once a frame before mods update, so an owner reading
    /// <see cref="Held"/>, <see cref="Body"/> and <see cref="Residual"/> in its Update sees this frame's values.
    /// Nothing changes how the game plays until a mod takes the outputs with <see cref="TryClaim"/>.
    /// </remarks>
    public static partial class WeaponHandling
    {
        /// <summary>A pause between shots that starts a new string: the next shot's index is 0 again.</summary>
        public const float ShotStringSeconds = 1f;

        private const float PollSeconds = .1f;

        private static WeaponHandlingClaim _claim;
        private static Action<WeaponShot> _shotFired;
        private static Action<int> _dryFired;
        private static bool _hooked;
        private static IntPtr _itemObject, _controllerPointer;
        private static RangedWeapon _weapon;
        private static MeleeWeaponController _melee;
        private static ChainsawWeaponController _chainsaw;
        private static int _meleeItemId, _meleeTries;
        private static float _meleeWeight;
        private static bool _meleeCharged;
        // A held tool's model loads a few frames after the item; it is looked for over the first polls only, so an item
        // that is no weapon (a log, a rock) costs no lookups once it is clearly none.
        private const int MeleeTries = 10;

        // The local player's held gun, whose rounds BallisticTuning follows; null with none in hand.
        internal static RangedWeapon HeldRangedWeapon => _weapon;
        internal static IntPtr ControllerPointer => _controllerPointer;
        internal static int HeldItemId => _itemId;
        // The rumble profile the game plays when the held gun fires.
        internal static string HeldFireRumble => Alive(_controller) ? _controller._fireGunRumbleProfileId : null;
        private static RangedWeaponController _controller;
        private static int _itemId, _ammo, _maxAmmo, _ammoType, _carried;
        private static bool _magazine;
        private static float _nextPoll;
        private static int _shotIndex = -1;
        private static float _lastShot = float.NegativeInfinity;
        private static global::Sons.StatSystem.StaminaStat _stamina;
        private static Vitals _vitals;
        private static FirstPersonCharacter _character;
        private static Rigidbody _body;

        public static HeldWeapon Held { get; private set; }

        /// <summary>The melee weapon or tool in hand, read every frame; <see cref="HeldMelee.ItemId"/> 0 with a gun or nothing.</summary>
        public static HeldMelee Melee { get; private set; }

        public static HandlingBody Body { get; private set; }

        /// <summary>The local player's velocity in the world, in m/s; read with <see cref="Body"/>.</summary>
        public static Vector3 BodyVelocity { get; private set; }

        /// <summary>
        /// How much the local player's velocity changed since the last frame, in m/s along the view's axes (x right, y up,
        /// z forward): what a held weapon feels as the feet take a landing, a jump leaves the ground, or a run starts or
        /// stops. Zero on the first frame read, after a frame without a read, and for a change over 20 m/s, which is a
        /// teleport or a seat rather than the body moving; read on a frame the body wasn't, zero as well.
        /// </summary>
        public static Vector3 BodyVelocityChange => _velocityFrame == Time.frameCount ? _velocityChange : Vector3.zero;

        private static Vector3 _velocityChange;
        private static int _velocityFrame = int.MinValue;
        private const float MostVelocityChange = 20;

        /// <summary>The last shot, for status lines.</summary>
        public static WeaponShot LastShot { get; private set; }

        /// <summary>Raised during the game's own fire for each shot of the local player's held weapon; handlers must be quick.</summary>
        public static event Action<WeaponShot> ShotFired
        {
            add
            {
                EnsureHooks();
                _shotFired += value;
            }
            remove => _shotFired -= value;
        }

        /// <summary>
        /// Raised with the gun's item id when the local player's trigger clicks and nothing fires: the gun is empty, or a
        /// round misfired or the gun is jammed (<see cref="WeaponFaults"/>). Handlers must be quick.
        /// </summary>
        public static event Action<int> DryFired
        {
            add
            {
                EnsureHooks();
                _dryFired += value;
            }
            remove => _dryFired -= value;
        }

        /// <summary>
        /// Pulls the held gun's trigger as the fire button does, for tests and scripted play: a loaded gun fires through its
        /// own controller and an empty one clicks. False with no ranged weapon in hand.
        /// </summary>
        public static bool TryPullTrigger(out bool fired)
        {
            fired = false;
            if (_controller == null || !Alive(_controller) || !Alive(_weapon)) return false;
            if (IsEmpty(_controller)) DryFire();
            else
            {
                _controller.TriggerFireWeapon();
                fired = true;
            }
            return true;
        }

        /// <summary>
        /// Scale for the presentation only, from 0 to 1: the weapon pose and the FOV punch. Look offsets are gameplay and
        /// keep their size. Set from the player's camera-motion comfort setting (Modstoke Accessibility).
        /// </summary>
        public static float CameraMotion
        {
            get => _cameraMotion;
            set => _cameraMotion = float.IsFinite(value) ? Mathf.Clamp01(value) : 1f;
        }

        private static float _cameraMotion = 1f;

        /// <summary>The mod holding the outputs, or null.</summary>
        public static string Owner => _claim?.Owner;

        internal static WeaponHandlingClaim Claim => _claim;

        /// <summary>Takes the look offsets, weapon pose and FOV punch; one owner at a time.</summary>
        public static bool TryClaim(string owner, out WeaponHandlingClaim claim, out string status)
        {
            claim = null;
            if (GameBuild.IsDedicatedServer)
            {
                status = "A dedicated server has no local player to handle a weapon for.";
                return false;
            }
            if (string.IsNullOrWhiteSpace(owner))
            {
                status = "A claim needs the owner's id.";
                return false;
            }
            if (_claim != null)
            {
                status = "Weapon handling is already held by " + _claim.Owner + ".";
                return false;
            }
            EnsureHooks();
            claim = _claim = new WeaponHandlingClaim(owner);
            StartPresentation();
            status = "";
            return true;
        }

        internal static void Release(WeaponHandlingClaim claim)
        {
            if (!ReferenceEquals(_claim, claim)) return;
            _claim = null;
            _hipCone = 0;
            ForgetLook();
            if (Sights.Count == 0 && AddedPoses.Count == 0 && !_pullBack) StopPresentation();
        }

        internal static void Tick()
        {
            if (GameBuild.IsDedicatedServer) return;
            if (!GameRuntime.IsWorldLoaded || !GameRuntime.IsInWorld)
            {
                // Under the loading screen the held item's components and the arm rig are looked up ahead and kept through
                // the opening, so the first frame in the world only reads them; looked up there they cost 2.9 ms. Nothing
                // is published until then.
                if (GameRuntime.IsWorldLoaded)
                {
                    if (!WorldReveal.Covered) _nextPoll = 0;
                    else if (Time.time >= _nextPoll)
                    {
                        _nextPoll = Time.time + PollSeconds;
                        Poll();
                    }
                    Held = default;
                    Melee = default;
                    Body = default;
                }
                else if (_itemId != 0 || _meleeItemId != 0 || _vitals != null) Clear();
                CloseLook();
                return;
            }
            var now = Time.time;
            var polled = now >= _nextPoll || (_controllerPointer != IntPtr.Zero && !Alive(_controller));
            if (polled)
            {
                _nextPoll = now + PollSeconds;
                Poll();
            }
            // Every frame with a ranged weapon in hand; without one, only with the poll.
            if (polled || _controller != null) ReadBody();
            ReadHeld();
            ReadAction();
            ReadMelee();
            if (_claim != null) SampleLook();
        }

        // The right hand's item, its ranged weapon and the body parts handling reads. Only a change of item looks up components.
        private static void Poll()
        {
            var inventory = LocalPlayer.Inventory;
            var item = Alive(inventory) ? inventory.RightHandItem : null;
            var held = item?.ItemObject;
            var pointer = Alive(held) ? held.Pointer : IntPtr.Zero;
            // A held weapon's model, with the pistol's controller in it, loads a few frames after the item comes into the
            // hand, so a weapon still without its controller is looked at again on the next poll.
            if (pointer != _itemObject || (_controllerPointer != IntPtr.Zero && !Alive(_controller))
                || (pointer != IntPtr.Zero && _controller == null && Alive(_weapon)))
            {
                _itemObject = pointer;
                _weapon = pointer != IntPtr.Zero ? held.GetComponentInChildren<RangedWeapon>(true) : null;
                _controller = Alive(_weapon) ? _weapon._rangedWeaponController : null;
                // The weapon's own reference is empty on the held pistol; its controller sits on the held object with it.
                if (!Alive(_controller) && Alive(_weapon)) _controller = held.GetComponentInChildren<RangedWeaponController>(true);
                if (!Alive(_controller)) _controller = null;
                _controllerPointer = _controller?.Pointer ?? IntPtr.Zero;
                _itemId = _controller != null ? item._itemID : 0;
                _shotIndex = -1;
                _lastShot = float.NegativeInfinity;
                ResolveRig(_controller != null ? held : null);
                FindAction(_controller != null ? held : null);
                ForgetMelee();
                _meleeTries = pointer != IntPtr.Zero && _controller == null ? MeleeTries : 0;
            }
            // A respawn or a camera change rebuilds the rig under the same item.
            else if (_controller != null && (!Alive(_wrist) || !Alive(_camera))) ResolveRig(held);
            if (_controller != null) ReadAmmo();
            if (_meleeTries > 0 && !Alive(_melee)) FindMelee(held, item);
            var vitals = LocalPlayer.Vitals;
            if (!Same(vitals, _vitals))
            {
                _vitals = Alive(vitals) ? vitals : null;
                _stamina = _vitals?._stamina;
            }
            var character = LocalPlayer.FpCharacter;
            if (!Same(character, _character)) _character = Alive(character) ? character : null;
            var body = LocalPlayer.Rigidbody;
            if (!Same(body, _body)) _body = Alive(body) ? body : null;
            ResolveLook();
        }

        private static void ReadHeld()
        {
            if (_controller == null || !Alive(_weapon))
            {
                if (Held.IsHeld) Held = default;
                return;
            }
            // Ammo is read with the poll and after each shot; the aim and reload flags every frame. A bow never aims
            // with the aim button (its controller can't aim); holding fire draws it, and the draw is its aim.
            var aiming = _controller._canAim ? _weapon._IsAiming_k__BackingField : _controller._isCharging;
            Held = new HeldWeapon(_itemId, aiming, _controller._isReloading, _ammo, _maxAmmo)
            {
                AmmoItemId = _ammoType,
                Carried = _carried,
                Magazine = _magazine
            };
        }

        private static void FindMelee(GameObject held, global::Sons.Inventory.ItemInstance item)
        {
            _meleeTries--;
            var melee = Alive(held) ? held.GetComponentInChildren<MeleeWeaponController>(true) : null;
            if (!Alive(melee)) return;
            _meleeTries = 0;
            _melee = melee;
            _chainsaw = melee.TryCast<ChainsawWeaponController>();
            _meleeItemId = item._itemID;
            var data = melee._meleeWeaponData;
            _meleeWeight = data is not null && float.IsFinite(data.Weight) ? data.Weight : 1;
            _meleeCharged = melee.TryCast<GenericMeleeWeaponController>() is { _hasChargeAttack: true };
        }

        private static void ForgetMelee()
        {
            (_melee, _chainsaw, _meleeItemId) = (null, null, 0);
            Melee = default;
        }

        // While the attack button stays down the game raises the hold flag and adds each frame to the hold time, both cleared
        // on release; it stamps the last-held time every frame, so that stamp says nothing about how long. A chainsaw with no
        // power left is switched on and asks for no chain speed.
        private static void ReadMelee()
        {
            var melee = _melee;
            if (melee == null) return;
            if (!Alive(melee))
            {
                ForgetMelee();
                return;
            }
            var saw = _chainsaw;
            bool running = false, tree = false;
            var revs = 0f;
            if (saw != null && Alive(saw))
            {
                running = saw._isPoweredOn && saw.HasPower();
                var (idle, flat) = (saw._idleChainSpeed, saw._activeChainSpeed);
                revs = running && flat > idle ? Mathf.Clamp01((saw._chainSpeed - idle) / (flat - idle)) : 0;
                tree = saw._isTreeAttack;
            }
            Melee = new HeldMelee(_meleeItemId, _meleeWeight, _meleeCharged, melee._allowBlocking)
            {
                AttackHeld = melee._isHoldingAttack ? Math.Max(0, melee._attackHoldTime) : 0,
                Blocking = melee._isHoldingBlocking,
                Chainsaw = saw != null,
                Running = running,
                Revs = revs,
                InTree = tree
            };
        }

        // The rounds in the weapon, and those of the same kind carried, counted as the game's own reload check counts them.
        private static void ReadAmmo()
        {
            var ammo = Alive(_weapon) ? _weapon._ammo : null;
            if (ammo == null)
            {
                _ammo = _maxAmmo = _ammoType = _carried = 0;
                _magazine = false;
                return;
            }
            (_ammo, _maxAmmo, _ammoType, _magazine) = (ammo._currentCount, ammo._maxCount, ammo._type, ammo._usesInternalAmmoStorage);
            var inventory = LocalPlayer.Inventory;
            _carried = _ammoType > 0 && Alive(inventory) ? Math.Max(0, inventory.AmountOf(_ammoType, true, false)) : 0;
        }

        private static void ReadBody()
        {
            var stamina = _stamina != null && !_stamina.WasCollected && _stamina._max > 0
                ? Mathf.Clamp01(_stamina._currentValue / _stamina._max) : 1f;
            var character = _character;
            var velocity = Alive(_body) ? _body.velocity : Vector3.zero;
            ReadVelocity(velocity);
            Body = character == null
                ? new HandlingBody(stamina, false, false, true, false, 0)
                : new HandlingBody(stamina, character._IsCrouchActive_k__BackingField, character._isRunning, character._isGrounded,
                    _vitals != null && _vitals._isCold, new Vector2(velocity.x, velocity.z).magnitude);
        }

        // The change is turned into the view as the game's rotators aim it, which carry no roll.
        private static void ReadVelocity(Vector3 velocity)
        {
            var frame = Time.frameCount;
            var change = Vector3.zero;
            var world = velocity - BodyVelocity;
            if (_velocityFrame == frame - 1 && world.sqrMagnitude <= MostVelocityChange * MostVelocityChange && Alive(_pitch) && Alive(_yaw))
            {
                var view = System.Numerics.Quaternion.CreateFromYawPitchRoll(_yaw._targetAngles.y * Mathf.Deg2Rad,
                    _pitch._targetAngles.x * Mathf.Deg2Rad, 0);
                var local = System.Numerics.Vector3.Transform(new System.Numerics.Vector3(world.x, world.y, world.z),
                    System.Numerics.Quaternion.Conjugate(view));
                change = new Vector3(local.X, local.Y, local.Z);
            }
            _velocityFrame = frame;
            BodyVelocity = velocity;
            _velocityChange = change;
        }

        private static void Clear()
        {
            _itemObject = _controllerPointer = IntPtr.Zero;
            WeaponFaults.Reset();
            _weapon = null;
            _controller = null;
            ForgetMelee();
            _meleeTries = 0;
            _itemId = _ammo = _maxAmmo = _ammoType = _carried = 0;
            _magazine = false;
            // Polled again the moment the world view is back.
            _nextPoll = 0;
            _vitals = null;
            _stamina = null;
            _character = null;
            _body = null;
            Held = default;
            Body = default;
            ResolveRig(null);
            FindAction(null);
        }

        private static void EnsureHooks()
        {
            if (_hooked || GameBuild.IsDedicatedServer) return;
            _hooked = true;
            try
            {
                // Bows, crossbows and the shotgun all come through the base FireWeapon (read in the disassembly).
                var harmony = new HarmonyLib.Harmony(RuntimeEntryPoint.PluginGuid + ".sons-weapon-handling");
                harmony.Patch(AccessTools.Method(typeof(RangedWeaponController), "FireWeapon", Type.EmptyTypes),
                    postfix: new HarmonyMethod(typeof(WeaponHandling), nameof(AfterFire)));
                harmony.Patch(AccessTools.Method(typeof(RangedWeaponController), "CheckFireInput", Type.EmptyTypes),
                    prefix: new HarmonyMethod(typeof(WeaponHandling), nameof(BeforeFireInput)));
            }
            catch (Exception error)
            {
                RuntimeEntryPoint.LogSource?.LogWarning("Weapon handling sees no shots: " + error.Message);
            }
        }

        private static void AfterFire(RangedWeaponController __instance, bool __runOriginal)
        {
            // Strict combat's prefix can hold the native fire back; Virginia's and other players' weapons are not ours.
            if (!__runOriginal || __instance == null || __instance.Pointer != _controllerPointer) return;
            var now = Time.time;
            var since = now - _lastShot;
            _shotIndex = since > ShotStringSeconds ? 0 : _shotIndex + 1;
            _lastShot = now;
            ReadAmmo();
            Held = Held with { Ammo = _ammo, MaxAmmo = _maxAmmo, AmmoItemId = _ammoType, Carried = _carried, Magazine = _magazine };
            LastShot = new WeaponShot(_itemId, _shotIndex, float.IsFinite(since) ? since : 0, Held.Aiming, Time.frameCount);
            RollHip();
            Modding.Dispatch("WeaponHandling.ShotFired", _shotFired, LastShot);
        }

        // The game's fire input reads the trigger and fires only with a round in the gun; on an empty one it does nothing,
        // so the press is read here the way it reads it (in the disassembly): a gun that isn't charged like a bow, not
        // reloading, aimed if it must be, its fire delay over.
        private static void BeforeFireInput(RangedWeaponController __instance, bool __runOriginal)
        {
            if (_dryFired == null || !__runOriginal || __instance == null || __instance.Pointer != _controllerPointer) return;
            try
            {
                if (__instance._isChargedWeapon || __instance._isReloading || __instance._nextFireDelay <= __instance._fireDelay
                    || (__instance._mustAimToFire && !Held.Aiming) || !IsEmpty(__instance)
                    || !GameInput.GetButtonDown(GameInput.Actions.PrimaryAction)) return;
                DryFire();
            }
            catch (Exception)
            {
                // A weapon being put away mid-frame: no click.
            }
        }

        private static bool IsEmpty(RangedWeaponController controller)
        {
            var ammo = Alive(_weapon) ? _weapon._ammo : null;
            return ammo != null && ammo._usesInternalAmmoStorage && ammo._maxCount > 0 && ammo._currentCount == 0
                && !controller._isChargedWeapon;
        }

        internal static void DryFire()
        {
            if (_itemId != 0) Modding.Dispatch("WeaponHandling.DryFired", _dryFired, _itemId);
        }

        // The engine object's pointer rather than Unity's bool, which the interop invokes through the game's runtime and
        // boxes on its heap: this is asked many times a frame.
        internal static bool Alive(UnityEngine.Object value) => value is not null && !value.WasCollected && value.m_CachedPtr != IntPtr.Zero;

        internal static bool Same(Il2CppObjectBase first, Il2CppObjectBase second) => first is not null && second is not null
            && !first.WasCollected && !second.WasCollected && first.Pointer == second.Pointer;
    }

    /// <summary>The one owner's hold on the handling outputs. Dispose it to give them back.</summary>
    /// <remarks>
    /// Look offsets go straight onto the game's look rotators, so the shot always follows the view. Call the look methods
    /// from Update, once a frame; they do nothing while <see cref="WeaponHandling.LookOpen"/> is false.
    /// </remarks>
    public sealed class WeaponHandlingClaim : IDisposable
    {
        internal WeaponHandlingClaim(string owner) => Owner = owner;

        public string Owner { get; }

        public bool IsReleased { get; private set; }

        /// <summary>Kicks the view by degrees up and right; the recoverable share joins the residual. Returns what was applied.</summary>
        public Vector2 Kick(Vector2 degrees, float recoverable) => Live ? WeaponHandling.Kick(degrees, recoverable) : default;

        /// <summary>Gives back up to these degrees of the residual, never past it. Returns what was applied.</summary>
        public Vector2 Recover(Vector2 degrees) => Live ? WeaponHandling.Recover(degrees) : default;

        /// <summary>The sway offset, degrees up and right; only the change from the last value moves the view.</summary>
        public Vector2 Sway
        {
            get => WeaponHandling.Sway;
            set
            {
                if (Live) WeaponHandling.SetSway(value);
            }
        }

        /// <summary>The weapon pose for this frame, scaled by <see cref="WeaponHandling.CameraMotion"/>.</summary>
        public WeaponPose Pose
        {
            get => WeaponHandling.Pose;
            set
            {
                if (Live) WeaponHandling.Pose = value;
            }
        }

        /// <summary>Degrees the view widens for this frame (0 to 5), scaled by <see cref="WeaponHandling.CameraMotion"/>.</summary>
        public float FovPunch
        {
            get => WeaponHandling.FovPunch;
            set
            {
                if (Live) WeaponHandling.FovPunch = float.IsFinite(value) ? Mathf.Clamp(value, 0, 5) : 0;
            }
        }

        /// <summary>
        /// Degrees from the view a shot may leave at with the aim down (0 to 15): each shot goes in a direction rolled at
        /// random inside this cone, and the cone closes as the aim comes up. 0, as claimed, leaves shots where the game
        /// aims them. The owner sets it each frame from its rules, the gun and the body.
        /// </summary>
        public float HipCone
        {
            get => WeaponHandling.HipCone;
            set
            {
                if (Live) WeaponHandling.SetHipCone(value);
            }
        }

        private bool Live => !IsReleased && ReferenceEquals(WeaponHandling.Claim, this);

        public void Dispose()
        {
            if (IsReleased) return;
            IsReleased = true;
            WeaponHandling.Release(this);
        }
    }
}
