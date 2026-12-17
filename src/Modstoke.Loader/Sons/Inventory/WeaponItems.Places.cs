// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using HarmonyLib;
using Modstoke.Loader;
using global::Sons.Crafting;
using global::Sons.Cutscenes;
using global::Sons.Gameplay;
using global::Sons.Inventory;
using global::Sons.Items.Core;
using TheForest.Items.Inventory;
using UnityEngine;
using UnityEngine.Animations;
using AnchorOffset = global::Sons.Gameplay.ItemAnchorLocalOffsetData.ItemAnchorLocalOffsetDataElement;
using Object = UnityEngine.Object;
using Types = global::Sons.Items.Core.Types;
using ResultList = Il2CppSystem.Collections.Generic.List<global::Sons.Crafting.CraftingRecipe.ResultingItem>;

namespace Modstoke.Sons
{
    // A weapon item that replaces nothing, and ammunition of its own, has no donor's place to take: the game keeps
    // one mat group, one crafting mat place of each kind and one backpack row per item id. Each gets a copy of its
    // donor's, with its own id in it, so the game lays it out, loads its model, equips it on a click and combines
    // it as it does the donor. The inventory mat copy lies on a weapons page of the mod's side of the mat, or
    // beside the donor's place when the mod chose an offset.
    internal static partial class WeaponItems
    {
        private const string PlayerPrefabName = "PlayerBase";
        // Clear of the bag's fabric, which the game's own flat items rest a few millimetres above.
        private const float GearLift = 0.004f;
        // How often a shown weapons page looks again at how large its weapons lie, and the least change it acts on.
        private const float ReseatSeconds = 0.5f, ReseatSlack = 0.002f;
        private sealed class MatPlace
        {
            internal GameObject Group;
            // The weapons page's holder, and below it what stands in for the case the donor lies in; none for a
            // place beside the donor's.
            internal Transform Holder, Seat;
            // The model the row showed first, and the seat's scale before any shrink to fit a lane.
            internal GameObject Model;
            internal Vector3 SeatScale;
            internal Vector2 Footprint;
            internal float Height;
            internal bool Seated;
        }

        private static readonly Dictionary<int, MatPlace> MatPlaces = new();
        // The places each weapon has been given on this player: the mat's, then the crafting mat's two.
        private static readonly Dictionary<int, int> PlacesGiven = new();
        private static Dictionary<int, Entry> _placedFor;
        private static Transform _playerPrefab, _searchedPrefab;
        // Each made once: a search of the whole player costs more than the copy it finds the source for.
        private static InventoryLayoutItemGroup[] _liveGroups, _prefabGroups;
        private static CraftingSystem _craftingSystem;
        private static IngredientLayoutItemGroup[] _prefabIngredients;
        private static CraftingResultLayoutItemGroup[] _prefabResults;
        private static string _matReport;
        private static int _placedInventory, _craftingPlaces;
        private static bool _placeHooksAttempted;

        /// <summary>The copy of its donor's mat group a weapon item has on the current inventory.</summary>
        internal static bool TryGetMatGroup(int itemId, out InventoryLayoutItemGroup group)
        {
            group = MatPlaces.TryGetValue(itemId, out var place) && Live(place.Group)
                ? place.Group.GetComponent<InventoryLayoutItemGroup>() : null;
            return group != null;
        }

        /// <summary>Whether the item is a weapon item, or ammunition, with places of its own rather than a donor's.</summary>
        internal static bool HasOwnPlaces(int itemId) => _byId.TryGetValue(itemId, out var entry) && !entry.Weapon.ReplacesDonor;

