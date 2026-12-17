// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Globalization;
using System.Text;
using Modstoke.Loader;
using Modstoke.Localization;
using TheForest.Utils;
using UnityEngine;
using UnityEngine.InputSystem;

namespace Modstoke.Sons
{
    public enum TouchGesture
    {
        SwipeUp = 1,
        SwipeDown,
        SwipeLeft,
        SwipeRight,
        TwoFingerTap,
    }

    /// <summary>What a touchpad gesture does in the world: what the game's own button for it does.</summary>
    public enum TouchAction
    {
        Nothing,
        Inventory,
        Gps,
        Book,
        Light,
        PhotoMode,
    }

    // A DualSense's touchpad as five more buttons. The controller service reads the strokes at the pad's report rate;
    // here each runs the game's own handler for the button it stands for, so the game's rules (an item it must own, hands
    // that are busy) and its hints apply as for the D-pad. The game reads no touch on a PC and a click of the touchpad is
    // no gesture, so nothing is taken from the game's own bindings.
    public static class Touchpad
    {
        private const string SectionId = "modstoke.touchpad", EnabledKey = "padTouch";
        private static readonly string[] Keys = { "", "padTouchUp", "padTouchDown", "padTouchLeft", "padTouchRight", "padTouchTap" };
        private static readonly string[] Words = { "", "up", "down", "left", "right", "tap" };
        private static readonly TouchAction[] Defaults =
            { TouchAction.Nothing, TouchAction.Inventory, TouchAction.Light, TouchAction.Gps, TouchAction.Book, TouchAction.PhotoMode };
        private static readonly TouchAction[] Actions = (TouchAction[])Defaults.Clone();
        // The game holds its controls elsewhere in these: a menu, a seat or device, building, a cutscene, typing.
        private static readonly InputState[] Elsewhere =
        {
            InputState.Locked, InputState.Menu, InputState.Chat, InputState.RadialWorld, InputState.GrabBag, InputState.Console,
            InputState.TextInput, InputState.Construction, InputState.Debug, InputState.StructureCrafting, InputState.GameOver,
            InputState.FirstDeath, InputState.InputBinding, InputState.ModalDialog, InputState.Cutscene, InputState.Vehicle,
            InputState.FreeCamera, InputState.SavingMaps, InputState.SteamOverlay, InputState.VirtualKeyboard,
        };
        private static readonly HapticTexture Taken = HapticTexture.Click(190, .006f);

        private static Action<TouchGesture> _gestured;
        private static int _count;
        private static string _last = "none yet";

        public static bool Enabled { get; set; } = true;

        /// <summary>Raised on the main thread for each gesture on the DualSense in use while gestures are on, before its
        /// action runs.</summary>
        public static event Action<TouchGesture> Gestured
        {
            add => _gestured += value;
            remove => _gestured -= value;
        }

        public static TouchAction ActionFor(TouchGesture gesture) => Actions[(int)gesture];

        internal static void AddOptions()
        {
            Enabled = RuntimePreferences.ReadBoolean(EnabledKey, true);
            for (var i = 1; i < Keys.Length; i++)
                Actions[i] = Enum.TryParse<TouchAction>(RuntimePreferences.ReadText(Keys[i], ""), true, out var action) ? action : Defaults[i];
            var text = LocalizationStartup.Text;
            var choices = new (string, Func<string>)[]
            {
                (nameof(TouchAction.Nothing), () => text["controller.touchpad.action.nothing"]),
                (nameof(TouchAction.Inventory), () => text["controller.touchpad.action.inventory"]),
                (nameof(TouchAction.Gps), () => text["controller.touchpad.action.gps"]),
                (nameof(TouchAction.Book), () => text["controller.touchpad.action.book"]),
                (nameof(TouchAction.Light), () => text["controller.touchpad.action.light"]),
                (nameof(TouchAction.PhotoMode), () => text["controller.touchpad.action.photo"]),
            };
            var settings = new OptionsSetting[Keys.Length];
            settings[0] = new OptionsSwitch("enabled", () => text["controller.touchpad.enabled.name"], () => text["controller.touchpad.enabled.about"],
                () => Enabled, value => Save(EnabledKey, (Enabled = value) ? "true" : "false"), true);
            for (var i = 1; i < Keys.Length; i++)
            {
                var at = i;
                settings[i] = new OptionsChoice(Words[at], () => text["controller.touchpad." + Words[at]], () => text["controller.touchpad.gesture"],
                    choices, () => Actions[at].ToString(), value => Save(Keys[at], (Actions[at] = Enum.Parse<TouchAction>(value)).ToString()),
                    Defaults[at].ToString());
            }
            ModOptions.TryAddSection(SectionId, OptionsPage.Controls, () => text["controller.touchpad.section"], settings);
        }

