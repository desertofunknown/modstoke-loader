// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using Sons.Gui;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Modstoke.Loader
{
    /// <summary>
    /// The root canvases drawn flat over the screen: the game's HUD, hints, subtitles, chat, notices and pause panel,
    /// and mods' overlays. Modstoke's own full-screen surfaces sort at the front end's order or above and are left alone.
    /// </summary>
    internal static class ScreenCanvases
    {
        /// <summary>The front end's sorting order; the mods menu, loading view, screen host and console draw above it.</summary>
        internal const int FrontEndOrder = 4500;

        // An overlay canvas is put out of view by sending it to a display the game never uses rather than switching it
        // off: switching a canvas off and on has every graphic under it register with it again, which took 3-5 ms of
        // each photo mode opening and closing for the game's HUD.
        private const int NoDisplay = 7;

        /// <summary>
        /// Puts every shown root screen canvas sorting at or below <paramref name="topOrder"/> out of view, except the front
        /// end and the game's modal dialogs, and hands each to <paramref name="hidden"/>. Nothing is deactivated, so the
        /// game's own scripts keep running.
        /// </summary>
        internal static void HideBelow(int topOrder, Action<HiddenCanvas> hidden)
        {
            var own = FrontEnd.Canvas();
            Transform modal = null;
            try
            {
                var manager = ModalDialogManager._instance;
                if (manager != null && manager) modal = manager.transform;
            }
            catch (Exception)
            {
                // Then no dialog needs keeping.
            }
            // Most canvases in a world are world-space ones, so that is asked first: each answer is a call into the game.
            foreach (var canvas in Object.FindObjectsOfType<Canvas>())
            {
                if (!Live(canvas)) continue;
                var mode = canvas.renderMode;
                if (mode == RenderMode.WorldSpace || !canvas.isRootCanvas || !canvas.enabled) continue;
                var overlay = mode == RenderMode.ScreenSpaceOverlay;
                if (overlay && canvas.targetDisplay == NoDisplay) continue;
                var transform = canvas.transform;
                if (transform.Pointer == own.Pointer || canvas.sortingOrder > topOrder) continue;
                // The dialogs' own canvas sits under the manager; a canvas holding the manager would hold them too.
                if (modal != null && modal && (transform.IsChildOf(modal) || modal.IsChildOf(transform))) continue;
                var away = new HiddenCanvas(canvas, overlay ? canvas.targetDisplay : -1);
                away.Hold();
                hidden(away);
            }
        }

        internal static bool Live(Object value) => value is not null && !value.WasCollected && value.m_CachedPtr != IntPtr.Zero;

        /// <summary>
        /// A screen canvas put out of view: an overlay sent to a display that is never shown, any other switched off.
        /// It comes back only while it is still as it was left.
        /// </summary>
        internal readonly struct HiddenCanvas
        {
            private readonly int _display;

            internal HiddenCanvas(Canvas canvas, int display)
            {
                Canvas = canvas;
                _display = display;
            }

            internal Canvas Canvas { get; }

            /// <summary>Puts it out of view, again where the game has brought it back.</summary>
            internal void Hold()
            {
                if (_display < 0)
                {
                    if (Canvas.enabled) Canvas.enabled = false;
                }
                else if (Canvas.targetDisplay != NoDisplay) Canvas.targetDisplay = NoDisplay;
            }

            internal void Restore()
            {
                if (!Live(Canvas)) return;
                if (_display < 0)
                {
                    if (!Canvas.enabled) Canvas.enabled = true;
                }
                else if (Canvas.targetDisplay == NoDisplay) Canvas.targetDisplay = _display;
            }
        }
    }

    /// <summary>
    /// Keeps the game's HUD off the screen while the mods menu is open over the world, where hint popups, the minimap
    /// and notices would otherwise read through its veil. Only canvases it put away are put back, and only while
    /// they are still away.
    /// </summary>
    internal static class MenuHudHold
    {
        private const float SweepSeconds = 0.5f;
        private static readonly List<ScreenCanvases.HiddenCanvas> Held = new();
        private static readonly Action<ScreenCanvases.HiddenCanvas> Hold = Held.Add;
        private static bool _active;
        private static float _nextSweep;

        internal static void Begin()
        {
            _active = true;
            Sweep();
        }

        /// <summary>Catches canvases that appear, and ones the game brings back, while the menu stays open.</summary>
        internal static void Tick()
        {
            if (!_active) return;
            for (var i = Held.Count - 1; i >= 0; i--)
            {
                var held = Held[i];
                if (!ScreenCanvases.Live(held.Canvas)) Held.RemoveAt(i);
                else held.Hold();
            }
            if (Time.unscaledTime >= _nextSweep) Sweep();
        }

        internal static void End()
        {
            if (!_active) return;
            _active = false;
            foreach (var held in Held) held.Restore();
            Held.Clear();
        }

        private static void Sweep()
        {
            _nextSweep = Time.unscaledTime + SweepSeconds;
            try
            {
                ScreenCanvases.HideBelow(ScreenCanvases.FrontEndOrder, Hold);
            }
            catch (Exception error)
            {
                // The menu still works over a visible HUD, so what was held goes back until it next opens.
                End();
                RuntimeEntryPoint.LogSource?.LogWarning("The mods menu could not put the game's HUD away: " + error.Message);
            }
        }
    }
}
