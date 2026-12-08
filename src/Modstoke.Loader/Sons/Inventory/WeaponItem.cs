// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using UnityEngine;

namespace Modstoke.Sons
{
    /// <summary>
    /// A weapon registered as its own item, started from one of the game's weapons. Pass it to
    /// <see cref="ItemRegistration.ExecuteWeaponRegistration"/>.
    /// </summary>
    /// <remarks>
    /// The new item gets copies of the donor's data, held prefab and pickup with its own id in them, so it swings,
    /// fires and reloads as the donor does and takes the donor's ammunition and attachments. Its model is the
    /// donor's until the mod prepares each loaded instance in <see cref="WeaponModels.Ready"/>.
    /// </remarks>
    public sealed class WeaponItem
    {
        /// <summary>The game's weapon it starts from: data, held and pickup prefabs, arm animations.</summary>
        public int DonorItemId { get; init; }

        /// <summary>
        /// Takes the donor's place: grants and pickups of the donor give this item, the donor's mat spot, recipes
        /// and plating are its own, and saves keep the donor's id so a world opens without the mod. In a network
        /// session the donor stays itself for now; its models are still announced as this item's.
        /// </summary>
        public bool ReplacesDonor { get; init; }

        /// <summary>Null keeps the donor's description.</summary>
        public string Description { get; init; }

        /// <summary>
        /// Inventory icon; the donor's when null. It must be readable, as the game copies icon pixels when it builds
        /// its UI.
        /// </summary>
        public Texture2D Icon { get; init; }

        /// <summary>
        /// Where a weapon that replaces nothing lies on the inventory mat. Null puts it on the mod gear page, where
        /// the SDK finds it a pocket. A value puts it on the game's own page beside its donor: this far from the
        /// donor's place, in metres along the axes of what the donor lies in (the weapon case for a firearm). The
        /// game's page has a fixed place for each of its own items, so an offset is chosen by eye for one weapon.
        /// A replacement lies in its donor's place and ignores this.
        /// </summary>
        public Vector3? MatOffset { get; init; }

        /// <summary>
        /// The ammunition this weapon loads instead of its donor's: an item registered before it through
        /// <see cref="ItemRegistration.ExecuteAmmunitionRegistration"/>. Zero keeps the donor's.
        /// </summary>
        public int AmmoItemId { get; init; }

        // Ammunition goes the weapon's way with nothing to hold: data, pickup and mat rows copied from the donor's.
        internal bool Ammunition { get; init; }
    }

    /// <summary>
    /// Ammunition of a calibre the game does not have, started from one of the game's own. Pass it to
    /// <see cref="ItemRegistration.ExecuteAmmunitionRegistration"/>, then name the new item in
    /// <see cref="WeaponItem.AmmoItemId"/>.
    /// </summary>
    public sealed class AmmunitionItem
    {
        /// <summary>The game's ammunition it starts from: data, pickup, projectile and mat rows.</summary>
        public int DonorItemId { get; init; }

        /// <summary>Null keeps the donor's description.</summary>
        public string Description { get; init; }

        /// <summary>Inventory icon; the donor's when null. It must be readable.</summary>
        public Texture2D Icon { get; init; }

        /// <summary>As <see cref="WeaponItem.MatOffset"/>: null for the mod gear page, a value for a place beside the donor's.</summary>
        public Vector3? MatOffset { get; init; }
    }
}
