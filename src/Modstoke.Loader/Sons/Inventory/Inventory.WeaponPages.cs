// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using Modstoke.Loader;
using global::Sons.Gui;
using TheForest.Items.Inventory;
using TMPro;
using TheForest.Utils;
using UnityEngine;
using UnityEngine.InputSystem.LowLevel;
using UnityEngine.UI;

namespace Modstoke.Sons
{
    /// <summary>The order mod weapons are laid out in: each kind in item id order, one kind after the other.</summary>
    internal enum WeaponShelf
    {
        Ranged,
        Melee,
        Thrown,
        Ammunition
    }

    // The weapons pages: the roll bag once more, with the game's items and the other mod gear put away, for the
    // weapons mods add. A page is the bag's long columns as lanes, a weapon lying along each at its real length with
    // its far end in line with the others, and the flaps for what is small: sidearms, grenades, cartridges. When a
    // page is full the next weapon starts another, so the arsenal is as many pages as it needs, and the mode key
    // passes over a page the player carries nothing of. The two page keybinds step back and forth through them.
    public static partial class Inventory
    {
        private const int MaximumWeaponPages = 12;
        // Up to this size either way a weapon is tried in the flaps before a lane.
        private const float SmallWeapon = 0.3f;
        private const string PreviousPageKeybind = "modstoke.loader.inventory.page.previous";
        private const string NextPageKeybind = "modstoke.loader.inventory.page.next";
        private static readonly Vector3 WaitingOffset = new(400, -60, 0);

        // The lanes of one page in the bag's layout space, in the order they fill: left, right, near and far edge of
        // the fabric, how far one weapon alone may lie over the zip strips beside its lane, and how near the first
        // weapon in the lane may reach. Right of the crafting mat first, as the game lays its own axes and blades,
        // then the two pocket columns left of it and the open panel beyond them, where the fabric runs on towards
        // the player and the longest weapons lie whole. Past the other lanes' near ends is the ground or a flap.
        private static readonly float[][] WeaponLanes =
        {
            new[] { 0.647f, 0.885f, 1.020f, 1.980f, 0.10f, 0.620f },
            new[] { 1.012f, 1.248f, 1.020f, 1.980f, 0.10f, 0.880f },
            new[] { 1.374f, 1.588f, 1.020f, 1.980f, 0.10f, 0.880f },
            new[] { 1.714f, 1.935f, 1.020f, 1.980f, 0.10f, 0.880f },
            new[] { 2.082f, 2.303f, 1.020f, 1.980f, 0.05f, 0.880f },
            new[] { -0.881f, -0.625f, 1.010f, 1.980f, 0.10f, 0.620f },
            new[] { -1.268f, -1.015f, 1.010f, 1.980f, 0.10f, 0.620f },
            new[] { -1.780f, -1.395f, 0.500f, 1.980f, 0.03f, 0.500f },
            new[] { -2.110f, -1.860f, 0.550f, 1.600f, 0.02f, 0.550f },
        };

        // The pockets above the crafting mat and the two lower flaps, as on the gear page.
        private static readonly float[][] WeaponFlaps =
        {
            new[] { -0.496f, -0.235f, 1.490f, 1.930f },
            new[] { -0.111f, 0.138f, 1.490f, 1.930f },
            new[] { 0.264f, 0.526f, 1.490f, 1.930f },
            new[] { -0.520f, -0.274f, 0.687f, 0.918f },
            new[] { -0.233f, -0.039f, 0.687f, 0.918f },
            new[] { 0.045f, 0.243f, 0.687f, 0.918f },
            new[] { 0.287f, 0.520f, 0.687f, 0.890f },
            new[] { -0.520f, -0.274f, 0.345f, 0.576f },
            new[] { -0.233f, -0.039f, 0.345f, 0.576f },
            new[] { 0.045f, 0.243f, 0.345f, 0.576f },
            new[] { 0.287f, 0.520f, 0.345f, 0.576f },
            new[] { 1.200f, 1.451f, 0.585f, 0.858f },
            new[] { 1.490f, 1.693f, 0.585f, 0.858f },
            new[] { 1.735f, 1.951f, 0.585f, 0.858f },
            new[] { 1.990f, 2.220f, 0.585f, 0.858f },
        };

        private static readonly List<GearPocket[]> WeaponPagePockets = new();
        private static bool _pageKeybindsAttempted, _weaponsFullLogged;
        private static TMP_Text _modeLabel;
        // The mode prompt's text as the game wrote it, and as it stands with the page count after it.
        private static string _modeText, _modeCounted;

