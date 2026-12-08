// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using Modstoke.Sons;
using Sons.Gui;
using TheForest.Utils;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace Modstoke.Loader
{
    /// <summary>
    /// Clears the frame for photo mode: the pause menu's blur fades out, the game's screen-space canvases
    /// (subtitles, chat, notices, the pause panel and any mod's overlay) are put out of view without deactivating
    /// anything, the low-health and drowning tints can be held back, and online the name tags go. Every change
    /// is recorded in the session's undo log and put back only where it is still as photo mode left it.
    /// </summary>
    internal sealed class PhotoUiHider
    {
        private const float FadeSeconds = 0.3f, SweepSeconds = 0.5f;
        // The world's low-health and drowning tints, found once while its loading screen still covers it: the search walks
        // every behaviour in the scene, too long for the frame photo mode opens in.
        private static readonly List<Volume> WorldTints = new();
        private static IntPtr _tintsPlayer;
        private readonly PhotoUndo _undo;
        private readonly List<Volume> _tints = new();
        private Volume _pauseBlur;
        private float _pauseWeight, _fade, _nextSweep;
        private bool _logged, _tintsHeld;

        internal PhotoUiHider(PhotoUndo undo) => _undo = undo;

        internal static void Start() => WorldReveal.HoldUntil("Photo mode", FindWorldTints);

        /// <summary>Whether the pause menu's blur has faded out of the frame altogether.</summary>
        internal bool Clear => _pauseBlur == null || _fade >= 1f;

        internal void Begin(bool online)
        {
            HoldPauseBlur();
            FindTints();
            Sweep();
            if (online) HideNameTags();
        }

        internal void Tick(float dt, bool hideTints)
        {
            if (_pauseBlur != null && _fade < 1f)
            {
                _fade = Mathf.Min(1f, _fade + dt / FadeSeconds);
                if (Live(_pauseBlur)) _pauseBlur.weight = _fade >= 1f ? 0f : _pauseWeight * (1f - Moving.EaseOut(_fade));
            }
            if (hideTints != _tintsHeld) HoldTints(hideTints);
            if (Time.unscaledTime < _nextSweep) return;
            using (Timings.MeasureCapture("Photo.Sweep")) Sweep();
        }

        // The pause menu's own depth of field blurs the whole frame; it eases away so the world comes into focus.
        private void HoldPauseBlur()
        {
            var menu = PauseHost.Current;
            if (menu == null) return;
            foreach (var volume in menu.GetComponentsInChildren<Volume>(true))
            {
                if (!Live(volume) || !volume.name.Contains("PauseMenuPostProcessingVolume", StringComparison.Ordinal)) continue;
                _pauseBlur = volume;
                _pauseWeight = volume.weight;
                var held = volume;
                var weight = volume.weight;
                _undo.Add("the pause menu's blur", () =>
                {
                    if (Live(held)) held.weight = weight;
                });
                return;
            }
            RuntimeEntryPoint.LogSource?.LogInfo("Photo mode found no pause menu blur to fade.");
        }

        // A new player is a new world.
        private static bool FindWorldTints()
        {
            var player = LocalPlayer.Transform;
            if (!Live(player) || player.Pointer == _tintsPlayer) return true;
            PhotoSession.Warm();
            var started = Stopwatch.GetTimestamp();
            _tintsPlayer = player.Pointer;
            WorldTints.Clear();
            foreach (var effect in Object.FindObjectsOfType<global::Sons.LowHealthEffect>())
                if (Live(effect) && Live(effect._targetVolume)) WorldTints.Add(effect._targetVolume);
            foreach (var effect in Object.FindObjectsOfType<global::Sons.DrowningEffect>())
                if (Live(effect) && Live(effect._targetVolume)) WorldTints.Add(effect._targetVolume);
            RuntimeEntryPoint.LogSource?.LogInfo("Photo mode found " + WorldTints.Count + " low-health and drowning tint(s) in this world in "
                + Stopwatch.GetElapsedTime(started).TotalMilliseconds.ToString("0.0", CultureInfo.InvariantCulture) + " ms.");
            return true;
        }

        private void FindTints()
        {
            foreach (var volume in WorldTints)
                if (Live(volume)) _tints.Add(volume);
            _undo.Add("the low-health and drowning tints", () => HoldTints(false));
        }

        // The game writes these volumes' weights from the player's state, so they are switched off instead, which
        // also leaves the time of day's own colour filter alone.
        private readonly List<Volume> _heldTints = new();

        private void HoldTints(bool held)
        {
            _tintsHeld = held;
            if (held)
            {
                foreach (var volume in _tints)
                {
                    if (!Live(volume) || !volume.enabled) continue;
                    volume.enabled = false;
                    _heldTints.Add(volume);
                }
                return;
            }
            foreach (var volume in _heldTints)
                if (Live(volume) && !volume.enabled) volume.enabled = true;
            _heldTints.Clear();
        }

        // Root canvases drawn over the screen, the game's and mods' alike. New ones are caught as they appear.
        private void Sweep()
        {
            _nextSweep = Time.unscaledTime + SweepSeconds;
            var names = _logged ? null : new List<string>();
            ScreenCanvases.HideBelow(ScreenCanvases.FrontEndOrder, held =>
            {
                names?.Add(held.Canvas.name + " (" + held.Canvas.renderMode + ")");
                _undo.Add("the " + held.Canvas.name + " canvas", held.Restore);
            });
            if (names == null) return;
            _logged = true;
            RuntimeEntryPoint.LogSource?.LogInfo("Photo mode put away " + names.Count + " screen canvas(es): " + string.Join(", ", names) + ".");
        }

        private void HideNameTags()
        {
            try
            {
                var before = UiManager._playerNameTagsUiOffUserOverride;
                UiManager.SetShowPlayerNameTagsUiOffUserOverride(true);
                _undo.Add("the name tags", () => UiManager.SetShowPlayerNameTagsUiOffUserOverride(before));
            }
            catch (Exception error)
            {
                RuntimeEntryPoint.LogSource?.LogWarning("Photo mode could not hide name tags: " + error.Message);
            }
        }

        private static bool Live(Object value) => value is not null && !value.WasCollected && value.m_CachedPtr != IntPtr.Zero;
    }
}
