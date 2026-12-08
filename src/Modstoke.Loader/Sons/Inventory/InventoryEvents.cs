// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Threading;
using Modstoke.Loader;

namespace Modstoke.Sons
{
    /// <summary>Process-local native inventory notifications, independent of legacy SDK initialization.</summary>
    /// <remarks>A view over the gameplay event bus's native bridges, which hold the one registration per event.</remarks>
    public static class InventoryEvents
    {
        private static int _registeredKinds;

        /// <summary>Native registration calls that returned successfully, not proof of gameplay delivery.</summary>
        public static InventoryActivityKind RegisteredKinds =>
            (InventoryActivityKind)Volatile.Read(ref _registeredKinds);

        /// <summary>Runs synchronously on the native publisher's thread. This is an observation, not a cancellable request.</summary>
        public static event Action<InventoryActivity> Observed;

        internal static void Initialize()
        {
            Gameplay.GameplayNativeEvents.Initialize();
            Volatile.Write(ref _registeredKinds, (int)Gameplay.GameplayNativeEvents.InventoryKinds);
        }

        internal static void Raise(InventoryActivityKind kind, int? itemId, int? count)
        {
            var observed = Observed;
            if (observed == null || (RegisteredKinds & kind) == 0)
                return;
            Modding.Dispatch("OpenACAISonsInventoryEvents.Observed", observed,
                new InventoryActivity(kind, itemId, count, DateTimeOffset.UtcNow));
        }
    }

    [Flags]
    public enum InventoryActivityKind
    {
        None = 0,
        PickedUp = 1,
        Crafted = 2,
        Consumed = 4,
        ArmorEquipped = 8,
        All = PickedUp | Crafted | Consumed | ArmorEquipped
    }

    public sealed class InventoryActivity
    {
        internal InventoryActivity(InventoryActivityKind kind, int? itemId,
            int? reportedCount, DateTimeOffset observedAt)
        {
            Kind = kind;
            ItemId = itemId;
            ReportedCount = reportedCount;
            ObservedAt = observedAt;
        }

        public InventoryActivityKind Kind { get; }
        /// <summary>Reported item ID for pickup, crafting or consumption; absent for armor notifications.</summary>
        public int? ItemId { get; }
        /// <summary>Raw pickup payload count. Other notifications do not supply a count through this API.</summary>
        public int? ReportedCount { get; }
        public DateTimeOffset ObservedAt { get; }
    }
}
