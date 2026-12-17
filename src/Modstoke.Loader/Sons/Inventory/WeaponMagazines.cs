// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.Json;
using HarmonyLib;
using Modstoke.Loader;
using Modstoke.Sons.Gameplay;
using global::Sons.Gameplay;
using global::Sons.Inventory;
using global::Sons.Items.Core;
using global::Sons.Weapon;
using TheForest.Items.Inventory;
using TheForest.Utils;

namespace Modstoke.Sons
{
    /// <summary>
    /// Magazines and speedloaders carried as items. Each one the player carries holds rounds of one kind, kept per
    /// player in the world save. A gun given detachable magazines reloads by seating the fullest one of the round it is
    /// set to, keeps the round in its chamber, and the magazine taken out goes back into the pockets with what was left
    /// in it, also when it is reloaded with another kind. A revolver given speedloaders empties its cylinder into the
    /// pockets and takes the fullest loader's rounds at once, and the loader goes back empty. A reload that would leave
    /// the gun with fewer rounds than it has, or with no filled one of that round carried, tops the gun up from loose
    /// rounds as the game does.
    /// </summary>
    /// <remarks>
    /// The rounds in a magazine stay in the inventory's count of that round; a magazine only says which of them it
    /// holds, so the game's own checks and a save opened without the mod see the rounds. A carried magazine the
    /// record doesn't know yet (found, given) is empty. A magazine is a counted item: the game's drop hands its pickup
    /// any one instance, so nothing says which was dropped, and keeps nothing on the pickup but the item and, as a mod's
    /// item lying in the world save, a name. So a drop takes the emptiest, its rounds leave the pockets with it and are
    /// kept in the world save under that name, and taking the pickup puts them back, past the pockets' room falling loose
    /// at the player's feet. One that leaves the pockets otherwise (used up, a pickup the save doesn't keep) takes the
    /// emptiest along, its rounds loose. Single player and on a host; a gun of a client of someone else's server reloads
    /// as the game's. A magazine keeps its rounds on the ground in single player only: on a host a client could take it,
    /// so there a drop leaves its rounds in the pockets.
    /// </remarks>
    public static class WeaponMagazines
    {
        private const string StoreId = "modstoke.loader";

        private sealed class Kind
        {
            internal int MagazineItemId, Rounds;
            internal MagazineKind Type;
            internal string ModId;
        }

        private static readonly Dictionary<int, Kind> ByGun = new(), ByMagazine = new();
        private static IPlayerRecords<MagazinesRecord> _records;
        private static IWorldState<DroppedRecord> _dropped;
        private static bool _hooked, _commandAdded;
        private static string _lastReload = "none yet", _lastDrop = "none yet";

        // A drop is a magazine leaving the pockets and a pickup of it spawning, in one call of the game's and in either
        // order: the inventory's drop spawns the pickup first, the SDK's takes the item out first. The first waits here.
        private struct Drop
        {
            internal int Frame, Item, Removed, Count;
            internal PickUp Pickup;
        }

        private static Drop _drop;

        // The pickup whose untaken rest the game is dropping again as a new pickup.
        private static PickUp _redropOf;
        private static int _redropFrame = -1;

        // The held gun's round and count as the game's switch of round began, which empties the gun into the pockets
        // before it reloads with the other kind.
        private struct Switch
        {
            internal int Gun, Round, Count;
            internal float At;
        }

        private static Switch _switch;

        /// <summary>
        /// Gives a gun detachable magazines: carried items of <paramref name="magazineItemId"/>, each holding up to
        /// <paramref name="rounds"/> of any round the gun loads. The gun then holds that many and one in the chamber.
        /// </summary>
        public static bool TryAdd(string modId, int gunItemId, int magazineItemId, int rounds, out string problem) =>
            TryAdd(modId, gunItemId, magazineItemId, rounds, MagazineKind.Detachable, out problem);

        /// <summary>
        /// Gives a gun magazines or speedloaders of <paramref name="type"/>: carried items of
        /// <paramref name="magazineItemId"/>, each holding up to <paramref name="rounds"/> of any round the gun loads.
        /// </summary>
        public static bool TryAdd(string modId, int gunItemId, int magazineItemId, int rounds, MagazineKind type, out string problem)
        {
            problem = null;
            if (string.IsNullOrWhiteSpace(modId) || gunItemId <= 0 || magazineItemId <= 0 || rounds <= 0 || rounds > 200
                || !Enum.IsDefined(type))
                problem = "A mod id, a gun, a magazine item, its kind and from 1 to 200 rounds are needed.";
            else if (ByGun.TryGetValue(gunItemId, out var held) && (held.MagazineItemId != magazineItemId || held.ModId != modId))
                problem = "Item " + gunItemId + " already takes magazine item " + held.MagazineItemId + " from " + held.ModId + ".";
            else if (ByMagazine.TryGetValue(magazineItemId, out var known) && (known.Rounds != rounds || known.Type != type))
                problem = "Magazine item " + magazineItemId + " already holds " + known.Rounds + " rounds as a " + known.Type + ".";
            if (problem != null) return false;
            var kind = ByMagazine.TryGetValue(magazineItemId, out var same) ? same
                : new Kind { MagazineItemId = magazineItemId, Rounds = rounds, Type = type, ModId = modId };
            ByMagazine[magazineItemId] = kind;
            ByGun[gunItemId] = kind;
            Hook();
            WeaponCapacity.Watch();
            return true;
        }

