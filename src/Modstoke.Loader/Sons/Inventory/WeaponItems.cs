// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System.Collections.Generic;
using global::Sons.Items.Core;
using global::Sons.Weapon;
using UnityEngine;
using Types = global::Sons.Items.Core.Types;

namespace Modstoke.Sons
{
    /// <summary>
    /// The weapons registered through <see cref="ItemRegistration.ExecuteWeaponRegistration"/> and the game weapons
    /// they replace. The held item hooks read the hand, pose donor and publication of a weapon item from here.
    /// </summary>
    internal static partial class WeaponItems
    {
        internal sealed class Entry
        {
            internal ItemData Item, Donor;
            internal WeaponItem Weapon;
            internal int ItemId, DonorId;
            internal EquipmentSlot Slot;
            // Has round data of its own rather than its donor's: it flies (and a thrown one lands) as itself (ItemRegistration's
            // OwnRounds and CopyRounds).
            internal bool OwnRounds;
        }

        // Both are swapped whole on a registration, so the hooks on the game's inventory calls read them unlocked.
        private static volatile Dictionary<int, Entry> _byId = new();
        private static volatile Dictionary<int, Entry> _byDonor = new();

        internal static void Add(ItemData item, WeaponItem weapon, ItemData donor)
        {
            var entry = new Entry
            {
                Item = item, Donor = donor, Weapon = weapon, ItemId = item._id, DonorId = donor._id, Slot = item._equipmentSlot,
                OwnRounds = Live(item._ammoProperties) && !Same(item._ammoProperties, donor._ammoProperties)
            };
            _byId = new Dictionary<int, Entry>(_byId) { [entry.ItemId] = entry };
            if (entry.OwnRounds) AddRounds(entry);
            if (weapon.Rounds > 0) WeaponCapacity.Watch();
            if (weapon.Ammunition && weapon.Box == null) EnsureRoundHooks(weapon.Round);
            HeldItems.EnsureHooks();
            // Without the hand definition the game's TryEquip would take the weapon and give nothing back.
            if (!HeldItems.HooksInstalled) item._type &= ~Types.Equippable;
            WeaponModels.Announce(entry.ItemId, entry.ItemId);
            if (!weapon.ReplacesDonor)
            {
                EnsurePlaceHooks();
                return;
            }
            _byDonor = new Dictionary<int, Entry>(_byDonor) { [entry.DonorId] = entry };
            // A donor's model is the replacement's in every session, so the weapon looks the same where the donor
            // stays itself.
            WeaponModels.Announce(entry.DonorId, entry.ItemId);
            EnsureReplaceHooks();
            if (weapon.Ammunition) LootTables.Watch();
            // The player in the world, if there is one, still has the donor's id in its data.
            _rekeyedInventory = 0;
        }

        // A held copy of a weapon item as the game loads it: one that reloads at once (WeaponItem.ReloadsAtOnce) has its
        // controller told so, as the copy comes from a donor that loads a round a pass. Setting it twice changes nothing.
        internal static void HeldModelLoaded(int itemId, GameObject held)
        {
            if (!TryGet(itemId, out var weapon) || !weapon.ReloadsAtOnce) return;
            foreach (var controller in held.GetComponentsInChildren<RangedWeaponController>(true))
                controller._reloadSingleRound = false;
        }

        internal static bool Any => _byId.Count != 0;

        internal static bool TryGetEntry(int itemId, out Entry entry) => _byId.TryGetValue(itemId, out entry);

        internal static int[] Ids()
        {
            var ids = new int[_byId.Count];
            _byId.Keys.CopyTo(ids, 0);
            return ids;
        }

        internal static bool TryGet(int itemId, out WeaponItem weapon)
        {
            var found = _byId.TryGetValue(itemId, out var entry);
            weapon = found ? entry.Weapon : null;
            return found;
        }

        internal static bool TryGetReplacement(int donorItemId, out int itemId)
        {
            var found = _byDonor.TryGetValue(donorItemId, out var entry);
            itemId = found ? entry.ItemId : -1;
            return found;
        }

        /// <summary>The replacement where it stands for its donor: not in a network session.</summary>
        internal static bool TryGetStanding(int donorItemId, out int itemId)
        {
            itemId = -1;
            return _byDonor.ContainsKey(donorItemId) && InForce && TryGetReplacement(donorItemId, out itemId);
        }
    }
}
