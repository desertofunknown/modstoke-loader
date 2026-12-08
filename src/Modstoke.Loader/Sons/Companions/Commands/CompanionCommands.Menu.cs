// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using Il2CppInterop.Runtime.InteropTypes;
using Modstoke.Localization;
using Modstoke.Sons.Gameplay;
using global::Sons.Gameplay;
using UnityEngine;

namespace Modstoke.Sons
{
    // Every Kelvin this machine has loaded, server copy or client proxy, found when his component starts. A companion's
    // id is his Bolt network id; single player runs without Bolt, so there it is his component's native address, which
    // holds for as long as he lives and is never sent anywhere.
    public static partial class CompanionCommands
    {
        private const float OrderReadSeconds = 1f;
        private static readonly List<Known> Companions = new(2);

        private sealed class Known
        {
            internal Robby Robby;
            internal IntPtr Pointer;
            internal Transform Transform;
            internal BoltEntity Entity;
            internal CompanionMenu Menu;
            internal float OrderReadAt = float.NegativeInfinity;
            internal CompanionOrder? Order;
            internal IntPtr OrderPointer;
        }

        /// <summary>The nearest Kelvin within <paramref name="radius"/> metres, and how he is.</summary>
        /// <remarks>
        /// Works wherever Kelvin is loaded. On a client Busy and Order stay empty: the game keeps them on the server. The
        /// order he runs is read at most once a second, so a caller polling a few times a second allocates nothing new.
        /// </remarks>
        public static bool TryReadNearest(Vector3 from, float radius, out ulong companion, out CompanionState state)
        {
            companion = 0;
            state = default;
            var known = Nearest(from, radius, out var position);
            if (known == null) return false;
            companion = IdOf(known);
            state = new CompanionState(Injured(known.Robby), Busy(known.Robby, null), ReadOrder(known), position);
            return true;
        }

        /// <summary>The sub-orders a companion enables, wherever Kelvin is loaded; 0 is the nearest within 40 m of this player.</summary>
        public static bool TryReadMenu(ulong companion, out CompanionMenu menu, out string problem)
        {
            menu = null;
            problem = null;
            var known = companion != 0 ? Find(companion) : Nearest(LocalPosition(), RangeMetres, out _);
            if (known == null)
            {
                problem = "No companion is near.";
                return false;
            }
            try
            {
                menu = known.Menu ??= ReadMenu(known);
                if (menu == null) problem = "His orders can't be read.";
                return menu != null;
            }
            catch (Exception error)
            {
                problem = "His orders can't be read.";
                Report("menu", error);
                return false;
            }
        }

        private static ulong IdOf(Known known)
        {
            var entity = known.Entity;
            if (BoltNetwork.isRunning && Alive(entity) && entity.isAttached) return entity.networkId.PackedValue;
            return (ulong)known.Pointer.ToInt64();
        }

        // Found by id: his network id with Bolt running, his component's address without.
        private static Known Find(ulong id)
        {
            for (var i = Companions.Count - 1; i >= 0; i--)
            {
                var known = Companions[i];
                if (!Alive(known.Robby)) { Companions.RemoveAt(i); continue; }
                if (IdOf(known) == id) return known;
            }
            return null;
        }

        /// <summary>A loaded Kelvin by id, for the Loader's own queue and observations.</summary>
        internal static bool TryFind(ulong id, out Robby robby)
        {
            var known = Find(id);
            robby = known?.Robby;
            return known != null;
        }

        /// <summary>The id the Loader gives this Kelvin; 0 when he isn't known.</summary>
        internal static ulong IdOf(Robby robby)
        {
            if (!Alive(robby)) return 0;
            foreach (var known in Companions)
                if (known.Pointer == robby.Pointer) return IdOf(known);
            return 0;
        }

        private static Known Nearest(Vector3 from, float radius, out Vector3 position)
        {
            Known best = null;
            position = default;
            var bestSquare = radius * radius;
            for (var i = Companions.Count - 1; i >= 0; i--)
            {
                var known = Companions[i];
                if (!Alive(known.Robby) || !Alive(known.Transform)) { Companions.RemoveAt(i); continue; }
                if (!known.Robby.isActiveAndEnabled) continue;
                var at = known.Transform.position;
                var square = (at - from).sqrMagnitude;
                if (square > bestSquare) continue;
                bestSquare = square;
                best = known;
                position = at;
            }
            return best;
        }

        private static void Track(Robby robby)
        {
            if (!Alive(robby)) return;
            foreach (var known in Companions)
                if (known.Pointer == robby.Pointer) return;
            Companions.Add(new Known
            {
                Robby = robby,
                Pointer = robby.Pointer,
                Transform = robby.transform,
                Entity = robby.GetComponentInParent<BoltEntity>()
            });
        }

        private static void Forget(Robby robby)
        {
            if (robby == null) return;
            var pointer = robby.Pointer;
            Companions.RemoveAll(known => known.Pointer == pointer);
        }