        /// <summary>The magazine item a gun takes, or 0.</summary>
        public static int MagazineOf(int gunItemId) => ByGun.TryGetValue(gunItemId, out var kind) ? kind.MagazineItemId : 0;

        /// <summary>The local player's carried magazines of an item and what each holds, fullest first.</summary>
        public static MagazineFill[] Fills(int magazineItemId)
        {
            if (!ByMagazine.ContainsKey(magazineItemId) || !TryRecord(out _, out var record, out var inventory)) return Array.Empty<MagazineFill>();
            Settle(record, inventory);
            var fills = new List<MagazineFill>();
            foreach (var held in record.Carried)
                if (held.Magazine == magazineItemId) fills.Add(new MagazineFill(held.Magazine, held.Count > 0 ? held.Round : 0, held.Count));
            fills.Sort((a, b) => b.Rounds.CompareTo(a.Rounds));
            return fills.ToArray();
        }

        /// <summary>
        /// Presses up to <paramref name="most"/> loose rounds of one kind into the local player's carried magazines of
        /// an item, the fullest of that round first, then empty ones. Returns how many went in.
        /// </summary>
        public static int Fill(int magazineItemId, int roundItemId, int most = int.MaxValue)
        {
            if (!ByMagazine.TryGetValue(magazineItemId, out var kind) || most <= 0 || !Takes(magazineItemId, roundItemId)
                || !TryRecord(out var key, out var record, out var inventory))
                return 0;
            Settle(record, inventory);
            var loose = inventory.AmountOf(roundItemId, true, false) - Reserved(record, roundItemId);
            var pressed = 0;
            while (pressed < most && loose > 0)
            {
                Held best = null;
                foreach (var held in record.Carried)
                {
                    if (held.Magazine != magazineItemId || held.Count >= kind.Rounds || held.Count > 0 && held.Round != roundItemId) continue;
                    if (best == null || held.Count > best.Count) best = held;
                }
                if (best == null) break;
                var into = Math.Min(Math.Min(kind.Rounds - best.Count, loose), most - pressed);
                best.Round = roundItemId;
                best.Count += into;
                loose -= into;
                pressed += into;
            }
            if (pressed > 0) _records.Write(key, record);
            return pressed;
        }

        /// <summary>
        /// Fills the local player's carried magazines of an item from loose rounds: each partly filled one with the round
        /// it holds, then the empty ones with the round the player carries most of. Returns the line for the player, or
        /// null for an item that is no magazine. The mat's click on a magazine (<see cref="ItemMatAction.Use"/>).
        /// </summary>
        public static string FillFromPockets(int magazineItemId)
        {
            if (!ByMagazine.TryGetValue(magazineItemId, out var kind)) return null;
            var text = LocalizationStartup.Text;
            var lines = kind.Type == MagazineKind.Speedloader ? "hud.speedloaders." : "hud.magazines.";
            if (!TryRecord(out _, out var record, out var inventory)) return text[lines + "remote"];
            Settle(record, inventory);
            var pressed = 0;
            var partly = new List<int>();
            foreach (var held in record.Carried)
                if (held.Magazine == magazineItemId && held.Count > 0 && held.Count < kind.Rounds && !partly.Contains(held.Round))
                    partly.Add(held.Round);
            foreach (var round in partly) pressed += Fill(magazineItemId, round);
            if (record.Carried.Exists(held => held.Magazine == magazineItemId && held.Count == 0))
            {
                int most = 0, chosen = 0;
                foreach (var round in RoundsFor(magazineItemId))
                {
                    var loose = inventory.AmountOf(round, true, false) - Reserved(record, round);
                    if (loose <= most) continue;
                    most = loose;
                    chosen = round;
                }
                if (chosen != 0) pressed += Fill(magazineItemId, chosen);
            }
            int full = 0, carried = 0;
            foreach (var held in record.Carried)
            {
                if (held.Magazine != magazineItemId) continue;
                carried++;
                if (held.Count >= kind.Rounds) full++;
            }
            if (pressed > 0)
                return text.Get(lines + "filled", ("rounds", pressed.ToString(CultureInfo.CurrentCulture)),
                    ("full", full.ToString(CultureInfo.CurrentCulture)), ("carried", carried.ToString(CultureInfo.CurrentCulture)));
            return text[lines + (full == carried ? "full" : "none")];
        }

        private static List<int> RoundsFor(int magazineItemId)
        {
            var rounds = new List<int>();
            foreach (var (gun, kind) in ByGun)
                if (kind.MagazineItemId == magazineItemId)
                    foreach (var round in WeaponRounds.Of(gun))
                        if (!rounds.Contains(round)) rounds.Add(round);
            return rounds;
        }

        // The game's guns that take the magazine's item take any round of theirs in it.
        private static bool Takes(int magazineItemId, int roundItemId)
        {
            foreach (var (gun, kind) in ByGun)
                if (kind.MagazineItemId == magazineItemId && Array.IndexOf(WeaponRounds.Of(gun), roundItemId) >= 0)
                    return true;
            return false;
        }

        /// <summary>The round in the chamber the gun holds over its magazine: 1 for a gun with detachable magazines.</summary>
        internal static int Chamber(int gunItemId) => ByGun.TryGetValue(gunItemId, out var kind) && kind.Type == MagazineKind.Detachable ? 1 : 0;