        private static void EnsurePlaceHooks()
        {
            if (_placeHooksAttempted) return;
            _placeHooksAttempted = true;
            if (GameBuild.IsDedicatedServer) return;
            WorldReveal.HoldUntil("Weapon item places", () => !Placing);
            try
            {
                // The backpack is made anew from its prefab on every use and lists its rows before it shows them.
                new HarmonyLib.Harmony(RuntimeEntryPoint.PluginGuid + ".sons-weapon-places").Patch(
                    AccessTools.Method(typeof(InventoryBagController), nameof(InventoryBagController.RefreshQuickSelectItems), Type.EmptyTypes),
                    prefix: new HarmonyMethod(typeof(WeaponItems), nameof(BeforeQuickSelectRefresh)));
            }
            catch (Exception error)
            {
                ReportOnce("backpack hook", "Weapon items have no backpack rows: " + error.Message);
            }
            PatchStorage();
        }

        /// <summary>Whether the player's weapon items still have places to be given; they come one a frame.</summary>
        internal static bool Placing => _byId.Count != 0 && !ReferenceEquals(_byId, _placedFor) && Inventory.TryGetCurrentInventory(out _, out _);

        // Once per player object, and again when a weapon registers later, then their storage places: all at once while
        // the loading screen covers the world, one place a frame once it shows.
        private static void Place(PlayerInventory inventory)
        {
            var instance = inventory.GetInstanceID();
            var known = _byId;
            if (instance == _placedInventory && ReferenceEquals(known, _placedFor)) return;
            if (instance != _placedInventory)
            {
                MatPlaces.Clear();
                PlacesGiven.Clear();
                _liveGroups = null;
                _craftingSystem = null;
            }
            _placedInventory = instance;
            try
            {
                var covered = WorldReveal.Covered;
                foreach (var entry in known.Values)
                    while (!entry.Weapon.ReplacesDonor && entry.Weapon.Box == null && GiveNextPlace(inventory, entry))
                        if (!covered) return;
                if (!PlaceInStorage(covered)) return;
            }
            catch (Exception error)
            {
                ReportOnce("own places", "Weapon items could not be given their places on the mat: " + error);
            }
            _placedFor = known;
        }

        // False once the weapon has all three.
        private static bool GiveNextPlace(PlayerInventory inventory, Entry entry)
        {
            PlacesGiven.TryGetValue(entry.ItemId, out var given);
            if (given >= 3) return false;
            PlacesGiven[entry.ItemId] = given + 1;
            var prefab = PlayerPrefab();
            if (!ReferenceEquals(prefab, _searchedPrefab))
            {
                _searchedPrefab = prefab;
                _prefabGroups = null;
                _prefabIngredients = null;
                _prefabResults = null;
            }
            if (given == 0)
            {
                using var mat = Timings.MeasureCapture("Sons.WeaponItems.Mat");
                _liveGroups ??= inventory.GetComponentsInChildren<InventoryLayoutItemGroup>(true);
                if (prefab != null) _prefabGroups ??= prefab.GetComponentsInChildren<InventoryLayoutItemGroup>(true);
                _matReport = PlaceOnMat(inventory, entry, _liveGroups, _prefabGroups);
                _craftingPlaces = 0;
                return true;
            }
            using var timing = Timings.MeasureCapture("Sons.WeaponItems.Crafting");
            if (!Live(_craftingSystem)) _craftingSystem = inventory.GetComponentInChildren<CraftingSystem>(true);
            var system = _craftingSystem;
            if (system != null && given == 1)
            {
                if (prefab != null) _prefabIngredients ??= prefab.GetComponentsInChildren<IngredientLayoutItemGroup>(true);
                if (PlaceOnCraftingMat<IngredientLayoutItemGroup, IngredientLayoutItem>(entry, _prefabIngredients,
                        system._ingredientLayoutGroups, system._ingredientLayoutItemGroups, system._isInitialized, false)) _craftingPlaces++;
            }
            else if (system != null)
            {
                if (prefab != null) _prefabResults ??= prefab.GetComponentsInChildren<CraftingResultLayoutItemGroup>(true);
                if (PlaceOnCraftingMat<CraftingResultLayoutItemGroup, CraftingResultLayoutItem>(entry, _prefabResults,
                        system._craftingResultLayoutGroups, system._craftingResultLayoutItemGroups, system._isInitialized, true)) _craftingPlaces++;
            }
            if (given == 2)
                RuntimeEntryPoint.LogSource?.LogInfo("Item " + entry.ItemId + " (from item " + entry.DonorId + ") lies " + _matReport
                    + " and has " + _craftingPlaces + " crafting mat place(s) from its donor.");
            return true;
        }

