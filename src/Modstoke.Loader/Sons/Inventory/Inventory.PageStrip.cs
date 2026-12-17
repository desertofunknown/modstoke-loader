// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using Modstoke.Loader;
using Modstoke.Localization;
using TheForest.Items.Inventory;
using TheForest.Utils;
using TMPro;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Modstoke.Sons
{
    // The page strip: while the open inventory has more than the game's own page, a plate at the top of the screen
    // names each page the mode key stops at, the open one lit and underlined, between caps for the two page keys. The
    // game's mode prompt only says "Toggle Mode", small at the foot of the bright bag, and not where the key goes.
    public static partial class Inventory
    {
        private static readonly List<int> StripPages = new(), StripShown = new();
        private static int _stripOpen = -1;

        // The pages in the order the mode key steps through them: the game's, each mod page the player carries
        // something of or has open, then the building page (numbered MatPageCount) while creative mode offers it.
        // Without a page, the inventory is shut and the strip goes.
        private static void ShowPageStrip(PlayerInventory inventory, GearPage page)
        {
            StripPages.Clear();
            var open = -1;
            if (page != null)
            {
                StripPages.Add(0);
                for (var at = 1; at < MatPageCount; at++)
                    if (at == _matPage || CarriesOnPage(inventory, at)) StripPages.Add(at);
                var building = page.Cutscene._inConstructionMaterialMode;
                if (building || page.Cutscene._allowConstructionMaterialMode) StripPages.Add(MatPageCount);
                open = building ? StripPages.Count - 1 : StripPages.IndexOf(_matPage);
            }
            if (open != _stripOpen || !SamePages())
            {
                _stripOpen = open;
                StripShown.Clear();
                StripShown.AddRange(StripPages);
                PageStrip.Set(PageNames(), open);
            }
            PageStrip.Tick(StripPages.Count > 1 && !LocalPlayer.IsInMidAction && HudComposer.Context == HudContext.Inventory);
        }

        private static bool SamePages()
        {
            if (StripPages.Count != StripShown.Count) return false;
            for (var index = 0; index < StripPages.Count; index++)
                if (StripPages[index] != StripShown[index]) return false;
            return true;
        }

        // The weapons pages are numbered only when more than one is carried.
        private static string[] PageNames()
        {
            var text = LocalizationStartup.Text;
            var weapons = 0;
            foreach (var at in StripPages)
                if (at >= 2 && at < MatPageCount) weapons++;
            var names = new string[StripPages.Count];
            for (int index = 0, weapon = 0; index < names.Length; index++)
            {
                var at = StripPages[index];
                names[index] = at == 0 ? text["hud.pages.items"] : at == 1 ? text["hud.pages.gear"]
                    : at == MatPageCount ? text["hud.pages.building"]
                    : weapons == 1 ? text["hud.pages.weapons"] : text.Get("hud.pages.weaponsNumbered", ("page", ++weapon));
            }
            return names;
        }

        private static class PageStrip
        {
            // Over the HUD's prompt labels, under Modstoke's screens.
            private const int SortingOrder = 111;
            // Design units on the front end's 860-unit screen height, as the HUD's other plates.
            private const float Top = 26f, Height = 40f, TagHeight = 22f, TextSize = 15f, Pad = 14f, Gap = 24f, Spill = 12f;
            private const float InSeconds = 0.14f;
            private static readonly List<(TextMeshProUGUI Label, RectTransform Under)> Tabs = new();
            private static string[] _names = Array.Empty<string>();
            private static GameObject _canvas;
            private static RectTransform _plate;
            private static CanvasGroup _group;
            private static KeyTag _back, _on;
            private static Glide _under;
            private static float _unit, _alpha;
            private static int _open, _screenHeight, _revision = -1;
            private static bool _contrast, _pad, _dirty;

            internal static void Set(string[] names, int open)
            {
                (_names, _open, _dirty) = (names, open, true);
            }

            internal static void Tick(bool shown)
            {
                if (!shown)
                {
                    if (_alpha <= 0f) return;
                    _alpha = 0f;
                    if (_canvas != null && _canvas) _canvas.SetActive(false);
                    return;
                }
                Measure();
                var pad = FrontInput.PadActive;
                if (_dirty || pad != _pad || InputBindings.Revision != _revision) Paint(pad);
                if (!_canvas.activeSelf) _canvas.SetActive(true);
                _alpha = Mathf.Min(1f, _alpha + Time.unscaledDeltaTime / InSeconds);
                _group.alpha = _alpha;
            }

            // Sized from the screen's height, and built again when that or the contrast changes.
            private static void Measure()
            {
                var height = Screen.height;
                if (_canvas != null && _canvas && height == _screenHeight && MenuKit.Contrast == _contrast) return;
                if (_canvas != null && _canvas) Object.Destroy(_canvas);
                (_screenHeight, _contrast) = (height, MenuKit.Contrast);
                var u = _unit = Math.Max(0.25f, height / FrontEnd.DesignHeight);
                _canvas = new GameObject("Modstoke Inventory Pages");
                Object.DontDestroyOnLoad(_canvas);
                var canvas = _canvas.AddComponent<Canvas>();
                canvas.renderMode = RenderMode.ScreenSpaceOverlay;
                canvas.sortingOrder = SortingOrder;
                _plate = MenuKit.Box(_canvas.transform, "Strip");
                _plate.anchorMin = _plate.anchorMax = _plate.pivot = new Vector2(0.5f, 1f);
                _plate.anchoredPosition = new Vector2(0, -Top * u);
                _group = _plate.gameObject.AddComponent<CanvasGroup>();
                _group.interactable = false;
                _group.blocksRaycasts = false;
                MenuKit.GlowBehind(_plate, Spill * u, 0.45f);
                MenuKit.Fill(MenuKit.Box(_plate, "Plate").Place(0, 0, 1, 1), Glyphs.Keycap, MenuKit.HudPlate);
                _under = new Glide(_plate, true);
                _back = new KeyTag(_plate, "Previous", TagHeight * u);
                _on = new KeyTag(_plate, "Next", TagHeight * u);
                Tabs.Clear();
                _alpha = 0f;
                _dirty = true;
            }

            private static void Paint(bool pad)
            {
                (_pad, _revision, _dirty) = (pad, InputBindings.Revision, false);
                var u = _unit;
                var culture = Languages.CultureOf(Languages.Current);
                var x = Pad * u;
                var back = PlaceTag(_back, PreviousPageKeybind, pad, x);
                if (back > 0) x += back + Pad * u;
                for (var index = 0; index < _names.Length; index++)
                {
                    if (index == Tabs.Count)
                    {
                        var made = MenuKit.Text(_plate, "Page", "", TextSize * u, true, MenuKit.Muted, TextAlignmentOptions.Center);
                        made.characterSpacing = 12;
                        Tabs.Add((made, MenuKit.Box(made.rectTransform, "Under").Place(0, 0, 1, 0, 0, 6 * u, 0, -9 * u)));
                    }
                    var label = Tabs[index].Label;
                    var name = _names[index].ToUpper(culture);
                    var width = label.GetPreferredValues(name).x + 2 * u;
                    label.gameObject.SetActive(true);
                    label.text = name;
                    label.color = index == _open ? MenuKit.Ink : MenuKit.Muted;
                    label.rectTransform.At(x, 0, width, Height * u);
                    x += width + Gap * u;
                }
                for (var index = _names.Length; index < Tabs.Count; index++) Tabs[index].Label.gameObject.SetActive(false);
                x -= Gap * u;
                var on = PlaceTag(_on, NextPageKeybind, pad, x + Pad * u);
                if (on > 0) x += Pad * u + on;
                _plate.sizeDelta = new Vector2(x + Pad * u, Height * u);
                _under.Target(_open >= 0 && _open < _names.Length ? Tabs[_open].Under : null, _alpha <= 0f);
            }

            // A page key's cap at x as the device in hand has it bound, and its width; none for a side left unbound.
            private static float PlaceTag(KeyTag tag, string id, bool pad, float x)
            {
                if (!InputBindings.TryGetKeybind(id, out var keybind) || !keybind.Enabled) tag.Set("", pad);
                else if (!pad) tag.Set(InputGlyphs.Name(keybind.Key), false);
                else if (keybind.Pad.IsNone || keybind.Pad.IsChord) tag.Set(InputGlyphs.Name(keybind.Pad), false);
                else tag.Set(InputGlyphs.IconName(keybind.Pad.First.Value), true, InputGlyphs.Name(keybind.Pad));
                if (!tag.Rect.gameObject.activeSelf) return 0f;
                var size = tag.Size;
                tag.Rect.At(x, (Height * _unit - size.y) / 2, size.x, size.y);
                return size.x;
            }
        }
    }
}