        /// <summary>
        /// Whether a reload of the gun in the right hand begun now would seat one of its carried magazines or speedloaders,
        /// as the reload chooses: the fullest filled with the round the gun is set to, where it leaves the gun more rounds
        /// than it has. False for another gun than the one in hand, a gun given none, and where reloads go as the game's (a
        /// client of someone else's server). A hand track asks as the reload's states begin (<c>"when": "loader"</c>).
        /// </summary>
        public static bool WillSwap(int gunItemId)
        {
            var inventory = LocalPlayer.Inventory;
            var item = inventory != null && inventory ? inventory.RightHandItem : null;
            if (item == null || item.WasCollected || item._itemID != gunItemId || item.ItemObject is not { } held || !held) return false;
            return WillSwap(held.GetComponentInChildren<RangedWeapon>(true));
        }

        // The same for the ranged weapon of the gun in hand.
        internal static bool WillSwap(RangedWeapon weapon)
        {
            try
            {
                if (weapon == null || !weapon || weapon._ammo is not { } ammo || ammo.WasCollected || !ammo._usesInternalAmmoStorage
                    || !TryRecord(out _, out var record, out var inventory) || inventory.RightHandItem is not { } held
                    || held.WasCollected || !ByGun.TryGetValue(held._itemID, out var kind))
                    return false;
                Settle(record, inventory);
                return Choose(record, kind, held._itemID, ammo._type, Math.Max(0, ammo._currentCount), ammo._maxCount) != null;
            }
            catch (Exception)
            {
                return false;
            }
        }

        internal static void Install()
        {
            if (_records != null) return;
            _records = GameplayStore.RegisterPlayers<MagazinesRecord>(StoreId, "magazines", MagazinesRecord.Version,
                (int _, JsonElement _, out MagazinesRecord value) => { value = null; return false; }, () => new MagazinesRecord());
            // A record of nothing but empty magazines is dropped when the share runs over.
            _records.SetCompaction(record => record.Carried.Exists(held => held.Count > 0) ? record : null);
            _dropped = GameplayStore.RegisterWorld<DroppedRecord>(StoreId, "magazines-dropped", DroppedRecord.Version, null, () => new DroppedRecord());
            SaveLifecycle.Lifecycle += OnSaveLifecycle;
        }

        private static void Hook()
        {
            if (!_commandAdded)
                _commandAdded = ServerHosting.RegisterCommand("weapon.magazines", "weapon.magazines [fill <magazine id> <round id> [count] | use <magazine id> | drop <magazine id> [count] | take]: what each gun takes, the carried and dropped magazines and the last reload and drop; press rounds into magazines, fill them as a click on the mat does, drop one as the inventory does (several as one pickup), or take the nearest lying one", Command);
            if (_hooked || GameBuild.IsDedicatedServer) return;
            _hooked = true;
            var harmony = new HarmonyLib.Harmony(RuntimeEntryPoint.PluginGuid + ".sons-weapon-magazines");
            try
            {
                harmony.Patch(AccessTools.Method(typeof(RangedWeaponController), nameof(RangedWeaponController.ReloadAmmo),
                        new[] { typeof(RangedWeapon), typeof(bool) }),
                    prefix: new HarmonyMethod(typeof(WeaponMagazines), nameof(BeforeReload)),
                    postfix: new HarmonyMethod(typeof(WeaponMagazines), nameof(AfterReload)));
                harmony.Patch(AccessTools.Method(typeof(RangedWeaponController), nameof(RangedWeaponController.CycleAmmoType), Type.EmptyTypes),
                    prefix: new HarmonyMethod(typeof(WeaponMagazines), nameof(BeforeSwitch)));
            }
            catch (Exception error)
            {
                RuntimeEntryPoint.LogSource?.LogWarning("Guns with magazines reload from loose rounds as the game's: " + error.Message);
            }
            try
            {
                harmony.Patch(AccessTools.Method(typeof(PlayerInventory), nameof(PlayerInventory.RemoveItem),
                        new[] { typeof(int), typeof(int), typeof(bool), typeof(bool), typeof(bool), typeof(ItemInstance), typeof(bool) }),
                    prefix: new HarmonyMethod(typeof(WeaponMagazines), nameof(BeforeRemove)),
                    postfix: new HarmonyMethod(typeof(WeaponMagazines), nameof(AfterRemove)));
                // After DroppedItems' postfix, which gives a mod item's pickup its name in the world save.
                harmony.Patch(AccessTools.Method(typeof(PlayerInventory), nameof(PlayerInventory.DropItemInternal), new[]
                        { typeof(int), typeof(ItemInstance), typeof(bool), typeof(UnityEngine.GameObject).MakeByRefType(), typeof(int) }),
                    postfix: new HarmonyMethod(typeof(WeaponMagazines), nameof(AfterSpawn)) { priority = Priority.Last });
                // Collect calls it, then drops again as a new pickup what the pockets had no room for (DoFakeDrop).
                harmony.Patch(AccessTools.Method(typeof(PickUp), nameof(PickUp.MainEffect), Type.EmptyTypes),
                    prefix: new HarmonyMethod(typeof(WeaponMagazines), nameof(BeforeTake)),
                    postfix: new HarmonyMethod(typeof(WeaponMagazines), nameof(AfterTake)));
                harmony.Patch(AccessTools.Method(typeof(PickUp), nameof(PickUp.DoFakeDrop), Type.EmptyTypes),
                    prefix: new HarmonyMethod(typeof(WeaponMagazines), nameof(BeforeRedrop)),
                    postfix: new HarmonyMethod(typeof(WeaponMagazines), nameof(AfterRedrop)));
            }
            catch (Exception error)
            {
                RuntimeEntryPoint.LogSource?.LogWarning("Dropped magazines leave their rounds in the pockets: " + error.Message);
            }
        }