        // The loaded player prefab: its groups have never run, so they hold no model and no row state.
        private static Transform PlayerPrefab()
        {
            if (Live(_playerPrefab)) return _playerPrefab;
            foreach (var group in Resources.FindObjectsOfTypeAll<InventoryLayoutItemGroup>())
            {
                if (group == null || group.gameObject.scene.IsValid()) continue;
                var root = group.transform.root;
                if (root.name == PlayerPrefabName) return _playerPrefab = root;
            }
            return null;
        }

        // The donor's id, or its replacement's where one has taken the donor's places on the live player.
        private static bool IsDonors(int itemId, Entry entry)
            => itemId == entry.DonorId || _byDonor.TryGetValue(entry.DonorId, out var replaced) && itemId == replaced.ItemId;

        private static string PlaceOnMat(PlayerInventory inventory, Entry entry, InventoryLayoutItemGroup[] live, InventoryLayoutItemGroup[] prefab)
        {
            InventoryLayoutItemGroup donor = null;
            foreach (var group in live)
                if (group != null && IsDonors(group._itemId, entry))
                {
                    donor = group;
                    break;
                }
            if (donor == null) return "nowhere on the inventory mat (item " + entry.DonorId + " has no place there)";
            var source = donor;
            foreach (var group in prefab ?? Array.Empty<InventoryLayoutItemGroup>())
                if (group != null && group._itemId == entry.DonorId)
                {
                    source = group;
                    break;
                }

            // The groups below the mat's own root, down to the donor's: a weapon case and what lies in it.
            Transform container = null;
            var levels = 0;
            for (var at = donor.transform; at != null && at.parent != null; at = at.parent)
            {
                var cutscene = at.parent.GetComponent<InventoryCutscene>();
                if (cutscene != null && Same(cutscene._inventoryLayoutItemGroupsRoot, at))
                {
                    container = at;
                    break;
                }
                levels++;
            }

            var place = new MatPlace();
            string where;
            Transform parent;
            string problem = null;
            if (entry.Weapon.MatOffset == null && container != null
                && Inventory.TryAddGearGuest(inventory, container, entry.ItemId, entry.Item._name, ShelfOf(entry),
                    owner => Carried(owner, entry), out place.Holder, out problem))
            {
                // The copy lies in the seat as the donor lies in what holds it, a weapon case for one: turned and
                // scaled alike. The page puts the holder where it belongs, and the first model moves the seat so
                // that the weapon is centred on the holder.
                var seat = new GameObject("Seat");
                seat.layer = place.Holder.gameObject.layer;
                place.Seat = seat.transform;
                place.Seat.SetParent(place.Holder, false);
                PoseBelow(source.transform.parent, levels - 1, out var rotation, out var scale);
                place.Seat.localRotation = rotation;
                place.Seat.localScale = scale;
                parent = place.Seat;
                where = "on a weapons page";
            }
            else
            {
                parent = donor.transform.parent;
                where = "beside item " + entry.DonorId + "'s place in " + parent.name
                    + (entry.Weapon.MatOffset == null ? " (the weapons pages were not available: " + (problem ?? "the mat's root was not found") + ")" : "");
            }

            var onGear = place.Holder != null;
            place.Group = Copy(source.gameObject, parent, source._itemId, entry, copy =>
            {
                var group = copy.GetComponent<InventoryLayoutItemGroup>();
                group._itemData = entry.Item;
                group._inventory = inventory;
                // A group with this set switches itself off as it wakes, and the game switches its own back on by
                // reference; nothing would do that for a copy.
                group._startDisabled = false;
                if (onGear)
                {
                    // The game ties its bolts and arrows to their case with a constraint, which would hold the copy
                    // where the game's own lies whatever the seat under it does.
                    foreach (var constraint in copy.GetComponents<ParentConstraint>())
                        if (constraint != null) constraint.enabled = false;
                    return;
                }
                var pose = copy.transform;
                var beside = donor.transform;
                pose.localPosition = beside.localPosition + beside.localRotation * (entry.Weapon.MatOffset ?? Vector3.zero);
                pose.localRotation = beside.localRotation;
                pose.localScale = beside.localScale;
            });
            MatPlaces[entry.ItemId] = place;
            return where;
        }

