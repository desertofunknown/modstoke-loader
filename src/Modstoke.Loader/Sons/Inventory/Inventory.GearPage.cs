// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using HarmonyLib;
using Modstoke.Loader;
using global::Sons.Cutscenes;
using global::Sons.Gui;
using global::Sons.Inventory;
using global::Sons.Items.Core;
using TheForest.Items.Inventory;
using TheForest.Utils;
using UnityEngine;
using UnityEngine.InputSystem;
using Object = UnityEngine.Object;
using SavedPlayerState = global::Sons.Player.PlayerState;

namespace Modstoke.Sons
{
    /// <summary>The part of the mod gear page an item lies in.</summary>
    public enum MatCategory
    {
        Device,
        WeaponPart,
        Tool,
        Consumable,
        Other,
        /// <summary>A weapon of a mod's own, or its ammunition. These lie on the weapons pages, apart from other mod gear.</summary>
        Weapon
    }

    // The mod gear page: the roll bag with the game's own items put away and mod items laid out in their
    // place. The game's inventory mode key steps through the pages: the game's items, mod gear while the
    // player carries any, a weapons page for each bagful of mod weapons carried (Inventory.WeaponPages), then
    // the game's building materials while creative mode is on. The crafting mat stays put on all but the
    // last, so a mod item can combine with one of the game's.
    public static partial class Inventory
    {
        private const int GearDonorItemId = 412;
        // Between items in a row, and between rows: a near row hides some of the one behind it.
        private const float GearGap = 0.045f, GearRowGap = 0.06f;
        private const string ModePrompt = "screen.toggleInventoryMode";
        // A turned item points its right-hand end away from the player.
        private static readonly Quaternion GearTurn = Quaternion.Euler(0, -90, 0);
        // Where the inventory camera rests, in the bag's layout space. A tall item's top appears to lean away
        // from the point under the camera, so its row moves back by half that lean to look centred in its pocket.
        private static readonly Vector3 GearEye = new(0.024f, 1.015f, 0.81f);

        // The roll bag's pockets in its layout space (metres; +X right of the screen, +Z away from the player):
        // the fabric between its zip strips and dividers, taken from the bag's meshes less a 12 mm margin. A
        // category fills its own pockets in this order, nearest the crafting mat first; any spills onto the flaps.
        private static readonly GearPocket[] GearPockets =
        {
            // Left of the crafting mat: two columns of four pockets.
            new(MatCategory.Device, -0.881f, -0.625f, 1.487f, 1.686f),
            new(MatCategory.Device, -1.268f, -1.015f, 1.487f, 1.686f),
            new(MatCategory.Device, -0.881f, -0.625f, 1.230f, 1.441f),
            new(MatCategory.Device, -1.268f, -1.015f, 1.230f, 1.441f),
            new(MatCategory.Device, -0.881f, -0.625f, 1.732f, 1.940f),
            new(MatCategory.Device, -1.268f, -1.015f, 1.732f, 1.940f),
            new(MatCategory.Device, -0.881f, -0.625f, 1.010f, 1.183f),
            new(MatCategory.Device, -1.268f, -1.015f, 1.010f, 1.183f),
            // Right of it: two columns the length of the bag.
            new(MatCategory.WeaponPart, 0.647f, 0.885f, 1.030f, 1.950f),
            new(MatCategory.WeaponPart, 1.012f, 1.248f, 1.020f, 1.950f),
            // Above it, in front of the weapon cases.
            new(MatCategory.Tool, -0.496f, -0.235f, 1.490f, 1.930f),
            new(MatCategory.Tool, -0.111f, 0.138f, 1.490f, 1.930f),
            new(MatCategory.Tool, 0.264f, 0.526f, 1.490f, 1.930f),
            // The next two columns to the right.
            new(MatCategory.Consumable, 1.374f, 1.588f, 1.020f, 1.950f),
            new(MatCategory.Consumable, 1.714f, 1.935f, 1.020f, 1.950f),
            // The open panel on the far left, then the far right pockets.
            new(MatCategory.Other, -1.780f, -1.395f, 1.210f, 1.720f),
            new(MatCategory.Other, 2.082f, 2.303f, 1.539f, 1.730f),
            new(MatCategory.Other, 2.082f, 2.303f, 1.272f, 1.455f),
            new(MatCategory.Other, 2.082f, 2.303f, 1.772f, 1.950f),
            new(MatCategory.Other, 2.082f, 2.303f, 1.020f, 1.230f),
            // Lower centre flap, two rows of four; the last of the first row stops short of the light switch.
            new(null, -0.520f, -0.274f, 0.687f, 0.918f),
            new(null, -0.233f, -0.039f, 0.687f, 0.918f),
            new(null, 0.045f, 0.243f, 0.687f, 0.918f),
            new(null, 0.287f, 0.520f, 0.687f, 0.890f),
            new(null, -0.520f, -0.274f, 0.345f, 0.576f),
            new(null, -0.233f, -0.039f, 0.345f, 0.576f),
            new(null, 0.045f, 0.243f, 0.345f, 0.576f),
            new(null, 0.287f, 0.520f, 0.345f, 0.576f),
            // Lower right flap.
            new(null, 1.200f, 1.451f, 0.585f, 0.858f),
            new(null, 1.490f, 1.693f, 0.585f, 0.858f),
            new(null, 1.735f, 1.951f, 0.585f, 0.858f),
            new(null, 1.990f, 2.220f, 0.585f, 0.858f),
        };

