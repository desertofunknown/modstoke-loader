// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using global::Sons.Inventory;
using global::Sons.Items.Core;
using global::Sons.Weapon;
using TheForest.Utils;
using UnityEngine;

namespace Modstoke.Sons
{
    /// <summary>
    /// What an attachment does to the gun carrying it. The defaults change nothing; shares multiply between attachments
    /// and the rest add up.
    /// </summary>
    public sealed record WeaponAttachmentHandling
    {
        /// <summary>Nothing attached, or nothing that changes handling.</summary>
        public static WeaponAttachmentHandling None { get; } = new();

        /// <summary>
        /// The share of the kick left, up and back: below 1 for a muzzle brake, which turns some of the gas that pushes
        /// the gun back aside.
        /// </summary>
        public float Kick { get; init; } = 1;

        /// <summary>The share of the sideways kick left.</summary>
        public float Side { get; init; } = 1;

        /// <summary>
        /// Kilograms added to the gun. A heavier gun kicks less for the same round and swings with more inertia; mods
        /// that model kick read it with the gun's own weight.
        /// </summary>
        public float Weight { get; init; }

        /// <summary>Rounds the magazine holds beyond the gun's own.</summary>
        public int Rounds { get; init; }

        /// <summary>How far a shot is heard, as a share of the gun's own: above 1 for a muzzle brake.</summary>
        public float Loudness { get; init; } = 1;

        internal WeaponAttachmentHandling With(WeaponAttachmentHandling other) => new()
        {
            Kick = Kick * other.Kick, Side = Side * other.Side, Weight = Weight + other.Weight, Rounds = Rounds + other.Rounds,
            Loudness = Loudness * other.Loudness
        };
    }

    public static partial class WeaponAttachments
    {
        private static WeaponAttachmentHandling _heldHandling = WeaponAttachmentHandling.None;
        private static int _heldHandlingFrame = -1;

        /// <summary>
        /// What the attachments on the gun in the local player's hand add up to, <see cref="WeaponAttachmentHandling.None"/>
        /// with nothing attached or no gun in hand. Read on the game thread; worked out once a frame.
        /// </summary>
        public static WeaponAttachmentHandling HeldHandling
        {
            get
            {
                var frame = Time.frameCount;
                if (frame != _heldHandlingFrame)
                {
                    _heldHandlingFrame = frame;
                    _heldHandling = CombineHeld();
                }
                return _heldHandling;
            }
        }

        // The rounds the attachments on a gun add to its magazine.
        internal static int RoundsOn(RangedWeaponItemInstanceModule module)
        {
            var mods = module._weaponMods;
            if (ByHash.Count == 0 || mods == null || mods.WasCollected) return 0;
            var rounds = 0;
            foreach (var mod in mods)
                if (mod != null && !mod.WasCollected && ByHash.TryGetValue(mod._hashId, out var registration)
                    && registration.Spec.Handling is { } added)
                    rounds += added.Rounds;
            return rounds;
        }

        private static WeaponAttachmentHandling CombineHeld()
        {
            if (ByHash.Count == 0) return WeaponAttachmentHandling.None;
            var inventory = LocalPlayer.Inventory;
            var held = Alive(inventory) ? inventory.RightHandItem : null;
            if (held == null || held.WasCollected || !Fits(held, null, out var module)) return WeaponAttachmentHandling.None;
            var handling = WeaponAttachmentHandling.None;
            foreach (var mod in module._weaponMods)
                if (mod != null && !mod.WasCollected && ByHash.TryGetValue(mod._hashId, out var registration)
                    && registration.Spec.Handling is { } added)
                    handling = handling.With(added);
            return handling;
        }
    }
}