        private static void PoseBelow(Transform group, int levels, out Quaternion rotation, out Vector3 scale)
        {
            rotation = Quaternion.identity;
            scale = Vector3.one;
            var at = group;
            for (var level = 0; level < levels && at != null; level++, at = at.parent)
            {
                rotation = at.localRotation * rotation;
                scale = Vector3.Scale(at.localScale, scale);
            }
        }

        // Ranged weapons first, as the game keeps its own to one side of the mat, then what is swung, then the rest.
        private static WeaponShelf ShelfOf(Entry entry)
        {
            if (entry.Weapon.Ammunition) return WeaponShelf.Ammunition;
            var type = entry.Donor._type;
            return (type & Types.RangedWeapon) != 0 ? WeaponShelf.Ranged
                : (type & (Types.Weapon | Types.Axe)) != 0 ? WeaponShelf.Melee : WeaponShelf.Thrown;
        }

        private static bool Carried(PlayerInventory inventory, Entry entry)
            => inventory._itemInstanceManager.GetItemCount(entry.ItemId) > 0
               || !entry.Weapon.Ammunition && inventory.HasInSlotOrNextSlot(entry.Slot, entry.ItemId);

        // Made below an inactive nursery, so the copy first wakes with its own id and data in it.
        private static GameObject Copy(GameObject source, Transform parent, int from, Entry entry, Action<GameObject> prepare)
        {
            var nursery = new GameObject("weapon item place");
            nursery.SetActive(false);
            nursery.transform.SetParent(parent, false);
            try
            {
                var copy = Object.Instantiate(source, nursery.transform, false);
                copy.name = source.name;
                // A live source may hold the model its row has loaded; the copy loads its own.
                foreach (var tag in copy.GetComponentsInChildren<ItemRenderableTag>(true))
                    if (tag != null) Object.DestroyImmediate(tag.gameObject);
                NativeFields.ReplaceInComponents(copy, from, entry.ItemId);
                foreach (var tag in copy.GetComponentsInChildren<ItemLocatorTag>(true))
                    if (tag != null) tag._name = entry.Item._name;
                prepare(copy);
                copy.transform.SetParent(parent, false);
                return copy;
            }
            finally
            {
                Object.Destroy(nursery);
            }
        }

        // The first model the row loads says how large the weapon lies: the copy is centred on its holder and set on
        // the fabric, and a weapons page then finds the holder a lane or a flap of that size. A weapon lies at its
        // real size; only one longer than the longest lane is drawn smaller, as the game draws what it lays in its
        // cases. That first model is the donor's until a mod dresses it, so a shown page measures it again.
        internal static void MatModelLoaded(int itemId, GameObject model, Transform row)
        {
            if (!MatPlaces.TryGetValue(itemId, out var place) || !Live(place.Holder) || !Live(place.Seat)
                || row == null || !row.IsChildOf(place.Holder))
                return;
            // The row loads its model again each time its page shows; the page measures the new one.
            place.Model = model;
            if (place.Seated) return;
            try
            {
                place.SeatScale = place.Seat.localScale;
                Reseat(itemId, place);
            }
            catch (Exception error)
            {
                ReportOnce("seat", "A weapon item could not be seated on a weapons page: " + error.Message);
            }
        }

        private static float _nextReseat;
        private static Transform _reseatPage;