        private static bool Injured(Robby robby)
        {
            if (robby._injuredState != Robby.InjuredState.None) return true;
            var actor = robby._actor;
            return Alive(actor) && (actor.IsDead() || actor.IsDying());
        }

        // Another player at his notepad, or waiting for one, holds him; a wheel order for that player is no clash.
        private static bool Busy(Robby robby, Transform player)
        {
            if (!robby._waitingForOrders) return false;
            if (player == null) return true;
            var interacting = robby._interactingPlayer;
            return !Alive(interacting) || interacting.transform.root.Pointer != player.root.Pointer;
        }

        // The running order's kind, read once a second per companion and only on the authority, where the game keeps it.
        private static CompanionOrder? ReadOrder(Known known)
        {
            if (!GameplayAuthority.IsAuthority) return null;
            var now = Time.unscaledTime;
            if (now - known.OrderReadAt < OrderReadSeconds) return known.Order;
            known.OrderReadAt = now;
            var running = known.Robby._activeOrder;
            if (running == null || running.WasCollected)
            {
                known.Order = null;
                known.OrderPointer = IntPtr.Zero;
                return null;
            }
            if (running.Pointer == known.OrderPointer) return known.Order;
            known.OrderPointer = running.Pointer;
            known.Order = KindOf(running._order);
            return known.Order;
        }

        private static CompanionOrder? KindOf(Robby.RobbyOrder order)
        {
            if (order == null || order.WasCollected) return null;
            if (order.TryCast<Robby.RobbyGetOrder>() != null) return CompanionOrder.Get;
            if (order.TryCast<Robby.RobbyBuildOrder>() != null) return CompanionOrder.Build;
            if (order.TryCast<Robby.RobbyStayOrder>() != null) return CompanionOrder.StayHere;
            if (order.TryCast<Robby.RobbyClearOrder>() != null) return CompanionOrder.ClearArea;
            if (order.TryCast<Robby.RobbyMaintainOrder>() != null) return CompanionOrder.MaintainBase;
            return null;
        }

        private static CompanionOrder OrderOf(CompanionOrderKind kind) => kind switch
        {
            CompanionOrderKind.Get => CompanionOrder.Get,
            CompanionOrderKind.Build => CompanionOrder.Build,
            CompanionOrderKind.Stay => CompanionOrder.StayHere,
            CompanionOrderKind.ClearArea => CompanionOrder.ClearArea,
            CompanionOrderKind.MaintainBase => CompanionOrder.MaintainBase,
            _ => CompanionOrder.Follow
        };

        // Enabled entries only, by the game's own index, with the game's text for them in its language.
        private static CompanionMenu ReadMenu(Known known)
        {
            var data = known.Robby._orderData;
            if (!Alive(data)) return null;
            return new CompanionMenu(IdOf(known), Items(data._getItemOrders), Items(data._buildItemOrders), Items(data._stayOrders),
                Items(data._clearAreaOrders), Items(data._maintainOrders).Length > 0);
        }

        private static CompanionMenuItem[] Items<T>(Il2CppSystem.Collections.Generic.List<T> list) where T : Robby.RobbyOrder
        {
            if (list == null || list.WasCollected || list.Count > 64) return Array.Empty<CompanionMenuItem>();
            var items = new List<CompanionMenuItem>(list.Count);
            for (var i = 0; i < list.Count; i++)
            {
                var entry = list[i];
                if (entry == null || entry.WasCollected || !entry._enabled) continue;
                var name = entry._itemName ?? "";
                if (name.Length > 128) name = name.Substring(0, 128);
                string type = null;
                var get = entry.TryCast<Robby.RobbyGetOrder>();
                if (get != null) type = get._itemType;
                items.Add(new CompanionMenuItem(i, name, LocalizedName(name), type));
            }
            return items.ToArray();
        }

        // The game's own name for an order, as its notepad shows it; the key itself when the game has none.
        private static string LocalizedName(string key)
        {
            if (string.IsNullOrEmpty(key)) return key;
            try
            {
                var text = Robby.Localized(key);
                return string.IsNullOrWhiteSpace(text) ? key : text;
            }
            catch (Exception)
            {
                return key;
            }
        }

        // The game's language changed, so the names are read again.
        private static void ForgetMenus()
        {
            foreach (var known in Companions) known.Menu = null;
        }

        private static bool Alive(Il2CppObjectBase value) => value != null && !value.WasCollected
            && (value is not UnityEngine.Object unity || unity);

        private static Vector3 LocalPosition()
        {
            try
            {
                var player = TheForest.Utils.LocalPlayer.Transform;
                return Alive(player) ? player.position : Vector3.zero;
            }
            catch (Exception)
            {
                return Vector3.zero;
            }
        }

        private static void HookLanguages() => Languages.Changed += ForgetMenus;
    }
}
