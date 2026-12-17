// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using HarmonyLib;
using Modstoke.Loader;
using global::Sons.Weapon;
using UnityEngine;
using UnityEngine.InputSystem;

namespace Modstoke.Sons.Combat
{
    /// <summary>What goes wrong when the local player pulls the trigger.</summary>
    public enum WeaponFault : byte
    {
        /// <summary>The round fires.</summary>
        None,
        /// <summary>The round doesn't go off and is lost; the next pull fires the next round, as a revolver's does.</summary>
        Misfire,
        /// <summary>The round doesn't go off and is lost, and the weapon won't fire again until the player clears it with the
        /// reload input.</summary>
        Jam
    }

    /// <summary>A fault on a pull of the local player's trigger.</summary>
    public readonly record struct WeaponFaultEvent(int ItemId, WeaponFault Fault);

    /// <summary>
    /// Misfires and jams of the local player's guns. One mod judges each pull of the trigger that would fire a round; on a
    /// fault the round is spent through the game's own call, so the inventory and the item's saved count agree, and the
    /// gun clicks as it does when empty. A jammed gun clicks on every pull until the player presses reload: the game then
    /// reloads where it can, and otherwise the action is worked by hand. Client only and local: the server sees no shot.
    /// </summary>
    public static class WeaponFaults
    {
        // A cleared gun is worked by hand for this long when the game has nothing to reload it with.
        private const float WorkSeconds = .7f;
        private static string _owner;
        private static Func<int, WeaponFault> _judge;
        private static Action<WeaponFaultEvent> _faulted;
        private static Action<int> _cleared;
        private static bool _hooked;
        private static int _jammedItem, _workedItem;
        private static float _workedUntil;
        private static string _judgeFailed;

        /// <summary>The mod that judges pulls, or null.</summary>
        public static string Owner => _owner;

        /// <summary>The gun in the local player's hand is jammed.</summary>
        public static bool Jammed => _jammedItem != 0 && _jammedItem == WeaponHandling.HeldItemId;

        /// <summary>Raised when a pull misfires or jams; handlers must be quick.</summary>
        public static event Action<WeaponFaultEvent> Faulted
        {
            add => _faulted += value;
            remove => _faulted -= value;
        }

        /// <summary>Raised with the item when a jam is cleared, by the player or through <see cref="TryClear"/>.</summary>
        public static event Action<int> Cleared
        {
            add => _cleared += value;
            remove => _cleared -= value;
        }

        /// <summary>
        /// Hands one mod the judging. <paramref name="judge"/> is asked with the held item's id on every pull that would fire
        /// a round and the gun isn't jammed; keep it quick and allocation free. Dispose the claim to stop.
        /// </summary>
        public static bool TryClaim(string owner, Func<int, WeaponFault> judge, out IDisposable claim, out string status)
        {
            claim = null;
            if (string.IsNullOrWhiteSpace(owner) || judge == null) status = "A claim needs an owner and a judge.";
            else if (_owner != null) status = "Weapon faults are judged by " + _owner + ".";
            else if (GameBuild.IsDedicatedServer) status = "A dedicated server has no trigger to judge.";
            else if (!EnsureHooks()) status = "The game's trigger can't be reached.";
            else
            {
                _owner = owner;
                _judge = judge;
                _judgeFailed = null;
                claim = new Claim(judge);
                status = "claimed";
                return true;
            }
            return false;
        }

        /// <summary>
        /// Clears a jam of the item, or of another id of the same game item, without the reload input, as stripping and
        /// cleaning the gun does. Only the mod that judges may; false when that gun isn't jammed.
        /// </summary>
        public static bool TryClear(string owner, int itemId)
        {
            if (owner == null || owner != _owner || itemId == 0 || _jammedItem == 0
                || _jammedItem != itemId && WeaponItems.GameIdOf(_jammedItem) != WeaponItems.GameIdOf(itemId)) return false;
            var jammed = _jammedItem;
            _jammedItem = 0;
            Modding.Dispatch("WeaponFaults.Cleared", _cleared, jammed);
            return true;
        }

        // The world went: whatever was jammed is gone with it.
        internal static void Reset()
        {
            _jammedItem = _workedItem = 0;
            _workedUntil = 0;
        }

        private sealed class Claim : IDisposable
        {
            private Func<int, WeaponFault> _judge;

            internal Claim(Func<int, WeaponFault> judge) => _judge = judge;

            public void Dispose()
            {
                if (_judge == null || !ReferenceEquals(_judge, WeaponFaults._judge)) return;
                _judge = null;
                WeaponFaults._judge = null;
                _owner = null;
                Reset();
            }
        }

