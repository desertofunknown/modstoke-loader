// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using HarmonyLib;
using Modstoke.Loader;
using RedLoader;
using global::Sons.Inventory;
using global::Sons.Items.Core;
using TheForest.Items.Inventory;
using TheForest.Player.Actions;
using TheForest.Utils;
using UnityEngine;
using InventorySave = TheForest.Items.Inventory.PlayerInventory.PlayerInventorySaveData;
using ItemBlock = global::Sons.Inventory.ItemInstanceManager.ItemInstanceManagerSaveData.ItemBlock;
using ItemsSave = global::Sons.Inventory.ItemInstanceManager.ItemInstanceManagerSaveData;
using KnownItems = Il2CppSystem.Collections.Generic.Dictionary<int, global::Sons.Items.Core.ItemData>;
using Object = UnityEngine.Object;
using UniqueItem = global::Sons.Inventory.ItemInstanceManager.ItemInstanceManagerSaveData.UniqueItem;
using WorldSave = global::Sons.Inventory.WorldItemManager.WorldItemSaveData;

namespace Modstoke.Sons
{
    // A save can name items of a mod that is not installed any more: a weapon of its own, which has no game item to
    // be saved as. The game passes over such an item among the carried ones, but it throws on one saved in the
    // player's hands, which ends the inventory's load half way (no inventory check, an empty hand), and it keeps
    // the id in a quick-select slot, where asking whether the player owns it throws again. So ids the item database
    // does not know are taken out of the hands, the slots and the hotkeys before the inventory reads them. The
    // items themselves are lost with their mod; everything else loads.
    //
    // An id inside a range an installed mod reserved is that mod's before it registers: a mod can register after
    // the game has read the save, or fail to this session. Every item manager (the inventory, each storage slot of
    // a structure or rack, the bag a dead player leaves, what a companion carries) and the world's item list skip
    // an id they do not know, and the next save would lose it for good. Such an item waits where it was read, goes
    // into every save made meanwhile, and is read back through the game's own calls once its id registers. One
    // that was in the hands waits among the carried items; a quick-select slot or hotkey keeps it until then.
    internal static class MissingSavedItems
    {
        // The item database is filled at the title; a count this low means it is not the one a save is read against.
        private const int FewestItems = 50;
        // Blocks waiting for their mod, by the item manager that read them. The manager is held, so its address is
        // never reused while it is a key.
        private static readonly Dictionary<IntPtr, (ItemInstanceManager Manager, List<ItemBlock> Blocks)> Stored = new();
        private static readonly List<WorldItemState> Lying = new();
        private static readonly List<(int Index, int ItemId, float Age)> Slots = new();
        private static readonly List<(bool Left, int Index, int ItemId)> Hotkeys = new();
        // What waits since the last report, for one log line a load, and what came back in a tick.
        private static readonly List<string> Noted = new();
        private static readonly List<string> Returned = new();
        // Blocks read back since the last registration that did not go back: they wait for the next one, or the frame's
        // one block would be the same refused one again and again while the rest waited behind it.
        private static readonly HashSet<ItemBlock> Refused = new(ReferenceEqualityComparer.Instance);
        private static WorldItemManager _world;
        private static ItemInstanceManager _reader;
        private static bool _saving, _shown, _loggedFailure, _lookAgain;
        // ItemRegistration.Publications when what waits was last looked at: nothing can come back until it moves, unless
        // that look left some for the next frame (_lookAgain).
        private static int _lookedAt = -1;