        /// <summary>Seats again the weapons on a shown weapons page whose models have changed how large they lie.</summary>
        internal static void ReseatShown(Transform pageRoot)
        {
            var now = Time.unscaledTime;
            if (Same(pageRoot, _reseatPage) && now < _nextReseat) return;
            _reseatPage = pageRoot;
            _nextReseat = now + ReseatSeconds;
            using var timing = Timings.MeasureCapture("Sons.WeaponItems.Reseat");
            try
            {
                foreach (var entry in MatPlaces)
                {
                    var place = entry.Value;
                    if (place.Seated && Live(place.Holder) && Live(place.Model) && place.Holder.IsChildOf(pageRoot))
                        Reseat(entry.Key, place);
                }
            }
            catch (Exception error)
            {
                ReportOnce("reseat", "A weapon item could not be seated again on a weapons page: " + error.Message);
            }
        }

        // What the model draws, not every mesh it holds: a dressed weapon keeps the donor's parts, emptied or switched
        // off. Until anything draws (a dressing waits for its textures) the first seat takes every mesh.
        private static void Reseat(int itemId, MatPlace place)
        {
            if (!Live(place.Model) || !Live(place.Seat) || !Live(place.Holder)) return;
            // Nothing drawn yet: a dressing waits, and the weapon keeps the seat it has.
            if (place.Seated && !DrawnBounds(place.Holder, place.Model, out _)) return;
            Straighten(place, place.Model);
            if (!DrawnBounds(place.Holder, place.Model, out var bounds)) bounds = ItemModelCopies.LocalBounds(place.Holder, place.Model);
            // A model drawn again a quarter turn from how it was seated (a dressing that lays its art along another of
            // the donor's parts) turns back onto its place: a new place would turn the page under it and start again.
            if (place.Seated && Quartered(bounds.size, place.Footprint))
            {
                place.Seat.localRotation = Quaternion.Euler(0, 90, 0) * place.Seat.localRotation;
                if (!DrawnBounds(place.Holder, place.Model, out bounds)) bounds = ItemModelCopies.LocalBounds(place.Holder, place.Model);
            }
            var longest = Math.Max(bounds.size.x, bounds.size.z);
            if (!(longest > 0) || !(place.SeatScale.x != 0)) return;
            var drawnAt = place.Seat.localScale.x / place.SeatScale.x;
            var whole = longest / drawnAt;
            var room = Inventory.LongestWeaponPlace;
            var shrink = whole > room ? room / whole : 1f;
            if (Math.Abs(shrink - drawnAt) > 0.001f)
            {
                place.Seat.localScale = place.SeatScale * shrink;
                if (!DrawnBounds(place.Holder, place.Model, out bounds)) bounds = ItemModelCopies.LocalBounds(place.Holder, place.Model);
            }
            var shift = new Vector3(-bounds.center.x, GearLift - bounds.min.y, -bounds.center.z);
            if (shift.sqrMagnitude > ReseatSlack * ReseatSlack / 4) place.Seat.localPosition += shift;
            var footprint = new Vector2(bounds.size.x, bounds.size.z);
            if (place.Seated && Math.Abs(footprint.x - place.Footprint.x) <= ReseatSlack
                && Math.Abs(footprint.y - place.Footprint.y) <= ReseatSlack && Math.Abs(bounds.size.y - place.Height) <= ReseatSlack)
                return;
            var first = !place.Seated;
            place.Seated = true;
            place.Footprint = footprint;
            place.Height = bounds.size.y;
            Inventory.SetGearGuestPlace(itemId, footprint, bounds.size.y);
            RuntimeEntryPoint.LogSource?.LogInfo("Item " + itemId + " lies " + (footprint.x * 1000).ToString("F0") + " by "
                + (footprint.y * 1000).ToString("F0") + " mm on the mat and " + (first ? "gets" : "moves to") + " a place on a weapons page."
                + (shrink < 1 ? " It is drawn at " + (shrink * 100).ToString("F0") + "% to fit." : ""));
        }

        private static bool Quartered(Vector3 size, Vector2 footprint)
        {
            const float slack = ReseatSlack * 3;
            return Math.Abs(size.x - footprint.y) <= slack && Math.Abs(size.z - footprint.x) <= slack
                && Math.Abs(footprint.x - footprint.y) > slack * 2;
        }