        /// <summary>The longest a weapon can lie on a weapons page; a longer one is drawn smaller to fit.</summary>
        internal static float LongestWeaponPlace
        {
            get
            {
                var longest = 0f;
                foreach (var lane in WeaponLanes) longest = Math.Max(longest, lane[3] - lane[5]);
                return longest;
            }
        }

        /// <summary>How many pages the open inventory can be turned to: the game's, mod gear and the weapons pages.</summary>
        internal static int MatPageCount => 2 + WeaponPagePockets.Count;

        /// <summary>Turns the open inventory to a page by number: 0 the game's, 1 mod gear, 2 and up the weapons pages.</summary>
        internal static bool TrySetMatPage(int matPage)
        {
            if (matPage < 0 || matPage >= MatPageCount || !TryGetCurrentInventory(out var inventory, out _)
                || inventory._currentView != PlayerInventory.PlayerViews.Inventory
                || !GearPages.TryGetValue(inventory.Pointer, out var page)
                || !InventoryLayout.Live(page.Root) || !InventoryLayout.Live(page.Container))
                return false;
            // Even onto the page it holds: the game may have switched its own items on under it.
            ShowMatPage(page, matPage);
            return true;
        }

        /// <summary>Whether the transform lies on the inventory's mod gear page or on one of its weapons pages.</summary>
        internal static bool OnModPage(PlayerInventory inventory, Transform transform)
        {
            if (inventory is null || !GearPages.TryGetValue(inventory.Pointer, out var page) || !InventoryLayout.Live(transform))
                return false;
            if (InventoryLayout.Live(page.Root) && transform.IsChildOf(page.Root.transform)) return true;
            foreach (var root in page.Weapons)
                if (InventoryLayout.Live(root) && transform.IsChildOf(root.transform)) return true;
            return InventoryLayout.Live(page.Waiting) && transform.IsChildOf(page.Waiting.transform);
        }

        private static GearPocket[] NewWeaponPockets()
        {
            var pockets = new GearPocket[WeaponLanes.Length + WeaponFlaps.Length];
            for (var index = 0; index < WeaponLanes.Length; index++)
            {
                var lane = WeaponLanes[index];
                pockets[index] = new GearPocket(MatCategory.Weapon, lane[0], lane[1], lane[2], lane[3], lane[4], lane[5]);
            }
            for (var index = 0; index < WeaponFlaps.Length; index++)
            {
                var flap = WeaponFlaps[index];
                pockets[WeaponLanes.Length + index] = new GearPocket(null, flap[0], flap[1], flap[2], flap[3]);
            }
            return pockets;
        }

        // The first page with room, so a set of mods always lays its weapons out the same way. A small weapon looks
        // in the flaps first and a long one in the lanes; either takes the other when its own kind is full.
        private static void TakeWeaponPocket(GearPlace place)
        {
            var small = Math.Max(place.Size.x, place.Size.y) <= SmallWeapon;
            for (var index = 0; index < MaximumWeaponPages; index++)
            {
                if (index == WeaponPagePockets.Count) WeaponPagePockets.Add(NewWeaponPockets());
                var pockets = WeaponPagePockets[index];
                for (var pass = 0; pass < 2; pass++)
                    foreach (var pocket in pockets)
                    {
                        if ((pocket.Category is null) != (small == (pass == 0)) || !pocket.TryTake(place)) continue;
                        place.Page = index + 1;
                        return;
                    }
            }
            place.Page = 1;
            place.Turned = true;
            place.Position = WeaponPagePockets[0][0].Middle;
            if (_weaponsFullLogged) return;
            _weaponsFullLogged = true;
            RuntimeEntryPoint.LogSource?.LogWarning("The weapons pages have no place for item " + place.ItemId + " ("
                + (place.Size.x * 1000).ToString("F0") + " by " + (place.Size.y * 1000).ToString("F0")
                + " mm); it and any like it overlap the first weapon.");
        }

        private static GameObject WeaponsRoot(GearPage page, int weaponsPage)
        {
            while (page.Weapons.Count < weaponsPage)
            {
                // A sibling of the game's groups and of the gear page, so one page shows at a time.
                var root = new GameObject("Mod weapons page " + (page.Weapons.Count + 1));
                root.SetActive(false);
                root.layer = page.Root.layer;
                root.transform.SetParent(page.Root.transform.parent, false);
                root.transform.localPosition = page.Root.transform.localPosition;
                root.transform.localRotation = page.Root.transform.localRotation;
                root.transform.localScale = page.Root.transform.localScale;
                page.Weapons.Add(root);
            }
            return page.Weapons[weaponsPage - 1];
        }