        internal static void InstallHarmonyPatches(HarmonySupportSnapshot support, Action<string> addStartupWarning)
        {
            if (support == null || !support.SafeForHarmonyPatches) return;
            try
            {
                var harmony = new HarmonyLib.Harmony(RuntimeEntryPoint.PluginGuid + ".sons-missing-saved-items");
                var manager = typeof(ItemInstanceManager);
                harmony.Patch(AccessTools.Method(manager, nameof(ItemInstanceManager.DeserializeItemsFromExternalData), new[] { typeof(ItemsSave) }),
                    prefix: new HarmonyMethod(typeof(MissingSavedItems), nameof(BeforeItemsLoad)));
                harmony.Patch(AccessTools.Method(manager, nameof(ItemInstanceManager.GetSerializedItems), Type.EmptyTypes),
                    postfix: new HarmonyMethod(typeof(MissingSavedItems), nameof(AfterItemsSave)));
                harmony.Patch(AccessTools.Method(typeof(WorldItemManager), nameof(WorldItemManager.OnDeserialize), new[] { typeof(WorldSave) }),
                    prefix: new HarmonyMethod(typeof(MissingSavedItems), nameof(BeforeWorldLoad)));
                // A dedicated server has no local inventory, and the players it keeps are checked by their own rules.
                if (!GameBuild.IsDedicatedServer)
                {
                    var inventory = typeof(PlayerInventory);
                    harmony.Patch(AccessTools.Method(inventory,
                            nameof(PlayerInventory.Sons_Save_ISaveGameSerializer_TheForest_Items_Inventory_PlayerInventory_PlayerInventorySaveData__OnDeserialize),
                            new[] { typeof(InventorySave) }),
                        prefix: new HarmonyMethod(typeof(MissingSavedItems), nameof(BeforeInventoryLoad)));
                    harmony.Patch(AccessTools.Method(inventory,
                            nameof(PlayerInventory.Sons_Save_ISaveGameSerializer_TheForest_Items_Inventory_PlayerInventory_PlayerInventorySaveData__OnSerialize),
                            Type.EmptyTypes),
                        postfix: new HarmonyMethod(typeof(MissingSavedItems), nameof(AfterInventorySave)));
                }
                SaveLifecycle.Lifecycle += OnSaveLifecycle;
                GlobalEvents.OnUpdate.Subscribe(Tick);
            }
            catch (Exception error)
            {
                addStartupWarning?.Invoke("A save that names items of a missing mod may load with an empty hand, and items of a mod "
                    + "that registers late may be lost: " + error.Message);
            }
        }

        private static void BeforeInventoryLoad(InventorySave __0)
        {
            try
            {
                // A second world in one run has a new item database; mods' items go back into it first.
                ItemRegistration.RepublishIntoNewDatabase();
                if (__0 == null || !TryKnown(out var known)) return;
                Slots.Clear();
                var held = new List<int>();
                var equipped = __0.EquippedItems;
                for (var index = (equipped?.Count ?? 0) - 1; index >= 0; index--)
                {
                    var item = equipped[index];
                    if (item == null || item.ItemId <= 0 || known.ContainsKey(item.ItemId)) continue;
                    equipped.RemoveAt(index);
                    if (ItemIds.TryGetOwner(item.ItemId, out _)) Carry(__0, item);
                    else held.Add(item.ItemId);
                }
                var slotted = new List<int>();
                var slots = __0.QuickSelect != null ? __0.QuickSelect.Slots : null;
                for (var index = 0; slots != null && index < slots.Count; index++)
                {
                    var slot = slots[index];
                    if (slot == null || slot.ItemId <= 0 || known.ContainsKey(slot.ItemId)) continue;
                    if (ItemIds.TryGetOwner(slot.ItemId, out _))
                    {
                        Slots.Add((index, slot.ItemId, slot.Age));
                        Noted.Add("item " + slot.ItemId + " in quick select");
                    }
                    else slotted.Add(slot.ItemId);
                    slot.ItemId = 0;
                }
                // The game skips these itself; they are counted so the log says what the save held.
                var carried = new List<int>();
                var blocks = __0.ItemInstanceManagerData != null ? __0.ItemInstanceManagerData.ItemBlocks : null;
                for (var index = 0; blocks != null && index < blocks.Count; index++)
                {
                    var id = blocks[index] != null ? blocks[index].ItemId : 0;
                    if (id > 0 && !known.ContainsKey(id) && !ItemIds.TryGetOwner(id, out _)) carried.Add(id);
                }
                if (held.Count + slotted.Count + carried.Count == 0) return;
                RuntimeEntryPoint.LogSource?.LogWarning("This save names items no installed mod provides, and they are left out: "
                    + Describe(held, "held") + Describe(slotted, "in quick select") + Describe(carried, "carried")
                    + "Everything else in the inventory loads. Their mod brings them back only for a save made with it.");
            }
            catch (Exception error) { Failed(error); }
        }

        private static string Describe(List<int> ids, string where)
            => ids.Count == 0 ? "" : "item " + string.Join(", ", ids) + " " + where + "; ";