        private static bool DrawnBounds(Transform space, GameObject model, out Bounds bounds)
        {
            var found = false;
            bounds = new Bounds();
            var root = model.transform;
            foreach (var renderer in model.GetComponentsInChildren<Renderer>(true))
            {
                if (renderer == null || !renderer.enabled || renderer.forceRenderingOff || !ShownBelow(renderer.transform, root)) continue;
                Bounds local;
                if (renderer.TryCast<SkinnedMeshRenderer>() is { } skinned) local = skinned.localBounds;
                else if (renderer.GetComponent<MeshFilter>() is { } filter && filter && filter.sharedMesh is { } mesh && mesh)
                    local = mesh.bounds;
                else continue;
                // An emptied part still has bounds, a point where its mesh was.
                if (local.size.sqrMagnitude < 1e-6f) continue;
                var owner = renderer.transform;
                var min = local.min;
                var max = local.max;
                for (var corner = 0; corner < 8; corner++)
                {
                    var point = space.InverseTransformPoint(owner.TransformPoint(new Vector3((corner & 1) == 0 ? min.x : max.x,
                        (corner & 2) == 0 ? min.y : max.y, (corner & 4) == 0 ? min.z : max.z)));
                    if (found) bounds.Encapsulate(point);
                    else
                    {
                        bounds = new Bounds(point, Vector3.zero);
                        found = true;
                    }
                }
            }
            return found;
        }

        // Switched on from the model's root down; a page that is not shown leaves everything inactive in the hierarchy.
        private static bool ShownBelow(Transform at, Transform root)
        {
            for (; at != null; at = at.parent)
            {
                if (!at.gameObject.activeSelf) return false;
                if (at.Pointer == root.Pointer) return true;
            }
            return false;
        }

        // The game lays some of its weapons askew, a bow across the pockets it lies on. In a lane a weapon lies
        // straight: the seat is turned by the least that brings the model's long axis onto one of the holder's. A
        // dressed model's long axis can differ from its donor's, so this goes by what it draws once anything does.
        private static void Straighten(MatPlace place, GameObject model)
        {
            var size = DrawnBounds(model.transform, model, out var drawn) ? drawn.size : ItemModelCopies.LocalBounds(model.transform, model).size;
            var axis = size.x >= size.y && size.x >= size.z ? Vector3.right : size.y >= size.z ? Vector3.up : Vector3.forward;
            var along = place.Holder.InverseTransformDirection(model.transform.TransformDirection(axis));
            along.y = 0;
            // One that stands on end has no direction to lie in.
            if (along.sqrMagnitude < 0.25f) return;
            var yaw = Math.Atan2(along.x, along.z) * 180 / Math.PI;
            var askew = (float)(yaw - Math.Round(yaw / 90) * 90);
            if (Math.Abs(askew) > 1) place.Seat.localRotation = Quaternion.Euler(0, -askew, 0) * place.Seat.localRotation;
        }

