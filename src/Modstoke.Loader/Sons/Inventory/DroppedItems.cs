// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using HarmonyLib;
using Modstoke.Loader;
using Modstoke.Sons.Gameplay;
using global::Sons.Gameplay;
using global::Sons.Inventory;
using TheForest.Items.Inventory;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Modstoke.Sons
{
    // The game keeps no loose pickup in a save: only one carrying a WorldItemSaver (the radio, the glider) goes into
    // WorldItemManager's part of it, and on load the game lays that item's pickup where it lay until somebody takes
    // it. A mod's item that comes to lie in the world gets one from the world's authority, so it lasts as long as
    // the world does: in single player and on a host as the drop spawns its pickup (from the inventory, the hands,
    // a full pack), on a server as it spawns the pickup a client's drop asked for, and where a thrown weapon lands
    // (WeaponItems.Landings). The pickup's item instance (ammunition, attachments) and a bundle's count go into a
    // world record under the saver's name as the world saves (reading them costs several milliseconds the first
    // time, which a save frame hides), and back onto the pickup the load lays. A weapon that replaces its donor
    // is saved as the donor, as everywhere else, so the save opens without its mod. Where not every player has the
    // content nothing new is kept, and a saved one stays in the save without being laid, as placements do. A client's
    // drop that a duplicate matters for waits for that client's own save first (DroppedItems.Clients).
    internal static partial class DroppedItems
    {
        private const string StoreOwner = "modstoke", StoreName = "dropped-items";
        private static IWorldState<Record> _store;
        // The pickups kept or laid in this world, and those the load laid before the world's records were read.
        private static readonly List<(string Name, PickUp Pickup)> Kept = new(), Laid = new();
        private static bool _warmed, _loggedFailure;

        public sealed class Record
        {
            public Dictionary<string, Lying> Items = new();
        }

        public sealed class Lying
        {
            // The instance's modules as the game saves them, or null; a bundle's count, or 0 for one.
            public string Modules;
            public int Count;
        }

        private static bool Shared => !BoltNetwork.isRunning || ContentAgreement.CanUseNetworkedContent;

        private static bool Authority => !BoltNetwork.isRunning || BoltNetwork.isServer;

        internal static void InstallHarmonyPatches(HarmonySupportSnapshot support, Action<string> addStartupWarning)
        {
            if (support == null || !support.SafeForHarmonyPatches) return;
            try
            {
                var harmony = new HarmonyLib.Harmony(RuntimeEntryPoint.PluginGuid + ".sons-dropped-items");
                // Every drop from a player's inventory or hands ends here, the SDK's own included.
                harmony.Patch(AccessTools.Method(typeof(PlayerInventory), nameof(PlayerInventory.DropItemInternal), new[]
                        { typeof(int), typeof(ItemInstance), typeof(bool), typeof(GameObject).MakeByRefType(), typeof(int) }),
                    postfix: new HarmonyMethod(typeof(DroppedItems), nameof(AfterDrop)));
                harmony.Patch(AccessTools.Method(typeof(WorldItemManager), nameof(WorldItemManager.ApplyState), new[] { typeof(WorldItemState) }),
                    prefix: new HarmonyMethod(typeof(DroppedItems), nameof(BeforeWorldItemLaid)),
                    postfix: new HarmonyMethod(typeof(DroppedItems), nameof(AfterWorldItemLaid)));
                ServerItemDrops.Handled += OnServerDrop;
                SaveLifecycle.Lifecycle += OnSaveLifecycle;
                _store = GameplayStore.RegisterWorld<Record>(StoreOwner, StoreName, 1, null, () => new Record());
                _store.Loaded += OnRecordLoaded;
                StartClientSaves();
                if (!GameBuild.IsDedicatedServer) WorldReveal.HoldUntil("Dropped items", Warm);
            }
            catch (Exception error)
            {
                addStartupWarning?.Invoke("Mod items dropped in the world are not kept in saves: " + error.Message);
            }
        }

        private static void AfterDrop(int __0, GameObject __3, bool __runOriginal)
        {
            // A client's drop spawns nothing here; the server spawns it.
            if (__runOriginal && Authority && ItemIds.TryGetOwner(__0, out _) && Live(__3)) Keep(__3.GetComponent<PickUp>());
        }

        private static void OnServerDrop(ItemDropObservation drop)
        {
            try
            {
                if (drop.Outcome != ItemDropCallOutcome.Returned || !drop.PolicyAllowed) return;
                var owner = new PlayerKey(drop.Source?.RegisteredSteamId ?? 0);
                foreach (var result in drop.FactoryResults)
                    if (result.Status == ItemDropResultReadStatus.Available && result.NetworkId is { } id && id != 0)
                    {
                        var entity = BoltNetwork.FindEntity(new Bolt.NetworkId(id));
                        if (Live(entity)) Keep(entity.GetComponent<PickUp>(), owner);
                    }
            }
            catch (Exception error) { Failed(error); }
        }

        /// <summary>Gives a pickup of a mod's item lying in the world a place in the world save, from its authority.</summary>
        /// <remarks>
        /// Owner is the client whose drop or throw it was, if any: what it puts down waits for its own save, a game item
        /// whose pickup comes with a saver of its own too.
        /// </remarks>
        internal static void Keep(PickUp pickup, PlayerKey owner = default)
        {
            try
            {
                if (!Live(pickup) || Holds(pickup) || Kept.Exists(k => k.Pickup.Pointer == pickup.Pointer)) return;
                using var timing = Timings.MeasureCapture("Sons.DroppedItems");
                var saver = pickup.GetComponent<WorldItemSaver>();
                var kept = saver == null && Shared && ItemIds.TryGetOwner(pickup._itemId, out _);
                if (SavesFirst(owner) && Matters(pickup, saver)) Hold(pickup, owner, saver ?? (kept ? AddSaver(pickup) : null), saver == null);
                else if (kept) Register(AddSaver(pickup));
            }
            catch (Exception error) { Failed(error); }
        }

        // Its Awake put it in the save as item 0; it goes back in as this item, from where it lies, on Register.
        private static WorldItemSaver AddSaver(PickUp pickup)
        {
            var saver = pickup.gameObject.AddComponent<WorldItemSaver>();
            WorldItemManager.UnregisterItem(saver, true);
            saver._pickUpComponent = pickup;
            saver._itemState.ItemId = WeaponItems.Saved(pickup._itemId, true);
            StayPut(pickup);
            return saver;
        }

        private static void Register(WorldItemSaver saver)
        {
            var pickup = saver._pickUpComponent;
            WorldItemManager.RegisterItem(saver);
            Kept.Add((saver._itemState.ObjectNameId, pickup));
            RuntimeEntryPoint.LogSource?.LogInfo("Item " + pickup._itemId + " lies at " + pickup.transform.position.ToString("F1")
                + " and is kept in the world save.");
        }

        // A dropped pickup on a server goes after a while; one the save keeps would be lost with it.
        private static void StayPut(PickUp pickup)
        {
            var dynamic = pickup.GetComponent<CoopDynamicPickUp>();
            if (Live(dynamic) && dynamic._hasLifeTime) dynamic.CancelDespawn();
        }

        // Null when a fresh pickup of the item is the same thing.
        private static Lying Describe(PickUp pickup)
        {
            var item = pickup._ItemInstance_k__BackingField;
            string modules = null;
            try
            {
                if (item != null && !item.WasCollected && item._data != null && item._data._eachInstanceIsUnique
                    && item._modules != null && item._modules.Count > 0)
                    modules = PlayerInventoryBaseline.CaptureModules(item);
            }
            catch (Exception error)
            {
                Failed("Item " + pickup._itemId + " is kept in the world save without its ammunition and attachments", error);
            }
            var amount = pickup._amount;
            var count = amount != null && amount._min == amount._max && amount._min > 1 ? amount._min : 0;
            return modules == null && count == 0 ? null : new Lying { Modules = modules, Count = count };
        }

        private static bool BeforeWorldItemLaid(WorldItemManager __instance, WorldItemState __0, out int __state)
        {
            __state = 0;
            if (__0 == null || __0.State == 1) return true;
            var saved = __0.ItemId;
            var itemId = WeaponItems.Saved(saved, !WeaponItems.InForce);
            if (!ItemIds.TryGetOwner(itemId, out _)) return true;
            if (!Shared)
            {
                __instance._saveData?.WorldItemStates?.Add(__0);
                RuntimeEntryPoint.LogSource?.LogInfo("Item " + itemId + " lying in the save stays there unlaid: not every "
                    + "player in this session has its mod (" + ContentAgreement.Sharing + ").");
                return false;
            }
            __0.ItemId = itemId;
            __state = saved;
            return true;
        }

        // The saver the game gave the laid pickup keeps this state, and registering it put a copy in the save's list,
        // made while the state named the item laid; both go back to the id it is saved as. The game sets no pickup on
        // that saver. The pickup lies still where it lay, as placements do: one laid in the air fell, and a small one
        // could fall through the ground and be gone.
        private static void AfterWorldItemLaid(WorldItemManager __instance, WorldItemState __0, int __state)
        {
            if (__state == 0) return;
            var laidAs = __0.ItemId;
            __0.ItemId = __state;
            try
            {
                var name = __0.ObjectNameId;
                var states = __instance._saveData?.WorldItemStates;
                for (var index = (states?.Count ?? 0) - 1; laidAs != __state && index >= 0; index--)
                    if (states[index] != null && states[index].ObjectNameId == name)
                    {
                        states[index].ItemId = __state;
                        break;
                    }
                var savers = __instance._worldItems;
                for (var index = (savers?.Count ?? 0) - 1; index >= 0; index--)
                {
                    var saver = savers[index];
                    if (saver == null || saver._itemState == null || saver._itemState.Pointer != __0.Pointer) continue;
                    var pickup = saver.GetComponent<PickUp>();
                    if (!Live(pickup)) return;
                    pickup.SetDynamic(false);
                    StayPut(pickup);
                    Kept.Add((name, pickup));
                    if (_store is { IsReady: true }) Restore(name, pickup);
                    else Laid.Add((name, pickup));
                    return;
                }
            }
            catch (Exception error) { Failed(error); }
        }

        private static void OnRecordLoaded()
        {
            foreach (var (name, pickup) in Laid)
                if (Live(pickup)) Restore(name, pickup);
            Laid.Clear();
        }

        private static void Restore(string name, PickUp pickup)
        {
            if (name == null || !_store.TryRead(out var record) || record?.Items == null || !record.Items.TryGetValue(name, out var lying)) return;
            try
            {
                if (lying.Modules != null)
                {
                    var item = MissingSavedItems.ReadUnique(pickup._itemId, PlayerInventoryBaseline.ReadModules(lying.Modules))
                        ?? throw new InvalidOperationException("the game read no item from its record");
                    pickup.SetItemInstance(item, true);
                    item.SetItemObject(pickup.gameObject, true);
                }
                if (lying.Count > 1 && pickup._amount != null)
                {
                    pickup._amount._min = pickup._amount._max = lying.Count;
                    var dynamic = pickup.GetComponent<CoopDynamicPickUp>();
                    if (Live(dynamic)) dynamic.SetBundleCount(lying.Count);
                }
            }
            catch (Exception error)
            {
                Failed("Item " + pickup._itemId + " lies where it was saved without its ammunition and attachments", error);
            }
        }

        // Each kept pickup still lying is read into the record, and what was taken since goes from it, before the
        // gameplay records are captured for the same save (GameplayRuntime subscribes after this). The world's states
        // are all there, and those waiting for their mod are kept by MissingSavedItems.
        private static void OnSaveLifecycle(SaveLifecycleEvent e)
        {
            if (e.Operation == "Load" && e.Phase == "Before")
            {
                Kept.Clear();
                Laid.Clear();
                ForgetSaveAsks();
                return;
            }
            if (e.Operation != "Save" || e.Phase != "Before" || _store is not { IsReady: true, IsReadOnly: false }
                || !_store.TryRead(out var record) || record == null) return;
            try
            {
                using var timing = Timings.MeasureCapture("Sons.DroppedItems");
                var items = record.Items ??= new();
                var changed = false;
                for (var index = Kept.Count - 1; index >= 0; index--)
                {
                    var (name, pickup) = Kept[index];
                    if (!Live(pickup) || pickup._isCollected)
                    {
                        Kept.RemoveAt(index);
                        continue;
                    }
                    var lying = Describe(pickup);
                    if (lying != null) items[name] = lying;
                    changed |= lying != null || items.Remove(name);
                }
                var states = WorldItemManager.HasInstance ? WorldItemManager._instance._saveData?.WorldItemStates : null;
                if (states != null && items.Count > 0)
                {
                    var standing = new HashSet<string>();
                    foreach (var state in states)
                        if (state != null && state.State != 1 && state.ObjectNameId != null) standing.Add(state.ObjectNameId);
                    var gone = new List<string>();
                    foreach (var name in items.Keys)
                        if (!standing.Contains(name) && !MissingSavedItems.IsLying(name)) gone.Add(name);
                    foreach (var name in gone) items.Remove(name);
                    changed |= gone.Count > 0;
                }
                if (changed) _store.Write(record);
            }
            catch (Exception error) { Failed(error); }
        }

        // Under the first world's loading screen: the first drop of a run compiled this and bound the game's saver and
        // pickup types, about 2 ms of that frame.
        private static bool Warm()
        {
            if (_warmed) return true;
            _warmed = true;
            Warmup.Prepare(typeof(DroppedItems));
            return true;
        }

        private static bool Live(Object value) => value is not null && !value.WasCollected && value;

        private static void Failed(Exception error) => Failed("A mod item lying in the world may not be kept in saves", error);

        private static void Failed(string what, Exception error)
        {
            if (_loggedFailure) return;
            _loggedFailure = true;
            RuntimeEntryPoint.LogSource?.LogWarning(what + ": " + error.Message);
        }
    }
}
