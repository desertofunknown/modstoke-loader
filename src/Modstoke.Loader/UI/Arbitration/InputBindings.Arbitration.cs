// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Modstoke.Sons;

namespace Modstoke.Loader
{
    // Arbitration between a one-button controller bind and a chord on the same button: when the chord could answer
    // now, the single waits up to ChordWindowSeconds after its button goes down. If the chord completes meanwhile, the
    // single stays silent until its button is let go; if not, it fires late, its hold timed from the real press. Only
    // binds that share a button with a chord ever wait, and only while that chord's context is allowed.
    public static partial class InputBindings
    {
        /// <summary>How long a one-button controller bind waits to see whether a chord on its button is being pressed.</summary>
        public const float ChordWindowSeconds = 0.12f;

        private static readonly Dictionary<string, ChordPartner[]> Partners = new(StringComparer.OrdinalIgnoreCase);
        private static int _partnersRevision = -1;
        private static long _waits, _held, _late;

        // A chord a single waits for; whether its context allows it is asked at most once a frame.
        private sealed class ChordPartner(KeybindSnapshot keybind)
        {
            internal readonly KeybindSnapshot Keybind = keybind;
            internal readonly int Mask = keybind.Pad.Mask;
            private int _frame = -1;
            private bool _allowed;

            internal bool Allowed(int frame)
            {
                if (_frame == frame) return _allowed;
                _frame = frame;
                return _allowed = IsContextAllowed(Keybind, out _);
            }
        }

        // On every change to the keybinds: for each enabled one-button pad bind, the enabled chords that share its button.
        private static void RefreshPartnersNoLock()
        {
            if (_partnersRevision == Revision) return;
            _partnersRevision = Revision;
            Partners.Clear();
            List<ChordPartner> chords = null;
            foreach (var keybind in Keybinds.Values)
                if (keybind.Enabled && keybind.Pad.IsChord) (chords ??= new List<ChordPartner>()).Add(new ChordPartner(keybind));
            if (chords != null)
                foreach (var keybind in Keybinds.Values)
                {
                    if (!keybind.Enabled || keybind.Pad.IsNone || keybind.Pad.IsChord) continue;
                    var mask = keybind.Pad.Mask;
                    var shared = chords.Where(chord => (chord.Mask & mask) != 0).ToArray();
                    if (shared.Length > 0) Partners[keybind.Id] = shared;
                }
            foreach (var (id, track) in Tracks) track.Partners = Partners.GetValueOrDefault(id);
        }

        private static bool AnyAllowed(ChordPartner[] partners, int frame)
        {
            foreach (var partner in partners)
                if (partner.Allowed(frame)) return true;
            return false;
        }

        private static bool AnyHeld(ChordPartner[] partners, int padBits)
        {
            foreach (var partner in partners)
                if ((padBits & partner.Mask) == partner.Mask) return true;
            return false;
        }

        // Walking the world: in play (not aiming, in a vehicle, a menu or a dialog, with the HUD shown or turned off),
        // the game's own controls on (no seat or full-screen device), and not building or placing.
        private static bool OnFootNow(out string blockedReason)
        {
            var context = HudComposer.PlayContext;
            if (context != HudContext.InWorld)
            {
                blockedReason = context == HudContext.Aiming ? "Aiming." : "Not walking the world (" + ContextName(context) + ").";
                return false;
            }
            if (GameControlsOff())
            {
                blockedReason = "The game's own controls are off.";
                return false;
            }
            if (Building(out var what))
            {
                blockedReason = "Building or placing (" + what + ").";
                return false;
            }
            blockedReason = "";
            return true;
        }

        private static bool ConstructionNow(out string blockedReason)
        {
            if (HudComposer.PlayContext is HudContext.InWorld or HudContext.Aiming && !GameControlsOff() && Building(out _))
            {
                blockedReason = "";
                return true;
            }
            blockedReason = "Not building or placing.";
            return false;
        }

        private static bool AimingNow(out string blockedReason)
        {
            var aiming = HudComposer.PlayContext == HudContext.Aiming;
            blockedReason = aiming ? "" : "No ranged weapon is aimed.";
            return aiming;
        }

        // The roll bag open, with no menu or dialog over it; not the grab bag or a loot view, which the HUD counts with it.
        private static bool InventoryNow(out string blockedReason)
        {
            var inventory = HudComposer.PlayContext == HudContext.Inventory ? TheForest.Utils.LocalPlayer._Inventory_k__BackingField : null;
            var open = inventory != null && inventory
                && inventory._currentView == TheForest.Items.Inventory.PlayerInventory.PlayerViews.Inventory;
            blockedReason = open ? "" : "The inventory is not open.";
            return open;
        }

        // The game's blueprint and structure-crafting input, or the two other readers of Rotate.
        private static bool Building(out string what)
        {
            what = null;
            try
            {
                if (global::Sons.Input.InputSystem.GetState(TheForest.Utils.InputState.Construction)) what = "blueprint";
                else if (global::Sons.Input.InputSystem.GetState(TheForest.Utils.InputState.StructureCrafting)) what = "structure crafting";
            }
            catch (Exception)
            {
                // The game's input isn't up yet; nothing is being built.
            }
            what ??= InputAllocations.Placing();
            return what != null;
        }

        private static readonly string[] ContextNames = Enum.GetNames(typeof(HudContext));

        private static string ContextName(HudContext context) => (int)context < ContextNames.Length ? ContextNames[(int)context] : "?";

        /// <summary>The <c>input.arbitration</c> console command, registered once.</summary>
        internal static void RegisterArbitrationCommand()
        {
            ServerHosting.RegisterCommand("input.arbitration", "input.arbitration: controller chords and the binds that wait for them, "
                + "how often they waited, the input contexts now, and the button allocations that aren't keybinds.",
                _ => ServerHostReply.Ok(null, string.Join("\n", ArbitrationLines())));
        }

        private static IEnumerable<string> ArbitrationLines()
        {
            var lines = new List<string> { "window " + (ChordWindowSeconds * 1000).ToString("0", CultureInfo.InvariantCulture) + " ms; waited "
                + _waits + ", chord took over " + _held + ", fired late " + _late };
            lock (SyncRoot)
            {
                RefreshPartnersNoLock();
                if (Partners.Count == 0) lines.Add("no one-button controller bind shares a button with a chord");
                foreach (var (id, partners) in Partners)
                    lines.Add("  " + id + " (" + Keybinds[id].Pad + ") waits for " + string.Join(", ", partners.Select(p => p.Keybind.Id
                        + " (" + p.Keybind.Pad + ", " + p.Keybind.Context + ")")));
            }
            foreach (var context in new[] { InputContexts.OnFoot, InputContexts.Aiming, InputContexts.Construction, InputContexts.Inventory })
            {
                var allowed = context == InputContexts.OnFoot ? OnFootNow(out var reason)
                    : context == InputContexts.Aiming ? AimingNow(out reason)
                    : context == InputContexts.Construction ? ConstructionNow(out reason) : InventoryNow(out reason);
                lines.Add("context " + context + ": " + (allowed ? "now" : "not now, " + reason));
            }
            lines.Add("hud " + Hud.Context + ", device " + CurrentDevice);
            foreach (var allocation in InputAllocations.Snapshot())
                lines.Add("allocation " + allocation.Buttons + " in " + allocation.Context + ": " + allocation.Describe() + " (" + allocation.Owner + ")");
            return lines;
        }
    }
}
