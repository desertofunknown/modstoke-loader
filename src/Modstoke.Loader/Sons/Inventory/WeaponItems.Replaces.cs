// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using HarmonyLib;
using Modstoke.Loader;
using global::Sons.Crafting;
using global::Sons.Gameplay;
using global::Sons.Inventory;
using global::Sons.Items.Core;
using TheForest.Items.Inventory;
using UnityEngine;
using ItemIdList = Il2CppSystem.Collections.Generic.List<int>;
using ResultList = Il2CppSystem.Collections.Generic.List<global::Sons.Crafting.CraftingRecipe.ResultingItem>;

namespace Modstoke.Sons
{
    // A weapon item that replaces its donor: the game's grants and questions about the donor are answered with the
    // replacement, and the donor's per-id data on the player is re-keyed to it. That stands in single player. In a
    // network session the server's inventories, recipes and grants still name the game's weapons, so there the donors
    // stay themselves: what was re-keyed goes back to them, and the replacement's id is answered with its donor's.
    internal static partial class WeaponItems
    {
        private const int BackpackItemId = 402;

        private static readonly HashSet<string> Reported = new();
        private static bool _replaceHooksAttempted;
        private static int _rekeyedInventory;

        /// <summary>Whether replacements stand in this session.</summary>
        internal static bool InForce => !BoltNetwork.isRunning;

        private static void EnsureReplaceHooks()
        {
            if (_replaceHooksAttempted) return;
            _replaceHooksAttempted = true;
            // A dedicated server has no local inventory, mat or player save to answer for.
            if (GameBuild.IsDedicatedServer) return;
            try
            {
                var harmony = new HarmonyLib.Harmony(RuntimeEntryPoint.PluginGuid + ".sons-weapon-replacements");
                var inventory = typeof(PlayerInventory);
                // Ahead of strict inventory's own prefixes, so every later reader of the call sees the redirected id.
                HarmonyMethod First(string name) => new(typeof(WeaponItems), name) { priority = Priority.First + 1 };
                harmony.Patch(AccessTools.Method(inventory, nameof(PlayerInventory.AddItem),
                        new[] { typeof(int), typeof(int), typeof(bool), typeof(bool), typeof(ItemInstance) }),
                    prefix: First(nameof(BeforeAddItem)));
                // The one-argument Owns jumps straight into this one.
                harmony.Patch(AccessTools.Method(inventory, nameof(PlayerInventory.Owns),
                        new[] { typeof(int), typeof(Il2CppSystem.Collections.Generic.List<EquipmentSlot>) }),
                    prefix: First(nameof(BeforeItemId)));
                harmony.Patch(AccessTools.Method(inventory, nameof(PlayerInventory.AmountOf),
                        new[] { typeof(int), typeof(bool), typeof(bool) }),
                    prefix: First(nameof(BeforeItemId)));
                harmony.Patch(AccessTools.Method(inventory, nameof(PlayerInventory.TryEquip),
                        new[] { typeof(int), typeof(bool), typeof(bool), typeof(bool) }),
                    prefix: First(nameof(BeforeItemId)));
                // A reload takes its rounds out by the id the gun was loaded with.
                harmony.Patch(AccessTools.Method(inventory, nameof(PlayerInventory.RemoveItem),
                        new[] { typeof(int), typeof(int), typeof(bool), typeof(bool), typeof(bool), typeof(ItemInstance), typeof(bool) }),
                    prefix: First(nameof(BeforeItemId)));
                harmony.Patch(AccessTools.Method(inventory, nameof(PlayerInventory.SanityCheckItems), new[] { typeof(ItemInstanceManager) }),
                    prefix: new HarmonyMethod(typeof(WeaponItems), nameof(BeforeSanityCheck)),
                    postfix: new HarmonyMethod(typeof(WeaponItems), nameof(AfterSanityCheck)));
                harmony.Patch(AccessTools.Method(typeof(ItemPlatingStructure), "Awake", Type.EmptyTypes),
                    prefix: new HarmonyMethod(typeof(WeaponItems), nameof(BeforePlatingAwake)));
                PatchSaves(harmony);
                PatchRounds(harmony);
            }
            catch (Exception error)
            {
                RuntimeEntryPoint.LogSource?.LogWarning("Weapon replacements are incomplete, so the game may still hand out "
                    + "the weapons they replace: " + error.Message);
            }
        }

