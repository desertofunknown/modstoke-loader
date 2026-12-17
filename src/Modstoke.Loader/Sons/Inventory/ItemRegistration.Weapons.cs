// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Globalization;
using Modstoke.Loader;
using global::Sons.Gameplay;
using global::Sons.Items.Core;
using global::Sons.Weapon;
using UnityEngine;
using ImpactObject = Ballistics.ImpactObject;
using NativeItemCache = Il2CppSystem.Collections.Generic.Dictionary<int, global::Sons.Items.Core.ItemData>;
using Object = UnityEngine.Object;
using Types = global::Sons.Items.Core.Types;

namespace Modstoke.Sons
{
    public static partial class ItemRegistration
    {
        /// <summary>
        /// Registers a weapon as a new item started from one of the game's weapons: its data, held prefab and pickup
        /// are copied with the new id in them, so the game equips, fires, reloads, drops and saves it as its own.
        /// </summary>
        /// <remarks>
        /// The definition must be a <see cref="ItemRegistrationKind.CustomItem"/> without asset references; its base
        /// item, when given, is the donor. Item type, spawning and hotkeys are the donor's whatever the definition
        /// says. Register in the first frame the item database is up: a save names its weapons a few seconds later.
        /// Subscribe to <see cref="WeaponModels.Ready"/> first to give the weapon its own model.
        /// </remarks>
        public static ItemRegistrationResult ExecuteWeaponRegistration(CustomItemDefinition definition, WeaponItem weapon)
            => weapon == null
                ? Result(false, false, false, "missing-weapon-item", "A weapon item is required.")
                : ExecuteRegistration(definition, null, false, 0, null, weapon);

        /// <summary>
        /// Registers ammunition as a new item started from one of the game's: its data and pickup are copied with the
        /// new id, and it gets the donor's kind of rows on the inventory and crafting mats, or the donor's own where it
        /// replaces it. A weapon item loads it when it names it in <see cref="WeaponItem.AmmoItemId"/>, and any gun when
        /// <see cref="WeaponRounds.TryAdd"/> adds it; register the ammunition first.
        /// </summary>
        /// <remarks>The definition follows the rules of <see cref="ExecuteWeaponRegistration"/>.</remarks>
        public static ItemRegistrationResult ExecuteAmmunitionRegistration(CustomItemDefinition definition, AmmunitionItem ammunition)
            => ammunition == null
                ? Result(false, false, false, "missing-ammunition-item", "An ammunition item is required.")
                : ExecuteRegistration(definition, null, false, 0, null, new WeaponItem
                {
                    DonorItemId = ammunition.DonorItemId, ReplacesDonor = ammunition.ReplacesDonor, Description = ammunition.Description,
                    Icon = ammunition.Icon, MatOffset = ammunition.MatOffset, Ammunition = true, Round = ammunition.Round,
                    OneOnMat = ammunition.OneOnMat
                });

        /// <summary>
        /// Registers a box of one round as a new item started from one of the game's ammunition boxes: its pickup is
        /// copied with the new id and gives <see cref="AmmunitionBox.RoundItemId"/>, so it goes into loot tables and
        /// placements as any mod item does. Register the round first.
        /// </summary>
        /// <remarks>The definition follows the rules of <see cref="ExecuteWeaponRegistration"/>.</remarks>
        public static ItemRegistrationResult ExecuteAmmunitionBoxRegistration(CustomItemDefinition definition, AmmunitionBox box)
            => box == null
                ? Result(false, false, false, "missing-ammunition-box", "An ammunition box is required.")
                : ExecuteRegistration(definition, null, false, 0, null, new WeaponItem
                {
                    DonorItemId = box.DonorItemId, ReplacesDonor = box.ReplacesDonor, Description = box.Description, Icon = box.Icon,
                    Ammunition = true, Box = box
                });

        /// <summary>The weapon item registered under this id.</summary>
        public static bool TryGetWeaponItem(int itemId, out WeaponItem weapon) => WeaponItems.TryGet(itemId, out weapon);