        // Into the carried items, where it waits like any other: the game cannot put an item it does not know in a hand.
        private static void Carry(InventorySave save, InventorySave.EquippedItem item)
        {
            var data = save.ItemInstanceManagerData ??= new ItemsSave { Version = "0.0.0" };
            var blocks = data.ItemBlocks ??= new Il2CppSystem.Collections.Generic.List<ItemBlock>();
            var block = new ItemBlock { ItemId = item.ItemId, TotalCount = 1, UniqueItems = new Il2CppSystem.Collections.Generic.List<UniqueItem>() };
            if (item.Modules != null && item.Modules.Count > 0) block.UniqueItems.Add(new UniqueItem { Modules = item.Modules });
            blocks.Add(block);
        }

        // Every item manager is read through this call; the game then passes over the blocks it holds back here.
        private static void BeforeItemsLoad(ItemInstanceManager __instance, ItemsSave __0)
        {
            try
            {
                if (__instance == null || _reader != null && __instance.Pointer == _reader.Pointer) return;
                // A manager read again waits only for what this read names.
                Stored.Remove(__instance.Pointer);
                var blocks = __0 != null ? __0.ItemBlocks : null;
                if (blocks == null || blocks.Count == 0 || !Owned(__instance)) return;
                ItemRegistration.RepublishIntoNewDatabase();
                if (!TryKnown(out var known)) return;
                List<ItemBlock> held = null;
                for (var index = 0; index < blocks.Count; index++)
                    if (blocks[index] != null && Waits(blocks[index].ItemId, known)) (held ??= new()).Add(blocks[index]);
                if (held == null) return;
                Stored[__instance.Pointer] = (__instance, held);
                var where = IsPlayers(__instance) ? " carried" : " stored";
                foreach (var block in held) Noted.Add("item " + block.ItemId + " x" + block.TotalCount + where);
            }
            catch (Exception error) { Failed(error); }
        }

        // Only while saving: the contents are serialized at other times too, and those say what the manager holds.
        private static void AfterItemsSave(ItemInstanceManager __instance, ItemsSave __result)
        {
            if (!_saving || Stored.Count == 0 || __result == null || !Stored.TryGetValue(__instance.Pointer, out var held)) return;
            try
            {
                var blocks = __result.ItemBlocks ??= new Il2CppSystem.Collections.Generic.List<ItemBlock>();
                foreach (var block in held.Blocks) blocks.Add(block);
            }
            catch (Exception error) { Failed(error); }
        }

        private static void BeforeWorldLoad(WorldItemManager __instance, WorldSave __0)
        {
            try
            {
                Lying.Clear();
                _world = __instance;
                var states = __0 != null ? __0.WorldItemStates : null;
                if (states == null || BoltNetwork.isRunning && !BoltNetwork.isServer) return;
                ItemRegistration.RepublishIntoNewDatabase();
                if (!TryKnown(out var known)) return;
                for (var index = 0; index < states.Count; index++)
                {
                    var state = states[index];
                    // State 1 is one the game would not lay out again either.
                    if (state == null || state.State == 1 || !Waits(state.ItemId, known)) continue;
                    Lying.Add(state);
                    Noted.Add("item " + state.ItemId + " lying in the world");
                }
            }
            catch (Exception error) { Failed(error); }
        }

        // A slot still waiting for its item keeps it in the save, unless the player has filled the slot since.
        private static void AfterInventorySave(InventorySave __result)
        {
            if (!_saving || Slots.Count == 0) return;
            try
            {
                var slots = __result?.QuickSelect != null ? __result.QuickSelect.Slots : null;
                foreach (var (index, itemId, age) in Slots)
                {
                    if (slots == null || index >= slots.Count || slots[index] == null || slots[index].ItemId > 0) continue;
                    slots[index].ItemId = itemId;
                    slots[index].Age = age;
                }
            }
            catch (Exception error) { Failed(error); }
        }

        private static void OnSaveLifecycle(SaveLifecycleEvent e)
        {
            try
            {
                if (e.Operation == "Load" && e.Phase == "Before") Forget();
                else if (e.Operation == "Load" && e.Phase == "After") ClearHotkeys();
                else if (e.Operation == "Save")
                {
                    _saving = e.Phase == "Before";
                    // The world's item list and the hotkey table are written as they stand, so what waits is in them
                    // for the length of the save.
                    ShowWaiting(_saving);
                }
            }
            catch (Exception error) { Failed(error); }
        }

        // What waits belongs to the world it was read in.
        private static void Forget()
        {
            Report();
            Stored.Clear();
            Refused.Clear();
            Lying.Clear();
            Slots.Clear();
            Hotkeys.Clear();
            _world = null;
        }

