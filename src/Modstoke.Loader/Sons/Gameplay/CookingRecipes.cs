// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using global::Sons.Gameplay.Cooking;
using global::Sons.Items.Core;

namespace Modstoke.Sons.Gameplay;

/// <summary>What the game's cooking recipes are made of, by the recipe's asset name (the key of a <see cref="GameplayEventKind.Drank"/> event).</summary>
/// <remarks>
/// Game thread only. A recipe is learnt as this machine's player drinks it; one not seen yet is looked up once among the
/// recipes the game has loaded, so a server knows the stews its joined players drink.
/// </remarks>
public static class CookingRecipes
{
    private const float RescanSeconds = 60f;
    private static readonly Dictionary<string, (int Item, int Count)[]> Known = new(StringComparer.Ordinal);
    private static bool _scanned;
    private static float _nextScan;

    /// <summary>Copies a recipe's ingredients; false when no cooking recipe has that name or it has none, as plain water.</summary>
    public static bool TryGetIngredients(string recipe, List<(int Item, int Count)> into)
    {
        ArgumentNullException.ThrowIfNull(into);
        into.Clear();
        if (string.IsNullOrEmpty(recipe)) return false;
        if (!Known.TryGetValue(recipe, out var found) && !_scanned && UnityEngine.Time.unscaledTime >= _nextScan)
        {
            // Walking every loaded object costs tens of milliseconds, so it is done once the recipes are in memory.
            _nextScan = UnityEngine.Time.unscaledTime + RescanSeconds;
            foreach (var each in UnityEngine.Resources.FindObjectsOfTypeAll<CookingRecipe>())
            {
                Remember(each);
                _scanned = true;
            }
            Known.TryGetValue(recipe, out found);
        }
        if (found == null) return false;
        into.AddRange(found);
        return found.Length > 0;
    }

    internal static void Remember(StatRecipe recipe)
    {
        if (recipe is null || recipe.WasCollected || !recipe) return;
        var name = recipe.name;
        if (string.IsNullOrEmpty(name) || Known.ContainsKey(name)) return;
        var cooking = recipe.TryCast<CookingRecipe>();
        var ingredients = cooking?._ingredients;
        var list = new List<(int Item, int Count)>();
        for (var i = 0; ingredients != null && i < ingredients.Count; i++)
            if (ingredients[i] is { WasCollected: false } ingredient && ingredient.ItemId > 0)
                list.Add((ingredient.ItemId, Math.Max(1, ingredient.Count)));
        Known[name] = list.ToArray();
    }
}
