// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using Modstoke.Loader;
using Modstoke.Sons.Gameplay;
using global::Sons.Gameplay;
using global::Sons.Items.Core;
using TheForest.Items.Utils;
using TheForest.Utils;
using UnityEngine;

namespace Modstoke.Sons
{
    /// <summary>
    /// Fixed places in the world where one of a mod's items lies to be found, as the game's own weapons lie in its
    /// caves and bunkers. Each is given once per world: the pickup is there until somebody takes it, and the world
    /// save remembers that it was taken. Register at mod start in every process, clients and servers alike.
    /// </summary>
    /// <remarks>
    /// The game does not keep loose pickups in a save, so a pickup nobody took is laid out again each time the world
    /// loads. The world's authority lays them (single player, the host, a dedicated server), and in multiplayer only
    /// while <see cref="ContentAgreement.CanUseNetworkedContent"/>. Single player and a host lay them while the loading
    /// screen still covers the world, which waits for them (<see cref="WorldReveal"/>), so a mod that dresses a pickup
    /// as it comes does that unseen. A pickup that disappears for another reason, such
    /// as the game removing one of an item the player may not carry twice, counts as taken.
    /// </remarks>
    public static class ItemPlacements
    {
        private const string StoreOwner = "modstoke", StoreName = "placements";
        private const int MaximumPlacements = 256;
        private const float CheckSeconds = 1f, RevealSeconds = 4f;

        private static readonly List<Placement> Placements = new();
        private static IWorldState<Record> _store;
        private static float _nextCheck;
        private static bool _loggedFailure;
        // Whether this world's pickups are still to be laid. The reveal waits for them, so the mods that dress a pickup
        // (the Armory's weapons) do it under the loading screen: laid as the player stepped in, the knife on the beach
        // was baked in the first seconds of play, 9-16 ms in one frame.
        private static bool _waiting = true;

        private sealed class Placement
        {
            internal string ModId, Key, Id;
            internal int ItemId;
            internal Vector3 Position;
            internal Quaternion Rotation;
            internal GameObject Laid;
            internal PickUp Pickup;
            internal bool Refused;
        }

        /// <summary>The keys of the placements taken in a world, as <c>modId:key</c>.</summary>
        public sealed class Record
        {
            public List<string> Taken = new();
        }

        /// <summary>
        /// Lays one <paramref name="itemId"/> at a world position, lying still as placed. The item needs a world
        /// pickup, which weapon items and modeled items registered with <c>canBeSpawned</c> have. The key names the
        /// place in the save, so keep it when the position is corrected and change it to give the item again.
        /// </summary>
        public static bool TryAdd(string modId, string key, int itemId, Vector3 position, Quaternion rotation, out string problem)
        {
            problem = null;
            modId = modId?.Trim();
            key = key?.Trim();
            if (string.IsNullOrEmpty(modId) || string.IsNullOrEmpty(key) || key.Contains(':') || modId.Contains(':'))
                problem = "A mod id and a key without ':' are required.";
            else if (!ItemIds.TryGetOwner(itemId, out var owner) || !string.Equals(owner.ModId, modId, StringComparison.Ordinal))
                problem = "Item " + itemId + " is not reserved by " + modId + ".";
            else if (!Finite(position) || !Finite(new Vector3(rotation.x, rotation.y, rotation.z)) || !float.IsFinite(rotation.w)
                     || rotation.x * rotation.x + rotation.y * rotation.y + rotation.z * rotation.z + rotation.w * rotation.w < 0.5f)
                problem = "The position and rotation must be finite.";
            if (problem != null) return false;
            var id = modId + ":" + key;
            lock (Placements)
            {
                if (Placements.Count >= MaximumPlacements) { problem = "The placement limit is reached."; return false; }
                foreach (var existing in Placements)
                    if (existing.Id == id) { problem = "A placement with that key is already registered."; return false; }
                Placements.Add(new Placement { ModId = modId, Key = key, Id = id, ItemId = itemId, Position = position, Rotation = rotation.normalized });
            }
            try
            {
                if (_store == null)
                {
                    _store = GameplayStore.RegisterWorld<Record>(StoreOwner, StoreName, 1, null, () => new Record());
                    // A new world's pickups are its own; what the last one laid went with its scene.
                    _store.Loaded += Forget;
                    WorldReveal.HoldUntil("Placed items", () => !_waiting, RevealSeconds);
                }
            }
            catch (Exception error) { Failed(error); }
            return true;
        }

        /// <summary>Whether the placement was taken in the loaded world. False where this process is not the world's authority.</summary>
        public static bool WasTaken(string modId, string key)
            => _store is { IsReady: true } && _store.TryRead(out var record) && record?.Taken != null
               && record.Taken.Contains(modId?.Trim() + ":" + key?.Trim());

        private static bool Finite(Vector3 value) => float.IsFinite(value.x) && float.IsFinite(value.y) && float.IsFinite(value.z);

