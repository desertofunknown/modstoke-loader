// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Linq;
using Modstoke.Loader;
using global::Sons.Inventory;
using global::Sons.Items.Core;
using global::Sons.Weapon;
using UnityEngine;
using NativeSlot = global::Sons.Items.Core.WeaponMod.Slot;

namespace Modstoke.Sons
{
    /// <summary>
    /// A slot one weapon's model lacks, added so attachments can go on it: a locator under a named part of the model,
    /// at a pose in that part's frame. The mod that draws the weapon registers it, since it knows where the part is;
    /// attachment specs for that weapon and slot then work as they do on a slot the game's model has.
    /// </summary>
    public sealed class WeaponSlotSpec
    {
        public WeaponSlotSpec(string modId, int weaponItemId, WeaponAttachmentSlot slot, string parent)
        {
            ModId = modId ?? "";
            WeaponItemId = weaponItemId;
            Slot = slot;
            Parent = parent ?? "";
        }

        public string ModId { get; }
        public int WeaponItemId { get; }
        public WeaponAttachmentSlot Slot { get; }

        /// <summary>
        /// The name of the part under the weapon's model the locator rides on, for example the slide a pistol's
        /// optic plate is cut into, so it moves with it. Empty for the model's own root (the object with WeaponMods).
        /// </summary>
        public string Parent { get; }

        /// <summary>The locator's place in the parent's frame: an attachment's Offset and Rotation start from it.</summary>
        public Vector3 Position { get; init; }

        public Quaternion Rotation { get; init; } = Quaternion.identity;

        /// <summary>
        /// Other places for the locator, tried in order on a copy of the model that has no part named Parent: the
        /// crafting mat's and a dropped copy are often one merged mesh without the held model's moving parts, so the
        /// slot rides a locator they share, at the place that matches.
        /// </summary>
        public IReadOnlyList<WeaponSlotPlace> Elsewhere { get; init; } = Array.Empty<WeaponSlotPlace>();
    }

    /// <summary>A slot locator's place: the part it rides by name (empty for the model's root) and its pose there.</summary>
    public readonly record struct WeaponSlotPlace(string Parent, Vector3 Position, Quaternion Rotation);

    public static partial class WeaponAttachments
    {
        private static readonly Dictionary<(int Weapon, WeaponAttachmentSlot Slot), WeaponSlotSpec> AddedSlots = new();
        private static readonly HashSet<(int Weapon, WeaponAttachmentSlot Slot)> AddedSlotsLogged = new();
        private static readonly HashSet<int> HostsLogged = new();
        private static readonly List<WeaponMods> StandIns = new();
        private static readonly HashSet<int> StandInsRetired = new();

        /// <summary>
        /// Gives a weapon item's model a slot it lacks. Each copy of the model (held, other players', on the crafting
        /// mat, dropped) takes the locator when an attachment first goes on that slot, and a model with no slots of its
        /// own (no WeaponMods, as the game's revolver) takes the game's component for them over the slot's part. A slot
        /// the model already has is left as the game made it. Repeating an identical spec is accepted; a different one
        /// for the same weapon and slot is refused.
        /// </summary>
        public static bool TryAddSlot(WeaponSlotSpec spec, out string status)
        {
            status = "";
            if (spec == null || spec.ModId.Length == 0 || !Enum.IsDefined(spec.Slot))
            {
                status = "A slot spec with a mod id and known slot is required.";
                return false;
            }
            var key = (spec.WeaponItemId, spec.Slot);
            if (spec.Elsewhere == null)
            {
                status = "Elsewhere must be a list, empty for none.";
                return false;
            }
            if (AddedSlots.TryGetValue(key, out var existing))
            {
                var same = existing.Parent == spec.Parent && existing.Position == spec.Position && existing.Rotation == spec.Rotation
                    && existing.Elsewhere.SequenceEqual(spec.Elsewhere);
                status = same ? "" : "Item " + spec.WeaponItemId + " already has a " + spec.Slot + " slot from " + existing.ModId + ".";
                return same;
            }
            if (!ItemDatabaseManager.TryFindItemById(spec.WeaponItemId, out var weapon) || !Alive(weapon))
            {
                status = "The weapon item must be registered first.";
                return false;
            }
            EnsureHooks();
            AddedSlots.Add(key, spec);
            RuntimeEntryPoint.LogSource?.LogInfo("Item " + spec.WeaponItemId + " takes attachments on a " + spec.Slot + " slot on "
                + (spec.Parent.Length == 0 ? "its model" : "'" + spec.Parent + "'") + " (" + spec.ModId + ").");
            return true;
        }

