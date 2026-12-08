// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using HarmonyLib;
using Modstoke.Loader;
using Modstoke.Sons.Gameplay;
using global::Sons.Gameplay;
using global::Sons.Items.Core;
using global::Sons.Multiplayer;

namespace Modstoke.Sons
{
    // An item with rounds of its own lands as a copy of its pickup (ItemRegistration's OwnRounds). The game keeps no
    // loose pickup in a save, its own thrown spears included, so a weapon item that lands as itself is kept as a
    // dropped one is (DroppedItems), from the world's authority when it lands: in single player and on a host, on the
    // copy the impact pool laid; on a server, on its copy of a pickup a client's throw landed, which that client owns.
    // Arrows and bolts land as their own items but are not kept, as the game's are not.
    internal static partial class WeaponItems
    {
        // Weapon items whose landings are kept, and the donors whose projectiles can carry an item flying as itself.
        // Both are swapped whole on a registration and read unlocked by the hooks.
        private static volatile HashSet<int> _kept = new(), _flownAs = new();
        private static bool _landingHooksAttempted;

        private static void AddRounds(Entry entry)
        {
            _flownAs = new HashSet<int>(_flownAs) { entry.DonorId };
            if (entry.Weapon.Ammunition) return;
            _kept = new HashSet<int>(_kept) { entry.ItemId };
            if (_landingHooksAttempted) return;
            _landingHooksAttempted = true;
            try
            {
                var harmony = new HarmonyLib.Harmony(RuntimeEntryPoint.PluginGuid + ".sons-weapon-landings");
                // The landing machine plays the impact's particles once the copy lies where it landed; a server is
                // handed a client's landing as an entity that client owns.
                harmony.Patch(AccessTools.Method(typeof(ProjectileImpactObject), nameof(ProjectileImpactObject.PlayParticles), Type.EmptyTypes),
                    postfix: new HarmonyMethod(typeof(WeaponItems), nameof(AfterImpactParticles)));
                harmony.Patch(AccessTools.Method(typeof(ProjectileNetworkProxy), nameof(ProjectileNetworkProxy.Attached), Type.EmptyTypes),
                    postfix: new HarmonyMethod(typeof(WeaponItems), nameof(AfterProjectileAttached)));
            }
            catch (Exception error)
            {
                ReportOnce("landings", "Thrown weapon items lying in the world are not kept in saves: " + error.Message);
            }
        }

        private static bool Authority => !BoltNetwork.isRunning || BoltNetwork.isServer;

        private static void AfterImpactParticles(ProjectileImpactObject __instance)
        {
            if (__instance != null && Authority) Keep(__instance.GetComponent<PickUp>());
        }

        private static void AfterProjectileAttached(ProjectileNetworkProxy __instance)
        {
            if (__instance == null || !BoltNetwork.isServer) return;
            var entity = __instance.GetComponent<BoltEntity>();
            if (!Live(entity) || entity.isOwner) return;
            var thrower = entity.source != null && GameServerManager.GetRegisteredClient(entity.source, out var steam)
                ? new PlayerKey(steam.m_SteamID) : PlayerKey.None;
            Keep(__instance.GetComponent<PickUp>(), thrower);
        }

        private static void Keep(PickUp pickup, PlayerKey thrower = default)
        {
            if (Live(pickup) && _kept.Contains(pickup._itemId)) DroppedItems.Keep(pickup, thrower);
        }

        /// <summary>
        /// The item a donor's projectile flies as: on another player's screen a throw is the donor's projectile,
        /// carrying the thrown item's instance, so its model is announced as that item's.
        /// </summary>
        internal static bool TryGetFlying(ItemRenderable renderable, int modelItemId, out int itemId)
        {
            itemId = 0;
            if (!_flownAs.Contains(modelItemId)) return false;
            var carrier = renderable.GetComponentInParent<ProjectileItemInstance>();
            var instance = Live(carrier) ? carrier.ItemInstance : null;
            if (instance == null || !_byId.TryGetValue(instance._itemID, out var entry) || !entry.OwnRounds
                || entry.DonorId != modelItemId) return false;
            itemId = entry.ItemId;
            return true;
        }
    }
}