        private static readonly Dictionary<int, GearPlace> GearPlaces = new();
        private static readonly Dictionary<IntPtr, GearPage> GearPages = new();
        private static readonly List<GearGuest> GearGuests = new();
        private static bool _gearHookAttempted, _gearHookInstalled, _gearOpen, _gearPrompt;
        private static bool _gearFailureLogged, _gearFullLogged, _gearArrangePending;
        // The page the open inventory shows: 0 the game's own, 1 mod gear, 2 and up the weapons pages.
        private static int _matPage;
        // The page the inventory last closed on, which it opens on again.
        private static int _keptPage;

        /// <summary>Creates an inactive counted inventory group on the mod gear page, in a place the SDK picks.</summary>
        /// <remarks>
        /// Places follow category, then item id, and are packed into the bag's pockets from each item's footprint
        /// (metres across the screen and towards the player), so one set of mods always lays out the same way.
        /// The SDK owns Root's position and turn: it moves Root when other items register, and lays an item
        /// lengthwise in a long pocket, or where it is too wide to lie across. Lift and turn the visuals on Item.
        /// Everything else is as for <see cref="TryCreateLayout"/>, without an anchor.
        /// </remarks>
        public static bool TryCreateGearLayout(ItemData definition, MatCategory category, Vector2 footprint,
            out InventoryLayout layout, out string status)
        {
            layout = null;
            if (!Enum.IsDefined(category) || !(footprint.x > 0) || !(footprint.y > 0) || footprint.x > 2 || footprint.y > 2)
            {
                status = "A gear place needs a known category and a footprint of up to two metres each way.";
                return false;
            }
            if (!TryCreateGearLayout(definition, out layout, out status)) return false;
            SetGearPlace(layout.ItemId, category, footprint, Vector2.zero, 0);
            return true;
        }

        private static bool TryCreateGearLayout(ItemData definition, out InventoryLayout layout, out string status)
        {
            layout = null;
            if (!TryGetCurrentInventory(out var inventory, out status)) return false;
            InventoryLayoutItemGroup donor = null;
            try
            {
                var mat = MatContainer(inventory);
                foreach (var group in (mat != null ? mat.gameObject : inventory.gameObject)
                    .GetComponentsInChildren<InventoryLayoutItemGroup>(true))
                    if (InventoryLayout.Live(group) && group._itemId == GearDonorItemId)
                    {
                        donor = group;
                        break;
                    }
            }
            catch (Exception error)
            {
                status = "Could not search the inventory mat: " + error.Message;
                return false;
            }
            if (donor == null)
            {
                status = "The inventory mat has no group for item " + GearDonorItemId + " to take hover and audio settings from.";
                return false;
            }
            return TryCreateLayout(definition, donor, true, out layout, out status);
        }

