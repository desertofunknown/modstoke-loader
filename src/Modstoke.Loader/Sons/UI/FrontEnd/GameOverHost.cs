// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.IO;
using Modstoke.Sons;
using Sons.Gameplay.GameSetup;
using Sons.Gui;
using Sons.Gui.DeadScreen;
using Sons.Save;
using TMPro;
using UnityEngine;

namespace Modstoke.Loader
{
    /// <summary>
    /// The game's game-over screen after a final death, as the source for Modstoke's. The game still runs its death
    /// camera, its delay before the choices and its own load list, which Modstoke's loads go through unseen; its choices
    /// and its line of days survived are made invisible while Modstoke's screen shows in their place, and Modstoke's
    /// choices call the game's own.
    /// </summary>
    internal static class GameOverHost
    {
        private static readonly List<CanvasGroup> Hidden = new();
        private static DeadScreenMenu _menu;
        private static uint _lastSlot;
        // A new game started from the game-over screen, not saved yet: the game still names the slot it came from.
        private static bool _unsaved;
        private static bool _initialized;

        internal static void Initialize()
        {
            if (_initialized) return;
            _initialized = true;
            SaveLifecycle.Lifecycle += OnSaveLifecycle;
            GameRuntime.SceneChanged += OnScene;
        }

        // Back at the title the slot belongs to the game just left; a new game started from there has none until it saves.
        private static void OnScene(global::Modstoke.Sons.SceneEvent evt)
        {
            if (evt?.Phase != "Loaded" || evt.SceneKind != SceneKind.Title) return;
            _lastSlot = 0;
            _unsaved = false;
        }

        // Runs inside the game's own load and save, so it only notes the slot: a single-player slot is a folder named for
        // its id under SinglePlayer. Loading anything else leaves nothing to go back to.
        private static void OnSaveLifecycle(SaveLifecycleEvent evt)
        {
            if (evt?.Directory == null || evt.Phase != "After" || evt.Operation == "Load" && evt.Success != true) return;
            var directory = evt.Directory.TrimEnd('/', '\\');
            var single = string.Equals(Path.GetFileName(Path.GetDirectoryName(directory) ?? ""), "SinglePlayer", StringComparison.OrdinalIgnoreCase);
            if (single && uint.TryParse(Path.GetFileName(directory), out var id)) _lastSlot = id;
            else if (evt.Operation == "Load") _lastSlot = 0;
            _unsaved = false;
        }

        /// <summary>The game just showed its choices; Modstoke's screen takes their place from this frame.</summary>
        internal static void Adopt(DeadScreenMenu menu)
        {
            if (menu == null || !menu) return;
            if (_menu == null || !_menu || _menu.Pointer != menu.Pointer) Release();
            _menu = menu;
        }

        private static DeadScreenMenu Menu => _menu != null && !_menu.WasCollected && _menu ? _menu : null;

        /// <summary>Whether the game is offering its choices, with its own load list closed.</summary>
        internal static bool Open
        {
            get
            {
                var menu = Menu;
                if (menu == null) return false;
                try
                {
                    // While a load asked for here starts, Modstoke's screens stay drawn under the loading screen as it fades
                    // in, rather than the death camera showing between them.
                    if (InWorldLoad.Waiting) return menu.isActiveAndEnabled;
                    var dialog = menu._continueDialogGroup;
                    return menu.isActiveAndEnabled && menu._shownContinueDialog && !menu._shownLoadMenu
                        && dialog != null && dialog && dialog.activeInHierarchy;
                }
                catch (Exception)
                {
                    return false;
                }
            }
        }

        /// <summary>Makes the game's choices and its days-survived line invisible and unclickable.</summary>
        internal static void HideNative()
        {
            var menu = Menu;
            if (menu == null || Hidden.Count != 0) return;
            Hide(menu._continueDialogGroup);
            var days = menu.GetComponentInChildren<DaysSurvivedTextMesh>(true);
            if (days != null && days) Hide(days.gameObject);
        }

        private static void Hide(GameObject target)
        {
            if (target == null || !target) return;
            var group = target.GetComponent<CanvasGroup>();
            if (group == null || !group) group = target.AddComponent<CanvasGroup>();
            group.alpha = 0f;
            group.interactable = false;
            group.blocksRaycasts = false;
            Hidden.Add(group);
        }

        /// <summary>Shows the game's own choices again, as when Modstoke's menus stop.</summary>
        internal static void Release()
        {
            foreach (var group in Hidden)
            {
                if (group == null || !group) continue;
                group.alpha = 1f;
                group.interactable = true;
                group.blocksRaycasts = true;
            }
            Hidden.Clear();
            InWorldLoad.Reveal();
        }

