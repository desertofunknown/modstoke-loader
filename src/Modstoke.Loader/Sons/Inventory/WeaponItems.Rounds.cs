// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using HarmonyLib;
using Modstoke.Loader;
using global::Sons.Gameplay;
using global::Sons.Inventory;
using global::Sons.Items.Core;
using RoundList = Il2CppSystem.Collections.Generic.List<global::Sons.Items.Core.ItemData.CompatibleAmmoIdsForList>;
using WeaponSave = global::Sons.Inventory.RangedWeaponItemInstanceModule.RangedWeaponSaveData;

namespace Modstoke.Sons
{
    // Ammunition that replaces a game round. Each gun names the rounds it loads by id, on its item's list and in its
    // magazine, and the game switches, reloads and saves by those ids; the replacement takes the donor's id on every
    // list and in every magazine where replacements stand, and gives it back where they do not. A magazine is written
    // to the save with the donor's id, so a world opens without the mod with the gun loaded as the game's. A round that
    // replaces nothing is saved under its own id; without its mod the game's Ammo.SetItemType refuses the unknown id and
    // the gun keeps its prefab's round with the saved count. Boxes and rounds that replace a game item take its place in
    // the loot tables.
    internal static partial class WeaponItems
    {
        // The game lays one box on the mat for every 20 of its pistol rounds, shells and stun cartridges, by those items'
        // own ids; ammunition made from one of them is laid out the same way.
        private const float RoundsPerBox = 20;
        private static bool _roundHooksAttempted;

        private static void EnsureRoundHooks(AmmunitionRound round)
        {
            if (round is { Loudness: > 1 } or { SuppressedLoudness: > 0 }) WeaponNoise.Watch();
            if (round is { Flash: not 1 }) Combat.MuzzleFlashes.Watch();
            if (round is { Tracer: true }) Combat.Tracers.Watch();
            if (_roundHooksAttempted || GameBuild.IsDedicatedServer) return;
            _roundHooksAttempted = true;
            try
            {
                var count = typeof(int).MakeByRefType();
                var harmony = new HarmonyLib.Harmony(RuntimeEntryPoint.PluginGuid + ".sons-weapon-rounds");
                harmony.Patch(AccessTools.Method(typeof(InventoryLayoutItemGroup), nameof(InventoryLayoutItemGroup.GetNonUniqueCollectionValues),
                        new[] { count, count }),
                    postfix: new HarmonyMethod(typeof(WeaponItems), nameof(AfterMatCount)));
                harmony.Patch(AccessTools.Method(typeof(InventoryLayoutItemGroup), nameof(InventoryLayoutItemGroup.RefreshItems), Type.EmptyTypes),
                    postfix: new HarmonyMethod(typeof(WeaponItems), nameof(AfterMatRefresh)));
            }
            catch (Exception error)
            {
                ReportOnce("mat boxes", "Mod ammunition lies on the mat one box a round: " + error.Message);
            }
            // The arrow group lays arrows out by their upgrade, each kind in rows of its own, with its own count and
            // refresh.
            try
            {
                var count = typeof(int).MakeByRefType();
                var harmony = new HarmonyLib.Harmony(RuntimeEntryPoint.PluginGuid + ".sons-weapon-arrows");
                harmony.Patch(AccessTools.Method(typeof(ArrowInventoryLayoutItemGroup), nameof(ArrowInventoryLayoutItemGroup.GetNonUniqueCollectionValues),
                        new[] { typeof(ArrowUpgradeItemInstanceModule), count, count }),
                    postfix: new HarmonyMethod(typeof(WeaponItems), nameof(AfterArrowMatCount)));
                harmony.Patch(AccessTools.Method(typeof(ArrowInventoryLayoutItemGroup), nameof(ArrowInventoryLayoutItemGroup.RefreshItems), Type.EmptyTypes),
                    postfix: new HarmonyMethod(typeof(WeaponItems), nameof(AfterArrowMatRefresh)));
            }
            catch (Exception error)
            {
                ReportOnce("mat arrows", "Mod arrows shown as one box lie on the mat one an arrow: " + error.Message);
            }
        }