        /// <summary>
        /// A holder for a group the SDK did not build: a weapon item's copy of its donor's mat group. It waits out of
        /// sight until the guest has a place; a weapons page then holds, places and turns the holder as the gear page
        /// does a layout's root.
        /// </summary>
        internal static bool TryAddGearGuest(PlayerInventory inventory, Transform container, int itemId, string name,
            WeaponShelf shelf, Func<PlayerInventory, bool> carried, out Transform holder, out string status)
        {
            holder = null;
            if (!TryGetGearPage(inventory, container, out var page, out status)) return false;
            GearGuests.RemoveAll(guest => !InventoryLayout.Live(guest.Holder) || guest.Inventory == inventory.Pointer && guest.ItemId == itemId);
            var place = new GameObject(name + " gear place");
            place.layer = page.Root.layer;
            place.transform.SetParent(page.Waiting.transform, false);
            holder = place.transform;
            GearGuests.Add(new GearGuest(inventory.Pointer, itemId, holder, shelf, carried));
            return true;
        }

        /// <summary>The footprint of a guest as it lies in its holder, middle on the holder; a weapons page then places it.</summary>
        internal static void SetGearGuestPlace(int itemId, Vector2 footprint, float height)
        {
            var shelf = WeaponShelf.Thrown;
            foreach (var guest in GearGuests)
            {
                if (guest.ItemId != itemId) continue;
                shelf = guest.Shelf;
                guest.Placed = true;
            }
            // This comes from inside the row's own model call, and a place moves the row to a page that is switched
            // off; the pages are arranged on the next tick instead.
            if (!GearPlaces.TryGetValue(itemId, out var place) || place.Size != footprint || place.Height != height || place.Shelf != shelf)
                GearPlaces[itemId] = new GearPlace(itemId, MatCategory.Weapon, footprint, Vector2.zero, height, shelf);
            _gearArrangePending = true;
        }

        /// <summary>The gear page's root for an inventory whose mat groups live under the container.</summary>
        private static bool TryGetGearPage(PlayerInventory inventory, Transform container, out GearPage page, out string status)
        {
            status = "";
            EnsureGearPageHook();
            if (GearPages.TryGetValue(inventory.Pointer, out page))
            {
                if (InventoryLayout.Live(page.Root) && InventoryLayout.Same(page.Container, container)) return true;
                page.Destroy();
                GearPages.Remove(inventory.Pointer);
                page = null;
            }
            var system = container.parent;
            var cutscene = InventoryLayout.Live(system) ? system.GetComponent<InventoryCutscene>() : null;
            if (!InventoryLayout.Live(cutscene) || !InventoryLayout.Same(cutscene._inventoryLayoutItemGroupsRoot, container))
            {
                status = "The inventory mat's own item groups could not be told apart, so it has no gear page.";
                return false;
            }
            // A sibling of the game's groups, as its building materials are, so one page shows at a time.
            var root = new GameObject("Mod gear layout groups");
            root.SetActive(false);
            root.layer = container.gameObject.layer;
            root.transform.SetParent(system, false);
            root.transform.localPosition = container.localPosition;
            root.transform.localRotation = container.localRotation;
            root.transform.localScale = container.localScale;
            // Where a weapon's mat row loads its first model, which says how large it lies. Always on, far off to
            // the side and below the ground, so nothing of it is seen or comes under the cursor.
            var waiting = new GameObject("Mod weapons waiting for a place");
            waiting.layer = root.layer;
            waiting.transform.SetParent(system, false);
            waiting.transform.localPosition = container.localPosition + container.localRotation * WaitingOffset;
            waiting.transform.localRotation = container.localRotation;
            waiting.transform.localScale = container.localScale;
            page = new GearPage(root, waiting, container, cutscene);
            GearPages[inventory.Pointer] = page;
            // Here, while the world loads, rather than in the frame the inventory first opens.
            EnsurePageKeybinds();
            return true;
        }

        /// <summary>The inventory's gear page root, once a layout has been made on it; otherwise null.</summary>
        internal static Transform GearRoot(PlayerInventory inventory)
            => inventory is not null && GearPages.TryGetValue(inventory.Pointer, out var page)
                && InventoryLayout.Live(page.Root) ? page.Root.transform : null;

