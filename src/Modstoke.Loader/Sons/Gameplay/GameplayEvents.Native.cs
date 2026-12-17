// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Il2CppInterop.Runtime;
using Modstoke.Loader;
using global::Sons.Events;
using global::Sons.Inventory;
using NativeObject = Il2CppSystem.Object;

namespace Modstoke.Sons.Gameplay;

/// <summary>Listens to the game's own event registries and copies each event onto the bus.</summary>
/// <remarks>
/// The game keeps five registries. GameEvents arrive on Core (static Register), the legacy day and bush-eating
/// events on Player. These fire only on the machine where the local player acted. We only subscribe: invoking a
/// native event would tick Steam achievements.
/// </remarks>
internal static class GameplayNativeEvents
{
    private static readonly List<EventRegistry.SubscriberCallback> Callbacks = new();
    private static readonly Dictionary<IntPtr, string> ClassNames = new();
    private static readonly HashSet<GameplayEventKind> Reported = new();
    private static int _bridges;
    private static bool _initialized;

    internal static int Bridges => _bridges;

    /// <summary>The inventory kinds whose bridges registered, for <see cref="InventoryEvents.RegisteredKinds"/>.</summary>
    internal static InventoryActivityKind InventoryKinds { get; private set; }

    internal static void Initialize()
    {
        if (_initialized) return;
        _initialized = true;
        Core(GameplayEventKind.ItemPickedUp, () => GameEvent.ItemPickedUp);
        Core(GameplayEventKind.ItemCrafted, () => GameEvent.ItemCrafted);
        Core(GameplayEventKind.ItemConsumed, () => GameEvent.ItemConsumed);
        Core(GameplayEventKind.ArmorEquipped, () => GameEvent.ArmorEquipped);
        Core(GameplayEventKind.ItemPrinted, () => GameEvent.ItemPrinted);
        Core(GameplayEventKind.StructureCompleted, () => GameEvent.StructureCompleted);
        Core(GameplayEventKind.ClothingAdded, () => GameEvent.ClothingAdded);
        Core(GameplayEventKind.ClothingAdded, () => GameEvent.PlatedItemAddedToInventory, "plated");
        Core(GameplayEventKind.LogPlaced, () => GameEvent.LogPlaced);
        Core(GameplayEventKind.DugHole, () => GameEvent.DugHole);
        Core(GameplayEventKind.PointOfInterestDiscovered, () => GameEvent.PointOfInterestDiscovered);
        Core(GameplayEventKind.ViewedRecording, () => GameEvent.ViewedFoundRecording);
        Core(GameplayEventKind.PlayerDied, () => GameEvent.LocalPlayerDied);
        Player(GameplayEventKind.DaySurvived, () => LegacyEvent.SurvivedDay);
        Player(GameplayEventKind.ItemConsumed, () => LegacyEvent.UsedItem, "pickup");
    }

    private static void Core(GameplayEventKind kind, Func<NativeObject> key, string tag = null)
        => Register(kind, key, tag, (type, callback) => EventRegistry.Register(type, callback));

    private static void Player(GameplayEventKind kind, Func<NativeObject> key, string tag = null)
        => Register(kind, key, tag, (type, callback) => EventRegistry.Player.Subscribe(type, callback));

    private static void Register(GameplayEventKind kind, Func<NativeObject> key, string tag,
        Action<NativeObject, EventRegistry.SubscriberCallback> register)
    {
        try
        {
            EventRegistry.SubscriberCallback callback = (Action<NativeObject>)(value => Observe(kind, tag, value));
            // Held even if registration throws after the registry kept it.
            Callbacks.Add(callback);
            register(key(), callback);
            _bridges++;
            if (tag == null)
                InventoryKinds |= kind switch
                {
                    GameplayEventKind.ItemPickedUp => InventoryActivityKind.PickedUp,
                    GameplayEventKind.ItemCrafted => InventoryActivityKind.Crafted,
                    GameplayEventKind.ItemConsumed => InventoryActivityKind.Consumed,
                    GameplayEventKind.ArmorEquipped => InventoryActivityKind.ArmorEquipped,
                    _ => InventoryActivityKind.None
                };
        }
        catch (Exception error)
        {
            RuntimeEntryPoint.LogSource?.LogWarning("Gameplay events: the " + kind + (tag != null ? " (" + tag + ")" : "")
                + " bridge was not registered (" + error.GetType().Name + ").");
        }
    }