        /// <summary>How long the player survived, as the game counts it for its own screen.</summary>
        internal static bool TryReadSurvived(out TimeSpan survived)
        {
            survived = default;
            var menu = Menu;
            if (menu == null) return false;
            try
            {
                var days = menu.GetComponentInChildren<DaysSurvivedTextMesh>(true);
                if (days == null || !days) return false;
                survived = TimeSpan.FromTicks(days._timeSpan.Ticks);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>The tip the game picked for this death, or empty.</summary>
        internal static string Tip()
        {
            var menu = Menu;
            if (menu == null) return "";
            try
            {
                // The panel holding the tips also holds the days-survived line; the tips are its HintField texts, one shown.
                foreach (var hint in menu.GetComponentsInChildren<global::Sons.Gui.HintSystem.HintTextMesh>(true))
                {
                    if (hint == null || !hint) continue;
                    foreach (var text in hint.GetComponentsInChildren<TextMeshProUGUI>(false))
                        if (text != null && text && text.isActiveAndEnabled && text.name.StartsWith("HintField", StringComparison.Ordinal)
                            && !string.IsNullOrWhiteSpace(text.text)) return text.text.Trim();
                }
            }
            catch (Exception)
            {
                // No tip then.
            }
            return "";
        }

        /// <summary>
        /// The single-player slot this game was loaded from or last saved to, which "load last save" goes back to and the
        /// list of saves marks; 0 for none, as in a new game not saved yet or online.
        /// </summary>
        internal static uint CurrentSlot
        {
            get
            {
                try
                {
                    if (GameSetupManager.GetSaveGameType() != SaveGameType.SinglePlayer) return 0;
                    // The game forgets its selected save once the world has loaded; the slot noted at load or save stands.
                    return _lastSlot != 0 ? _lastSlot : _unsaved ? 0 : GameSetupManager.GetSelectedSaveId();
                }
                catch (Exception)
                {
                    return 0;
                }
            }
        }

        /// <summary>The single-player save this game last loaded or wrote, which "load last save" goes back to.</summary>
        internal static bool TryLastSave(out uint id, out GameStateData data) => TryLastSave(out id, out data, out _);

        private static bool TryLastSave(out uint id, out GameStateData data, out string why)
        {
            id = 0;
            data = null;
            try
            {
                var type = GameSetupManager.GetSaveGameType();
                if (type != SaveGameType.SinglePlayer) { why = "the game is " + type; return false; }
                id = CurrentSlot;
                if (id == 0) { why = "no single-player save was loaded or written in this game"; return false; }
                data = SaveGameManager.GetData<GameStateData>(SaveGameType.SinglePlayer, (int)id);
                why = data == null ? "the game has no data for save " + id : "save " + id;
                return data != null;
            }
            catch (Exception error)
            {
                why = error.Message;
                return false;
            }
        }

        /// <summary>One line for the log when the screen opens: which save "load last save" goes back to, or why none.</summary>
        internal static string DescribeLastSave() => TryLastSave(out _, out _, out var why) ? "loads " + why : "has nothing to load: " + why;

        /// <summary>Loads the last save through the game's own load list, opened unseen, under Modstoke's loading screen.</summary>
        internal static void LoadLast()
        {
            if (TryLastSave(out var id, out var data)) Load(id, data, "load the last save after a final death");
        }

        /// <summary>Loads a save picked from Modstoke's list of saves, the same way.</summary>
        internal static bool LoadSave(uint id, GameStateData data) => Load(id, data, "load a save after a final death");

        private static bool Load(uint id, GameStateData data, string why)
        {
            var menu = Menu;
            if (menu == null) return false;
            try
            {
                return InWorldLoad.Load(menu._loadMenu, new[] { menu._loadMenuGroup }, menu.ShowLoadMenu, id, data, why);
            }
            catch (Exception error)
            {
                RuntimeEntryPoint.LogSource?.LogWarning("The game's load list could not be reached from the game-over screen: " + error.Message);
                return false;
            }
        }

        /// <summary>Starts a new game, as the game's own Restart does.</summary>
        internal static void NewGame()
        {
            // The game goes straight to loading, not by the title, so the run just ended lets go of its slot here.
            _lastSlot = 0;
            _unsaved = true;
            Menu?.StartNewGame();
        }

        internal static void ExitToTitle() => Menu?.ExitToTitle();
    }
}
