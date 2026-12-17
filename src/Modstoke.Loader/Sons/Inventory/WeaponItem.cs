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

        /// <summary>
        /// How many rounds its magazine holds, where the donor's model holds another number; zero keeps the donor's.
        /// Attachments add to it (<see cref="WeaponAttachmentHandling.Rounds"/>). At most 255, the most the game sends.
        /// </summary>
        public int Rounds { get; init; }

        /// <summary>
        /// A reload puts in every round that fits in one pass, where the donor loads one round a pass and plays its
        /// loading loop again for the next (the game's rifle, shotgun and revolver): for a gun fed from a detachable
        /// magazine. The donor's arm animation still plays, once.
        /// </summary>
        public bool ReloadsAtOnce { get; init; }

        // Ammunition goes the weapon's way with nothing to hold: data, pickup and mat rows copied from the donor's.
        internal bool Ammunition { get; init; }

        // What the ammunition's rounds do beyond the donor's.
        internal AmmunitionRound Round { get; init; }

        // Ammunition that lies on the mat as one model however many are carried (AmmunitionItem.OneOnMat).
        internal bool OneOnMat { get; init; }

        // A box of rounds: ammunition's way with only a pickup, and no place on the mats.
        internal AmmunitionBox Box { get; init; }
    }

    /// <summary>
    /// Ammunition of its own, started from one of the game's: a calibre the game does not have, another load of one it
    /// has, or the game's own round remade. Pass it to <see cref="ItemRegistration.ExecuteAmmunitionRegistration"/>,
    /// then name the new item in <see cref="WeaponItem.AmmoItemId"/> or add it to guns through <see cref="WeaponRounds"/>.
    /// </summary>
    public sealed class AmmunitionItem
    {
        /// <summary>The game's ammunition it starts from: data, pickup, projectile and mat rows.</summary>
        public int DonorItemId { get; init; }

        /// <summary>
        /// Takes the donor's place as <see cref="WeaponItem.ReplacesDonor"/> does: the game's grants, pickups, loot and
        /// placements of the donor give these rounds, every gun that loads the donor loads them, the donor's mat place is
        /// theirs, and saves keep the donor's id, in a gun's magazine too. In a network session the donor stays itself.
        /// </summary>
        public bool ReplacesDonor { get; init; }

        /// <summary>What a round does beyond the donor's; null keeps the donor's round.</summary>
        public AmmunitionRound Round { get; init; }

        /// <summary>Null keeps the donor's description.</summary>
        public string Description { get; init; }

        /// <summary>Inventory icon; the donor's when null. It must be readable.</summary>
        public Texture2D Icon { get; init; }

        /// <summary>As <see cref="WeaponItem.MatOffset"/>: null for the mod gear page, a value for a place beside the donor's.</summary>
        public Vector3? MatOffset { get; init; }

        /// <summary>
        /// Lies on the mat as one model for as long as any are carried, where the donor's lies as a box for every 20
        /// rounds (pistol rounds, shells, stun cartridges) or one for each round (rifle rounds): for a mod that shows
        /// all it carries in one box of its own.
        /// </summary>
        public bool OneOnMat { get; init; }
    }

    /// <summary>
    /// A box of one round lying in the world, started from one of the game's ammunition boxes: taking it gives a number
    /// of rounds, never the box. Pass it to <see cref="ItemRegistration.ExecuteAmmunitionBoxRegistration"/>.
    /// </summary>
    public sealed class AmmunitionBox
    {
        /// <summary>The game's box it starts from: 370 pistol rounds, 371 buckshot, 372 slugs, 457 stun cartridges.</summary>
        public int DonorItemId { get; init; }

        /// <summary>The round it holds: the game's or registered ammunition.</summary>
        public int RoundItemId { get; init; }

        /// <summary>
        /// The fewest and most rounds taking it gives; zero for both keeps the donor's. The game halves both where
        /// containers give less ammunition (its reduced-ammo setting), as it does for its own boxes.
        /// </summary>
        public int MinRounds { get; init; }

        /// <inheritdoc cref="MinRounds"/>
        public int MaxRounds { get; init; }

        /// <summary>
        /// Takes the donor box's place in the game's loot tables. A box the game laid in a scene stays the game's and
        /// gives the round that stands for its own. In a network session the donor stays itself.
        /// </summary>
        public bool ReplacesDonor { get; init; }

        /// <summary>Null keeps the donor's description.</summary>
        public string Description { get; init; }

        /// <summary>Inventory icon; the donor's when null. It must be readable.</summary>
        public Texture2D Icon { get; init; }
    }
}
