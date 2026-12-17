// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using HarmonyLib;
using Modstoke.Loader;
using global::Sons.Weapon;
using TheForest.Utils;
using UnityEngine.InputSystem;
using CompatibleRound = global::Sons.Items.Core.ItemData.CompatibleAmmoIdsForList;

namespace Modstoke.Sons.Combat
{
    public static partial class WeaponHandling
    {
        private static Func<bool> _holdsReload;
        private static bool _reloadHooked, _replaying, _reloadOnly;

        /// <summary>
        /// Asked as the reload button's press reaches the local player's held gun, before the game reloads it or switches
        /// its rounds: true holds the press back, so a mod can wait to see whether the button is held. One mod at a time.
        /// </summary>
        /// <remarks>Game thread. A press held back is the mod's to finish: <see cref="TryReload"/> sends it on as the game takes it.</remarks>
        public static Func<bool> HoldsReload
        {
            get => _holdsReload;
            set
            {
                if (value != null) EnsureReloadHooks();
                _holdsReload = value;
            }
        }

        /// <summary>
        /// The reload button's press on the held gun, as the game takes it: a reload, or with the view turned well down the
        /// next round the player carries. Without <paramref name="lookDownSwitches"/> it only ever reloads. False with no
        /// ranged weapon in hand.
        /// </summary>
        public static bool TryReload(bool lookDownSwitches = true)
        {
            if (_controller == null || !Alive(_controller)) return false;
            if (!lookDownSwitches) EnsureReloadHooks();
            _replaying = true;
            _reloadOnly = !lookDownSwitches;
            // The game only hands the context on to its own later call, so a zero one stands in for the button's.
            try { _controller.OnReloadAction(new InputAction.CallbackContext()); }
            finally { _replaying = _reloadOnly = false; }
            return true;
        }

        /// <summary>
        /// Loads the held gun with another of the rounds it takes, as the game's own switch does: what it held goes back to
        /// the inventory and it reloads with the chosen kind. False, with the reason, when none is carried, the gun doesn't
        /// take it or the game won't switch now.
        /// </summary>
        public static bool TryLoadRound(int roundItemId, out string problem)
        {
            problem = null;
            var inventory = LocalPlayer.Inventory;
            var ammo = Alive(_weapon) ? _weapon._ammo : null;
            var data = _controller != null && Alive(_controller) ? _controller.GetItemData() : null;
            var list = data != null ? data._compatibleAmmo : null;
            var pick = -1;
            var loaded = -1;
            for (var i = 0; list != null && ammo != null && i < list.Count; i++)
            {
                var id = list[i]?._itemId ?? 0;
                if (id == roundItemId && pick < 0) pick = i;
                if (id == ammo._type && loaded < 0) loaded = i;
            }
            if (list == null || ammo == null || !Alive(inventory)) problem = "No ranged weapon in hand.";
            else if (ammo._type == roundItemId) problem = "The gun is already loaded with item " + roundItemId + ".";
            else if (pick < 0) problem = "The held gun doesn't take item " + roundItemId + ".";
            else if (!inventory.Owns(roundItemId)) problem = "No item " + roundItemId + " is carried.";
            else if (!_controller.CanCycleAmmo()) problem = "The game won't switch rounds now.";
            if (problem != null) return false;
            // The game's switch takes the next kind along the gun's list that the player carries, so the chosen kind
            // stands next for this one call and goes back to its place after.
            var next = (loaded + 1) % list.Count;
            Swap(list, next, pick);
            try { _controller.CycleAmmoType(); }
            finally { Swap(list, next, pick); }
            return true;
        }

        private static void Swap(Il2CppSystem.Collections.Generic.List<CompatibleRound> list, int first, int second)
        {
            if (first == second) return;
            (list[first], list[second]) = (list[second], list[first]);
        }

        private static void EnsureReloadHooks()
        {
            if (_reloadHooked || GameBuild.IsDedicatedServer) return;
            _reloadHooked = true;
            try
            {
                var harmony = new HarmonyLib.Harmony(RuntimeEntryPoint.PluginGuid + ".sons-weapon-reload");
                harmony.Patch(AccessTools.Method(typeof(RangedWeaponController), "OnReloadAction", new[] { typeof(InputAction.CallbackContext) }),
                    prefix: new HarmonyMethod(typeof(WeaponHandling), nameof(BeforeReloadAction)));
                harmony.Patch(AccessTools.Method(typeof(RangedWeaponController), "CanCycleAmmo", Type.EmptyTypes),
                    prefix: new HarmonyMethod(typeof(WeaponHandling), nameof(BeforeCanCycleAmmo)));
            }
            catch (Exception error)
            {
                RuntimeEntryPoint.LogSource?.LogWarning("Weapon handling can't hold the reload button's press: " + error.Message);
            }
        }

        // Only the local player's held gun. Strict combat's prefix comes first and may already have taken the press; the
        // game's own second call after stashing the left hand's item is asked again, as a press.
        private static bool BeforeReloadAction(RangedWeaponController __instance, bool __runOriginal)
        {
            var ask = _holdsReload;
            if (ask == null || _replaying || !__runOriginal || __instance == null || __instance.Pointer != _controllerPointer) return true;
            try { return !ask(); }
            catch (Exception error)
            {
                // Never asked again, so the button can't go dead.
                _holdsReload = null;
                RuntimeEntryPoint.LogSource?.LogWarning("Weapon handling: the reload button's press is no longer held back: " + error);
                return true;
            }
        }

        // The game's reload switches rounds when the view is turned well down and it can; a reload alone says it can't.
        private static bool BeforeCanCycleAmmo(ref bool __result)
        {
            if (!_reloadOnly) return true;
            __result = false;
            return false;
        }
    }
}