        /// <summary>
        /// The weapon item that stands in this game weapon's place in the current session. None in a network session,
        /// where the game's weapon stays itself.
        /// </summary>
        public static bool TryGetReplacement(int donorItemId, out int itemId) => WeaponItems.TryGetStanding(donorItemId, out itemId);

        /// <summary>
        /// The game's weapon an item stands for: the donor of a weapon item that replaces it, and any other item
        /// itself. A table keyed by the game's item ids (handling, wear, unlocks) is read with this, so it holds for
        /// the replacement in single player and for the game's weapon in a network session alike.
        /// </summary>
        public static int GameItemOf(int itemId) => WeaponItems.GameIdOf(itemId);

        /// <summary>Every weapon item registered so far.</summary>
        public static int[] WeaponItemIds() => WeaponItems.Ids();

        private static bool TryPrepareWeapon(ref NormalizedDefinition definition, WeaponItem weapon, NativeItemCache cache,
            out ItemData donor, out string reason, out string detail)
        {
            donor = null;
            reason = "unsupported-weapon-item";
            if (definition.Kind != ItemRegistrationKind.CustomItem
                || definition.AssetReferenceKind != "none" || definition.AssetReference.Length != 0)
            {
                detail = "Weapon items are custom items without asset references; the donor supplies the assets.";
                return false;
            }
            if (definition.BaseItemId > 0 && definition.BaseItemId != weapon.DonorItemId)
            {
                detail = "A weapon item's base item is its donor.";
                return false;
            }
            // The pickup's network prefab id and the held item's session rules both come from the SDK's id bands.
            if (definition.ItemId < ItemIds.FirstModItemId)
            {
                reason = "invalid-item-id";
                detail = "Weapon items take ids from " + ItemIds.FirstModItemId + " up.";
                return false;
            }
            if (!cache.TryGetValue(weapon.DonorItemId, out donor) || !Live(donor) || IsRuntimeItem(donor))
            {
                reason = "weapon-donor-unavailable";
                detail = "The donor " + weapon.DonorItemId + " must be one of the game's own items in the live database.";
                return false;
            }
            if (weapon.Box != null)
            {
                if (!TryCheckBox(weapon.Box, donor, cache, out reason, out detail)) return false;
            }
            else if (weapon.Ammunition)
            {
                if ((donor._type & Types.Ammo) == 0 || donor._uiData == null)
                {
                    reason = "weapon-donor-unavailable";
                    detail = "The donor " + weapon.DonorItemId + " must be one of the game's ammunition items.";
                    return false;
                }
            }
            else if ((donor._type & Types.Equippable) == 0 || (donor._type & (Types.Weapon | Types.RangedWeapon | Types.Axe)) == 0
                || donor._equipmentSlot is not (EquipmentSlot.LeftHand or EquipmentSlot.RightHand)
                || !Live(donor._heldPrefab) || donor._uiData == null)
            {
                reason = "weapon-donor-unavailable";
                detail = "The donor " + weapon.DonorItemId + " must be a weapon the player holds in one hand, with a held prefab.";
                return false;
            }
            var type = donor._type.ToString();
            if (definition.ItemType.Length != 0 && !string.Equals(definition.ItemType, type, StringComparison.OrdinalIgnoreCase))
            {
                reason = "base-type-mismatch";
                detail = "A weapon item keeps its donor's item type.";
                return false;
            }
            if (Live(donor._pickupPrefab) && weapon.Box == null)
            {
                var pickups = donor._pickupPrefab.GetComponentsInChildren<PickUp>(true);
                if (pickups.Length != 1 || !Same(pickups[0].transform, donor._pickupPrefab) || pickups[0]._itemId != donor._id)
                {
                    detail = "The donor's pickup must carry one PickUp, on its root, for the donor itself.";
                    return false;
                }
            }
            if (weapon.AmmoItemId != 0 && !TryCheckAmmunition(weapon, donor, cache, out detail))
            {
                reason = "weapon-ammunition-unavailable";
                return false;
            }
            if (weapon.Round != null && !Valid(weapon.Round))
            {
                reason = "invalid-round";
                detail = "A round's values are finite and not negative, with at least 1 pellet and a dismember chance up to 1.";
                return false;
            }
            if (weapon.ReplacesDonor && WeaponItems.TryGetReplacement(donor._id, out var other))
            {
                reason = "weapon-donor-replaced";
                detail = "Item " + other + " already replaces item " + donor._id + ".";
                return false;
            }
            if (!TranslationKeysFree(definition.ItemId, out reason, out detail))
                return false;

            definition = new NormalizedDefinition(definition.Kind, definition.ModId, definition.ItemId, definition.ItemKey,
                definition.DisplayName, type, donor._id, donor._canBeSpawned, donor._canBeHotKeyed,
                definition.AssetReferenceKind, definition.AssetReference, definition.Tags);
            reason = "ready";
            detail = "";
            return true;
        }

