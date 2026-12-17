// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System.Collections.Generic;
using Modstoke.Loader;
using TheForest.Items.Inventory;
using TheForest.Utils;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace Modstoke.Sons.Gameplay;

// What a hovered mod item is and a tracked item's condition, right under the game's item info in the inventory. The
// game's panel has room for a name and its click hints; its description box, which the game never fills, holds two
// short lines and runs under the hints, so a mod item's description is read here instead, wrapped at the plate's width.
// The condition is the keeping mod's line, a bar with the share mending can no longer reach drawn darker, the quality as
// pips, and the keeping mod's band word on a bone chip when it gives one. The plate sits beside the info panel rather
// than inside it, so it never joins the panel's own layout, and it follows the panel to wherever the panel moves. The
// inventory is looked at ten times a second; only while it is open is the hovered item read, every frame. Nothing is
// rebuilt unless the item or its state changed.
internal static class ConditionPlate
{
    private const float Height = 46f, Inset = 14f, Gap = 4f, EdgeWidth = 2f, LineSize = 17f, ChipSize = 12f, ChipHeight = 20f, Pip = 7f,
        PipGap = 3f, TrackHeight = 5f, CheckSeconds = 0.1f, AboutSize = 15f, AboutPad = 9f, AboutWidth = 380f, TitleSmallest = 14f;
    private const int Pips = 4;
    private static readonly Color PlateColor = MenuKit.Hex(0x050606, 0.78f);
    private static readonly Dictionary<int, string> Abouts = new();
    private static RectTransform _plate, _root, _condition, _fill, _cap, _chip;
    private static Image _fillImage;
    private static Image[] _pips;
    private static TextMeshProUGUI _line, _band, _about;
    private static System.IntPtr _builtFor, _titleFor;
    private static int _itemId;
    private static ItemConditionState _state;
    private static Vector3 _placedAt;
    private static float _placedWidth = -1, _contentWidth, _nextCheck;
    private static bool _inventoryOpen, _stopped, _tracked, _content;
    // The item and state the keeping mod's text last failed for, so a throwing mod is asked again only when they change.
    private static (int ItemId, ItemConditionState State) _failed;

    /// <summary>The description shown under the item info for a mod item, in place of the game panel's own box.</summary>
    internal static void Describe(int itemId, string about)
    {
        if (string.IsNullOrWhiteSpace(about)) Abouts.Remove(itemId);
        else Abouts[itemId] = about.Trim();
    }

    internal static void Tick()
    {
        if (_stopped || !GameRuntime.IsWorldLoaded)
        {
            if (!GameRuntime.IsWorldLoaded) _stopped = false;
            Hide();
            return;
        }
        var now = Time.unscaledTime;
        if (now >= _nextCheck)
        {
            _nextCheck = now + CheckSeconds;
            var inventory = LocalPlayer._Inventory_k__BackingField;
            _inventoryOpen = Toast.Alive(inventory) && inventory._currentView == PlayerInventory.PlayerViews.Inventory;
        }
        var hud = _inventoryOpen ? HudGui._instance : null;
        var view = Toast.Alive(hud) ? hud._inventoryItemInfoView : null;
        var root = view?._root;
        if (!Toast.Alive(root) || !root.activeInHierarchy)
        {
            Hide();
            return;
        }
        if (root.Pointer != _titleFor) FitTitle(root, view._title);
        var hovered = hud._hoveredItemInstance;
        var sessionId = hovered is { WasCollected: false } ? hovered._itemID : 0;
        Abouts.TryGetValue(sessionId, out var about);
        // The record and the mod's text are the game weapon's, also when its replacement is the one hovered.
        var itemId = sessionId != 0 ? WeaponItems.GameIdOf(sessionId) : 0;
        var text = ItemCondition.PlateText;
        ItemConditionState state = default;
        var tracked = text != null && itemId != 0 && ItemCondition.IsTracked(itemId) && ItemCondition.TryReadLocal(itemId, out state)
            && _failed != (itemId, state);
        if (!tracked && about == null)
        {
            Hide();
            return;
        }
        if (!Toast.Alive(_plate) || _builtFor != root.Pointer)
        {
            Build(root.GetComponent<RectTransform>());
            _itemId = 0;
        }
        if (sessionId != _itemId || tracked != _tracked || tracked && state != _state)
        {
            (_itemId, _tracked, _state) = (sessionId, tracked, state);
            string line = null, band = null;
            if (tracked)
            {
                try { (line, band) = text(itemId, state); }
                catch (System.Exception error)
                {
                    _failed = (itemId, state);
                    GameplayRuntime.ReportHandler("item condition plate text", error);
                }
            }
            _content = Show(line, band, state, about);
        }
        if (!_content)
        {
            if (_plate.gameObject.activeSelf) _plate.gameObject.SetActive(false);
            return;
        }
        if (!_plate.gameObject.activeSelf) _plate.gameObject.SetActive(true);
        Follow();
    }

    // Something about the inventory's panel broke the plate: it stays down until the next world, hidden next frame.
    internal static void Stop() => _stopped = true;

    private static void Hide()
    {
        if (Toast.Alive(_plate) && _plate.gameObject.activeSelf) _plate.gameObject.SetActive(false);
        _itemId = 0;
    }

    // The game's name box is one short line, and a longer name wraps onto the line under it, over the panel's other
    // text; a name keeps to its line and shrinks to fit instead.
    private static void FitTitle(GameObject root, TMP_Text title)
    {
        _titleFor = root.Pointer;
        if (!Toast.Alive(title)) return;
        title.enableWordWrapping = false;
        title.enableAutoSizing = true;
        title.fontSizeMin = Mathf.Min(title.fontSizeMin, TitleSmallest);
    }