        // A place the donor has among the mat's own groups is copied beside it. The mat lists its groups once, when
        // it sets itself up; a copy made after that is added to the list by hand, as the SDK's own places are.
        // A result place the game parks unused beside the listed ones (the rifle's) is copied into the listed root,
        // where the parked one lies, and switched off as that one is: the crafting mat switches on the places a mod
        // recipe hands its result to, so a recipe can make the weapon for a player who never carried one. A parked
        // ingredient place (the club's) is left, since the game would lay the weapon on a place it lists whether or
        // not a recipe takes it; such a weapon gets the SDK's own place when a mod recipe needs one.
        private static bool PlaceOnCraftingMat<TGroup, TRow>(Entry entry, TGroup[] prefab, Transform root,
            Il2CppSystem.Collections.Generic.List<TGroup> listed, bool initialized, bool parkedToo)
            where TGroup : LayoutItemGroup<TRow> where TRow : LayoutItem
        {
            if (!Live(root) || root.parent == null) return false;
            TGroup donor = null, parked = null;
            foreach (var group in root.parent.GetComponentsInChildren<TGroup>(true))
            {
                if (group == null) continue;
                if (!Same(group.transform.parent, root))
                {
                    if (parked == null && IsDonors(group._itemId, entry)) parked = group;
                    continue;
                }
                if (group._itemId == entry.ItemId) return true;
                if (donor == null && IsDonors(group._itemId, entry)) donor = group;
            }
            var listedPlace = donor != null;
            if (parkedToo) donor ??= parked;
            if (donor == null) return false;
            var source = donor;
            foreach (var group in prefab ?? Array.Empty<TGroup>())
                if (group != null && group._itemId == entry.DonorId && group.transform.parent != null
                    && group.transform.parent.name == donor.transform.parent.name)
                {
                    source = group;
                    break;
                }
            var made = Copy(source.gameObject, root, source._itemId, entry, copy =>
            {
                copy.GetComponent<TGroup>()._itemData = entry.Item;
                var pose = copy.transform;
                pose.localPosition = root.InverseTransformPoint(donor.transform.position);
                pose.localRotation = Quaternion.Inverse(root.rotation) * donor.transform.rotation;
                pose.localScale = donor.transform.localScale;
                if (!listedPlace) copy.SetActive(false);
            });
            if (!initialized || listed == null) return true;
            var added = made.GetComponent<TGroup>();
            foreach (var group in listed)
                if (group != null && group.Pointer == added.Pointer) return true;
            listed.Add(added);
            return true;
        }

        /// <summary>
        /// Gives each weapon that replaces nothing its donor's attachment recipes: every recipe in the list that
        /// fits a weapon mod to the donor, and the one that takes the donor's mods off, is copied with the weapon in
        /// the donor's place. The copies go to the end of the list in item id order, the same in every process.
        /// </summary>
        internal static int AppendDonorRecipes(Il2CppSystem.Collections.Generic.List<CraftingRecipe> recipes)
        {
            var known = _byId;
            if (known.Count == 0 || recipes == null) return 0;
            // Asked every second for the local mat: one list is gone through once for each set of weapons.
            if (recipes.Pointer == _donorRecipes && ReferenceEquals(known, _donorRecipesFor)) return 0;
            _donorRecipes = recipes.Pointer;
            _donorRecipesFor = known;
            var own = new List<Entry>();
            foreach (var entry in known.Values)
                if (!entry.Weapon.ReplacesDonor && !entry.Weapon.Ammunition) own.Add(entry);
            if (own.Count == 0) return 0;
            own.Sort((a, b) => a.ItemId.CompareTo(b.ItemId));
            var names = new HashSet<string>();
            foreach (var recipe in recipes)
                if (recipe != null && !recipe.WasCollected) names.Add(recipe.name);
            var added = 0;
            var count = recipes.Count;
            foreach (var entry in own)
                for (var index = 0; index < count; index++)
                {
                    var recipe = recipes[index];
                    // The game's own only: a recipe a mod made for the donor (its instance id is negative) names
                    // the weapon that mod meant.
                    if (recipe == null || recipe.WasCollected || recipe.GetInstanceID() < 0
                        || recipe._recipeType is not (CraftingRecipe.Type.ApplyWeaponMod or CraftingRecipe.Type.DismantleWeaponMods))
                        continue;
                    var from = 0;
                    var ingredients = recipe._ingredients;
                    for (var i = 0; ingredients != null && i < ingredients.Count && from == 0; i++)
                        if (ingredients[i] != null && IsDonors(ingredients[i].ItemId, entry)) from = ingredients[i].ItemId;
                    var name = recipe.name + " for item " + entry.ItemId;
                    if (from == 0 || !names.Add(name)) continue;
                    var copy = Object.Instantiate(recipe);
                    copy.name = name;
                    copy.hideFlags |= HideFlags.DontUnloadUnusedAsset;
                    ingredients = copy._ingredients;
                    for (var i = 0; i < ingredients.Count; i++)
                        if (ingredients[i] != null && ingredients[i].ItemId == from) ingredients[i].ItemId = entry.ItemId;
                    Rename(copy._resultingItems, from, entry.ItemId);
                    Rename(copy._generatedResultingItems, from, entry.ItemId);
                    recipes.Add(copy);
                    added++;
                }
            return added;
        }