        // A weapon takes its rounds from the inventory by the id its held prefab and data name, so the new calibre
        // has to be an item already, and the donor has to load one kind of round for it to stand in for.
        private static bool TryCheckAmmunition(WeaponItem weapon, ItemData donor, NativeItemCache cache, out string detail)
        {
            detail = "";
            if (weapon.ReplacesDonor || weapon.Ammunition)
                detail = "Only a weapon that replaces nothing takes ammunition of its own: a replacement is saved as its donor.";
            else if (!WeaponItems.TryGetEntry(weapon.AmmoItemId, out var ammunition) || !ammunition.Weapon.Ammunition
                || ammunition.Weapon.Box != null || !cache.TryGetValue(weapon.AmmoItemId, out var item) || !Live(item))
                detail = "Item " + weapon.AmmoItemId + " is not ammunition registered through ExecuteAmmunitionRegistration.";
            else if (donor._compatibleAmmo == null || donor._compatibleAmmo.Count != 1 || donor._compatibleAmmo[0] == null)
                detail = "The donor " + donor._id + " does not load exactly one kind of ammunition.";
            return detail.Length == 0;
        }

        // A box is its pickup alone, which gives rounds rather than the box.
        private static bool TryCheckBox(AmmunitionBox box, ItemData donor, NativeItemCache cache, out string reason, out string detail)
        {
            reason = "weapon-donor-unavailable";
            detail = "";
            var pickups = Live(donor._pickupPrefab) ? donor._pickupPrefab.GetComponentsInChildren<PickUp>(true) : null;
            if (donor._uiData == null || pickups == null || pickups.Length != 1 || !Same(pickups[0].transform, donor._pickupPrefab)
                || pickups[0]._amount == null)
                detail = "The donor " + donor._id + " must be a box whose pickup carries one PickUp, on its root.";
            else if (!cache.TryGetValue(box.RoundItemId, out var round) || !Live(round) || (round._type & Types.Ammo) == 0
                     || WeaponItems.TryGetEntry(box.RoundItemId, out var entry) && entry.Weapon.Box != null)
            {
                reason = "weapon-ammunition-unavailable";
                detail = "Item " + box.RoundItemId + " is not ammunition in the item database.";
            }
            else if (!(box.MinRounds == 0 && box.MaxRounds == 0 || box.MinRounds >= 1 && box.MaxRounds >= box.MinRounds))
            {
                reason = "invalid-box-rounds";
                detail = "A box gives at least 1 round and its most is no fewer than its fewest; 0 for both keeps the donor's.";
            }
            return detail.Length == 0;
        }

        private static bool Valid(AmmunitionRound round)
        {
            static bool Share(float? value) => value is not { } set || float.IsFinite(set) && set >= 0;
            return Share(round.Damage) && Share(round.PelletCone) && Share(round.Dismember) && round.Dismember is not > 1
                && Share(round.Ricochet) && round.Pellets is not < 1 && Share(round.EffectSeconds) && Share(round.Penetration)
                && Share(round.Kick) && Share(round.Loudness) && Share(round.SuppressedLoudness) && Share(round.Wear) && Share(round.Faults)
                && Share(round.Flash) && Share(round.Reach);
        }