        // Before the game looks for the slot: a model without it gets the registered locator. ApplyMod is the one way
        // the game puts a mod on a model (SwitchMods calls it per mod), so every copy passes here.
        private static void BeforeApplyMod(WeaponMods __instance, WeaponMod __0)
        {
            try
            {
                if (AddedSlots.Count == 0 || __0 == null || !ByHash.TryGetValue(__0.Id, out var registration) || !Alive(__instance)) return;
                var slot = (WeaponAttachmentSlot)(int)__0.AttachesToSlot;
                if (!TryAddedSlot(registration.Spec.WeaponItemId, slot, out var spec) || __instance.HasSlot(__0.AttachesToSlot)) return;
                var locations = __instance._modLocations;
                if (locations == null || locations.WasCollected) return;
                Transform parent = null;
                var place = new WeaponSlotPlace(spec.Parent, spec.Position, spec.Rotation);
                Transform[] parts = null;
                for (var i = -1; i < spec.Elsewhere.Count && parent == null; i++)
                {
                    if (i >= 0) place = spec.Elsewhere[i];
                    if (place.Parent.Length == 0)
                    {
                        parent = __instance.transform;
                        break;
                    }
                    parts ??= __instance.GetComponentsInChildren<Transform>(true);
                    foreach (var part in parts)
                        if (part.name == place.Parent)
                        {
                            parent = part;
                            break;
                        }
                }
                if (parent == null)
                {
                    if (AddedSlotsLogged.Add((spec.WeaponItemId, slot)))
                        RuntimeEntryPoint.LogSource?.LogWarning("Item " + spec.WeaponItemId + "'s model '" + __instance.name + "' has no part '"
                            + string.Join("' or '", spec.Elsewhere.Select(other => other.Parent).Prepend(spec.Parent)) + "' for its " + slot
                            + " slot; attachments on it stay off this copy.");
                    return;
                }
                // Named as the game names its own, so code that looks for a slot's locator finds this one too.
                var locator = new GameObject(slot + "ModLocator").transform;
                locator.SetParent(parent, false);
                locator.localPosition = place.Position;
                locator.localRotation = place.Rotation;
                locator.gameObject.layer = parent.gameObject.layer;
                locations.Add(new WeaponMods.ModLink { Slot = (NativeSlot)(int)slot, Location = locator });
            }
            catch (Exception error)
            {
                RuntimeEntryPoint.LogSource?.LogWarning("Adding a weapon slot failed: " + error.Message);
            }
        }

