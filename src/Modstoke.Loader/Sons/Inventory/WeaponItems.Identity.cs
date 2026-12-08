// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using global::Sons.Crafting;

namespace Modstoke.Sons
{
    // Which weapon an id means. Mods and the SDK's own tables name the game's weapons by the game's ids, in recipes,
    // attachment targets, condition records and handling tables, while the player may be carrying the replacement.
    internal static partial class WeaponItems
    {
        /// <summary>The game's weapon an item stands for: the donor of a weapon that replaces it, else the item itself.</summary>
        internal static int GameIdOf(int itemId)
            => _byId.TryGetValue(itemId, out var entry) && entry.Weapon.ReplacesDonor ? entry.DonorId : itemId;

        /// <summary>
        /// The id this session's inventories, mat and recipes carry for a weapon named by either id of a replaced
        /// pair: the replacement's where replacements stand, the donor's where they do not. Any other id is itself.
        /// </summary>
        internal static int SessionIdOf(int itemId) => TryRedirect(itemId, out _, out var to) ? to : itemId;

        /// <summary>
        /// A recipe a mod wrote with the game's ids, given the ids this session carries as it goes into a database.
        /// The player's re-keying keeps it right when the session changes.
        /// </summary>
        internal static void ToSession(CraftingRecipe recipe)
        {
            if (_byId.Count == 0 || recipe == null) return;
            var standing = InForce;
            var ingredients = recipe._ingredients;
            for (var index = 0; ingredients != null && index < ingredients.Count; index++)
                if (ingredients[index] != null && TryOther(ingredients[index].ItemId, standing, out _, out var to))
                    ingredients[index].ItemId = to;
            Rekey(recipe._resultingItems, standing);
            Rekey(recipe._generatedResultingItems, standing);
        }
    }
}
