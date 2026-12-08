// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using HarmonyLib;
using Modstoke.Localization;
using UnityEngine;
using UnityEngine.InputSystem.LowLevel;

namespace Modstoke.Loader
{
    /// <summary>A use of controller buttons that is no keybind, such as the game's Rotate while building.</summary>
    public sealed class InputAllocation
    {
        internal InputAllocation(string owner, PadBinding buttons, string context, Func<string> purpose, string[] gameActions)
        {
            Owner = owner;
            Buttons = buttons;
            Context = context;
            Purpose = purpose;
            GameActions = gameActions ?? Array.Empty<string>();
        }

        public string Owner { get; }
        public PadBinding Buttons { get; }
        /// <summary>The input context it answers in, one of <see cref="InputContexts"/>.</summary>
        public string Context { get; }
        /// <summary>What it does, in the player's language.</summary>
        public Func<string> Purpose { get; }
        /// <summary>The game's own binding definitions this use is, which never clash with it.</summary>
        internal string[] GameActions { get; }

        internal string Describe()
        {
            try { return Purpose() ?? Owner; }
            catch (Exception) { return Owner; }
        }
    }

    /// <summary>Uses of pad buttons that aren't keybinds, so clash checks and the bindings screen know about them.</summary>
    /// <remarks>
    /// Main thread. The Loader declares the game's own Rotate, which only building, the multitool and tent placement read
    /// (on both bumpers); mods declare theirs, such as a device that reads a button while it is open.
    /// </remarks>
    public static class InputAllocations
    {
        private static readonly List<InputAllocation> All = new();
        // The game's two readers of Rotate outside building, remembered as they start; OnFoot asks whether either is live.
        private static global::Sons.MultiToolController _multiTool;
        private static TentModulePlacement _tent;
        private static bool _hooked;

        static InputAllocations()
        {
            Func<string> rotate = () => Strings.For(GameplayLoaderOwner)["arbitration.rotate"];
            var actions = new[] { "Rotate", "RotateLeft", "RotateRight" };
            All.Add(new InputAllocation(InputBindings.GameOwner, new PadBinding(GamepadButton.LeftShoulder), InputContexts.Construction, rotate, actions));
            All.Add(new InputAllocation(InputBindings.GameOwner, new PadBinding(GamepadButton.RightShoulder), InputContexts.Construction, rotate, actions));
        }

        private const string GameplayLoaderOwner = "modstoke";

        /// <summary>Counts every change, so a cache of clashes knows when to look again.</summary>
        public static int Revision { get; private set; }

        /// <summary>Declares a use of <paramref name="buttons"/> in <paramref name="context"/>. Dispose to take it back.</summary>
        public static IDisposable Declare(string owner, PadBinding buttons, string context, Func<string> purpose)
        {
            if (string.IsNullOrWhiteSpace(owner)) throw new ArgumentException("An allocation needs an owner.", nameof(owner));
            ArgumentNullException.ThrowIfNull(purpose);
            if (buttons.IsNone) throw new ArgumentException("An allocation needs a button.", nameof(buttons));
            var allocation = new InputAllocation(owner.Trim(), buttons, string.IsNullOrWhiteSpace(context) ? InputContexts.Any : context.Trim(),
                purpose, null);
            All.Add(allocation);
            Revision++;
            return new Lease(allocation);
        }

        /// <summary>The allocations that use <paramref name="button"/>.</summary>
        public static IReadOnlyList<InputAllocation> For(GamepadButton button)
        {
            var found = new List<InputAllocation>();
            foreach (var allocation in All)
                if (allocation.Buttons.Uses(button)) found.Add(allocation);
            return found;
        }

        internal static IReadOnlyList<InputAllocation> Snapshot() => All.ToArray();

        /// <summary>The multitool in hand or a tent being placed: the game reads Rotate then, as while building.</summary>
        internal static bool PlacingActive()
            => Live(_multiTool) && _multiTool.isActiveAndEnabled || Live(_tent) && _tent.isActiveAndEnabled;

        internal static string Placing() => Live(_multiTool) && _multiTool.isActiveAndEnabled ? "the multitool"
            : Live(_tent) && _tent.isActiveAndEnabled ? "tent placement" : null;

        // Both run rarely (a component waking up), so they go on with the rest of the Loader's companion hooks.
        internal static void Install(HarmonyLib.Harmony harmony, Action<string> warning)
        {
            if (_hooked || harmony == null) return;
            _hooked = true;
            try
            {
                var tool = AccessTools.Method(typeof(global::Sons.MultiToolController), nameof(global::Sons.MultiToolController.OnEnable))
                    ?? throw new MissingMethodException(nameof(global::Sons.MultiToolController), "OnEnable");
                var tent = AccessTools.Method(typeof(TentModulePlacement), nameof(TentModulePlacement.Start))
                    ?? throw new MissingMethodException(nameof(TentModulePlacement), "Start");
                harmony.Patch(tool, postfix: new HarmonyMethod(typeof(InputAllocations), nameof(AfterToolEnabled)));
                harmony.Patch(tent, postfix: new HarmonyMethod(typeof(InputAllocations), nameof(AfterTentStarted)));
            }
            catch (Exception error)
            {
                warning?.Invoke("Input arbitration can't see the multitool or tent placement; the bumpers count as on foot there: " + error.Message);
            }
        }

        private static void AfterToolEnabled(global::Sons.MultiToolController __instance) => _multiTool = __instance;

        private static void AfterTentStarted(TentModulePlacement __instance) => _tent = __instance;

        private static bool Live(UnityEngine.Object value) => value != null && !value.WasCollected && value;

        private sealed class Lease(InputAllocation allocation) : IDisposable
        {
            public void Dispose()
            {
                if (All.Remove(allocation)) Revision++;
            }
        }
    }
}
