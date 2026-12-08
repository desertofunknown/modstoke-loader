// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using HarmonyLib;
using Modstoke.Loader;
using global::Sons.Gameplay;
using global::Sons.Inventory;
using UnityEngine;
using AnchorOffset = global::Sons.Gameplay.ItemAnchorLocalOffsetData.ItemAnchorLocalOffsetDataElement;
using ItemsSave = global::Sons.Inventory.ItemInstanceManager.ItemInstanceManagerSaveData;
using Object = UnityEngine.Object;
using OffsetList = Il2CppSystem.Collections.Generic.List<global::Sons.Gameplay.ItemAnchorLocalOffsetData.ItemAnchorLocalOffsetDataElement>;

namespace Modstoke.Sons
{
    // A weapon rack or the plating station takes a held item only if one of its hook's place templates names the
    // item, shows it through a copy of that template at the offset the hook lists for the item, and the station
    // also asks its own list of what it plates. A weapon that replaces nothing gets, on every hook that takes its
    // donor, a template copied from the donor's with its own id, the donor's offset, and a line in the station's
    // list. The hooks are found among everything loaded: the prefabs structures are built from, so what is built or
    // read from a save later has them, and whatever already stands. That search took about 100 ms of a frame, so a
    // weapon registered later for the same player is placed on what it found and on the hooks and stations woken
    // since, a hook a frame unless storage is being read.
    internal static partial class WeaponItems
    {
        private static readonly Dictionary<(IntPtr Template, int ItemId), InWorldLayoutItemGroup> StorageTemplates = new();
        private static readonly List<ItemStorageHookPoint> Hooks = new();
        private static readonly List<ItemPlatingStructure> Stations = new();
        private static readonly List<Entry> Storing = new();
        // The weapons whose pass has ended on this player object, and those the pass under way is for.
        private static Dictionary<int, Entry> _storedFor, _storingFor;
        private static Transform _templateHolder;
        private static int _storedInventory, _nextHook, _hooksTaken;
        private static bool _searched;

        private static void PatchStorage()
        {
            try
            {
                var harmony = new HarmonyLib.Harmony(RuntimeEntryPoint.PluginGuid + ".sons-weapon-storage");
                // The structures a save names are filled in the pass that reads the player, before the first tick.
                harmony.Patch(AccessTools.Method(typeof(ItemInstanceManager), nameof(ItemInstanceManager.DeserializeItemsFromExternalData),
                        new[] { typeof(ItemsSave) }),
                    prefix: new HarmonyMethod(typeof(WeaponItems), nameof(BeforeStoredItemsLoad)));
                harmony.Patch(AccessTools.Method(typeof(ItemStorageHookPoint), "Awake", Type.EmptyTypes),
                    postfix: new HarmonyMethod(typeof(WeaponItems), nameof(AfterHookAwake)));
                harmony.Patch(AccessTools.Method(typeof(ItemPlatingStructure), "Awake", Type.EmptyTypes),
                    postfix: new HarmonyMethod(typeof(WeaponItems), nameof(AfterStationAwake)));
            }
            catch (Exception error)
            {
                ReportOnce("storage hook", "A weapon item stored on a rack may not show after a load: " + error.Message);
            }
        }

        private static void BeforeStoredItemsLoad() => PlaceInStorage(true);

        private static void AfterHookAwake(ItemStorageHookPoint __instance)
        {
            if (_searched) Hooks.Add(__instance);
        }

        private static void AfterStationAwake(ItemPlatingStructure __instance)
        {
            if (_searched) Stations.Add(__instance);
        }

        // With no player there is no world to keep them for; the next one searches again.
        private static void ForgetStorageSearch()
        {
            if (!_searched) return;
            _searched = false;
            Hooks.Clear();
            Stations.Clear();
        }