        private static bool IsRuntimeItem(ItemData item)
        {
            foreach (var registration in RuntimeRegistrations.Values)
                if (Same(registration.Item, item)) return true;
            return false;
        }

        private static void CreateWeaponItem(NormalizedDefinition definition, WeaponItem weapon, ItemData donor,
            RuntimeRegistration registration)
        {
            var item = registration.Item = Object.Instantiate(donor);
            item.name = definition.ModId + ":" + definition.ItemKey;
            item._id = definition.ItemId;
            item._name = item._editorName = definition.DisplayName;
            var tags = new Il2CppSystem.Collections.Generic.List<string>();
            if (donor._tags != null)
                foreach (var tag in donor._tags) tags.Add(tag);
            foreach (var tag in definition.Tags)
                if (!tags.Contains(tag)) tags.Add(tag);
            item._tags = tags;
            // The console finds items by alias; only a replacement answers to the donor's.
            if (!weapon.ReplacesDonor) item._aliases = new Il2CppSystem.Collections.Generic.List<string>();

            var ui = item._uiData = CloneUiData(donor._uiData, definition);
            // The description shows under the game's item panel, whose own box holds two short lines.
            if (weapon.Description != null) ui._description = weapon.Description;
            ui._hasDescription = false;
            Gameplay.ConditionPlate.Describe(definition.ItemId, weapon.Description);
            if (Live(weapon.Icon)) ui._icon = ui._outlineIcon = weapon.Icon;
            item.hideFlags |= HideFlags.DontUnloadUnusedAsset;

            // Copied below an inactive root, so nothing wakes with the donor's id and the copies stay prefabs.
            var root = registration.PrefabRoot = new GameObject(item.name + " prefabs");
            root.SetActive(false);
            Object.DontDestroyOnLoad(root);

            var rewritten = 0;
            GameObject held = null;
            if (!weapon.Ammunition)
            {
                held = Object.Instantiate(donor._heldPrefab.gameObject, root.transform, false);
                held.name = donor._heldPrefab.name;
                rewritten = NativeFields.ReplaceInComponents(held, donor._id, item._id);
                item._heldPrefab = held.transform;
            }
            var calibre = "";
            if (weapon.AmmoItemId != 0)
            {
                // The copy's list is its own; the round the held weapon counts and reloads is named on its prefab.
                var from = item._compatibleAmmo[0]._itemId;
                item._compatibleAmmo[0]._itemId = weapon.AmmoItemId;
                var named = NativeFields.ReplaceInComponents(held, from, weapon.AmmoItemId);
                // The copy fires the ammunition's own round data, which flies as that round (BallisticTuning).
                var pointed = 0;
                if (WeaponItems.TryGetEntry(weapon.AmmoItemId, out var ammunition) && ammunition.OwnRounds)
                    foreach (var ranged in held.GetComponentsInChildren<RangedWeapon>(true))
                    {
                        var loaded = ranged._ammo;
                        if (loaded == null || !Same(loaded._properties, ammunition.Donor._ammoProperties)) continue;
                        loaded._properties = ammunition.Item._ammoProperties;
                        pointed++;
                    }
                calibre = ", loads item " + weapon.AmmoItemId + " in place of item " + from + " (" + named + " field(s), "
                    + pointed + " weapon(s) firing its rounds)";
            }

            var contents = "";
            if (Live(donor._pickupPrefab))
            {
                var prefab = Object.Instantiate(donor._pickupPrefab.gameObject, root.transform, false);
                prefab.name = donor._pickupPrefab.name;
                rewritten += NativeFields.ReplaceInComponents(prefab, donor._id, item._id);
                var pickup = prefab.GetComponent<PickUp>();
                pickup._itemDataCached = item;
                pickup.ItemInstance = null;
                if (weapon.Box != null) contents = Fill(pickup, weapon.Box, registration.Cache);
                foreach (var tag in prefab.GetComponentsInChildren<ItemLocatorTag>(true))
                    tag._name = definition.DisplayName;
                BindPickupEntity(definition.ItemId, prefab, registration);
                item._pickupPrefab = prefab.transform;
            }
            var rounds = weapon.Box != null ? "" : weapon.Ammunition ? OwnRounds(item, donor, root.transform)
                : held != null ? Thrown(item, donor, held, root.transform) : "";
            if (weapon.Ammunition && weapon.Box == null && rounds.Length == 0) rounds = CopyRounds(item, donor);
            if (weapon.Round != null) rounds += Shape(item, donor, weapon.Round);

            AddWeaponTranslations(definition, weapon, donor, registration);
            RuntimeEntryPoint.LogSource?.LogInfo("Weapon item " + item._id + " starts from item " + donor._id + " ("
                + donor._name + "): " + (held != null ? "held " + held.name : "nothing to hold")
                + (Live(item._pickupPrefab) ? ", pickup " + item._pickupPrefab.name : ", no pickup")
                + ", " + rewritten + " id fields rewritten" + calibre + contents
                + (rounds.Length == 0 ? "" : (weapon.Ammunition ? ", fired as itself" : ", thrown as itself") + rounds)
                + (weapon.ReplacesDonor ? "; it replaces the donor." : "."));
        }