        private static void PatchRounds(HarmonyLib.Harmony harmony)
        {
            var module = typeof(RangedWeaponItemInstanceModule);
            harmony.Patch(AccessTools.Method(module, nameof(RangedWeaponItemInstanceModule.Refresh),
                    new[] { typeof(ItemInstance), typeof(UnityEngine.GameObject) }),
                postfix: new HarmonyMethod(typeof(WeaponItems), nameof(AfterWeaponRefresh)));
            harmony.Patch(AccessTools.Method(module, nameof(RangedWeaponItemInstanceModule.GetSaveData), Type.EmptyTypes),
                postfix: new HarmonyMethod(typeof(WeaponItems), nameof(AfterWeaponSave)));
        }

        // The other id of a replaced round.
        private static bool TryOtherRound(int itemId, bool standing, out int to)
            => TryOther(itemId, standing, out var entry, out to) && entry.Weapon.Ammunition && entry.Weapon.Box == null;

        // Every gun's list, the game's and the weapon items' copies, in place: the order is the order the game switches in.
        private static int RekeyRounds(bool standing)
        {
            var cache = ItemDatabaseManager._itemsCache;
            if (cache == null) return 0;
            var count = 0;
            foreach (var pair in cache)
            {
                var list = pair.Value != null ? pair.Value._compatibleAmmo : null;
                for (var index = list == null ? -1 : list.Count - 1; index >= 0; index--)
                {
                    var round = list[index];
                    if (round == null || !TryOtherRound(round._itemId, standing, out var to)) continue;
                    if (Lists(list, to)) list.RemoveAt(index);
                    else round._itemId = to;
                    count++;
                }
            }
            return count;
        }

        private static bool Lists(RoundList list, int itemId)
        {
            foreach (var round in list)
                if (round != null && round._itemId == itemId) return true;
            return false;
        }

        // A gun a round was taken off (WeaponRounds.TryRemove) is checked as it comes into use, through the hook below,
        // which the replacements install; with none it changes nothing.
        internal static void WatchLoadedRounds() => EnsureReplaceHooks();

        // A gun comes into use loaded as its saved record, or its prefab, says; the replacement's round data goes in with
        // the id, and the count stays. A gun that no longer takes that round loads the first it does.
        private static void AfterWeaponRefresh(RangedWeaponItemInstanceModule __instance, ItemInstance __0)
        {
            try
            {
                var ammo = __instance != null ? __instance._ammo : null;
                if (ammo == null) return;
                if (TryOtherRound(ammo._type, InForce, out var to))
                {
                    ammo.SetItemType(to);
                    __instance._ammoType = to;
                }
                if (__0 == null || !WeaponRounds.TryInstead(__0._itemID, ammo._type, out var instead)) return;
                ammo.SetItemType(instead);
                __instance._ammoType = instead;
            }
            catch (Exception error)
            {
                ReportOnce("loaded rounds", "A gun stays loaded with a replaced round, or one it no longer takes: " + error.Message);
            }
        }

        // The record is made new for each save.
        private static void AfterWeaponSave(ItemInstanceModule.SaveData __result)
        {
            try
            {
                var record = __result?.TryCast<WeaponSave>();
                if (record != null) record.AmmoType = Saved(record.AmmoType, true);
            }
            catch (Exception error)
            {
                ReportOnce("magazine save", "A gun's rounds were saved under their own id, so this save needs their mod: " + error.Message);
            }
        }

        // Called with every table just before it rolls.
        internal static int RekeyLoot(ContainerItemSpawnerData table)
        {
            if (_byDonor.Count == 0) return 0;
            var items = table._items;
            var standing = InForce;
            var count = 0;
            for (var index = 0; index < items.Count; index++)
            {
                var loot = items[index];
                if (loot == null || !TryOther(loot._id, standing, out var entry, out var to) || !entry.Weapon.Ammunition) continue;
                var data = to == entry.ItemId ? entry.Item : entry.Donor;
                loot._id = to;
                if (Live(loot._item) && Live(data._pickupPrefab)) loot._item = data._pickupPrefab.gameObject;
                count++;
            }
            return count;
        }

