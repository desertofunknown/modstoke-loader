// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Threading;
using Modstoke.Loader;

namespace Modstoke.Sons
{
    /// <summary>
    /// Tells the player when Modstoke refuses a save to keep mod data safe. A refused save used to show only in the log,
    /// so a whole session could go unsaved with nothing on screen; dedicated servers report it through their events.
    /// </summary>
    internal static class RefusedSaves
    {
        private const float ToastSeconds = 10f;
        private const long WaitForWorldMs = 120000;
        private static readonly object Sync = new object();
        private static string _waiting;
        private static long _waitUntil;
        private static Timer _timer;
        private static bool _toldPaused;

        /// <summary>A world save was just refused (game thread).</summary>
        internal static void World() => Show("saves.notSavedToast");

        /// <summary>A player save was just refused (game thread).</summary>
        internal static void Player() => Show("saves.playerNotSavedToast");

        /// <summary>The world loaded with records that can't be read yet, so its saves will be refused until they are.</summary>
        internal static void Paused()
        {
            lock (Sync)
            {
                _waiting = "saves.savingPausedToast";
                _waitUntil = Environment.TickCount64 + WaitForWorldMs;
                _timer ??= new Timer(_ => Host.Post(ShowWaiting));
                _timer.Change(2000, 2000);
            }
        }

        /// <summary>The records were read after all; said only to a player who was told saving had stopped.</summary>
        internal static void Recovered()
        {
            lock (Sync)
            {
                if (_waiting == "saves.savingPausedToast")
                    _waiting = null;
                if (!_toldPaused)
                    return;
                _toldPaused = false;
            }
            Show("saves.savingResumedToast");
        }

        private static void Show(string key)
        {
            if (Host.IsServer)
                return;
            if (key != "saves.savingResumedToast")
                lock (Sync)
                    _toldPaused = true;
            // One key for them all: a world and a player refusal on the same save show once, and the note that saving
            // works again replaces the one that it stopped.
            try { Hud.Toast(new ToastSpec(LocalizationStartup.Text[key], ToastSeconds, "saves.refused")); }
            catch (Exception error) { RuntimeEntryPoint.LogSource?.LogWarning("The refused-save notice could not show: " + error.Message); }
        }

        private static void ShowWaiting()
        {
            string key;
            lock (Sync)
            {
                key = _waiting;
                if (key == null || Environment.TickCount64 > _waitUntil)
                {
                    _waiting = null;
                    _timer.Change(Timeout.Infinite, Timeout.Infinite);
                    return;
                }
            }
            if (!GameRuntime.IsInWorld)
                return;
            lock (Sync)
            {
                if (_waiting != key)
                    return;
                _waiting = null;
                _timer.Change(Timeout.Infinite, Timeout.Infinite);
            }
            Show(key);
        }
    }
}
