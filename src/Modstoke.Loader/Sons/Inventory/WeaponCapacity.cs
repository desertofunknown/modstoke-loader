// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using HarmonyLib;
using Modstoke.Loader;
using global::Sons.Inventory;
using global::Sons.Items.Core;
using global::Sons.Weapon;
using TheForest.Utils;
using UnityEngine;

namespace Modstoke.Sons
{
    // How many rounds a gun's magazine holds: its item's own number (WeaponItem.Rounds) or else its model's, what its
    // attachments add (WeaponAttachmentHandling.Rounds) and the chambered round of a gun with magazines (WeaponMagazines). The game keeps the number on the gun's Ammo, which starts as the
    // held prefab's and is never saved, so it is written each time the game refreshes a weapon, on every peer, before the
    // saved count is put into it: the game clamps that count to the number and drops the rest. So a number never goes
    // below what the gun holds there; the gun in the local player's hand settles to it, handing the rounds over it back
    // to the inventory loose.
    internal static class WeaponCapacity
    {
        // The game sends a gun's count in one byte.
        private const int Most = 255;
        // Each item's number as its model has it, read before anything here writes one.
        private static readonly Dictionary<int, int> Native = new();
        private static bool _watching, _hooked, _warned;
        // The last hand-back the inventory refused, so it is not asked again every frame.
        private static (IntPtr Module, int Wanted, int Count) _refused;

        // Something changes a magazine: start writing numbers.
        internal static void Watch()
        {
            _watching = true;
            if (_hooked) return;
            _hooked = true;
            try
            {
                var harmony = new HarmonyLib.Harmony(RuntimeEntryPoint.PluginGuid + ".sons-weapon-capacity");
                harmony.Patch(AccessTools.Method(typeof(RangedWeaponItemInstanceModule), nameof(RangedWeaponItemInstanceModule.Refresh),
                        new[] { typeof(ItemInstance), typeof(GameObject) }),
                    prefix: new HarmonyMethod(typeof(WeaponCapacity), nameof(BeforeRefresh)));
            }
            catch (Exception error)
            {
                RuntimeEntryPoint.LogSource?.LogWarning("Magazine sizes from weapon items and attachments reach only the gun in hand, "
                    + "and a saved gun holding more than its model's size loses the rest: " + error.Message);
            }
        }

        // The number for this gun as it is now.
        private static int Wanted(RangedWeaponItemInstanceModule module, int itemId, RangedWeapon.Ammo ammo)
        {
            if (!Native.TryGetValue(itemId, out var native)) Native[itemId] = native = ammo._maxCount;
            var rounds = WeaponItems.TryGet(itemId, out var weapon) && weapon.Rounds > 0 ? weapon.Rounds : native;
            return Math.Clamp(rounds + WeaponAttachments.RoundsOn(module) + WeaponMagazines.Chamber(itemId), 1, Most);
        }

        // Before the module puts its saved or known count into the Ammo: on its first refresh it takes the held weapon's
        // own Ammo, which is the one to write.
        private static void BeforeRefresh(RangedWeaponItemInstanceModule __instance, ItemInstance __0, GameObject __1)
        {
            try
            {
                if (!_watching || __instance == null || __0 == null || __0.WasCollected) return;
                var ammo = __instance._ammo;
                if (ammo == null || ammo.WasCollected)
                {
                    if (__1 == null || !__1) return;
                    var weapon = __1.GetComponentInChildren<RangedWeapon>(true);
                    ammo = weapon != null && weapon ? weapon._ammo : null;
                    if (ammo == null || ammo.WasCollected) return;
                }
                if (!ammo._usesInternalAmmoStorage) return;
                ammo._maxCount = Math.Max(Wanted(__instance, __0._itemID, ammo), Math.Min(__instance._ammoCount, Most));
            }
            catch (Exception error)
            {
                if (_warned) return;
                _warned = true;
                RuntimeEntryPoint.LogSource?.LogWarning("Setting a gun's magazine size failed: " + error.Message);
            }
        }

        // The gun in the local player's hand: a magazine fitted on the mat raises its number at once, and one taken off
        // hands back what it holds over the new number. Not while strict inventory is armed, where rounds may not appear
        // in it; they stay in the gun until fired.
        internal static void Tick()
        {
            if (!_watching) return;
            var inventory = LocalPlayer.Inventory;
            var held = inventory != null && inventory ? inventory.RightHandItem : null;
            if (held == null || held.WasCollected || !held.TryGetModule<RangedWeaponItemInstanceModule>(out var module) || module == null
                || module.WasCollected) return;
            var ammo = module._ammo;
            if (ammo == null || ammo.WasCollected || !ammo._usesInternalAmmoStorage) return;
            var wanted = Wanted(module, held._itemID, ammo);
            if (ammo._maxCount == wanted) return;
            var over = ammo._currentCount - wanted;
            if (over > 0)
            {
                var key = (module.Pointer, wanted, ammo._currentCount);
                if (key == _refused) return;
                var added = 0;
                if (!PlayerInventoryEnforcement.StrictInventoryArmed)
                {
                    var before = inventory.AmountOf(ammo._type, true, false);
                    inventory.AddItem(ammo._type, over, true, false, null);
                    added = Math.Clamp(inventory.AmountOf(ammo._type, true, false) - before, 0, over);
                }
                ammo._currentCount -= added;
                if (module._ammoCount > ammo._currentCount) module._ammoCount = ammo._currentCount;
                if (added < over)
                {
                    _refused = (module.Pointer, wanted, ammo._currentCount);
                    ammo._maxCount = ammo._currentCount;
                    return;
                }
            }
            ammo._maxCount = wanted;
        }
    }
}