        // The next page from this one, in the direction given, that the player carries something of; 0 when none.
        private static int NextMatPage(PlayerInventory inventory, int from, int step)
        {
            for (var at = from + step; at >= 1 && at < MatPageCount; at += step)
                if (CarriesOnPage(inventory, at)) return at;
            return 0;
        }

        // The game's prompt for the mode key says "Toggle Mode" and no more, which was enough for two pages. With
        // more to step through it also says which of them is open: "2 / 4", counting the pages the key stops at.
        private static void CountModePages(PlayerInventory inventory, GearPage page)
        {
            var count = "";
            if (page != null)
            {
                int pages = 1, open = 1;
                for (var at = 1; at < MatPageCount; at++)
                {
                    if (!CarriesOnPage(inventory, at) && at != _matPage) continue;
                    pages++;
                    if (at <= _matPage) open = pages;
                }
                if (page.Cutscene._allowConstructionMaterialMode) pages++;
                if (page.Cutscene._inConstructionMaterialMode) open = pages;
                if (pages > 2) count = "   " + open + " / " + pages;
            }
            if (!InventoryLayout.Live(_modeLabel))
            {
                if (count.Length == 0) return;
                var manager = UiManager._instance;
                var prompt = InventoryLayout.Live(manager) ? manager.FindElement(ModePrompt, null) : null;
                if (prompt == null) return;
                // The element shows its target, or a copy of it from its pool.
                var target = prompt._target;
                var pooled = prompt._pooledElements;
                for (var index = 0; pooled != null && index < pooled.Count; index++)
                    if (pooled[index] != null && InventoryLayout.Live(pooled[index]._target) && pooled[index]._target.activeInHierarchy) target = pooled[index]._target;
                // The key's own text comes first in the prompt; the words follow it.
                var texts = InventoryLayout.Live(target) ? target.GetComponentsInChildren<TMP_Text>(true) : null;
                _modeLabel = texts != null && texts.Length > 0 ? texts[texts.Length - 1] : null;
                if (!InventoryLayout.Live(_modeLabel)) return;
                _modeText = _modeCounted = null;
            }
            // Whatever is there that this did not write is the game's own, in the language it now speaks.
            var current = _modeLabel.text;
            if (current != _modeCounted) _modeText = current;
            var wanted = _modeText + count;
            if (current != wanted)
            {
                _modeLabel.text = wanted;
                // The prompt lays the key and the words out side by side and has to make room for the longer text.
                var row = _modeLabel.transform.parent;
                if (InventoryLayout.Live(row)) LayoutRebuilder.MarkLayoutForRebuild(row.Cast<RectTransform>());
            }
            _modeCounted = wanted;
        }

        private static void EnsurePageKeybinds()
        {
            if (_pageKeybindsAttempted) return;
            _pageKeybindsAttempted = true;
            // The mode key steps forward through every page; these two step both ways and pass the building page by.
            // The bumpers are free in the inventory, and turn pages in the game's own menus.
            InputBindings.TryRegisterKeybind(PreviousPageKeybind, "Previous inventory page", "Modstoke Loader", KeyCode.PageUp,
                new PadBinding(GamepadButton.LeftShoulder), InputContexts.InWorld, false,
                "Turn the open inventory back a page: mod weapons, mod gear, the game's items.");
            InputBindings.TryRegisterKeybind(NextPageKeybind, "Next inventory page", "Modstoke Loader", KeyCode.PageDown,
                new PadBinding(GamepadButton.RightShoulder), InputContexts.InWorld, false,
                "Turn the open inventory on a page: the game's items, mod gear, mod weapons.");
        }

        private static void TickPageKeys(PlayerInventory inventory, GearPage page)
        {
            EnsurePageKeybinds();
            if (LocalPlayer.IsInMidAction || page.Cutscene._inConstructionMaterialMode) return;
            var step = InputBindings.ReadState(NextPageKeybind).Pressed ? 1
                : InputBindings.ReadState(PreviousPageKeybind).Pressed ? -1 : 0;
            if (step == 0) return;
            // Back from the game's page is the last page carried; on from the last is the game's page again.
            var next = NextMatPage(inventory, step < 0 && _matPage == 0 ? MatPageCount : _matPage, step);
            if (next != _matPage) ShowMatPage(page, next);
        }
    }
}