    private static void Build(RectTransform root)
    {
        if (Toast.Alive(_plate)) Object.Destroy(_plate.gameObject);
        _root = root;
        _builtFor = root.gameObject.Pointer;
        _placedWidth = -1;
        _plate = MenuKit.Box(root.parent, "Modstoke Condition");
        _plate.SetSiblingIndex(root.GetSiblingIndex() + 1);
        _plate.anchorMin = _plate.anchorMax = new Vector2(0.5f, 0.5f);
        _plate.pivot = new Vector2(0, 1);
        MenuKit.Fill(_plate, null, PlateColor);
        MenuKit.Fill(MenuKit.Box(_plate, "Edge").Place(0, 0, 0, 1, 0, 0, -EdgeWidth), null, MenuKit.Accent);
        _condition = MenuKit.Box(_plate, "Condition").Strip(0, Height);
        _line = MenuKit.Text(_condition, "Line", "", LineSize, true, MenuKit.Ink);
        _line.rectTransform.Strip(6, 24, Inset, Inset);
        _chip = MenuKit.Box(_condition, "Band").AtRight(Inset - 4, 8, ChipHeight * 4, ChipHeight);
        MenuKit.Fill(_chip, null, MenuKit.Plate);
        _band = MenuKit.Text(_chip, "Text", "", ChipSize, true, MenuKit.OnPlate, TextAlignmentOptions.Center);
        _band.rectTransform.Place(0, 0, 1, 1);
        // Dark letters on the bone chip take the plate's heavier face, as the front end's focus plate does.
        MenuKit.PlateFace(_band, true);
        var pipsWidth = Pips * Pip + (Pips - 1) * PipGap;
        var track = MenuKit.Box(_condition, "Track").Strip(Height - 10 - TrackHeight, TrackHeight, Inset, Inset + pipsWidth + 10);
        MenuKit.Fill(track, null, MenuKit.BarOff);
        _cap = MenuKit.Box(track, "Out of reach");
        MenuKit.Fill(_cap, null, MenuKit.Hex(0x050606, 0.85f));
        _fill = MenuKit.Box(track, "Fill");
        _fillImage = MenuKit.Fill(_fill, null, MenuKit.Ink);
        _pips = new Image[Pips];
        for (var i = 0; i < Pips; i++)
            _pips[i] = MenuKit.Fill(MenuKit.Box(_condition, "Pip " + i).AtRight(Inset + (Pips - 1 - i) * (Pip + PipGap), Height - 11 - Pip + 1,
                Pip, Pip), null, MenuKit.BarOff);
        _about = MenuKit.Text(_plate, "About", "", AboutSize, false, MenuKit.Soft, TextAlignmentOptions.TopLeft);
        _about.enableWordWrapping = true;
    }

    // False when there is nothing to show: no condition line and no description.
    private static bool Show(string line, string band, in ItemConditionState state, string about)
    {
        var condition = line != null;
        _condition.gameObject.SetActive(condition);
        _about.gameObject.SetActive(about != null);
        _about.text = about ?? "";
        _contentWidth = about != null ? AboutWidth : 0;
        _placedWidth = -1;
        if (!condition) return about != null;
        _line.text = line;
        var chip = !string.IsNullOrEmpty(band);
        _chip.gameObject.SetActive(chip);
        if (chip)
        {
            _band.text = band;
            _chip.sizeDelta = new Vector2(MenuKit.TagWidth(_band, band, ChipHeight), ChipHeight);
        }
        var chipRoom = chip ? _chip.sizeDelta.x + 8 : 0;
        _line.rectTransform.offsetMax = new Vector2(-(Inset + chipRoom), _line.rectTransform.offsetMax.y);
        // The info panel can be narrower than a long line in some languages; the plate then grows to fit its line,
        // its chip and the pips under them, so nothing is drawn over the line.
        var pipsWidth = Pips * Pip + (Pips - 1) * PipGap;
        _contentWidth = Mathf.Max(_contentWidth, Inset + _line.GetPreferredValues(line).x + chipRoom + Inset,
            Inset + 40 + 10 + pipsWidth + Inset);
        _fill.Place(0, 0, Mathf.Clamp01(state.Condition), 1);
        _cap.Place(Mathf.Clamp01(state.Maximum), 0, 1, 1);
        _fillImage.color = state.Band switch
        {
            ConditionBand.Sound => MenuKit.Ink,
            ConditionBand.Worn => MenuKit.Amber,
            _ => MenuKit.Red
        };
        for (var i = 0; i < Pips; i++) _pips[i].color = i <= (int)state.Quality ? MenuKit.Ink : MenuKit.BarOff;
        return true;
    }

    // Top-left corner under the panel's bottom-left, as wide as the panel or its own content if that is wider, and as
    // tall as the condition and the description wrapped at that width; written only when the panel moved or the content
    // changed.
    private static void Follow()
    {
        var rect = _root.rect;
        var corner = _root.TransformPoint(new Vector3(rect.xMin, rect.yMin, 0));
        var width = Mathf.Max(rect.width * _root.localScale.x, _contentWidth);
        if (corner == _placedAt && width == _placedWidth) return;
        _placedAt = corner;
        _placedWidth = width;
        var height = _condition.gameObject.activeSelf ? Height : 0f;
        if (_about.gameObject.activeSelf)
        {
            var top = height > 0 ? height + 2 : AboutPad;
            var lines = _about.GetPreferredValues(_about.text, width - 2 * Inset, 0).y;
            _about.rectTransform.Strip(top, lines, Inset, Inset);
            height = top + lines + AboutPad;
        }
        _plate.position = corner;
        _plate.anchoredPosition += new Vector2(0, -Gap);
        _plate.sizeDelta = new Vector2(width, height);
    }
}