        private static void Save(string key, string value)
        {
            if (!RuntimePreferences.WriteText(key, value, out var error))
                RuntimeEntryPoint.LogSource?.LogWarning("Touchpad gestures: the setting could not be saved: " + error);
        }

        // Once a frame. Gestures are taken every frame the service runs, used or not, so one made while the world
        // couldn't take it never comes out later.
        internal static void Tick()
        {
            if (!ControllerService.Running) return;
            var gestures = ControllerService.ReadGestures();
            if (gestures == 0 || !Enabled || ControllerService.Seen.ObserveOnly != 0) return;
            for (var gesture = TouchGesture.SwipeUp; gesture <= TouchGesture.TwoFingerTap; gesture++)
            {
                if ((gestures & (1u << (int)gesture)) != 0) Take(gesture);
            }
        }

        private static void Take(TouchGesture gesture)
        {
            _count++;
            Modding.Dispatch("Touchpad.Gestured", _gestured, gesture);
            var action = Actions[(int)gesture];
            var refused = Run(action);
            _last = gesture + ": " + action + (refused == null ? "" : " (not now: " + refused + ")");
            if (refused == null && action != TouchAction.Nothing) Haptics.Play(Taken, .5f, name: "touchpad");
        }

        // Runs an action, or says why the world can't take it now. With the inventory or the book open, only their own
        // gesture works, and closes them, as the D-pad does.
        private static string Run(TouchAction action)
        {
            if (action == TouchAction.Nothing) return null;
            if (!Application.isFocused) return "game in the background";
            if (!GameRuntime.IsInWorld || PhotoMode.Active || ConsoleOverlay.IsVisible || MenuController.IsVisible) return "not in the world's view";
            var inventory = LocalPlayer.Inventory;
            if (inventory == null) return "no local player";
            if (State(InputState.Inventory))
            {
                if (action != TouchAction.Inventory) return "inventory open";
                inventory.Close();
                return null;
            }
            if (State(InputState.Book))
            {
                if (action != TouchAction.Book) return "book open";
                inventory.CloseBook(default(InputAction.CallbackContext));
                return null;
            }
            foreach (var state in Elsewhere)
            {
                if (State(state)) return "the game's controls are on " + state;
            }
            switch (action)
            {
                case TouchAction.Inventory: inventory.ToggleInventoryCallback(default(InputAction.CallbackContext)); break;
                case TouchAction.Gps: inventory.ToggleGpsTracker(default(InputAction.CallbackContext)); break;
                case TouchAction.Book: inventory.ToggleBook(default(InputAction.CallbackContext)); break;
                case TouchAction.Light: inventory.ToggleLeftHandLight(default(InputAction.CallbackContext)); break;
                case TouchAction.PhotoMode: if (!PhotoGate.TryOpenFromWorld()) return "photo mode can't open"; break;
            }
            return null;
        }

        private static bool State(InputState state)
        {
            try { return global::Sons.Input.InputSystem.GetState(state); }
            catch (Exception) { return false; }
        }

        internal static bool TryParse(string word, out TouchGesture gesture)
        {
            var at = Array.IndexOf(Words, word.ToLowerInvariant());
            gesture = at > 0 ? (TouchGesture)at : default;
            return at > 0;
        }

        /// <summary>For the console: a gesture as if made on the pad, with no pad needed.</summary>
        internal static string Test(TouchGesture gesture)
        {
            Take(gesture);
            return _last;
        }

        internal static string Status()
        {
            var text = new StringBuilder(Enabled ? "touchpad gestures on" : "touchpad gestures off");
            for (var i = 1; i < Words.Length; i++) text.Append(i == 1 ? " | " : ", ").Append(Words[i]).Append(' ').Append(Actions[i]);
            return text.Append(" | ").Append(_count.ToString(CultureInfo.InvariantCulture)).Append(" gestures, last ").Append(_last).ToString();
        }
    }
}