        private static void SetGearPlace(int itemId, MatCategory category, Vector2 size, Vector2 centre, float height,
            WeaponShelf shelf = default)
        {
            if (GearPlaces.TryGetValue(itemId, out var place) && place.Category == category && place.Size == size
                && place.Centre == centre && place.Height == height && place.Shelf == shelf)
            {
                MoveToGearPlace(itemId);
                return;
            }
            GearPlaces[itemId] = new GearPlace(itemId, category, size, centre, height, shelf);
            ArrangeGearPage();
        }

        // Every known item keeps its place whether or not the player carries one, as the game's own items do.
        private static void ArrangeGearPage()
        {
            foreach (var pocket in GearPockets) pocket.Clear();
            foreach (var pockets in WeaponPagePockets)
                foreach (var pocket in pockets) pocket.Clear();
            var places = new List<GearPlace>(GearPlaces.Values);
            places.Sort((a, b) => a.Category != b.Category ? a.Category.CompareTo(b.Category)
                : a.Shelf != b.Shelf ? a.Shelf.CompareTo(b.Shelf) : a.ItemId.CompareTo(b.ItemId));
            foreach (var place in places)
            {
                place.Page = 0;
                if (place.Category == MatCategory.Weapon)
                {
                    TakeWeaponPocket(place);
                    continue;
                }
                if (TakeGearPocket(place)) continue;
                place.Turned = false;
                place.Position = Array.Find(GearPockets, pocket => pocket.Category == place.Category).Middle;
                if (_gearFullLogged) continue;
                _gearFullLogged = true;
                RuntimeEntryPoint.LogSource?.LogWarning("The mod gear page has no pocket left for item " + place.ItemId
                    + "; it and any after it overlap the first items of their category.");
            }
            foreach (var pocket in GearPockets) pocket.Settle();
            foreach (var pockets in WeaponPagePockets)
                foreach (var pocket in pockets) pocket.Settle();
            foreach (var layout in LayoutOwners.Values)
                if (layout.OnGearPage) MoveToGearPlace(layout);
            foreach (var guest in GearGuests) MoveToGearPlace(guest);
        }

        // Its category's pockets, then the flaps, then whatever another category has left.
        private static bool TakeGearPocket(GearPlace place)
        {
            foreach (var pocket in GearPockets)
                if (pocket.Category == place.Category && pocket.TryTake(place)) return true;
            foreach (var pocket in GearPockets)
                if (pocket.Category is null && pocket.TryTake(place)) return true;
            foreach (var pocket in GearPockets)
                if (pocket.Category is { } other && other != place.Category && pocket.TryTake(place)) return true;
            return false;
        }

        private static void MoveToGearPlace(int itemId)
        {
            foreach (var layout in LayoutOwners.Values)
                if (layout.OnGearPage && layout.ItemId == itemId) MoveToGearPlace(layout);
            foreach (var guest in GearGuests)
                if (guest.ItemId == itemId) MoveToGearPlace(guest);
        }

        private static void MoveToGearPlace(GearGuest guest)
        {
            // Until its row has shown a model the guest waits where that row can load one.
            if (!guest.Placed || !GearPlaces.TryGetValue(guest.ItemId, out var place) || place.Page == 0
                || !InventoryLayout.Live(guest.Holder) || !GearPages.TryGetValue(guest.Inventory, out var page)
                || !InventoryLayout.Live(page.Root))
                return;
            var root = WeaponsRoot(page, place.Page).transform;
            if (!InventoryLayout.Same(guest.Holder.parent, root)) guest.Holder.SetParent(root, false);
            guest.Holder.localPosition = new Vector3(place.Position.x, 0, place.Position.y);
            guest.Holder.localRotation = place.Turned ? GearTurn : Quaternion.identity;
        }

        private static void MoveToGearPlace(InventoryLayout layout)
        {
            if (!GearPlaces.TryGetValue(layout.ItemId, out var place) || !InventoryLayout.Live(layout.Root)) return;
            var centre = place.Turned ? new Vector2(-place.Centre.y, place.Centre.x) : place.Centre;
            var root = layout.Root.transform;
            root.localPosition = new Vector3(place.Position.x - centre.x, 0, place.Position.y - centre.y);
            root.localRotation = place.Turned ? GearTurn : Quaternion.identity;
            // The cursor only takes an anchor whose line of sight meets the collider it is already over.
            if (InventoryLayout.Live(layout.SnapAnchor))
                layout.SnapAnchor.position = root.TransformPoint(new Vector3(place.Centre.x, place.Height / 2, place.Centre.y));
        }