        // The other id of a replaced pair: the replacement's where replacements stand, the donor's where they do not.
        private static bool TryOther(int itemId, bool standing, out Entry entry, out int to)
        {
            var found = standing ? _byDonor.TryGetValue(itemId, out entry)
                : _byId.TryGetValue(itemId, out entry) && entry.Weapon.ReplacesDonor;
            to = !found ? itemId : standing ? entry.ItemId : entry.DonorId;
            return found;
        }

        // The inventory calls come for every item the game touches, so the session is only asked for an id of a pair.
        private static bool TryRedirect(int itemId, out Entry entry, out int to)
        {
            to = itemId;
            return (_byDonor.TryGetValue(itemId, out entry) || _byId.TryGetValue(itemId, out entry) && entry.Weapon.ReplacesDonor)
                   && TryOther(itemId, InForce, out entry, out to);
        }

        private static void BeforeItemId(ref int __0)
        {
            if (TryRedirect(__0, out _, out var to)) __0 = to;
        }

        // Pickups, loot, crafting results and story grants all arrive here. A donor's own instance, such as a world
        // pickup's, becomes the replacement's and keeps its modules: ammunition, attachments, plating.
        private static void BeforeAddItem(ref int __0, ItemInstance __4)
        {
            var from = __0;
            if (!TryRedirect(from, out var entry, out var to)) return;
            __0 = to;
            try
            {
                if (__4 == null || __4.WasCollected || __4._itemID != from) return;
                __4._itemID = to;
                __4._data = to == entry.ItemId ? entry.Item : entry.Donor;
                var modules = __4._modules;
                for (var index = 0; modules != null && index < modules.Count; index++)
                    if (modules[index] != null) modules[index].ItemId = to;
            }
            catch (Exception error)
            {
                ReportOnce("instance", "An item " + from + " instance could not become item " + to + ": " + error.Message);
            }
        }

        // The check runs on every load and counts items in the item manager itself, past the redirected inventory
        // calls: with no lighter, no tactical axe and no emergency pack it hands the pack back and leaves its other
        // hand-backs out. While it runs, a carried replacement counts as its donor too.
        private static void BeforeSanityCheck(ItemInstanceManager __0, out List<int> __state)
        {
            __state = null;
            try
            {
                if (__0 == null || !InForce) return;
                foreach (var entry in _byDonor.Values)
                {
                    if (!Carries(__0, entry) || !__0.TryAddItems(entry.DonorId, 1, true)) continue;
                    (__state ??= new List<int>()).Add(entry.DonorId);
                }
            }
            catch (Exception error)
            {
                ReportOnce("check", "The inventory check could not be prepared for weapon replacements: " + error.Message);
            }
        }

        private static void AfterSanityCheck(ItemInstanceManager __0, List<int> __state)
        {
            if (__0 == null || !InForce) return;
            try
            {
                for (var index = 0; __state != null && index < __state.Count; index++)
                    __0.RemoveItems(__state[index], 1, true);
                // Whatever the check itself added under a donor's id is the replacement's; rounds add to the rounds carried.
                foreach (var entry in _byDonor.Values)
                {
                    var count = __0.GetItemCount(entry.DonorId);
                    if (count < 1) continue;
                    __0.RemoveAll(entry.DonorId, true);
                    if (entry.Weapon.Ammunition || !Carries(__0, entry)) __0.TryAddItems(entry.ItemId, count, false);
                }
            }
            catch (Exception error)
            {
                ReportOnce("hand-backs", "The inventory check's hand-backs could not be redirected to weapon replacements: " + error.Message);
            }
        }