        // The game's count for its own ammunition, applied to ammunition made from it: native code compares the group's
        // item id with the game's ids, so a mod round would otherwise lie one box a round. Ammunition shown as one box
        // of its own lies as one row, the first, from its first round.
        private static bool TryMatRows(InventoryLayoutItemGroup group, out int shown)
        {
            shown = 0;
            if (group == null || !_byId.TryGetValue(group._itemId, out var entry) || !entry.Weapon.Ammunition || group._isInfiniteGroupCount)
                return false;
            var one = entry.Weapon.OneOnMat;
            if (!one && entry.DonorId is not (362 or 363 or 364 or 369)) return false;
            var rows = group._layoutItems;
            var inventory = group._inventory;
            if (rows == null || inventory == null) return false;
            var carried = inventory.AmountOf(entry.ItemId, true, false);
            shown = Math.Min(one ? Math.Min(carried, 1) : (int)MathF.Round(carried / RoundsPerBox), rows.Count);
            return true;
        }

        // Adding and taking rounds ask the group for its count.
        private static void AfterMatCount(InventoryLayoutItemGroup __instance, ref int __1)
        {
            try
            {
                if (TryMatRows(__instance, out var shown)) __1 = shown;
            }
            catch (Exception error)
            {
                ReportOnce("mat count", "Mod ammunition could not be counted into boxes on the mat: " + error.Message);
            }
        }

        // A whole refresh (the inventory opening, a load) counts the rows itself, at least as many as the rule above
        // gives: the rows past it are put away as the game puts away a row.
        private static void AfterMatRefresh(InventoryLayoutItemGroup __instance)
        {
            try
            {
                if (!TryMatRows(__instance, out var shown)) return;
                var rows = __instance._layoutItems;
                for (var i = shown; i < rows.Count; i++)
                {
                    var row = rows[i];
                    if (row == null || !row.gameObject.activeSelf) continue;
                    row.SetItemInstance(null);
                    row.gameObject.SetActive(false);
                }
            }
            catch (Exception error)
            {
                ReportOnce("mat refresh", "Mod ammunition lies on the mat one box a round after a refresh: " + error.Message);
            }
        }

        // Arrows shown as one box of their own: the rows that box would take, of any kind.
        private static bool TryOneBox(InventoryLayoutItemGroup group, out int shown)
        {
            shown = 0;
            if (group == null || group._isInfiniteGroupCount || !_byId.TryGetValue(group._itemId, out var entry)
                || !entry.Weapon.Ammunition || !entry.Weapon.OneOnMat || group._inventory is not { } inventory)
                return false;
            shown = Math.Min(inventory.AmountOf(entry.ItemId, true, false), 1);
            return true;
        }

        private static void AfterArrowMatCount(ArrowInventoryLayoutItemGroup __instance, ref int __2)
        {
            try
            {
                if (TryOneBox(__instance, out var shown)) __2 = Math.Min(__2, shown);
            }
            catch (Exception error)
            {
                ReportOnce("arrow mat count", "Mod arrows could not be counted into one box on the mat: " + error.Message);
            }
        }

        // A row can sit in the group's list and in its kind's: each is counted once.
        private static void AfterArrowMatRefresh(ArrowInventoryLayoutItemGroup __instance)
        {
            try
            {
                if (!TryOneBox(__instance, out var shown)) return;
                var seen = new HashSet<IntPtr>();
                var kept = 0;
                void Keep(InventoryLayoutItem row)
                {
                    if (row == null || !seen.Add(row.Pointer) || !row.gameObject.activeSelf || kept++ < shown) return;
                    row.SetItemInstance(null);
                    row.gameObject.SetActive(false);
                }
                var rows = __instance._layoutItems;
                for (var i = 0; rows != null && i < rows.Count; i++) Keep(rows[i]);
                var kinds = __instance._arrowTypeLayoutItems;
                for (var k = 0; kinds != null && k < kinds.Count; k++)
                {
                    var kind = kinds[k]?.LayoutItems;
                    for (var i = 0; kind != null && i < kind.Count; i++) Keep(kind[i]);
                }
            }
            catch (Exception error)
            {
                ReportOnce("arrow mat refresh", "Mod arrows lie on the mat one box an arrow after a refresh: " + error.Message);
            }
        }
    }
}