        private static void EnsureGearPageHook()
        {
            if (_gearHookAttempted || HarmonySupport.CreateState()?.SafeForHarmonyPatches != true) return;
            _gearHookAttempted = true;
            var harmony = new HarmonyLib.Harmony(RuntimeEntryPoint.PluginGuid + ".sons-inventory-gear-page");
            try
            {
                var target = AccessTools.DeclaredMethod(typeof(InventoryCutscene), nameof(InventoryCutscene.OnToggleInventoryMode),
                    new[] { typeof(InputAction.CallbackContext) })
                    ?? throw new MissingMethodException(typeof(InventoryCutscene).FullName, nameof(InventoryCutscene.OnToggleInventoryMode));
                harmony.Patch(target,
                    prefix: new HarmonyMethod(typeof(Inventory), nameof(BeforeToggleInventoryMode)) { priority = Priority.Last });
                _gearHookInstalled = true;
            }
            catch (Exception error)
            {
                RuntimeEntryPoint.LogSource?.LogWarning("The mod gear page could not take the inventory mode key, "
                    + "so mod items share the mat with the game's items: " + error);
                return;
            }
            try
            {
                var open = AccessTools.DeclaredMethod(typeof(InventoryCutscene), nameof(InventoryCutscene.Play), Type.EmptyTypes)
                    ?? throw new MissingMethodException(typeof(InventoryCutscene).FullName, nameof(InventoryCutscene.Play));
                harmony.Patch(open, prefix: new HarmonyMethod(typeof(Inventory), nameof(BeforeInventoryOpens)));
            }
            catch (Exception error)
            {
                RuntimeEntryPoint.LogSource?.LogWarning("The inventory can still reopen on the building page with creative mode off: "
                    + error);
            }
        }

        // The game keeps the building page in the player's saved state and reopens on it without asking whether
        // creative mode is still on, where its own mode key no longer acts. Forget the page before it is read.
        // The roll-out also switches the game's own items back on, so a mod page left showing would show beside
        // them: the roll-out starts on the game's page, and TickGearPage turns to the kept page once it is open.
        private static void BeforeInventoryOpens(InventoryCutscene __instance)
        {
            try
            {
                foreach (var gear in GearPages.Values)
                    if (InventoryLayout.Same(gear.Cutscene, __instance) && InventoryLayout.Live(gear.Root)
                        && InventoryLayout.Live(gear.Container))
                    {
                        ShowMatPage(gear, 0);
                        _gearOpen = false;
                    }
                if (!Building.TryReadCreativeMode(out var creative) || creative
                    || !SavedPlayerState.TryGetInstance(out var state)) return;
                var page = InventoryCutscene.InCreativeInventoryMode;
                if (state.GetBool(page)) state.Set(page, false);
            }
            catch (Exception error)
            {
                ReportGearPageFailure(error);
            }
        }

        // The game's handler only acts while creative mode is on: it stashes the crafting mat and replays the
        // roll-out between its own items and the building materials. Creative mode is a live game setting an
        // admin can switch during play, read each time the inventory opens, so every press reads the cutscene.
        private static bool BeforeToggleInventoryMode(InventoryCutscene __instance, InputAction.CallbackContext __0, bool __runOriginal)
        {
            try
            {
                if (!__runOriginal || __instance is null || !__0.performed || LocalPlayer.IsInMidAction) return true;
                if (__instance._inConstructionMaterialMode)
                {
                    // With creative mode off this is a page that could not be forgotten when the inventory
                    // opened, and the game refuses to leave it. Let this press through; the replay reads the
                    // setting anew.
                    __instance._allowConstructionMaterialMode = true;
                    return true;
                }
                if (!TryGetCurrentInventory(out var inventory, out _) || !GearPages.TryGetValue(inventory.Pointer, out var page)
                    || !InventoryLayout.Live(page.Root) || !InventoryLayout.Live(page.Container)
                    || !InventoryLayout.Same(page.Cutscene, __instance))
                    return true;
                var next = NextMatPage(inventory, _matPage, 1);
                if (next > 0)
                {
                    ShowMatPage(page, next);
                    return false;
                }
                if (_matPage == 0) return true;
                ShowMatPage(page, 0);
                // The building page comes next while creative mode is on; otherwise this was the last page.
                return __instance._allowConstructionMaterialMode;
            }
            catch (Exception error)
            {
                ReportGearPageFailure(error);
                return true;
            }
        }