        private static bool TryRecord(out PlayerKey key, out MagazinesRecord record, out PlayerInventory inventory)
        {
            key = default;
            record = null;
            inventory = LocalPlayer.Inventory;
            if (_records == null || !_records.IsReady || _records.IsReadOnly || inventory == null || !inventory
                || BoltNetwork.isRunning && !BoltNetwork.isServer || PlayerInventoryEnforcement.StrictInventoryArmed
                || !GameplayAuthority.TryGetLocalKey(out key))
                return false;
            record = _records.GetOrCreate(key);
            return record != null;
        }

        // The record against what is carried: one entry a magazine, and no more rounds in them than the pockets hold.
        // Rounds spent some other way (another gun loading the same round loose) come out of the emptiest first. Halfway
        // through a drop or a take, the magazines moving count as still where they were.
        private static void Settle(MagazinesRecord record, PlayerInventory inventory, int magazine = 0, int moving = 0)
        {
            var changed = false;
            foreach (var item in ByMagazine.Keys)
            {
                var carried = Math.Max(0, inventory.AmountOf(item, true, false) + (item == magazine ? moving : 0));
                var known = record.Carried.FindAll(held => held.Magazine == item);
                for (var i = known.Count; i < carried; i++)
                {
                    record.Carried.Add(new Held { Magazine = item });
                    changed = true;
                }
                if (known.Count <= carried) continue;
                known.Sort((a, b) => a.Count.CompareTo(b.Count));
                for (var i = 0; i < known.Count - carried; i++) record.Carried.Remove(known[i]);
                changed = true;
            }
            var rounds = new HashSet<int>();
            foreach (var held in record.Carried)
                if (held.Count > 0) rounds.Add(held.Round);
            foreach (var round in rounds)
            {
                var over = Reserved(record, round) - Math.Max(0, inventory.AmountOf(round, true, false));
                if (over <= 0) continue;
                var holding = record.Carried.FindAll(held => held.Count > 0 && held.Round == round);
                holding.Sort((a, b) => a.Count.CompareTo(b.Count));
                foreach (var held in holding)
                {
                    var off = Math.Min(over, held.Count);
                    held.Count -= off;
                    over -= off;
                    if (over == 0) break;
                }
                changed = true;
            }
            if (changed && GameplayAuthority.TryGetLocalKey(out var key)) _records.Write(key, record);
        }

        private static int Reserved(MagazinesRecord record, int round)
        {
            var reserved = 0;
            foreach (var held in record.Carried)
                if (held.Count > 0 && held.Round == round) reserved += held.Count;
            return reserved;
        }

        private struct Reload
        {
            internal RangedWeapon.Ammo Ammo;
            internal int Most;
        }

        // The game adds what room the gun has, up to what the pockets hold, and takes that many loose rounds. For a gun
        // with magazines the swap is done here and the gun is told it is full, so the game adds nothing; a gun with no
        // filled magazine carried that would leave it fuller, or with a longer one fitted than the carried ones (an
        // attachment), is told it has room only for the loose rounds outside the magazines, and for no chambered round
        // when empty.
        private static void BeforeReload(RangedWeaponController __instance, RangedWeapon __0, out Reload __state)
        {
            __state = default;
            try
            {
                var weapon = __0 != null && __0 ? __0 : __instance != null ? __instance._rangedWeapon : null;
                // The gun's item is the one in hand: a Modstoke gun draws with its donor's weapon, whose own id is the donor's.
                if (weapon == null || !weapon || weapon._ammo is not { } ammo || ammo.WasCollected || !ammo._usesInternalAmmoStorage
                    || !TryRecord(out var key, out var record, out var inventory) || inventory.RightHandItem is not { } held
                    || held.WasCollected || !ByGun.TryGetValue(held._itemID, out var kind))
                    return;
                Settle(record, inventory);
                var gun = held._itemID;
                var round = ammo._type;
                var count = Math.Max(0, ammo._currentCount);
                var most = ammo._maxCount;
                __state = new Reload { Ammo = ammo, Most = most };
                // After a switch of round the gun's magazine comes out with the rounds it had, the chambered one loose.
                var switched = _switch;
                if (switched.Gun == gun) _switch = default;
                var kept = kind.Type == MagazineKind.Detachable && switched.Gun == gun && switched.Round != 0 && switched.Round != round
                    && count == 0 && UnityEngine.Time.realtimeSinceStartup - switched.At < 15f ? Math.Max(0, switched.Count - Chamber(gun)) : 0;
                var best = Choose(record, kind, gun, round, count, most);
                var chambered = count > 0 ? Chamber(gun) : 0;
                if (best != null && Swap(inventory, ammo, kind, gun, best, count, most, out var seated))
                {
                    if (held.TryGetModule<global::Sons.Inventory.RangedWeaponItemInstanceModule>(out var module) && module != null)
                        module._ammoCount = ammo._currentCount;
                    ammo._maxCount = ammo._currentCount;
                    if (kept > 0)
                    {
                        best.Count = kept;
                        best.Round = switched.Round;
                    }
                    _records.Write(key, record);
                    _lastReload = kind.Type == MagazineKind.Speedloader
                        ? "item " + gun + " took " + seated + " of " + round + " from a speedloader; " + count + " back in the pockets"
                        : "item " + gun + " seated " + seated + " of " + round + " over " + chambered + " chambered; the magazine out holds " + best.Count
                            + (kept > 0 ? " of " + switched.Round : "");
                    return;
                }
                // No filled one of the new round: an empty carried magazine goes in to be topped up, and the gun's comes out.
                var spare = kept > 0 ? record.Carried.Find(carried => carried.Magazine == kind.MagazineItemId && carried.Count == 0) : null;
                if (spare != null)
                {
                    spare.Count = kept;
                    spare.Round = switched.Round;
                    _records.Write(key, record);
                }
                var loose = Math.Max(0, inventory.AmountOf(round, true, false) - Reserved(record, round));
                var room = Math.Min(most - count, loose);
                if (count == 0) room = Math.Min(room, most - Chamber(gun));
                ammo._maxCount = count + Math.Max(0, room);
                _lastReload = "item " + gun + " topped up from " + loose + " loose of " + round
                    + (best != null ? " (the pockets had no room for the magazine taken out)" : most - Chamber(gun) > kind.Rounds ? " (a longer magazine is fitted)" : "")
                    + (spare != null ? "; the magazine out holds " + kept + " of " + switched.Round : "");
            }
            catch (Exception error)
            {
                RuntimeEntryPoint.LogSource?.LogWarning("A magazine change failed; the gun reloads as the game's: " + error.Message);
            }
        }