        // A weapon the game throws as its own round (the crafted spear) loads the item itself, from round data its held
        // prefab names, so the held copy is pointed at the item's own round data.
        private static string Thrown(ItemData item, ItemData donor, GameObject held, Transform root)
        {
            var weapons = held.GetComponentsInChildren<RangedWeapon>(true);
            var ammo = weapons.Length == 1 ? weapons[0]._ammo : null;
            if (ammo == null || ammo._type != item._id || !Same(ammo._properties, donor._ammoProperties)) return "";
            var rounds = OwnRounds(item, donor, root);
            if (rounds.Length != 0) ammo._properties = item._ammoProperties;
            return rounds;
        }

        // A round that lands as its item's pickup (the thrown spear, an arrow) flies the projectile its round data
        // names and lands as that data's impact object, the donor's own pickup, so a copy came back as the donor. The
        // item gets round data of its own: a copy of the projectile with the item's id in it, landing as a copy of the
        // item's pickup. That copy keeps the pickup's network entity, so another player is handed the item's pickup
        // where it lands, and is named apart, as the impact pool keys its prefabs by name. The projectile keeps the
        // donor's entity, which carries the item instance, so another player is sent the donor's in flight and
        // WeaponModels announces its model as the item's.
        private static string OwnRounds(ItemData item, ItemData donor, Transform root)
        {
            var rounds = donor._ammoProperties;
            if (!Live(rounds) || !Live(item._pickupPrefab)) return "";
            var flies = rounds.Prefabs?._default;
            var lands = rounds.ProjectileInfo?.impactObject;
            if (!Live(flies) || !Live(lands) || !Same(lands.transform, donor._pickupPrefab)) return "";

            // Instantiate copies the round data's projectile and impact settings, so the donor keeps its own.
            var own = item._ammoProperties = Object.Instantiate(rounds);
            own.name = rounds.name;
            own.hideFlags |= HideFlags.DontUnloadUnusedAsset;
            var projectile = Object.Instantiate(flies.gameObject, root, false);
            projectile.name = flies.name;
            var rewritten = NativeFields.ReplaceInComponents(projectile, donor._id, item._id);
            own.Prefabs._default = projectile.transform;
            var landed = Object.Instantiate(item._pickupPrefab.gameObject, root, false);
            landed.name = item._pickupPrefab.name + " " + item._id;
            own.ProjectileInfo.impactObject = landed.GetComponent<ImpactObject>();
            return ": flies as " + projectile.name + " (" + rewritten + " id field(s)), lands as " + landed.name;
        }