        /// <summary>Turns the open inventory to the mod gear page or back, as the mode key does; false when it has none.</summary>
        internal static bool TrySetGearPage(bool show) => TrySetMatPage(show ? 1 : 0);

        private static void ShowMatPage(GearPage page, int shown)
        {
            page.Container.gameObject.SetActive(shown == 0);
            page.Root.SetActive(shown == 1);
            for (var index = 0; index < page.Weapons.Count; index++)
                if (InventoryLayout.Live(page.Weapons[index])) page.Weapons[index].SetActive(shown == index + 2);
            _matPage = shown;
        }

        // Page 1 is carried while a mod layout on it shows; a weapons page while a weapon lying on it is carried.
        private static bool CarriesOnPage(PlayerInventory inventory, int matPage)
        {
            if (matPage == 1)
            {
                foreach (var entry in LayoutOwners)
                    if (entry.Key.Inventory == inventory.Pointer && entry.Value.OnGearPage
                        && InventoryLayout.Live(entry.Value.Root) && entry.Value.Root.activeSelf)
                        return true;
                return false;
            }
            foreach (var guest in GearGuests)
                if (guest.Inventory == inventory.Pointer && guest.Placed && InventoryLayout.Live(guest.Holder)
                    && GearPlaces.TryGetValue(guest.ItemId, out var place) && place.Page == matPage - 1 && guest.Carried(inventory))
                    return true;
            return false;
        }

        private static bool CarriesGear(PlayerInventory inventory) => NextMatPage(inventory, 0, 1) > 0;

        /// <summary>Opens the inventory on the page it closed on and keeps the mode key's prompt and the page strip honest.</summary>
        private static void TickGearPage()
        {
            if (GearPages.Count == 0) return;
            try
            {
                if (_gearArrangePending)
                {
                    _gearArrangePending = false;
                    ArrangeGearPage();
                }
                if (!TryGetCurrentInventory(out var inventory, out _) || !GearPages.TryGetValue(inventory.Pointer, out var page))
                {
                    _matPage = _keptPage = 0;
                    _gearOpen = false;
                    ShowPageStrip(inventory, null);
                    return;
                }
                if (!InventoryLayout.Live(page.Root) || !InventoryLayout.Live(page.Container) || !InventoryLayout.Live(page.Cutscene))
                {
                    page.Destroy();
                    GearPages.Remove(inventory.Pointer);
                    _matPage = _keptPage = 0;
                    _gearOpen = false;
                    ShowPageStrip(inventory, null);
                    return;
                }
                if (inventory._currentView != PlayerInventory.PlayerViews.Inventory)
                {
                    if (!_gearOpen) return;
                    _gearOpen = false;
                    _keptPage = _matPage;
                    if (_matPage != 0) ShowMatPage(page, 0);
                    SetModePrompt(false);
                    ShowPageStrip(inventory, null);
                    return;
                }
                // The game opens on its own page (BeforeInventoryOpens). Turn to the kept page, or the nearest before it
                // the player still carries something of, unless the game reopened on its building page.
                if (!_gearOpen)
                {
                    var kept = _keptPage < MatPageCount && !page.Cutscene._inConstructionMaterialMode ? _keptPage : 0;
                    if (kept != 0 && !CarriesOnPage(inventory, kept)) kept = NextMatPage(inventory, kept, -1);
                    if (kept != _matPage) ShowMatPage(page, kept);
                }
                _gearOpen = true;
                var cutscene = page.Cutscene;
                if (!_gearHookInstalled)
                {
                    var shared = !cutscene._inConstructionMaterialMode;
                    if (page.Root.activeSelf != shared) page.Root.SetActive(shared);
                    return;
                }
                // The game shows the prompt itself while creative mode is on.
                if (!cutscene._allowConstructionMaterialMode)
                    SetModePrompt(!LocalPlayer.IsInMidAction
                        && (_matPage != 0 || cutscene._inConstructionMaterialMode || CarriesGear(inventory)));
                if (!cutscene._inConstructionMaterialMode) KeepPageShown(page);
                TickPageKeys(inventory, page);
                ShowPageStrip(inventory, page);
                // The Armory dresses a weapon's mat model once its page shows, which changes how large it lies.
                if (_matPage >= 2 && _matPage - 2 < page.Weapons.Count && InventoryLayout.Live(page.Weapons[_matPage - 2]))
                    WeaponItems.ReseatShown(page.Weapons[_matPage - 2].transform);
            }
            catch (Exception error)
            {
                ReportGearPageFailure(error);
            }
        }