        // The hotkey table is read through a function too small to hook, so it is cleaned once the load is over.
        private static void ClearHotkeys()
        {
            var table = ItemHotkeyController.HasInstance ? ItemHotkeyController._instance._hotkeySaveData : null;
            if (table == null || !TryKnown(out var known)) return;
            var cleared = Clear(table.RightHandItemIds, false, known) + Clear(table.LeftHandItemIds, true, known);
            if (cleared > 0)
                RuntimeEntryPoint.LogSource?.LogWarning(cleared + " hotkey(s) named items no installed mod provides and are free again.");
        }

        private static int Clear(Il2CppSystem.Collections.Generic.List<int> ids, bool left, KnownItems known)
        {
            var cleared = 0;
            for (var index = 0; ids != null && index < ids.Count; index++)
            {
                var id = ids[index];
                if (id <= 0 || known.ContainsKey(id)) continue;
                if (ItemIds.TryGetOwner(id, out _))
                {
                    Hotkeys.Add((left, index, id));
                    Noted.Add("item " + id + " on a hotkey");
                }
                else cleared++;
                ids[index] = -1;
            }
            return cleared;
        }

        // Once a save: Before can come again without an After between, after a save that threw.
        private static void ShowWaiting(bool show)
        {
            if (show == _shown) return;
            _shown = show;
            var states = InventoryLayout.Live(_world) && _world._saveData != null ? _world._saveData.WorldItemStates : null;
            if (states != null)
                foreach (var state in Lying)
                {
                    if (show) states.Add(state);
                    else states.Remove(state);
                }
            var table = Hotkeys.Count > 0 && ItemHotkeyController.HasInstance ? ItemHotkeyController._instance._hotkeySaveData : null;
            if (table == null) return;
            foreach (var (left, index, itemId) in Hotkeys)
            {
                var ids = left ? table.LeftHandItemIds : table.RightHandItemIds;
                if (ids == null || index >= ids.Count) continue;
                if (show && ids[index] <= 0) ids[index] = itemId;
                else if (!show && ids[index] == itemId) ids[index] = -1;
            }
        }

        private static bool Waiting => Stored.Count + Lying.Count + Slots.Count + Hotkeys.Count > 0;

        /// <summary>Whether a world item saved under this name waits for its mod.</summary>
        internal static bool IsLying(string name) => Lying.Exists(state => state.ObjectNameId == name);

        // What has registered goes back where the save had it, looked for only once an item has gone into the
        // database since the last look: one saved block a frame, then one item lying in the world a frame, as putting
        // one back takes the game a couple of milliseconds. A weapon item is given its places first, a frame at a time, or a rack
        // would not show it. Under strict inventory it waits on, since putting it back is not an authorised custody
        // change.
        private static void Tick()
        {
            try
            {
                // A save runs within one call, so one still open a frame later threw before its After.
                if (_saving)
                {
                    _saving = false;
                    ShowWaiting(false);
                }
                if (Noted.Count > 0) Report();
                if (!Waiting || _lookedAt == ItemRegistration.Publications && !_lookAgain
                    || PlayerInventoryEnforcement.StrictInventoryArmed || WeaponItems.Placing) return;
                using var timing = Timings.MeasureCapture("Sons.WaitingItems");
                if (!TryKnown(out var known)) return;
                if (_lookedAt != ItemRegistration.Publications) Refused.Clear();
                _lookedAt = ItemRegistration.Publications;
                var back = Returned;
                ItemInstanceManager ready = null;
                List<ItemBlock> registered = null;
                List<IntPtr> done = null;
                var more = false;
                foreach (var (key, (manager, blocks)) in Stored)
                {
                    // Gone with what it held, as its own items are.
                    if (!InventoryLayout.Live(manager))
                    {
                        (done ??= new()).Add(key);
                        continue;
                    }
                    for (var index = blocks.Count - 1; index >= 0; index--)
                    {
                        if (!known.ContainsKey(blocks[index].ItemId) || Refused.Contains(blocks[index])) continue;
                        if (ready != null)
                        {
                            more = true;
                            break;
                        }
                        ready = manager;
                        registered = new List<ItemBlock> { blocks[index] };
                        blocks.RemoveAt(index);
                    }
                    if (blocks.Count == 0) (done ??= new()).Add(key);
                }
                if (done != null)
                    foreach (var key in done) Stored.Remove(key);
                var busy = ready != null;
                if (busy) ReadBack(ready, registered, back);
                if (!InventoryLayout.Live(_world)) Lying.Clear();
                for (var index = Lying.Count - 1; index >= 0; index--)
                {
                    var state = Lying[index];
                    if (!known.ContainsKey(state.ItemId)) continue;
                    if (busy)
                    {
                        more = true;
                        break;
                    }
                    busy = true;
                    Lying.RemoveAt(index);
                    _world.ApplyState(state);
                    back.Add("item " + state.ItemId + " lying in the world");
                }
                var slots = PutBackSlots(known, back);
                var hotkeys = PutBackHotkeys(known, back);
                // One whose inventory or hotkey table is not up yet, and what this frame left, are looked for next frame.
                _lookAgain = more || !slots || !hotkeys;
                if (back.Count == 0) return;
                RuntimeEntryPoint.LogSource?.LogInfo("Saved items came back once their mod registered them: " + string.Join(", ", back) + ".");
                back.Clear();
            }
            catch (Exception error) { Failed(error); }
        }