        // Once per player object and set of weapons; the prefabs of one world may not be the next one's. True once done.
        private static bool PlaceInStorage(bool all)
        {
            var known = _byId;
            var world = Inventory.TryGetCurrentInventory(out var inventory, out _) ? inventory.GetInstanceID() : 0;
            try
            {
                if (!ReferenceEquals(known, _storingFor) || world != _storedInventory)
                {
                    // Only a pass that ended on this player object counts: the weapons of one a later registration cut
                    // short go round again with it, and a hook or station that has a weapon's place already is passed
                    // over for that weapon.
                    if (!_searched || world != _storedInventory) _storedFor = null;
                    var placed = _storedFor;
                    _storingFor = known;
                    _storedInventory = world;
                    Storing.Clear();
                    foreach (var entry in known.Values)
                        if (!entry.Weapon.ReplacesDonor && !entry.Weapon.Ammunition && placed?.ContainsKey(entry.ItemId) != true) Storing.Add(entry);
                    if (Storing.Count == 0)
                    {
                        _storedFor = known;
                        return true;
                    }
                    if (placed == null)
                    {
                        Hooks.Clear();
                        Stations.Clear();
                        Hooks.AddRange(Resources.FindObjectsOfTypeAll<ItemStorageHookPoint>());
                        Stations.AddRange(Resources.FindObjectsOfTypeAll<ItemPlatingStructure>());
                        _searched = true;
                    }
                    else
                    {
                        Hooks.RemoveAll(hook => !Live(hook));
                        Stations.RemoveAll(station => !Live(station));
                    }
                    _nextHook = 0;
                    _hooksTaken = 0;
                }
                if (Storing.Count == 0) return true;
                using var timing = Timings.MeasureCapture("Sons.WeaponItems.Storage");
                while (_nextHook < Hooks.Count)
                {
                    var hook = Hooks[_nextHook++];
                    if (hook == null || !TakeIn(hook, Storing)) continue;
                    _hooksTaken++;
                    if (!all) return false;
                }
                var stations = 0;
                foreach (var station in Stations)
                {
                    var plated = station != null ? station._validUpgradeableItems : null;
                    if (plated == null) continue;
                    var added = false;
                    foreach (var entry in Storing)
                    {
                        if (plated.Contains(entry.ItemId) || !Names(plated, entry)) continue;
                        plated.Add(entry.ItemId);
                        added = true;
                    }
                    if (added) stations++;
                }
                if (_hooksTaken + stations > 0)
                    RuntimeEntryPoint.LogSource?.LogInfo("Weapon items were given their donors' places in storage: " + _hooksTaken
                        + " rack and station hook(s), " + stations + " plating list(s).");
            }
            catch (Exception error)
            {
                ReportOnce("storage", "Weapon items could not be given places on racks and the plating station: " + error.Message);
            }
            Storing.Clear();
            _storedFor = _storingFor;
            return true;
        }

        private static bool Names(Il2CppSystem.Collections.Generic.List<int> ids, Entry entry)
        {
            foreach (var id in ids)
                if (IsDonors(id, entry)) return true;
            return false;
        }

        private static bool TakeIn(ItemStorageHookPoint hook, List<Entry> own)
        {
            var templates = hook._itemLayoutGroups;
            if (templates == null) return false;
            var added = false;
            var count = templates.Count;
            foreach (var entry in own)
            {
                InWorldLayoutItemGroup donor = null;
                var has = false;
                for (var index = 0; index < count; index++)
                {
                    var template = templates[index];
                    if (template == null) continue;
                    has |= template._itemId == entry.ItemId;
                    if (donor == null && IsDonors(template._itemId, entry)) donor = template;
                }
                if (has || donor == null) continue;
                templates.Add(Template(donor, entry));
                added = true;
            }
            var data = hook._itemAnchorLocalOffsetData;
            if (added && data != null) GiveDonorOffsets(data._anchorOffsets, own);
            return added;
        }

        // A template is only ever copied by its hook, so one of a prefab's is kept once, switched off, for every
        // structure built from that prefab. A standing structure's template is its own child and gets a sibling,
        // which goes when the structure does.
        private static InWorldLayoutItemGroup Template(InWorldLayoutItemGroup donor, Entry entry)
        {
            var standing = donor.gameObject.scene.IsValid();
            var key = (donor.Pointer, entry.ItemId);
            if (!standing && StorageTemplates.TryGetValue(key, out var kept) && Live(kept)) return kept;
            if (!standing && !Live(_templateHolder))
            {
                var holder = new GameObject("Modstoke weapon storage places");
                holder.SetActive(false);
                holder.hideFlags = HideFlags.HideAndDontSave;
                Object.DontDestroyOnLoad(holder);
                _templateHolder = holder.transform;
            }
            var made = Copy(donor.gameObject, standing ? donor.transform.parent : _templateHolder, donor._itemId, entry,
                copy => copy.GetComponent<InWorldLayoutItemGroup>()._itemData = entry.Item)
                .GetComponent<InWorldLayoutItemGroup>();
            if (!standing) StorageTemplates[key] = made;
            return made;
        }

        // The offsets are assets the hooks share, so an item is added to a list once.
        private static void GiveDonorOffsets(OffsetList offsets, IEnumerable<Entry> own)
        {
            if (offsets == null) return;
            foreach (var entry in own)
            {
                AnchorOffset donor = null;
                var has = false;
                for (var at = 0; at < offsets.Count; at++)
                {
                    if (offsets[at] == null) continue;
                    has |= offsets[at]._itemId == entry.ItemId;
                    if (donor == null && IsDonors(offsets[at]._itemId, entry)) donor = offsets[at];
                }
                if (has || donor == null) continue;
                var added = new AnchorOffset();
                added.Set(entry.ItemId, donor._position, donor._rotation, donor._scale);
                offsets.Add(added);
            }
        }
    }
}