        // The carried magazine a reload seats: the fullest filled with the round the gun is set to, unless a longer one is
        // fitted than the carried ones (an attachment) or it would leave the gun no more rounds than it has.
        private static Held Choose(MagazinesRecord record, Kind kind, int gun, int round, int count, int most)
        {
            Held best = null;
            if (most - Chamber(gun) <= kind.Rounds)
                foreach (var carried in record.Carried)
                    if (carried.Magazine == kind.MagazineItemId && carried.Round == round && carried.Count > 0 && (best == null || carried.Count > best.Count))
                        best = carried;
            // Not a magazine that would leave fewer rounds in the gun than it has.
            var chambered = count > 0 ? Chamber(gun) : 0;
            return best != null && chambered + Math.Min(best.Count, most - chambered) <= count ? null : best;
        }

        // The fullest magazine of the round into the gun over its chambered round, and the one in it back into the pockets
        // as that magazine's entry; for a speedloader, the cylinder's rounds back into the pockets loose and the loader
        // empty. Undone, and false, when the pockets can't take the rounds back.
        private static bool Swap(PlayerInventory inventory, RangedWeapon.Ammo ammo, Kind kind, int gun, Held best, int count, int most, out int seated)
        {
            var round = ammo._type;
            var chambered = count > 0 ? Chamber(gun) : 0;
            var old = count - chambered;
            var take = Math.Min(best.Count, most - chambered);
            seated = best.Count;
            var before = inventory.AmountOf(round, true, false);
            inventory.RemoveItem(round, take);
            if (old > 0) inventory.AddItem(round, old, true, false, null);
            var now = inventory.AmountOf(round, true, false);
            if (now != before - take + old)
            {
                var off = now - (before - take);
                if (off > 0) inventory.RemoveItem(round, off);
                inventory.AddItem(round, take, true, false, null);
                return false;
            }
            best.Count = kind.Type == MagazineKind.Speedloader ? best.Count - take : old;
            best.Round = best.Count > 0 ? round : 0;
            ammo._currentCount = chambered + take;
            return true;
        }

        private static void AfterReload(Reload __state)
        {
            if (__state.Ammo is { } ammo && !ammo.WasCollected) ammo._maxCount = __state.Most;
        }

        private static void BeforeSwitch(RangedWeaponController __instance)
        {
            try
            {
                var weapon = __instance != null && __instance ? __instance._rangedWeapon : null;
                var inventory = LocalPlayer.Inventory;
                if (weapon == null || !weapon || weapon._ammo is not { } ammo || ammo.WasCollected || inventory == null || !inventory
                    || inventory.RightHandItem is not { } held || held.WasCollected || !ByGun.ContainsKey(held._itemID))
                    return;
                _switch = new Switch { Gun = held._itemID, Round = ammo._type, Count = Math.Max(0, ammo._currentCount), At = UnityEngine.Time.realtimeSinceStartup };
            }
            catch (Exception error)
            {
                RuntimeEntryPoint.LogSource?.LogWarning("A switch of round empties the gun's magazine loose: " + error.Message);
            }
        }

        private static void BeforeRemove(PlayerInventory __instance, int __0, out int __state)
        {
            __state = ByMagazine.ContainsKey(__0) ? __instance.AmountOf(__0, true, false) : -1;
        }