        // Through the game's own read, into a manager of ours, so a unique item gets its modules as a load gives them;
        // then into the real manager with the calls that read makes, callbacks and all. What does not go back there (the
        // read makes nothing of it, or the manager refuses an item whose data is gone; the manager's adds have no room to
        // run out of) waits on with that manager for the next registration, so saves keep it.
        private static void ReadBack(ItemInstanceManager manager, List<ItemBlock> blocks, List<string> back)
        {
            var reader = Reader();
            var where = IsPlayers(manager) ? " carried" : " stored";
            List<ItemBlock> left = null;
            foreach (var block in blocks)
            {
                var data = new ItemsSave { Version = "0.0.0", ItemBlocks = new Il2CppSystem.Collections.Generic.List<ItemBlock>() };
                data.ItemBlocks.Add(block);
                reader.DeserializeItemsFromExternalData(data);
                var read = reader._itemsMap.TryGetValue(block.ItemId, out var row);
                reader._itemsMap.Clear();
                if (!read)
                {
                    (left ??= new()).Add(block);
                    continue;
                }
                var unique = row.UniqueInstances;
                var uniqueCount = unique?.Count ?? 0;
                var counted = row.Count - uniqueCount;
                var added = 0;
                List<int> missed = null;
                for (var index = 0; index < uniqueCount; index++)
                {
                    if (manager.TryAddItem(unique[index], false)) added++;
                    else (missed ??= new()).Add(index);
                }
                if (counted > 0 && manager.TryAddItems(block.ItemId, counted, false)) added += counted;
                if (added > 0) back.Add("item " + block.ItemId + " x" + added + where);
                if (added == row.Count) continue;
                // The read makes a unique item for each of the block's, in order.
                var rest = new ItemBlock
                {
                    ItemId = block.ItemId, TotalCount = row.Count - added, UniqueItems = new Il2CppSystem.Collections.Generic.List<UniqueItem>()
                };
                var saved = block.UniqueItems;
                if (missed != null && saved != null)
                    foreach (var index in missed)
                        if (index < saved.Count) rest.UniqueItems.Add(saved[index]);
                (left ??= new()).Add(rest);
                RuntimeEntryPoint.LogSource?.LogWarning(rest.TotalCount + " of item " + block.ItemId + " read from the save did not go back "
                    + "where they were. They wait there for the next registration, and saves keep them.");
            }
            manager.OnDeserializeCompleted?.Invoke();
            if (left == null) return;
            Refused.UnionWith(left);
            if (Stored.TryGetValue(manager.Pointer, out var waiting)) waiting.Blocks.AddRange(left);
            else Stored[manager.Pointer] = (manager, left);
        }

        /// <summary>A unique item with these modules, read as a load reads it; null where the game reads none.</summary>
        internal static ItemInstance ReadUnique(int itemId, Il2CppSystem.Collections.Generic.List<ItemInstanceModule.SaveData> modules)
        {
            var block = new ItemBlock { ItemId = itemId, TotalCount = 1, UniqueItems = new Il2CppSystem.Collections.Generic.List<UniqueItem>() };
            block.UniqueItems.Add(new UniqueItem { Modules = modules });
            var data = new ItemsSave { Version = "0.0.0", ItemBlocks = new Il2CppSystem.Collections.Generic.List<ItemBlock>() };
            data.ItemBlocks.Add(block);
            var reader = Reader();
            reader.DeserializeItemsFromExternalData(data);
            var item = reader._itemsMap.TryGetValue(itemId, out var row) && row.UniqueInstances?.Count > 0 ? row.UniqueInstances[0] : null;
            reader._itemsMap.Clear();
            return item;
        }

