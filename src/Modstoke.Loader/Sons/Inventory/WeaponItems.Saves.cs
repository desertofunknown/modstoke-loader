// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using HarmonyLib;
using global::Sons.Inventory;
using TheForest.Items.Inventory;
using InventorySave = TheForest.Items.Inventory.PlayerInventory.PlayerInventorySaveData;
using ItemsSave = global::Sons.Inventory.ItemInstanceManager.ItemInstanceManagerSaveData;

namespace Modstoke.Sons
{
    // A weapon that replaces its donor is written to the save under the donor's id and read back as the replacement,
    // or left the donor in a network session: in the player's hands and quick-select slots, in every item manager
    // (the inventory, each storage slot of a rack or shelf, the bag a dead player leaves), in the hotkey table and
    // lying in the world (DroppedItems).
    // Module records (ammunition, attachments, plating) are the same for both and stay as they are, so the save
    // opens without the mod and shows the game's weapon; only the round a gun is loaded with is written as the round
    // it replaces (WeaponItems.Rounds).
    internal static partial class WeaponItems
    {
        private static bool _hotkeysSaving;

        private static void PatchSaves(HarmonyLib.Harmony harmony)
        {
            var manager = typeof(ItemInstanceManager);
            harmony.Patch(AccessTools.Method(manager, nameof(ItemInstanceManager.GetSerializedItems), Type.EmptyTypes),
                postfix: new HarmonyMethod(typeof(WeaponItems), nameof(AfterItemsSave)));
            harmony.Patch(AccessTools.Method(manager, nameof(ItemInstanceManager.DeserializeItemsFromExternalData),
                    new[] { typeof(ItemsSave) }),
                prefix: new HarmonyMethod(typeof(WeaponItems), nameof(BeforeItemsLoad)) { priority = Priority.First + 1 });
            SaveLifecycle.Lifecycle += OnSaveLifecycle;
            var inventory = typeof(PlayerInventory);
            harmony.Patch(AccessTools.Method(inventory,
                    nameof(PlayerInventory.Sons_Save_ISaveGameSerializer_TheForest_Items_Inventory_PlayerInventory_PlayerInventorySaveData__OnSerialize),
                    Type.EmptyTypes),
                postfix: new HarmonyMethod(typeof(WeaponItems), nameof(AfterInventorySave)));
            harmony.Patch(AccessTools.Method(inventory,
                    nameof(PlayerInventory.Sons_Save_ISaveGameSerializer_TheForest_Items_Inventory_PlayerInventory_PlayerInventorySaveData__OnDeserialize),
                    new[] { typeof(InventorySave) }),
                prefix: new HarmonyMethod(typeof(WeaponItems), nameof(BeforeInventoryLoad)) { priority = Priority.First + 1 });
        }

        private static void AfterInventorySave(InventorySave __result)
        {
            try
            {
                if (__result != null) Rewrite(__result, true);
            }
            catch (Exception error)
            {
                ReportOnce("save", "Weapon replacements were saved under their own ids, so this save needs their mods: " + error.Message);
            }
        }

        private static void BeforeInventoryLoad(PlayerInventory __instance, InventorySave __0)
        {
            try
            {
                // The load runs the inventory check, which reads the vital item list, right away.
                if (Inventory.TryGetCurrentInventory(out var current, out _) && current.Pointer == __instance.Pointer)
                    Rekey(current);
                if (__0 != null) Rewrite(__0, !InForce);
            }
            catch (Exception error)
            {
                ReportOnce("load", "Saved weapons could not be read as their replacements: " + error.Message);
            }
        }

        // The items the inventory carries are an item manager's, and are read and written as one below.
        private static void Rewrite(InventorySave data, bool toDonor)
        {
            var slots = data.QuickSelect != null ? data.QuickSelect.Slots : null;
            for (var index = 0; slots != null && index < slots.Count; index++)
                if (slots[index] != null) slots[index].ItemId = Saved(slots[index].ItemId, toDonor);
            var equipped = data.EquippedItems;
            for (var index = 0; equipped != null && index < equipped.Count; index++)
                if (equipped[index] != null) equipped[index].ItemId = Saved(equipped[index].ItemId, toDonor);
        }

        // Every item manager is written and read through these two calls: the player's inventory, each storage slot
        // of a structure, the bag a dead player leaves, and what a companion carries.
        private static void AfterItemsSave(ItemsSave __result)
        {
            try
            {
                if (__result != null) Rewrite(__result, true);
            }
            catch (Exception error)
            {
                ReportOnce("items save", "Stored weapon replacements were saved under their own ids, so this save needs their mods: "
                    + error.Message);
            }
        }

        private static void BeforeItemsLoad(ItemInstanceManager __instance, ItemsSave __0)
        {
            try
            {
                if (__0 == null) return;
                // The structures a save names are made and filled in the pass that reads the player, and their
                // places have to carry the ids their contents are read with.
                if (Inventory.TryGetCurrentInventory(out var inventory, out _)) Rekey(inventory);
                // What a companion carries sits in managers on the companions' own keeper, and the game's code for
                // them names its own weapons, so those stay the game's.
                bool companions = __instance.GetComponent<NpcItemManager>();
                Rewrite(__0, !InForce || companions);
            }
            catch (Exception error)
            {
                ReportOnce("items load", "Stored weapons could not be read as their replacements: " + error.Message);
            }
        }

        private static void Rewrite(ItemsSave data, bool toDonor)
        {
            var blocks = data.ItemBlocks;
            for (var index = 0; blocks != null && index < blocks.Count; index++)
                if (blocks[index] != null) blocks[index].ItemId = Saved(blocks[index].ItemId, toDonor);
        }

        // The hotkey table goes into the save as it stands, through functions too small to hook, so it holds the
        // donors' ids for the length of a save and the session's again after it, and a table just read from a save
        // is turned into the session's.
        private static void OnSaveLifecycle(SaveLifecycleEvent e)
        {
            var saving = e.Operation == "Save" && e.Phase == "Before";
            if (saving || e.Phase == "After") RekeyHotkeys(!saving && InForce);
        }

        private static void RekeyHotkeys(bool standing)
        {
            _hotkeysSaving = false;
            try
            {
                var table = ItemHotkeyController.HasInstance ? ItemHotkeyController._instance._hotkeySaveData : null;
                if (table == null) return;
                Rekey(table.RightHandItemIds, standing);
                Rekey(table.LeftHandItemIds, standing);
                _hotkeysSaving = !standing && InForce;
            }
            catch (Exception error)
            {
                ReportOnce("hotkeys", "Hotkeys could not follow weapon replacements: " + error.Message);
            }
        }

        /// <summary>The id an item is saved as (toDonor), or read back as.</summary>
        internal static int Saved(int itemId, bool toDonor)
        {
            if (toDonor) return _byId.TryGetValue(itemId, out var own) && own.Weapon.ReplacesDonor ? own.DonorId : itemId;
            return _byDonor.TryGetValue(itemId, out var replaced) ? replaced.ItemId : itemId;
        }
    }
}