        private static bool EnsureHooks()
        {
            if (_hooked) return true;
            try
            {
                var harmony = new HarmonyLib.Harmony(RuntimeEntryPoint.PluginGuid + ".sons-weapon-faults");
                var controller = typeof(RangedWeaponController);
                // Every gun's trigger goes through TriggerFireWeapon, which starts the fire animation; the round leaves
                // later from that animation.
                harmony.Patch(AccessTools.Method(controller, "TriggerFireWeapon", Type.EmptyTypes),
                    prefix: new HarmonyMethod(typeof(WeaponFaults), nameof(BeforeTrigger)));
                harmony.Patch(AccessTools.Method(controller, "OnReloadAction", new[] { typeof(InputAction.CallbackContext) }),
                    prefix: new HarmonyMethod(typeof(WeaponFaults), nameof(BeforeReload)));
                _hooked = true;
            }
            catch (Exception error)
            {
                RuntimeEntryPoint.LogSource?.LogWarning("Weapon faults are unavailable: " + error.Message);
            }
            return _hooked;
        }

        private static bool BeforeTrigger(RangedWeaponController __instance, bool __runOriginal)
        {
            if (!__runOriginal || _judge == null || __instance == null || __instance.Pointer != WeaponHandling.ControllerPointer) return true;
            var itemId = WeaponHandling.HeldItemId;
            if (itemId == 0) return true;
            if (_jammedItem == itemId)
            {
                Click(__instance, itemId);
                return false;
            }
            if (_workedItem == itemId && Time.time < _workedUntil) return false;
            var fault = WeaponFault.None;
            try { fault = _judge(itemId); }
            catch (Exception error)
            {
                if (_judgeFailed == null)
                {
                    _judgeFailed = error.Message;
                    RuntimeEntryPoint.LogSource?.LogWarning(_owner + "'s weapon fault judge failed: " + error.Message);
                }
            }
            if (fault is not (WeaponFault.Misfire or WeaponFault.Jam)) return true;
            // The dud goes the way a fired round does, so the game's count, the inventory and the saved item agree.
            try { __instance.OnAmmoSpent(); }
            catch (Exception error)
            {
                RuntimeEntryPoint.LogSource?.LogWarning("A misfired round could not be spent: " + error.Message);
                return true;
            }
            Click(__instance, itemId);
            if (fault == WeaponFault.Jam) _jammedItem = itemId;
            Modding.Dispatch("WeaponFaults.Faulted", _faulted, new WeaponFaultEvent(itemId, fault));
            return false;
        }

        // Reload clears a jam. The game reloads as well when it has rounds to put in; otherwise the player works the action.
        private static bool BeforeReload(RangedWeaponController __instance, InputAction.CallbackContext __0, bool __runOriginal)
        {
            if (!__runOriginal || _jammedItem == 0 || __instance == null || __instance.Pointer != WeaponHandling.ControllerPointer)
                return true;
            try
            {
                var itemId = WeaponHandling.HeldItemId;
                if (!__0.performed || _jammedItem != itemId) return true;
                _jammedItem = 0;
                if (!__instance.CanReload())
                {
                    _workedItem = itemId;
                    _workedUntil = Time.time + WorkSeconds;
                    GameSounds.TryPlay(Sounds(itemId).Work, __instance.transform.position);
                }
                Modding.Dispatch("WeaponFaults.Cleared", _cleared, itemId);
            }
            catch (Exception error)
            {
                RuntimeEntryPoint.LogSource?.LogWarning("A jam could not be cleared: " + error.Message);
            }
            return true;
        }

        // The game's own dry click, and the pause it keeps between pulls of an empty gun.
        private static void Click(RangedWeaponController controller, int itemId)
        {
            controller._nextFireDelay = 0;
            GameSounds.TryPlay(Sounds(itemId).Click, controller.transform.position);
            WeaponHandling.DryFire();
        }

        private const string Weapons = "event:/SotF Events/player sounds/Weapons/";

        // By the game's gun a weapon item was made from.
        private static (string Click, string Work) Sounds(int itemId)
        {
            if (WeaponItems.TryGetEntry(itemId, out var entry)) itemId = entry.DonorId;
            return itemId switch
            {
                386 => (Weapons + "RevolverTactical/RevolverTactical_dryfire", Weapons + "RevolverTactical/RevolverTactical_misc_cock"),
                358 => (Weapons + "shotgun_dryFire", Weapons + "shotgun_reload_front"),
                361 => (Weapons + "Rifle/rifle_dryfire", Weapons + "Rifle/rifle_reload"),
                _ => (Weapons + "PistolTactical/PistolDryFire", Weapons + "PistolTactical/PistolLoadChamber")
            };
        }
    }
}