    private static void Observe(GameplayEventKind kind, string tag, NativeObject value)
    {
        try
        {
            var e = new GameplayEvent { Kind = kind, Session = 0, Trust = GameplayAuthority.LocalTrust, Key = tag };
            int? count = null;
            switch (kind)
            {
                case GameplayEventKind.ItemPickedUp:
                    var pickup = value?.TryCast<ItemInstance.ItemInstanceAndCount>();
                    var item = pickup?.ItemInstance;
                    if (item is null || item.WasCollected) return;
                    e = e with { ItemId = item._itemID, Amount = pickup.Count };
                    count = pickup.Count;
                    break;
                case GameplayEventKind.ItemConsumed when tag == null:
                    var consumed = value?.TryCast<ItemInstance>();
                    if (consumed is null || consumed.WasCollected) return;
                    e = e with { ItemId = consumed._itemID, Key = GameplayFeeders.FoodState(consumed) };
                    break;
                case GameplayEventKind.ArmorEquipped:
                    break;
                default:
                    e = Parameter(e, value);
                    break;
            }
            // A mod's transform recipe, such as a repair, hands its item back through the game's craft; nothing was made.
            if (kind == GameplayEventKind.ItemCrafted && e.ItemId != 0 && e.ItemId == CraftingRecipeRegistration.Transforming) return;
            // Loading replays saved inventory and clothing through the same events; those aren't the player's actions.
            if (!GameplayFeeders.Restoring)
            {
                if (GameplayAuthority.TryGetLocalKey(out var local)) e = e with { Actor = local, Position = GameplayFeeders.LocalPosition() };
                GameplayEvents.Record(e);
            }
            if (kind is GameplayEventKind.ItemPickedUp or GameplayEventKind.ItemCrafted or GameplayEventKind.ItemConsumed
                or GameplayEventKind.ArmorEquipped && tag == null)
                InventoryEvents.Raise(kind switch
                {
                    GameplayEventKind.ItemPickedUp => InventoryActivityKind.PickedUp,
                    GameplayEventKind.ItemCrafted => InventoryActivityKind.Crafted,
                    GameplayEventKind.ItemConsumed => InventoryActivityKind.Consumed,
                    _ => InventoryActivityKind.ArmorEquipped
                }, kind == GameplayEventKind.ArmorEquipped ? null : e.ItemId, count);
        }
        catch (Exception error)
        {
            if (Reported.Add(kind))
                RuntimeEntryPoint.LogSource?.LogWarning("Gameplay events: reading a " + kind + " event failed (" + error.GetType().Name
                    + "); later failures of this kind are not logged.");
        }
    }

    // Parameters the game boxes: an int item or structure id, a float or bool, or text such as a place name. Any
    // other type is named in Key, so a run shows what the game passes.
    private static GameplayEvent Parameter(GameplayEvent e, NativeObject value)
    {
        if (value is null || value.WasCollected) return e;
        var type = IL2CPP.il2cpp_object_get_class(value.Pointer);
        if (type == Il2CppClassPointerStore<int>.NativeClassPtr) return e with { ItemId = value.Unbox<int>() };
        if (type == Il2CppClassPointerStore<float>.NativeClassPtr) return e with { Amount = value.Unbox<float>() };
        if (type == Il2CppClassPointerStore<bool>.NativeClassPtr) return e with { Amount = value.Unbox<bool>() ? 1 : 0 };
        if (type == Il2CppClassPointerStore<string>.NativeClassPtr)
            return e with { Key = Join(e.Key, IL2CPP.Il2CppStringToManaged(value.Pointer)) };
        if (!ClassNames.TryGetValue(type, out var name))
            ClassNames[type] = name = "param:" + Marshal.PtrToStringAnsi(IL2CPP.il2cpp_class_get_name(type));
        return e with { Key = Join(e.Key, name) };
    }

    private static string Join(string tag, string text) => tag == null ? text : tag + " " + text;
}