        private static void Forget()
        {
            _waiting = true;
            lock (Placements)
                foreach (var placement in Placements)
                {
                    placement.Laid = null;
                    placement.Pickup = null;
                    placement.Refused = false;
                }
        }

        internal static void Tick()
        {
            // Every frame while the loading screen covers the world, once a second after.
            if (_store == null || !WorldReveal.Covered && Time.unscaledTime < _nextCheck) return;
            _nextCheck = Time.unscaledTime + CheckSeconds;
            try
            {
                // Clients are shown the authority's pickups by the game.
                if (GameplayStore.Route != StoreRoute.WorldRecords || _store.IsReadOnly)
                {
                    _waiting = false;
                    return;
                }
                if (!_store.IsReady || !_store.TryRead(out var record) || record == null) return;
                // A hosting or lone player's world is ready for pickups once it is loaded with the player in it, under
                // the loading screen or stepped into.
                if (!GameBuild.IsDedicatedServer && !LocalPlayer.IsInWorld && !WorldReveal.Covered) return;
                record.Taken ??= new List<string>();
                var share = !BoltNetwork.isRunning || ContentAgreement.CanUseNetworkedContent;
                _waiting = false;
                var changed = false;
                lock (Placements)
                    foreach (var placement in Placements)
                    {
                        if (placement.Refused || record.Taken.Contains(placement.Id)) continue;
                        if (placement.Laid is null)
                        {
                            if (!share) continue;
                            // One that cannot be laid stays out of this world; the rest are still laid.
                            try { Lay(placement); }
                            catch (Exception error)
                            {
                                placement.Refused = true;
                                RuntimeEntryPoint.LogSource?.LogWarning("Item " + placement.ItemId + " placed as " + placement.Id
                                    + " could not be laid: " + error.Message);
                            }
                            continue;
                        }
                        if (Live(placement.Laid) && Live(placement.Pickup) && !placement.Pickup._isCollected) continue;
                        placement.Laid = null;
                        placement.Pickup = null;
                        record.Taken.Add(placement.Id);
                        changed = true;
                        RuntimeEntryPoint.LogSource?.LogInfo("Item " + placement.ItemId + " placed as " + placement.Id
                            + " was taken; this world does not lay it again.");
                    }
                if (changed) _store.Write(record);
            }
            catch (Exception error) { Failed(error); }
        }

        // Still, as the game's own placed weapons are: a pickup that falls would drop through ground that has not
        // streamed in yet.
        private static void Lay(Placement placement)
        {
            if (!ItemDatabaseManager.TryFindItemById(placement.ItemId, out var item) || item == null || !item._pickupPrefab)
            {
                placement.Refused = true;
                RuntimeEntryPoint.LogSource?.LogWarning("Item " + placement.ItemId + " placed as " + placement.Id
                    + " is not laid: the item is not registered or has no world pickup.");
                return;
            }
            if (!ItemUtils.IsValidForCurrentGameMode(item))
            {
                placement.Refused = true;
                return;
            }
            // In a network session the game lays a pickup as a network entity, and some of its pickups (ammunition
            // boxes among them) are no entity: such an item has no pickup the other players could see.
            if (BoltNetwork.isRunning && !Live(item._pickupPrefab.GetComponent<BoltEntity>()))
            {
                placement.Refused = true;
                RuntimeEntryPoint.LogSource?.LogInfo("Item " + placement.ItemId + " placed as " + placement.Id
                    + " is not laid in a network session: its pickup '" + item._pickupPrefab.name + "' is not networked.");
                return;
            }
            // Nullable<T> wrapper defaults must be real empty structs, not null wrappers.
            var laid = ItemUtils.SpawnItemPickup(item, placement.Position, placement.Rotation, Vector3.zero,
                false, false, false, false, null, null, 1,
                new Il2CppSystem.Nullable<Vector3>(), new Il2CppSystem.Nullable<Vector3>(), true, false);
            var pickup = Live(laid) ? laid.GetComponentInChildren<PickUp>(true) : null;
            if (!Live(pickup))
            {
                placement.Refused = true;
                RuntimeEntryPoint.LogSource?.LogWarning("Item " + placement.ItemId + " placed as " + placement.Id
                    + " could not be laid: the game made no pickup.");
                return;
            }
            placement.Laid = laid;
            placement.Pickup = pickup;
            RuntimeEntryPoint.LogSource?.LogInfo("Item " + placement.ItemId + " placed as " + placement.Id + " lies at "
                + placement.Position.ToString("F1") + ".");
        }

        private static bool Live(UnityEngine.Object value) => value is not null && !value.WasCollected && value;

        private static void Failed(Exception error)
        {
            if (_loggedFailure) return;
            _loggedFailure = true;
            RuntimeEntryPoint.LogSource?.LogWarning("Placed mod items could not be laid in the world: " + error.Message);
        }
    }
}