        private static ItemInstanceManager Reader()
        {
            if (InventoryLayout.Live(_reader)) return _reader;
            var holder = new GameObject("Modstoke saved item reader");
            holder.SetActive(false);
            Object.DontDestroyOnLoad(holder);
            return _reader = holder.AddComponent<ItemInstanceManager>();
        }

        // False while an item that has registered has no inventory to go back into yet.
        private static bool PutBackSlots(KnownItems known, List<string> back)
        {
            if (!Slots.Exists(slot => known.ContainsKey(slot.ItemId))) return true;
            if (!Inventory.TryGetCurrentInventory(out var inventory, out _)) return false;
            var quick = inventory._quickSlots;
            for (var index = Slots.Count - 1; index >= 0; index--)
            {
                var (slot, itemId, age) = Slots[index];
                if (!known.ContainsKey(itemId)) continue;
                Slots.RemoveAt(index);
                if (quick == null || slot >= quick.Count || quick[slot] == null || quick[slot]._itemId > 0) continue;
                quick[slot]._itemId = itemId;
                quick[slot]._age = age;
                back.Add("item " + itemId + " in quick select");
            }
            return true;
        }

        // False while an item that has registered has no hotkey table to go back into yet.
        private static bool PutBackHotkeys(KnownItems known, List<string> back)
        {
            if (!Hotkeys.Exists(hotkey => known.ContainsKey(hotkey.ItemId))) return true;
            var table = ItemHotkeyController.HasInstance ? ItemHotkeyController._instance._hotkeySaveData : null;
            if (table == null) return false;
            for (var index = Hotkeys.Count - 1; index >= 0; index--)
            {
                var (left, key, itemId) = Hotkeys[index];
                if (!known.ContainsKey(itemId)) continue;
                Hotkeys.RemoveAt(index);
                var ids = left ? table.LeftHandItemIds : table.RightHandItemIds;
                if (ids == null || key >= ids.Count || ids[key] > 0) continue;
                ids[key] = itemId;
                back.Add("item " + itemId + " on a hotkey");
            }
            return true;
        }

        private static void Report()
        {
            if (Noted.Count == 0) return;
            RuntimeEntryPoint.LogSource?.LogInfo("Items of installed mods that have not registered them yet wait where the save had them: "
                + string.Join(", ", Noted) + ". Each comes back once its mod registers it, and stays in saves until then.");
            Noted.Clear();
        }

        private static bool TryKnown(out KnownItems known)
        {
            known = ItemDatabaseManager._itemsCache;
            return known != null && known.Count >= FewestItems;
        }

        private static bool Waits(int itemId, KnownItems known)
            => itemId > 0 && !known.ContainsKey(itemId) && ItemIds.TryGetOwner(itemId, out _);

        private static bool IsPlayers(ItemInstanceManager manager)
            => Inventory.TryGetCurrentInventory(out var inventory, out _) && inventory._itemInstanceManager != null
                && inventory._itemInstanceManager.Pointer == manager.Pointer;

        // A client's own save holds what its player carries and the bag it left where it died; everything else reaches
        // it from the host.
        private static bool Owned(ItemInstanceManager manager)
            => !BoltNetwork.isRunning || BoltNetwork.isServer || IsPlayers(manager) || IsPlayersBag(manager);

        private static bool IsPlayersBag(ItemInstanceManager manager)
        {
            var player = LocalPlayer.GameObject;
            var bag = InventoryLayout.Live(player) ? player.GetComponentInChildren<PlayerRetrieveDroppedInventoryAction>(true) : null;
            return InventoryLayout.Live(bag) && bag._itemInstanceManager != null && bag._itemInstanceManager.Pointer == manager.Pointer;
        }

        private static void Failed(Exception error)
        {
            if (_loggedFailure) return;
            _loggedFailure = true;
            RuntimeEntryPoint.LogSource?.LogWarning("A save's items could not be checked against the installed mods: " + error.Message);
        }
    }
}