        // The game switches its own items on again when it replays a roll-out, which a mod page then shows beside.
        // Only reads while all is as it should be.
        private static void KeepPageShown(GearPage page)
        {
            var wrong = _matPage != 0 && page.Container.gameObject.activeSelf || page.Root.activeSelf != (_matPage == 1);
            for (var index = 0; !wrong && index < page.Weapons.Count; index++)
                wrong = InventoryLayout.Live(page.Weapons[index]) && page.Weapons[index].activeSelf != (_matPage == index + 2);
            if (wrong) ShowMatPage(page, _matPage);
        }

        private static void SetModePrompt(bool shown)
        {
            if (shown == _gearPrompt) return;
            _gearPrompt = shown;
            UiManager.SetActive(ModePrompt, shown);
        }

        private static void ReportGearPageFailure(Exception error)
        {
            if (_gearFailureLogged) return;
            _gearFailureLogged = true;
            RuntimeEntryPoint.LogSource?.LogWarning("The mod gear page stopped following the inventory: " + error);
        }

        private sealed class GearPage
        {
            internal readonly GameObject Root, Waiting;
            internal readonly Transform Container;
            internal readonly InventoryCutscene Cutscene;
            // One root per weapons page, made when a weapon is first placed on it.
            internal readonly List<GameObject> Weapons = new();

            internal GearPage(GameObject root, GameObject waiting, Transform container, InventoryCutscene cutscene)
            {
                Root = root;
                Waiting = waiting;
                Container = container;
                Cutscene = cutscene;
            }

            internal void Destroy()
            {
                if (InventoryLayout.Live(Root)) Object.Destroy(Root);
                if (InventoryLayout.Live(Waiting)) Object.Destroy(Waiting);
                foreach (var root in Weapons)
                    if (InventoryLayout.Live(root)) Object.Destroy(root);
            }
        }

        private sealed class GearGuest
        {
            internal readonly IntPtr Inventory;
            internal readonly int ItemId;
            internal readonly Transform Holder;
            internal readonly WeaponShelf Shelf;
            internal readonly Func<PlayerInventory, bool> Carried;
            // Set once the guest's row has shown a model and said how large it lies.
            internal bool Placed;

            internal GearGuest(IntPtr inventory, int itemId, Transform holder, WeaponShelf shelf, Func<PlayerInventory, bool> carried)
            {
                Inventory = inventory;
                ItemId = itemId;
                Holder = holder;
                Shelf = shelf;
                Carried = carried;
            }
        }

        private sealed class GearPlace
        {
            internal readonly int ItemId;
            internal readonly MatCategory Category;
            // Footprint on the mat before any turn, and where its middle lies from the layout root.
            internal readonly Vector2 Size, Centre;
            // How far it stands above the mat; zero where the mod gave a footprint alone.
            internal readonly float Height;
            // Where a weapon is sorted among the weapons, and the weapons page it lies on, from 1; 0 for other gear.
            internal readonly WeaponShelf Shelf;
            internal int Page;
            internal Vector2 Position;
            internal bool Turned;

            internal GearPlace(int itemId, MatCategory category, Vector2 size, Vector2 centre, float height, WeaponShelf shelf)
            {
                ItemId = itemId;
                Category = category;
                Size = size;
                Centre = centre;
                Height = height;
                Shelf = shelf;
            }