        private static bool Carries(ItemInstanceManager manager, Entry entry)
            => manager.GetItemCount(entry.ItemId) > 0
               || Inventory.TryGetCurrentInventory(out var inventory, out _) && inventory.HasInSlotOrNextSlot(entry.Slot, entry.ItemId);

        internal static void Tick()
        {
            if (_byId.Count == 0) return;
            // A save that throws never reports its end.
            if (_hotkeysSaving) RekeyHotkeys(InForce);
            if (!Inventory.TryGetCurrentInventory(out var inventory, out _))
            {
                ForgetStorageSearch();
                return;
            }
            if (_byDonor.Count != 0) Rekey(inventory);
            // After the donors' places are settled, as a copy is taken from one.
            Place(inventory);
        }

        // Once per player object, before its save is read: the donor's mat and crafting mat places, the lists that
        // name it, the assets the player's systems read by item id, and its places in racks and storage. The assets
        // outlive the player, so a network session after a single player one gives them back to the donors.
        private static void Rekey(PlayerInventory inventory)
        {
            var instance = inventory.GetInstanceID();
            if (instance == _rekeyedInventory) return;
            _rekeyedInventory = instance;
            try
            {
                var standing = InForce;
                var places = RekeyGroups<InventoryLayoutItemGroup, InventoryLayoutItem>(inventory, standing)
                    + RekeyGroups<IngredientLayoutItemGroup, IngredientLayoutItem>(inventory, standing)
                    + RekeyGroups<CraftingResultLayoutItemGroup, CraftingResultLayoutItem>(inventory, standing);
                var listed = Rekey(inventory._vitalItemsThatCantBeLost, standing);
                if (TryOther(inventory._defaultWeaponItemId, standing, out _, out var weapon))
                    inventory._defaultWeaponItemId = weapon;
                var recipes = RekeyRecipes(inventory._craftingRecipeDatabase, standing);
                var quickSelect = RekeyQuickSelect(standing);
                var stations = 0;
                foreach (var station in Resources.FindObjectsOfTypeAll<ItemPlatingStructure>())
                    if (station != null && Rekey(station, standing)) stations++;
                var stored = RekeyPlaces(standing);
                var rounds = RekeyRounds(standing);
                RuntimeEntryPoint.LogSource?.LogInfo((standing ? "Weapon replacements took their donors' places: "
                        : "Weapon replacements stand back in a network session, where the game's weapons stay themselves; given back: ")
                    + places + " mat and crafting mat group(s), " + recipes + " recipe entr(ies), " + quickSelect
                    + " quick-select entr(ies), " + listed + " vital item(s), " + stations + " plating station(s), "
                    + stored + " place(s) in racks and storage, " + rounds + " round(s) on guns' lists.");
            }
            catch (Exception error)
            {
                ReportOnce("places", "Weapon replacements could not take all of their donors' places: " + error.Message);
            }
        }

        private static int RekeyGroups<TGroup, TRow>(PlayerInventory inventory, bool standing)
            where TGroup : LayoutItemGroup<TRow> where TRow : LayoutItem
        {
            var count = 0;
            foreach (var group in inventory.GetComponentsInChildren<TGroup>(true))
                if (Rekey<TRow>(group, standing)) count++;
            return count;
        }

        private static bool Rekey<TRow>(LayoutItemGroup<TRow> group, bool standing) where TRow : LayoutItem
        {
            if (group == null) return false;
            var from = group._itemId;
            if (!TryOther(from, standing, out var entry, out var to)) return false;
            // The rows, their renderables and locator tags carry the id as well.
            NativeFields.ReplaceInComponents(group.gameObject, from, to);
            group._itemData = standing ? entry.Item : entry.Donor;
            return true;
        }

        // A rack, shelf or holder shows what it stores through layout groups keyed by item id, takes only an item
        // one of its groups or group templates names, and hands out that group's item. The loaded prefabs are found
        // here with the structures already standing, so what is built or read from the save afterwards has the same
        // ids.
        private static int RekeyPlaces(bool standing)
        {
            var count = 0;
            foreach (var group in Resources.FindObjectsOfTypeAll<InWorldLayoutItemGroup>())
                if (Rekey(group, standing)) count++;
            return count;
        }