        // A round that lands as nothing of its own (a bullet) still gets its own copy of the donor's round data, so it can
        // fly and hit as a different cartridge (BallisticTuning) while the donor keeps its own.
        private static string CopyRounds(ItemData item, ItemData donor)
        {
            var rounds = donor._ammoProperties;
            if (!Live(rounds)) return "";
            var own = item._ammoProperties = Object.Instantiate(rounds);
            own.name = rounds.name;
            own.hideFlags |= HideFlags.DontUnloadUnusedAsset;
            return ": round data of its own";
        }

        // The round's own data takes what the mod gives it; the donor keeps its own.
        private static string Shape(ItemData item, ItemData donor, AmmunitionRound round)
        {
            var properties = item._ammoProperties;
            var info = Live(properties) && !Same(properties, donor._ammoProperties) ? properties.ProjectileInfo : null;
            var theirs = Live(donor._ammoProperties) ? donor._ammoProperties.ProjectileInfo : null;
            if (info == null || info.WasCollected || theirs != null && info.Pointer == theirs.Pointer)
                return ", its round left as the donor's (no round data of its own)";
            if (round.Damage is { } damage) info.muzzleDamage = damage;
            if (round.Pellets is { } pellets)
            {
                properties.ScatterShot = pellets > 1;
                properties.ScatterShotCount = pellets;
            }
            if (round.PelletCone is { } cone) properties.ScatterShotConeAngleDegrees = cone;
            if (round.Projectile is { } projectile) info._projectileType = projectile;
            if (round.Dismember is { } dismember) info._dismember = dismember;
            if (round.Ricochet is { } ricochet) info.ricochetProbabilityMultiplier = ricochet;
            if (round.Effect is { } effect)
            {
                // The list came over with the copy; a new one leaves the donor's.
                var effects = new Il2CppSystem.Collections.Generic.List<StatusEffect>();
                effects.Add(new StatusEffect(effect, round.EffectSeconds));
                info._statusEffects = effects;
            }
            return string.Format(CultureInfo.InvariantCulture, " (damage {0:0.##}, {1}, {2}, dismember {3:0.##}, ricochet x{4:0.##})",
                info.muzzleDamage, properties.ScatterShot ? properties.ScatterShotCount + " pellets in " + properties.ScatterShotConeAngleDegrees + " deg" : "one",
                info._projectileType, info._dismember, info.ricochetProbabilityMultiplier);
        }

        // A box's pickup gives its round, as many as the box says or the donor gave. The game halves the range itself
        // when the pickup wakes, where containers give less ammunition.
        private static string Fill(PickUp pickup, AmmunitionBox box, NativeItemCache cache)
        {
            var range = pickup._amount;
            var gave = ", the donor's pickup gave item " + pickup._itemId + " x " + range._min + "-" + range._max;
            pickup._itemId = box.RoundItemId;
            pickup._itemDataCached = cache.TryGetValue(box.RoundItemId, out var round) ? round : null;
            if (box.MaxRounds > 0)
            {
                range._min = box.MinRounds;
                range._max = box.MaxRounds;
            }
            return gave + ", this one gives item " + box.RoundItemId + " x " + range._min + "-" + range._max;
        }

        // The game reads an item's description from the Items table, so a weapon without its own text takes the
        // donor's entry for the current locale.
        private static void AddWeaponTranslations(NormalizedDefinition definition, WeaponItem weapon, ItemData donor,
            RuntimeRegistration registration)
        {
            registration.Table = LoadedItemsTable();
            var description = weapon.Description;
            if (description == null)
            {
                var donorKey = donor._uiData._translationKey;
                var entry = string.IsNullOrEmpty(donorKey) ? null : registration.Table.GetEntry(donorKey + "_DESC");
                description = entry?.Value ?? registration.Item._uiData._description ?? "";
            }
            var key = TranslationKey(definition.ItemId);
            AddTranslation(registration, key, definition.DisplayName);
            AddTranslation(registration, key + "_PLURAL", definition.DisplayName);
            AddTranslation(registration, key + "_DESC", description);
        }
    }
}