        private static void AfterRemove(PlayerInventory __instance, int __0, int __state)
        {
            if (__state < 0) return;
            var removed = __state - __instance.AmountOf(__0, true, false);
            if (removed <= 0) return;
            var frame = UnityEngine.Time.frameCount;
            if (_drop.Frame == frame && _drop.Item == __0 && _drop.Pickup != null)
            {
                var drop = _drop;
                _drop = default;
                Dropped(drop.Pickup, __0, Math.Min(removed, drop.Count));
            }
            else _drop = new Drop { Frame = frame, Item = __0, Removed = removed };
        }

        private static void AfterSpawn(int __0, UnityEngine.GameObject __3, int __4, bool __runOriginal)
        {
            if (!__runOriginal || !ByMagazine.ContainsKey(__0) || __3 == null || !__3) return;
            var pickup = __3.GetComponent<PickUp>();
            if (pickup == null || !pickup) return;
            var frame = UnityEngine.Time.frameCount;
            if (_redropFrame == frame && _redropOf != null)
            {
                Redropped(_redropOf, pickup);
                return;
            }
            var count = Math.Max(1, __4);
            if (_drop.Frame == frame && _drop.Item == __0 && _drop.Pickup == null && _drop.Removed > 0)
            {
                var removed = _drop.Removed;
                _drop = default;
                Dropped(pickup, __0, Math.Min(removed, count));
            }
            else _drop = new Drop { Frame = frame, Item = __0, Pickup = pickup, Count = count };
        }

        // The emptiest carried magazines, as many as went into the pickup, go with it: their rounds out of the pockets and
        // into the world save under the pickup's name. A pickup the save doesn't keep has none, and Settle later takes the
        // emptiest along with its rounds loose. So does a host's drop in a multiplayer game: a client could take the pickup,
        // and its rounds would go with nobody.
        private static void Dropped(PickUp pickup, int magazine, int count)
        {
            if (BoltNetwork.isRunning) return;
            try
            {
                var name = SavedName(pickup);
                if (name == null || _dropped is not { IsReady: true, IsReadOnly: false } || !_dropped.TryRead(out var lying) || lying == null
                    || !TryRecord(out var key, out var record, out var inventory))
                    return;
                Settle(record, inventory, magazine, count);
                var known = record.Carried.FindAll(held => held.Magazine == magazine);
                known.Sort((a, b) => a.Count.CompareTo(b.Count));
                var fills = new List<Held>();
                for (var i = 0; i < Math.Min(count, known.Count); i++)
                {
                    var held = known[i];
                    record.Carried.Remove(held);
                    var taken = held.Count > 0 ? TakeRounds(inventory, held.Round, held.Count) : 0;
                    if (taken > 0) fills.Add(new Held { Magazine = magazine, Round = held.Round, Count = taken });
                }
                _records.Write(key, record);
                if (fills.Count > 0)
                {
                    lying.Lying[name] = fills;
                    _dropped.Write(lying);
                }
                _lastDrop = count + " of item " + magazine + " dropped as " + Short(name) + " holding " + Holding(fills)
                    + "; the pockets hold " + Pockets(inventory, magazine);
                RuntimeEntryPoint.LogSource?.LogInfo("Magazines: " + _lastDrop + ".");
            }
            catch (Exception error)
            {
                RuntimeEntryPoint.LogSource?.LogWarning("A dropped magazine may have left its rounds in the pockets: " + error.Message);
            }
        }

        private static void BeforeTake(PickUp __instance, out int __state)
        {
            var inventory = LocalPlayer.Inventory;
            __state = ByMagazine.ContainsKey(__instance._itemId) && inventory != null && inventory
                ? inventory.AmountOf(__instance._itemId, true, false) : -1;
        }

        // The magazines the pickup gave take the fullest of its rounds back into the pockets; what it still holds stays
        // with it for the game to drop again.
        private static void AfterTake(PickUp __instance, bool __result, int __state)
        {
            if (!__result || __state < 0) return;
            try
            {
                var name = SavedName(__instance);
                if (name == null || _dropped is not { IsReady: true, IsReadOnly: false } || !_dropped.TryRead(out var lying) || lying == null
                    || !lying.Lying.TryGetValue(name, out var fills) || !TryRecord(out var key, out var record, out var inventory))
                    return;
                var magazine = __instance._itemId;
                var taken = inventory.AmountOf(magazine, true, false) - __state;
                if (taken <= 0) return;
                Settle(record, inventory, magazine, -taken);
                fills.Sort((a, b) => b.Count.CompareTo(a.Count));
                var back = fills.GetRange(0, Math.Min(taken, fills.Count));
                fills.RemoveRange(0, back.Count);
                foreach (var fill in back)
                {
                    fill.Count = GiveRounds(inventory, fill.Round, fill.Count);
                    if (fill.Count == 0) fill.Round = 0;
                    record.Carried.Add(fill);
                }
                if (fills.Count == 0) lying.Lying.Remove(name);
                _records.Write(key, record);
                _dropped.Write(lying);
                _lastDrop = taken + " of item " + magazine + " taken from " + Short(name) + " holding " + Holding(back)
                    + (fills.Count > 0 ? ", leaving " + Holding(fills) : "") + "; the pockets hold " + Pockets(inventory, magazine);
                RuntimeEntryPoint.LogSource?.LogInfo("Magazines: " + _lastDrop + ".");
            }
            catch (Exception error)
            {
                RuntimeEntryPoint.LogSource?.LogWarning("A magazine taken from the ground may have come back without its rounds: " + error.Message);
            }
        }

