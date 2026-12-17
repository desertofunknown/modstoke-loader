// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Linq;
using global::Sons.Crafting.Structures;
using global::Sons.Gameplay;
using HarmonyLib;
using TheForest.Utils;

namespace Modstoke.Sons.Gameplay;

/// <summary>What the game refuses in water that a mod can allow.</summary>
public enum WaterAction : byte
{
    /// <summary>Picking an item up while swimming (the pickup's own block-while-swimming flag). Keyed by item id.</summary>
    PickUp,
    /// <summary>Placing a structure under water (the recipe's block-placement-underwater flag). Keyed by structure recipe id.</summary>
    Place,
    /// <summary>Keeping an item in hand while swimming and diving. Keyed by item id.</summary>
    /// <remarks>The game keeps only its lighter (413) and flashlight (471) on the surface and puts every hand away for a dive.</remarks>
    Hold
}

/// <summary>Lets chosen items and structures work in water where the game refuses them.</summary>
/// <remarks>
/// Game thread only, this machine's player. Each allowance holds until its handle is disposed; with none, the game's own
/// rules stand untouched.
/// </remarks>
public static class WaterActions
{
    private static readonly List<Allowance> Allowed = new();
    private static readonly List<(StructureRecipe Recipe, int Id, bool Shipped)> Cleared = new();
    private static HarmonyLib.Harmony _harmony;
    private static Action<string> _warning;
    private static bool _pickUpHooked, _pickUpFailed, _holdHooked, _holdFailed;
    private static int _pickUpsAllowed, _keptSwimming, _keptDiving, _keptFrame = -2;

    private sealed class Allowance(WaterAction action, int id, string source) : IDisposable
    {
        internal readonly WaterAction Action = action;
        internal readonly int Id = id;
        internal readonly string Source = source;

        public void Dispose()
        {
            if (Allowed.Remove(this)) Apply();
        }
    }

    /// <summary>Allows an action in water for an item or recipe id until the handle is disposed.</summary>
    /// <param name="source">Who allows it, as the console names it ("author.mymod:diving-kit").</param>
    public static IDisposable Allow(WaterAction action, int id, string source)
    {
        if (!Enum.IsDefined(action)) throw new ArgumentOutOfRangeException(nameof(action));
        var allowance = new Allowance(action, id, source ?? "unknown");
        Allowed.Add(allowance);
        Apply();
        return allowance;
    }

    /// <summary>Whether a mod allows the action for this id now.</summary>
    public static bool IsAllowed(WaterAction action, int id)
    {
        foreach (var allowance in Allowed)
            if (allowance.Action == action && allowance.Id == id) return true;
        return false;
    }

    internal static void Install(HarmonyLib.Harmony harmony, Action<string> warning)
    {
        _harmony = harmony;
        _warning = warning;
    }

    // The recipes come with a world, so a placement allowance is put on again as they appear.
    internal static void Tick()
    {
        if (Allowed.Count > 0 || Cleared.Count > 0) ApplyPlacement();
    }

    internal static IEnumerable<string> Lines()
    {
        if (Allowed.Count == 0)
        {
            yield return "water actions: the game's own (nothing allowed)";
            yield break;
        }
        foreach (var a in Allowed)
            yield return "allowed " + a.Action.ToString().ToLowerInvariant() + " " + a.Id + " for " + a.Source;
        if (_pickUpHooked) yield return "pickups let through while swimming: " + _pickUpsAllowed;
        if (_holdHooked) yield return "items kept in hand: " + _keptSwimming + " on swimming, " + _keptDiving + " on dives";
        var own = LocalPlayer._AnimControl_k__BackingField is { WasCollected: false } animation ? animation._swimmingBlockStashItems : null;
        if (own != null)
        {
            var ids = new List<int>();
            foreach (var id in own) ids.Add(id);
            yield return "the game's own items kept on the surface: " + string.Join(", ", ids);
        }
    }

    private static void Apply()
    {
        // Every swim check of a pickup (its prompt, its gather test and its take) asks this getter.
        if (!_pickUpHooked && !_pickUpFailed && Allowed.Any(a => a.Action == WaterAction.PickUp))
            Hook(AccessTools.PropertyGetter(typeof(PickUp), nameof(PickUp.IsSwimming)), null, nameof(AfterIsSwimming), ref _pickUpHooked, ref _pickUpFailed);
        if (!_holdHooked && !_holdFailed && Allowed.Any(a => a.Action == WaterAction.Hold))
        {
            // The game asks this for each hand when swimming starts and while a put-away hand holds something again.
            Hook(AccessTools.Method(typeof(PlayerAnimatorControl), nameof(PlayerAnimatorControl.SwimmingShouldStashItem)), null, nameof(AfterShouldStash),
                ref _holdHooked, ref _holdFailed);
            // The in-water control runs the Loader's own copy from a later prefix when a player authority owns it; ours
            // goes first so both copies see the same flags.
            if (_holdHooked)
                Hook(AccessTools.Method(typeof(PlayerAnimatorControl), nameof(PlayerAnimatorControl.UpdateInWaterControl)), nameof(BeforeInWaterControl),
                    nameof(AfterInWaterControl), ref _holdHooked, ref _holdFailed);
        }
        ApplyPlacement();
    }

