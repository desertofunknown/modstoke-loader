// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using Sons.Gui;
using Sons.Save;
using UnityEngine;

namespace Modstoke.Loader
{
    /// <summary>
    /// Loads a single-player save from inside the world through one of the game's own load pages (the pause menu's or
    /// the death screen's), opened unseen for the moment it takes, under Modstoke's loading screen. The game's page does
    /// the loading, so its save handling stays the game's. If no load starts, the page is shown once the loading screen
    /// has given way, so the player can still choose there.
    /// </summary>
    internal static class InWorldLoad
    {
        private const float GiveUpSeconds = 3f;

        private readonly struct Veil
        {
            internal readonly CanvasGroup Group;
            internal readonly float Alpha;
            internal readonly bool Blocks;

            internal Veil(CanvasGroup group)
            {
                Group = group;
                Alpha = group.alpha;
                Blocks = group.blocksRaycasts;
            }
        }

        private static readonly List<Veil> Veils = new();
        private static float _revealAfter;

        /// <summary>Whether a load asked for here has not started yet or is under way, its page kept unseen meanwhile.</summary>
        internal static bool Waiting
        {
            get
            {
                Watch();
                return Veils.Count > 0;
            }
        }

        /// <summary>
        /// Opens <paramref name="menu"/>'s page with <paramref name="open"/>, its parts in <paramref name="page"/> unseen,
        /// raises the loading screen and has the page load save <paramref name="id"/>. False when nothing was asked of the
        /// game, the page then left as it was.
        /// </summary>
        internal static bool Load(LoadMenu menu, IReadOnlyList<GameObject> page, Action open, uint id, GameStateData data, string why)
        {
            if (menu == null || !menu || data == null || Waiting) return false;
            foreach (var part in page) Hide(part);
            _revealAfter = Time.unscaledTime + GiveUpSeconds;
            try
            {
                open();
                LoadingScreen.Intend(LoadingIntent.FromSave(SaveGameType.SinglePlayer, id, data));
                // With Modstoke's loading screen off, the menus step aside for the game's own.
                if (!LoadingScreen.Raise(why)) FrontEnd.StepAside();
                menu.LoadSlotActivated((int)id, data);
                RuntimeEntryPoint.LogSource?.LogInfo("Asked the game to load single-player save " + id + " (" + why + ").");
                return true;
            }
            catch (Exception error)
            {
                Reveal();
                RuntimeEntryPoint.LogSource?.LogWarning("Save " + id + " could not be loaded (" + why + "): " + error.Message);
                return false;
            }
        }

        // Invisible and out of the mouse's way, but still interactable: the page closes itself through a click on its
        // own Back button as the load starts, which a non-interactable group would swallow.
        private static void Hide(GameObject part)
        {
            if (part == null || !part) return;
            var group = part.GetComponent<CanvasGroup>();
            if (group == null || !group) group = part.AddComponent<CanvasGroup>();
            Veils.Add(new Veil(group));
            group.alpha = 0f;
            group.blocksRaycasts = false;
        }

        // A load that never started leaves the page unseen; once the loading screen has given way it shows. After a load
        // that did start, the page went with its scene and there is nothing left to show.
        private static void Watch()
        {
            if (Veils.Count == 0 || Time.unscaledTime < _revealAfter || LoadingScreen.Covering) return;
            Reveal();
        }

        /// <summary>Shows the page again as it was, as when Modstoke's menus stop.</summary>
        internal static void Reveal()
        {
            foreach (var veil in Veils)
            {
                if (veil.Group == null || !veil.Group) continue;
                veil.Group.alpha = veil.Alpha;
                veil.Group.blocksRaycasts = veil.Blocks;
            }
            Veils.Clear();
        }
    }
}