        private static void BeforeRedrop(PickUp __instance)
        {
            if (ByMagazine.ContainsKey(__instance._itemId)) (_redropOf, _redropFrame) = (__instance, UnityEngine.Time.frameCount);
        }

        private static void AfterRedrop() => _redropOf = null;

        // What the old pickup still holds goes with the new one; with no name for it in the save, back into the pockets.
        private static void Redropped(PickUp from, PickUp to)
        {
            var name = SavedName(from);
            if (name == null || _dropped is not { IsReady: true, IsReadOnly: false } || !_dropped.TryRead(out var lying) || lying == null
                || !lying.Lying.Remove(name, out var fills))
                return;
            var next = SavedName(to);
            if (next != null) lying.Lying[next] = fills;
            else if (TryRecord(out _, out _, out var inventory))
                foreach (var fill in fills) GiveRounds(inventory, fill.Round, fill.Count);
            _dropped.Write(lying);
        }

        // The name the world save keeps a mod item's pickup by: DroppedItems gives it one as it comes to lie in the world.
        private static string SavedName(PickUp pickup)
        {
            var saver = pickup.GetComponent<WorldItemSaver>();
            return saver != null && saver && saver._itemState != null ? saver._itemState.ObjectNameId : null;
        }

        private static int TakeRounds(PlayerInventory inventory, int round, int count)
        {
            var before = inventory.AmountOf(round, true, false);
            if (before <= 0) return 0;
            inventory.RemoveItem(round, Math.Min(count, before));
            return Math.Clamp(before - inventory.AmountOf(round, true, false), 0, count);
        }

        // Rounds back into the pockets; those they have no room for fall loose at the player's feet, as the game drops
        // what a full pack can't take (ReceiveItems).
        private static int GiveRounds(PlayerInventory inventory, int round, int count)
        {
            var before = inventory.AmountOf(round, true, false);
            inventory.AddItem(round, count, true, false, null);
            var given = Math.Clamp(inventory.AmountOf(round, true, false) - before, 0, count);
            if (given < count) PlayerInventory.DropItemInternal(round, null, true, out _, count - given);
            return given;
        }

        // A pickup taken leaves the record as it goes; one gone some other way (a client took it, it fell out of the
        // world) leaves it as the world saves without it. One waiting for its mod stays.
        private static void OnSaveLifecycle(SaveLifecycleEvent e)
        {
            if (e.Operation == "Load" && e.Phase == "Before")
            {
                _drop = default;
                _redropOf = null;
                return;
            }
            if (e.Operation != "Save" || e.Phase != "Before" || _dropped is not { IsReady: true, IsReadOnly: false }
                || !_dropped.TryRead(out var record) || record?.Lying is not { Count: > 0 } lying)
                return;
            try
            {
                var states = WorldItemManager.HasInstance ? WorldItemManager._instance._saveData?.WorldItemStates : null;
                if (states == null) return;
                var standing = new HashSet<string>();
                foreach (var state in states)
                    if (state != null && state.State != 1 && state.ObjectNameId != null) standing.Add(state.ObjectNameId);
                var gone = new List<string>();
                foreach (var name in lying.Keys)
                    if (!standing.Contains(name) && !MissingSavedItems.IsLying(name)) gone.Add(name);
                foreach (var name in gone) lying.Remove(name);
                if (gone.Count > 0) _dropped.Write(record);
            }
            catch (Exception error)
            {
                RuntimeEntryPoint.LogSource?.LogWarning("Dropped magazines no longer lying stay in the world save: " + error.Message);
            }
        }

        private static ServerHostReply Command(ServerHostRequest request)
        {
            var words = request.Arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (words.Length >= 3 && words[0] == "fill" && int.TryParse(words[1], out var magazine) && int.TryParse(words[2], out var round))
            {
                var most = words.Length > 3 && int.TryParse(words[3], out var count) ? count : int.MaxValue;
                var pressed = Fill(magazine, round, most);
                return ServerHostReply.Ok(message: "Pressed " + pressed + " of item " + round + " into magazines " + magazine + ".\n" + Describe());
            }
            // What a click on the magazine on the mat does.
            if (words.Length == 2 && words[0] == "use" && int.TryParse(words[1], out var used))
                return ServerHostReply.Ok(message: (FillFromPockets(used) ?? "item " + used + " is no magazine") + "\n" + Describe());
            if (words.Length >= 2 && words[0] == "drop" && int.TryParse(words[1], out var dropped))
                return ServerHostReply.Ok(message: DropCarried(dropped, words.Length > 2 && int.TryParse(words[2], out var several) ? several : 1)
                    + "\n" + Describe());
            if (words.Length == 1 && words[0] == "take")
                return ServerHostReply.Ok(message: TakeNearest() + "\n" + Describe());
            return ServerHostReply.Ok(message: Describe());
        }