    private static void Hook(System.Reflection.MethodInfo target, string prefix, string postfix, ref bool hooked, ref bool failed)
    {
        try
        {
            if (_harmony == null) throw new InvalidOperationException("Harmony isn't available in this game build");
            if (target == null) throw new MissingMethodException(postfix + " target");
            _harmony.Patch(target, prefix: prefix == null ? null : new HarmonyMethod(typeof(WaterActions), prefix) { priority = Priority.First },
                postfix: new HarmonyMethod(typeof(WaterActions), postfix));
            hooked = true;
        }
        catch (Exception error)
        {
            hooked = false;
            failed = true;
            _warning?.Invoke("Water action " + target?.DeclaringType?.Name + "." + target?.Name + " not hooked: " + error.Message);
        }
    }

    private static void AfterShouldStash(global::Sons.Inventory.ItemInstance __0, ref bool __result)
    {
        if (!__result || !Kept(__0)) return;
        __result = false;
        // While a kept item is in hand the game asks again every frame; a run of frames counts once.
        var frame = UnityEngine.Time.frameCount;
        if (frame > _keptFrame + 1) _keptSwimming++;
        _keptFrame = frame;
    }

    // A dive start puts both hands away unless a hand's flag says it already is, so a kept item's flag is raised for
    // the call and lowered after. Only before a dive starts: the flags also choose what comes back after one.
    private static void BeforeInWaterControl(PlayerAnimatorControl __instance, out int __state)
    {
        __state = 0;
        if (__instance._divingStarted || !LocalPlayer.InWater) return;
        var slots = LocalPlayer.Inventory?._equipmentSlots;
        if (slots == null || slots.Length < 2) return;
        if (!__instance._divingStashedRight && Kept(slots[0]))
        {
            __instance._divingStashedRight = true;
            __state |= 1;
        }
        if (!__instance._divingStashedLeft && Kept(slots[1]))
        {
            __instance._divingStashedLeft = true;
            __state |= 2;
        }
    }

    private static void AfterInWaterControl(PlayerAnimatorControl __instance, int __state)
    {
        if (__state == 0) return;
        if ((__state & 1) != 0) __instance._divingStashedRight = false;
        if ((__state & 2) != 0) __instance._divingStashedLeft = false;
        if (__instance._divingStarted) _keptDiving++;
    }

    private static bool Kept(global::Sons.Inventory.ItemInstance item)
        => item != null && !item.WasCollected && IsAllowed(WaterAction.Hold, item._itemID);

    private static void AfterIsSwimming(PickUp __instance, ref bool __result)
    {
        if (!__result || !IsAllowed(WaterAction.PickUp, __instance._itemId)) return;
        __result = false;
        _pickUpsAllowed++;
    }

    // The recipes are assets that outlive a world: the flag is cleared while allowed and the shipped value put back after.
    private static void ApplyPlacement()
    {
        for (var i = Cleared.Count - 1; i >= 0; i--)
        {
            var (recipe, id, shipped) = Cleared[i];
            if (IsAllowed(WaterAction.Place, id)) continue;
            if (Live(recipe)) recipe._blockPlacementUnderwater = shipped;
            Cleared.RemoveAt(i);
        }
        if (!Allowed.Any(a => a.Action == WaterAction.Place)
            || !StructureCraftingSystem.TryGetInstance(out var system) || !Live(system) || system._recipeDatabase == null) return;
        foreach (var a in Allowed)
            if (a.Action == WaterAction.Place && system._recipeDatabase.TryGetRecipeById(a.Id, out var recipe) && Live(recipe)
                && !Cleared.Any(c => c.Recipe.Pointer == recipe.Pointer))
            {
                Cleared.Add((recipe, a.Id, recipe._blockPlacementUnderwater));
                recipe._blockPlacementUnderwater = false;
            }
    }

    private static bool Live(UnityEngine.Object value) => value is not null && !value.WasCollected && value;
}
