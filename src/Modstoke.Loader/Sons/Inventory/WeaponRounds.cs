// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using Modstoke.Loader;
using global::Sons.Items.Core;
using CompatibleRound = global::Sons.Items.Core.ItemData.CompatibleAmmoIdsForList;
using Types = global::Sons.Items.Core.Types;

namespace Modstoke.Sons
{
    /// <summary>
    /// The rounds each gun loads, in the order the game switches between them: reloading while looking well down takes
    /// the next round on the list that the player carries, hands back what the gun held and loads that.
    /// </summary>
    /// <remarks>
    /// Game thread, once the gun and the round are items. A change goes into the named item's own list: a weapon item
    /// copies its donor's list as it stands when it registers, so a round for the game's pistol and for a weapon made from
    /// it before is added to each. Ammunition that replaces a game round takes that round's place on every list by itself,
    /// and gives it back in a network session.
    /// </remarks>
    public static class WeaponRounds
    {
        /// <summary>Adds a round to the end of a gun's list.</summary>
        public static bool TryAdd(string modId, int weaponItemId, int roundItemId, out string problem)
            => TryChange(modId, weaponItemId, roundItemId, true, out problem);

        /// <summary>Takes a round off a gun's list. A gun keeps at least one.</summary>
        /// <remarks>
        /// A copy of the gun that comes into use loaded with a round it no longer takes, from a save or the game's own
        /// prefab, loads the first round on its list instead, with the same count.
        /// </remarks>
        public static bool TryRemove(string modId, int weaponItemId, int roundItemId, out string problem)
            => TryChange(modId, weaponItemId, roundItemId, false, out problem);

        // Guns a round was taken off, whose copies may still come loaded with it.
        private static readonly HashSet<int> Narrowed = new();

        /// <summary>The rounds a gun loads in this session, in the order the game switches through them; empty for an item that loads none.</summary>
        public static int[] Of(int weaponItemId)
        {
            var list = ItemDatabaseManager.TryFindItemById(weaponItemId, out var weapon) && weapon != null ? weapon._compatibleAmmo : null;
            if (list == null) return Array.Empty<int>();
            var ids = new List<int>(list.Count);
            foreach (var round in list)
                if (round != null) ids.Add(round._itemId);
            return ids.ToArray();
        }

        /// <summary>What a round does beyond the game's: its <see cref="AmmunitionItem.Round"/>, else <see cref="AmmunitionRound.Game"/>.</summary>
        public static AmmunitionRound RoundOf(int roundItemId)
            => WeaponItems.TryGetEntry(roundItemId, out var entry) && entry.Weapon.Round is { } round ? round : AmmunitionRound.Game;

        // The round a copy of a gun loads in place of one that was taken off its list.
        internal static bool TryInstead(int weaponItemId, int loadedItemId, out int instead)
        {
            instead = loadedItemId;
            if (!Narrowed.Contains(weaponItemId) || !ItemDatabaseManager.TryFindItemById(weaponItemId, out var weapon) || weapon == null) return false;
            var list = weapon._compatibleAmmo;
            if (list == null || list.Count == 0 || list[0] == null) return false;
            var loaded = WeaponItems.SessionIdOf(loadedItemId);
            foreach (var round in list)
                if (round != null && WeaponItems.SessionIdOf(round._itemId) == loaded) return false;
            instead = WeaponItems.SessionIdOf(list[0]._itemId);
            return true;
        }

        private static bool TryChange(string modId, int weaponItemId, int roundItemId, bool adds, out string problem)
        {
            problem = null;
            var id = WeaponItems.SessionIdOf(roundItemId);
            if (string.IsNullOrWhiteSpace(modId)) problem = "A mod id is required.";
            else if (!ItemDatabaseManager.TryFindItemById(weaponItemId, out var weapon) || weapon == null
                     || weapon._compatibleAmmo == null || weapon._compatibleAmmo.Count == 0)
                problem = "Item " + weaponItemId + " is not a gun in the item database.";
            else if (!ItemDatabaseManager.TryFindItemById(roundItemId, out var round) || round == null || (round._type & Types.Ammo) == 0
                     || WeaponItems.TryGetEntry(roundItemId, out var entry) && entry.Weapon.Box != null)
                problem = "Item " + roundItemId + " is not ammunition in the item database.";
            else if (!adds && Array.TrueForAll(Of(weaponItemId), listed => WeaponItems.SessionIdOf(listed) == id))
                problem = "Item " + weaponItemId + " would load nothing.";
            else
            {
                // A list can still name a replaced round by its other id, before the player's lists are re-keyed.
                var list = weapon._compatibleAmmo;
                var found = false;
                for (var index = list.Count - 1; index >= 0; index--)
                {
                    if (list[index] == null || WeaponItems.SessionIdOf(list[index]._itemId) != id) continue;
                    found = true;
                    if (!adds) list.RemoveAt(index);
                }
                if (adds && !found) list.Add(new CompatibleRound { _itemId = id });
                if (!adds && found && Narrowed.Add(weaponItemId)) WeaponItems.WatchLoadedRounds();
                RuntimeEntryPoint.LogSource?.LogInfo(modId.Trim() + (adds ? " adds item " : " takes item ") + id + (adds ? " to" : " off")
                    + " the rounds of item " + weaponItemId + ": " + string.Join(", ", Of(weaponItemId)) + ".");
            }
            return problem == null;
        }
    }
}