        // A test of the drop without the inventory open: one as the inventory's drop does it (the pickup, then the item
        // out), several as one pickup the way the SDK drops (the items out, then the pickup).
        private static string DropCarried(int magazine, int count)
        {
            if (!ByMagazine.ContainsKey(magazine) || count < 1 || !TryRecord(out _, out _, out var inventory)) return "item " + magazine + " is no magazine to drop here";
            if (inventory.AmountOf(magazine, true, false) < count) return "fewer than " + count + " of item " + magazine + " carried";
            UnityEngine.GameObject spawned;
            if (count == 1)
            {
                inventory.DropItemFromInventory(magazine, out spawned);
                inventory.RemoveItem(magazine, 1, false, true, true, null, false);
            }
            else
            {
                inventory.RemoveItem(magazine, count, false, true, true, null, false);
                PlayerInventory.DropItemInternal(magazine, null, true, out spawned, count);
            }
            return spawned != null && spawned ? "dropped " + count + " of item " + magazine + " at " + spawned.transform.position.ToString("F1")
                : "dropped " + count + " of item " + magazine + " with no pickup";
        }

        // The nearest magazine lying in the world save within 10 m, through the game's own take.
        private static string TakeNearest()
        {
            var player = LocalPlayer.Transform;
            var savers = WorldItemManager.HasInstance ? WorldItemManager._instance._worldItems : null;
            if (player == null || !player || savers == null) return "not in a world";
            PickUp nearest = null;
            var distance = 10f;
            for (var i = 0; i < savers.Count; i++)
            {
                var pickup = savers[i] != null && savers[i] ? savers[i].GetComponent<PickUp>() : null;
                if (pickup == null || !pickup || pickup._isCollected || !ByMagazine.ContainsKey(pickup._itemId)) continue;
                var away = UnityEngine.Vector3.Distance(player.position, pickup.transform.position);
                if (away > distance) continue;
                distance = away;
                nearest = pickup;
            }
            if (nearest == null) return "no magazine lying within 10 m";
            var taken = "took item " + nearest._itemId + " " + Short(SavedName(nearest)) + " from "
                + distance.ToString("F1", CultureInfo.InvariantCulture) + " m";
            nearest.Take();
            return taken;
        }

        private static string Holding(List<Held> fills)
        {
            if (fills.Count == 0) return "nothing";
            var text = new StringBuilder();
            foreach (var fill in fills)
                text.Append(text.Length > 0 ? ", " : "").Append(fill.Count == 0 ? "empty" : fill.Count + " of " + fill.Round);
            return text.ToString();
        }

        // Each round the magazine takes that the pockets hold, loose and in magazines together.
        private static string Pockets(PlayerInventory inventory, int magazine)
        {
            var text = new StringBuilder();
            foreach (var round in RoundsFor(magazine))
            {
                var held = inventory.AmountOf(round, true, false);
                if (held > 0) text.Append(text.Length > 0 ? ", " : "").Append(held).Append(" of ").Append(round);
            }
            return text.Length > 0 ? text.ToString() : "none of its rounds";
        }

        private static string Short(string name) => name == null ? "(unsaved)" : name.Length > 8 ? name[..8] : name;

        private static string Describe()
        {
            var text = new StringBuilder();
            foreach (var (gun, kind) in ByGun)
                text.Append("item ").Append(gun).Append(kind.Type == MagazineKind.Speedloader ? " takes speedloader " : " takes magazine ")
                    .Append(kind.MagazineItemId).Append(" (")
                    .Append(kind.Rounds).Append(" rounds) from ").Append(kind.ModId).Append('\n');
            if (!TryRecord(out _, out _, out var inventory)) return text.Append("no record: not in a world, a client, or strict inventory").ToString();
            foreach (var magazine in ByMagazine.Keys)
            {
                text.Append("carried ").Append(magazine).Append(':');
                var fills = Fills(magazine);
                if (fills.Length == 0) text.Append(" none");
                foreach (var fill in fills)
                    text.Append(' ').Append(fill.Rounds == 0 ? "empty" : fill.Rounds.ToString(CultureInfo.InvariantCulture) + " of " + fill.RoundItemId);
                text.Append("; the pockets hold ").Append(Pockets(inventory, magazine)).Append('\n');
            }
            if (_dropped is { IsReady: true } && _dropped.TryRead(out var lying) && lying != null)
                foreach (var (name, fills) in lying.Lying)
                    text.Append("lying ").Append(Short(name)).Append(": ").Append(Holding(fills)).Append('\n');
            return text.Append("last drop: ").Append(_lastDrop).Append('\n').Append("last reload: ").Append(_lastReload).ToString();
        }

        internal sealed class MagazinesRecord
        {
            internal const int Version = 1;
            public List<Held> Carried = new();
        }

        internal sealed class DroppedRecord
        {
            internal const int Version = 1;
            // What the magazines of each pickup lying in the world hold, by the name the world save keeps it by.
            public Dictionary<string, List<Held>> Lying = new();
        }

        internal sealed class Held
        {
            public int Magazine;
            public int Round;
            public int Count;
        }
    }

    /// <summary>One carried magazine: the round it holds (0 when empty) and how many.</summary>
    public readonly record struct MagazineFill(int MagazineItemId, int RoundItemId, int Rounds);

    /// <summary>How a gun's carried magazines go in.</summary>
    public enum MagazineKind
    {
        /// <summary>A box magazine swapped whole: the round in the chamber stays, the one taken out keeps its rounds.</summary>
        Detachable,

        /// <summary>A revolver's speedloader: the cylinder is emptied into the pockets and filled at once.</summary>
        Speedloader,
    }
}