        private static IntPtr _donorRecipes;
        private static Dictionary<int, Entry> _donorRecipesFor;

        private static void Rename(ResultList results, int from, int to)
        {
            for (var index = 0; results != null && index < results.Count; index++)
                if (results[index] != null && results[index].Id == from) results[index].Id = to;
        }

        private static void BeforeQuickSelectRefresh(InventoryBagController __instance)
        {
            try
            {
                if (__instance != null) AddBackpackRows(__instance);
            }
            catch (Exception error)
            {
                ReportOnce("backpack rows", "Weapon items could not be given their backpack rows: " + error.Message);
            }
        }

        // The backpack shows a quick-select slot through the row that names the slot's item, set on the slot's
        // hook at the offset listed for that item. A weapon item gets a copy of its donor's row and the donor's
        // offsets. The offsets are assets the backpacks share, so they are added once.
        private static void AddBackpackRows(InventoryBagController bag)
        {
            var rows = bag._quickSelectLayoutItems;
            if (rows == null) return;
            QuickSelectLayoutItem[] prefabRows = null;
            foreach (var entry in _byId.Values)
            {
                if (entry.Weapon.ReplacesDonor) continue;
                QuickSelectLayoutItem donor = null;
                var has = false;
                foreach (var row in rows)
                {
                    if (row == null) continue;
                    has |= row._itemId == entry.ItemId;
                    if (donor == null && IsDonors(row._itemId, entry)) donor = row;
                }
                if (has || donor == null) continue;
                // The prefab's row has never shown anything; this backpack's may hold the donor's model.
                var source = donor;
                if (prefabRows == null)
                {
                    var cache = ItemDatabaseManager._itemsCache;
                    prefabRows = cache != null && cache.TryGetValue(BackpackItemId, out var backpack) && backpack != null && backpack._heldPrefab
                        ? backpack._heldPrefab.GetComponentsInChildren<QuickSelectLayoutItem>(true)
                        : Array.Empty<QuickSelectLayoutItem>();
                }
                foreach (var row in prefabRows)
                    if (row != null && row._itemId == donor._itemId)
                    {
                        source = row;
                        break;
                    }
                // The donor's row may be showing; this one is switched on when its slot is filled.
                var made = Copy(source.gameObject, donor.transform.parent, source._itemId, entry, copy => copy.SetActive(false));
                rows.Add(made.GetComponent<QuickSelectLayoutItem>());
            }
            var points = bag._quickSlotHookPoints;
            for (var index = 0; points != null && index < points.Count; index++)
            {
                var data = points[index] != null ? points[index]._itemAnchorLocalOffsetData : null;
                var offsets = data != null ? data._anchorOffsets : null;
                if (offsets == null) continue;
                foreach (var entry in _byId.Values)
                {
                    if (entry.Weapon.ReplacesDonor) continue;
                    AnchorOffset donor = null;
                    var has = false;
                    for (var at = 0; at < offsets.Count; at++)
                    {
                        if (offsets[at] == null) continue;
                        has |= offsets[at]._itemId == entry.ItemId;
                        if (donor == null && IsDonors(offsets[at]._itemId, entry)) donor = offsets[at];
                    }
                    if (has || donor == null) continue;
                    var own = new AnchorOffset();
                    own.Set(entry.ItemId, donor._position, donor._rotation, donor._scale);
                    offsets.Add(own);
                }
            }
        }

        private static bool Live(Object value) => value is not null && !value.WasCollected && value;

        private static bool Same(Object first, Object second) => Live(first) && Live(second) && first.Pointer == second.Pointer;
    }
}