        // Before a weapon's module looks for the WeaponMods on its model (on every copy, and again once a held weapon's
        // rig has loaded): a model of a weapon with an added slot that has none of its own gets one, so the game puts
        // attachments on it as on any other. The game's revolver has none on any of its models.
        private static void BeforeWeaponRefresh(ItemInstance __0, GameObject __1)
        {
            try
            {
                if (AddedSlots.Count == 0 || __0 == null || __0.WasCollected || !Alive(__1)) return;
                WeaponSlotSpec spec = null;
                var session = WeaponItems.SessionIdOf(__0._itemID);
                foreach (var pair in AddedSlots)
                    if (pair.Key.Weapon == __0._itemID || WeaponItems.SessionIdOf(pair.Key.Weapon) == session)
                    {
                        spec = pair.Value;
                        break;
                    }
                if (spec == null) return;
                var found = __1.GetComponentsInChildren<WeaponMods>(true);
                if (found.Length > 1) RetireStandIn(__0._itemID, __1, found);
                if (found.Length != 0) return;
                var host = SlotHost(__1.transform, spec);
                if (host == null) return;
                var mods = host.gameObject.AddComponent<WeaponMods>();
                mods._modLocations ??= new Il2CppSystem.Collections.Generic.List<WeaponMods.ModLink>();
                StandIns.RemoveAll(standIn => !Alive(standIn));
                StandIns.Add(mods);
                if (HostsLogged.Add(__0._itemID))
                    RuntimeEntryPoint.LogSource?.LogInfo("Item " + __0._itemID + "'s model '" + __1.name + "' has no slots of its own; its "
                        + "added slots go on '" + host.name + "'.");
            }
            catch (Exception error)
            {
                RuntimeEntryPoint.LogSource?.LogWarning("Giving a weapon model its added slots failed: " + error.Message);
            }
        }

        // A held weapon's rig, which carries the game's own component, can load after the model's first refresh. The game
        // looks for the component from its weapon down and keeps the first it finds, which can be the stand-in on the
        // root, and then the rig's slots (the rifle's rail among them) take nothing. The stand-in goes, with the locators
        // it added and what sits on them, and the refresh puts every attachment on the rig's own, adding the slot there.
        private static void RetireStandIn(int itemId, GameObject model, IEnumerable<WeaponMods> found)
        {
            foreach (var mods in found)
            {
                if (!StandIns.Exists(standIn => Alive(standIn) && standIn.Pointer == mods.Pointer)) continue;
                var links = mods._modLocations;
                if (links != null && !links.WasCollected)
                    foreach (var link in links)
                        if (link != null && Alive(link.Location)) UnityEngine.Object.DestroyImmediate(link.Location.gameObject);
                StandIns.RemoveAll(standIn => !Alive(standIn) || standIn.Pointer == mods.Pointer);
                if (StandInsRetired.Add(itemId))
                    RuntimeEntryPoint.LogSource?.LogInfo("Item " + itemId + "'s model '" + model.name + "' has its own slots once its rig "
                        + "loads; the stand-in on '" + mods.name + "' goes then.");
                UnityEngine.Object.DestroyImmediate(mods);
            }
        }

        // The object over the slot's part, its first place found or one of the others, that is outermost under the
        // item's: a held weapon's loaded rig, which the game may load again, takes it along when it goes.
        private static Transform SlotHost(Transform item, WeaponSlotSpec spec)
        {
            Transform[] parts = null;
            for (var i = -1; i < spec.Elsewhere.Count; i++)
            {
                var name = i < 0 ? spec.Parent : spec.Elsewhere[i].Parent;
                if (name.Length == 0) return item;
                parts ??= item.GetComponentsInChildren<Transform>(true);
                foreach (var part in parts)
                {
                    if (part.name != name) continue;
                    var host = part;
                    while (host.Pointer != item.Pointer && host.parent != null && host.parent.Pointer != item.Pointer) host = host.parent;
                    return host;
                }
            }
            return null;
        }

        private static bool TryAddedSlot(int weaponItemId, WeaponAttachmentSlot slot, out WeaponSlotSpec spec)
        {
            if (AddedSlots.TryGetValue((weaponItemId, slot), out spec)) return true;
            // A replaced game weapon is registered under one id and carried under the other.
            var session = WeaponItems.SessionIdOf(weaponItemId);
            foreach (var pair in AddedSlots)
                if (pair.Key.Slot == slot && WeaponItems.SessionIdOf(pair.Key.Weapon) == session)
                {
                    spec = pair.Value;
                    return true;
                }
            return false;
        }
    }
}