        private static int Rekey(ItemIdList ids, bool standing)
        {
            var count = 0;
            for (var index = 0; ids != null && index < ids.Count; index++)
            {
                if (!TryOther(ids[index], standing, out _, out var to)) continue;
                ids[index] = to;
                count++;
            }
            return count;
        }

        // Ingredient and result, so a recipe that takes the weapon takes the replacement and hands it back; each
        // keeps its weapon mod. The recipes the SDK builds for mods are written with the session's ids when they are
        // built and follow here like the game's own, so a mod names the game's weapon and need not know.
        private static int RekeyRecipes(CraftingRecipeDatabase database, bool standing)
        {
            var recipes = database != null ? database._recipes : null;
            var count = 0;
            for (var index = 0; recipes != null && index < recipes.Count; index++)
            {
                var recipe = recipes[index];
                if (recipe == null) continue;
                var ingredients = recipe._ingredients;
                for (var i = 0; ingredients != null && i < ingredients.Count; i++)
                {
                    if (ingredients[i] == null || !TryOther(ingredients[i].ItemId, standing, out _, out var to)) continue;
                    ingredients[i].ItemId = to;
                    count++;
                }
                count += Rekey(recipe._resultingItems, standing) + Rekey(recipe._generatedResultingItems, standing);
            }
            return count;
        }

        private static int Rekey(ResultList results, bool standing)
        {
            var count = 0;
            for (var index = 0; results != null && index < results.Count; index++)
            {
                if (results[index] == null || !TryOther(results[index].Id, standing, out _, out var to)) continue;
                results[index].Id = to;
                count++;
            }
            return count;
        }

        // The backpack's quick-select rows and their placements live in its held prefab, one per item id; the game
        // makes a new backpack from it on every use.
        private static int RekeyQuickSelect(bool standing)
        {
            var cache = ItemDatabaseManager._itemsCache;
            if (cache == null || !cache.TryGetValue(BackpackItemId, out var backpack) || backpack == null || !backpack._heldPrefab)
                return 0;
            var count = 0;
            foreach (var row in backpack._heldPrefab.GetComponentsInChildren<QuickSelectLayoutItem>(true))
            {
                if (row == null) continue;
                var from = row._itemId;
                if (!TryOther(from, standing, out _, out var to)) continue;
                NativeFields.ReplaceInComponents(row.gameObject, from, to);
                count++;
            }
            foreach (var point in backpack._heldPrefab.GetComponentsInChildren<QuickSlotHookPoint>(true))
            {
                var offsets = point != null && point._itemAnchorLocalOffsetData ? point._itemAnchorLocalOffsetData._anchorOffsets : null;
                for (var index = 0; offsets != null && index < offsets.Count; index++)
                {
                    if (offsets[index] == null || !TryOther(offsets[index]._itemId, standing, out _, out var to)) continue;
                    offsets[index]._itemId = to;
                    count++;
                }
            }
            return count;
        }

        private static void BeforePlatingAwake(ItemPlatingStructure __instance)
        {
            try
            {
                if (__instance != null) Rekey(__instance, InForce);
            }
            catch (Exception error)
            {
                ReportOnce("plating", "A plating station could not take weapon replacements: " + error.Message);
            }
        }

        // The station's list of items it plates, and the display places it lays them on.
        private static bool Rekey(ItemPlatingStructure station, bool standing)
        {
            if (Rekey(station._validUpgradeableItems, standing) == 0) return false;
            foreach (var group in station.GetComponentsInChildren<InWorldLayoutItemGroup>(true))
                Rekey(group, standing);
            return true;
        }

        private static void ReportOnce(string key, string message)
        {
            if (Reported.Add(key)) RuntimeEntryPoint.LogSource?.LogWarning(message);
        }
    }
}
