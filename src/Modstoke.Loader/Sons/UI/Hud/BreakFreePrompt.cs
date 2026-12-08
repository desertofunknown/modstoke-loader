// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using Modstoke.Localization;
using Modstoke.Sons;
using TMPro;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Modstoke.Loader
{
    /// <summary>
    /// The prompt while a first death's wake-up waits for the player to break free. The game wants its Open input held
    /// and draws its own prompt inside the dark wake-up scene, where nobody sees it; this one sits low in the middle of
    /// the screen with the bound key or button, and its line fills as the hold goes on.
    /// </summary>
    internal static class BreakFreePrompt
    {
        // With the HUD's other plates, under the front end's 4500.
        private const int SortingOrder = 130;
        // Design units on the front end's 860-unit screen height.
        private const float Above = 132, Height = 46, Pad = 16, Key = 26, Gap = 12, Track = 3, Inset = 7, FadeSeconds = 0.18f;
        private static readonly Color Plate = MenuKit.Hex(0x050606, MenuKit.Deep(0.84f));
        private static GameObject _canvas;
        private static RectTransform _root, _fill;
        private static CanvasGroup _group;
        private static KeyTag _key;
        private static TextMeshProUGUI _text;
        private static float _alpha, _drawnAlpha = -1f, _drawnFill = -1f, _unit, _last, _nextMeasure;
        private static int _screenHeight;
        private static string _shownPath, _shownText;
        private static bool _failed, _shown, _shownPad;

        internal static void Tick()
        {
            if (_failed || GameBuild.IsDedicatedServer) return;
            var now = Time.unscaledTime;
            var dt = Math.Min(now - _last, 0.1f);
            _last = now;
            var wanted = DeathWakeup.BreakOutWaiting && FrontEnd.Enabled && GameRuntime.IsWorldLoaded && !PauseHost.Open;
            if (!wanted && _alpha <= 0f) return;
            try
            {
                Measure(now);
                _alpha = VoiceBars.Step(_alpha, wanted ? 1f : 0f, dt / FadeSeconds);
                Show(_alpha > 0f);
                if (!_shown) return;
                if (_alpha != _drawnAlpha) _group.alpha = _drawnAlpha = _alpha;
                if (!wanted) return;
                Paint();
                var fill = DeathWakeup.HoldProgress;
                if (fill != _drawnFill) _fill.anchorMax = new Vector2(_drawnFill = fill, 1);
            }
            catch (Exception error)
            {
                _failed = true;
                RuntimeEntryPoint.LogSource?.LogWarning("The break-free prompt stopped: " + error);
                if (_canvas != null && _canvas) Object.Destroy(_canvas);
            }
        }

        // The key follows the device in hand, and a binding changed in the options shows at once.
        private static void Paint()
        {
            var pad = global::Sons.Input.InputSystem.IsGamePad;
            var path = DeathWakeup.BreakOutPath(pad);
            var text = LocalizationStartup.Text["hud.breakFree"].ToUpper(Languages.CultureOf(Languages.Current));
            if (path == _shownPath && pad == _shownPad && text == _shownText) return;
            _shownPath = path;
            _shownPad = pad;
            _shownText = text;
            var u = _unit;
            var x = Pad * u;
            var height = (Height - Inset) * u;
            if (path.Length != 0)
            {
                var look = BindingNames.Look(path);
                _key.Set(look.Glyph ?? look.Text, pad, look.Text);
                var size = _key.Size;
                _key.Rect.At(x, (height - size.y) / 2, size.x, size.y);
                x += size.x + Gap * u;
            }
            else _key.Set("", pad);
            _text.text = text;
            var width = _text.GetPreferredValues(text).x + 2 * u;
            _text.rectTransform.At(x, 0, width, height);
            _root.sizeDelta = new Vector2(x + width + Pad * u, Height * u);
        }

        // Sized from the screen's height as the HUD's other plates are, and built again when that changes.
        private static void Measure(float now)
        {
            if (_root is not null && now < _nextMeasure) return;
            _nextMeasure = now + 1f;
            var height = Screen.height;
            if (_root is not null && _root && height == _screenHeight) return;
            if (_canvas == null || !_canvas)
            {
                _canvas = new GameObject("Modstoke Break Free");
                Object.DontDestroyOnLoad(_canvas);
                var canvas = _canvas.AddComponent<Canvas>();
                canvas.renderMode = RenderMode.ScreenSpaceOverlay;
                canvas.sortingOrder = SortingOrder;
            }
            if (_root is not null && _root) Object.Destroy(_root.gameObject);
            _screenHeight = height;
            var u = _unit = Math.Max(0.25f, height / FrontEnd.DesignHeight);
            _root = MenuKit.Box(_canvas.transform, "Prompt");
            _root.anchorMin = _root.anchorMax = _root.pivot = new Vector2(0.5f, 0);
            _root.anchoredPosition = new Vector2(0, Above * u);
            _root.sizeDelta = new Vector2(Pad * 2 * u, Height * u);
            _group = _root.gameObject.AddComponent<CanvasGroup>();
            MenuKit.GlowBehind(_root, 18 * u, 0.5f);
            MenuKit.Fill(MenuKit.Box(_root, "Plate").Place(0, 0, 1, 1), Glyphs.Keycap, Plate);
            _key = new KeyTag(_root, "Key", Key * u);
            _text = MenuKit.Text(_root, "Text", "", 15 * u, true, MenuKit.Ink);
            _text.characterSpacing = 14;
            var track = MenuKit.Box(_root, "Track").Place(0, 0, 1, 0, Pad * u, Inset * u, Pad * u, -(Inset + Track) * u);
            MenuKit.Fill(track, null, MenuKit.Line);
            _fill = MenuKit.Box(track, "Fill").Place(0, 0, 0, 1);
            MenuKit.Fill(_fill, null, MenuKit.Ink);
            _drawnAlpha = _drawnFill = -1f;
            _shownPath = _shownText = null;
            _shown = true;
        }

        private static void Show(bool shown)
        {
            if (shown == _shown) return;
            _shown = shown;
            _root.gameObject.SetActive(shown);
        }
    }
}