            internal Vector2 Lying => Turned ? new Vector2(Size.y, Size.x) : Size;
        }

        // One pocket of the bag. Items lie in rows, and the rows sit in the middle of the pocket as the game's
        // own items do.
        private sealed class GearPocket
        {
            internal readonly MatCategory? Category;
            private readonly float _left, _right, _near, _far;
            // In a pocket much longer than it is wide, long items lie along it, as the game's axes and spears do.
            private readonly bool _lengthwise;
            // A weapons lane: rows start at the far end, so the muzzles make a line; an item alone in its row may
            // lie this far over the zip strips beside the lane; and the first row may run past the lane's near end
            // as far as the reach, as the game lets its own long weapons hang over the bag's edge.
            private readonly bool _fromFar;
            private readonly float _spill, _reach;
            private readonly List<GearRow> _rows = new();

            internal GearPocket(MatCategory? category, float left, float right, float near, float far)
                : this(category, left, right, near, far, -1, near)
            {
            }

            internal GearPocket(MatCategory? category, float left, float right, float near, float far, float spill, float reach)
            {
                Category = category;
                _left = left;
                _right = right;
                _near = near;
                _far = far;
                _lengthwise = far - near >= 1.5f * (right - left);
                _fromFar = spill >= 0;
                _spill = Math.Max(spill, 0);
                _reach = Math.Min(reach, near);
            }

            internal Vector2 Middle => new((_left + _right) / 2, (_near + _far) / 2);

            internal void Clear() => _rows.Clear();

            internal bool TryTake(GearPlace place)
            {
                float width = _right - _left + 0.001f, depth = _far - _near + 0.001f;
                var size = place.Size;
                var turned = _lengthwise ? size.x > size.y : size.x > width && size.y <= width;
                if (turned) size = new Vector2(size.y, size.x);
                // Only the first row may use the reach.
                if (_rows.Count <= 1) depth = _far - _reach + 0.001f;
                if (size.x > width + _spill || size.y > depth) return false;
                var rows = 0f;
                foreach (var row in _rows) rows += row.Depth + GearRowGap;
                var last = _rows.Count > 0 ? _rows[^1] : null;
                if (last != null && last.Width + GearGap + size.x <= width)
                {
                    if (rows - GearRowGap - last.Depth + Math.Max(last.Depth, size.y) > depth) return false;
                    last.Width += GearGap + size.x;
                    last.Depth = Math.Max(last.Depth, size.y);
                }
                else
                {
                    if (rows + size.y > (_rows.Count == 0 ? depth : _far - _near + 0.001f)) return false;
                    last = new GearRow { Width = size.x, Depth = size.y };
                    _rows.Add(last);
                }
                last.Places.Add(place);
                last.Height = Math.Max(last.Height, place.Height);
                place.Turned = turned;
                return true;
            }

            internal void Settle()
            {
                float rows = -GearRowGap, height = 0;
                foreach (var row in _rows)
                {
                    rows += row.Depth + GearRowGap;
                    height = Math.Max(height, row.Height);
                }
                var middle = Middle;
                var far = _fromFar ? _far : middle.y + rows / 2 - Lean(height, middle.y - GearEye.z, (_far - _near - rows) / 2);
                foreach (var row in _rows)
                {
                    var x = middle.x - row.Width / 2
                        - (_fromFar ? 0 : Lean(row.Height, middle.x - GearEye.x, (_right - _left - row.Width) / 2));
                    foreach (var place in row.Places)
                    {
                        var size = place.Lying;
                        place.Position = new Vector2(x + size.x / 2, far - row.Depth / 2);
                        x += size.x + GearGap;
                    }
                    far -= row.Depth + GearRowGap;
                }
            }

            // Half of how far the top of an item this tall appears to lean, within the room the pocket has left.
            private static float Lean(float height, float fromEye, float room)
            {
                room = Math.Max(room, 0);
                return Math.Clamp(height * fromEye / (2 * GearEye.y), -room, room);
            }
        }

        private sealed class GearRow
        {
            internal readonly List<GearPlace> Places = new();
            internal float Width, Depth, Height;
        }
    }
}
