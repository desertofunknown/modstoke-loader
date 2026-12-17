// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Linq;
using Modstoke.Loader;
using global::Sons.Crafting;
using global::Sons.Inventory;
using global::Sons.Items.Core;
using TheForest.Items.Inventory;
using TheForest.Utils;
using UnityEngine;
using NativeIngredient = global::Sons.Crafting.CraftingIngredient;
using Object = UnityEngine.Object;

namespace Modstoke.Sons
{
    /// <summary>A crafting mat recipe that combines ingredients into new items.</summary>
    public sealed class CraftRecipeSpec
    {
        public CraftRecipeSpec(string modId, string key, IReadOnlyList<(int ItemId, int Count)> ingredients, int resultItemId, int resultCount = 1)
        {
            ModId = modId;
            Key = key;
            Ingredients = ingredients ?? Array.Empty<(int, int)>();
            ResultItemId = resultItemId;
            ResultCount = resultCount;
        }

        public string ModId { get; }
        public string Key { get; }
        public IReadOnlyList<(int ItemId, int Count)> Ingredients { get; }
        public int ResultItemId { get; }
        public int ResultCount { get; }

        /// <summary>An item whose own crafting recipe lends this one its craft animation and sounds. The animation moves
        /// that recipe's own parts in the player's hands, so name one only for the same ingredients; 0 completes the
        /// craft at once.</summary>
        public int AnimationFromItemId { get; init; }

        /// <summary>Ingredients the recipe uses rather than uses up, such as a tool: each is laid once and comes back as
        /// the same instance. Only items whose every instance is its own (tools, weapons) keep their data.</summary>
        public IReadOnlyList<int> Reusable { get; init; } = Array.Empty<int>();

        /// <summary>Makes this a recipe that works on an item instead of making one: <see cref="ResultItemId"/> is one of
        /// the ingredients, laid once and given back as the same instance (plating, blood and the rest kept), and this
        /// runs once the mat has finished. The item may be any item, not only the mod's own.</summary>
        public CraftTransform Transform { get; init; }

        /// <summary>Asked as the cog turns with this recipe chosen: null lets the mat make it, a reason refuses it and is
        /// shown on the game's message line. Keep it cheap.</summary>
        public Func<string> Refusal { get; init; }
    }

    /// <summary>The item a transform recipe worked on, given back on the mat.</summary>
    public readonly record struct CraftTransformed(int ItemId, ItemInstance Instance);

    public delegate void CraftTransform(in CraftTransformed made);

    /// <summary>
    /// Adds crafting mat recipes. Strict inventory checks a craft against the server's recipe list by position and
    /// content, so every recipe database in every process gets the same additions in the same order, after the
    /// game's own: weapon attachment recipes first, then these sorted by mod id, more ingredient kinds first, and
    /// key. Register at mod start in every process, clients and servers alike; recipes go in once a world is loading.
    /// The mat makes the first recipe all of whose ingredients lie on it, in at least each count (other items may
    /// lie there too and stay), and only while every result still fits the inventory: a player who carries the most
    /// of an item they may cannot make another. A result that is one of the ingredients is that ingredient given back
    /// as the same instance, as the game's own recharge recipes do, which is how reusable ingredients and transforms
    /// keep an item.
    /// </summary>
    public static class CraftingRecipeRegistration
    {
        private const int MaximumRecipes = 128, MaximumRows = 8;
        private static readonly List<Registration> Registrations = new();
        private static readonly List<CraftingRecipeDatabase> Known = new();
        private static float _nextCheck;
        private static bool _loggedFailure, _loggedNoTemplate, _hooked, _loggedGuardFailure, _loggedRefusalFailure, _loggedTransformFailure;
        private static IntPtr _lastRefused, _lastUnplaced, _placesOpened, _preparedAhead;

        /// <summary>The item a transform recipe is giving back while the mat finishes it, else 0. The game reports that
        /// item as crafted; the gameplay events leave it out, since nothing was made.</summary>
        internal static int Transforming { get; private set; }

        private sealed class Registration
        {
            internal CraftRecipeSpec Spec;
            internal CraftingRecipe Recipe;
        }

        public static bool TryRegister(CraftRecipeSpec spec, out string problem)
        {
            problem = Validate(spec);
            if (problem != null) return false;
            lock (Registrations)
            {
                if (Registrations.Count >= MaximumRecipes) { problem = "The recipe limit is reached."; return false; }
                if (Registrations.Any(existing => existing.Spec.ModId == spec.ModId && existing.Spec.Key == spec.Key))
                {
                    problem = "A recipe with that key is already registered.";
                    return false;
                }
                Registrations.Add(new Registration { Spec = spec });
                // The mat makes the first recipe all of whose ingredients lie on it, so within a mod the recipes with
                // more kinds come first, then those taking more items: a recipe whose ingredients include another's
                // wins when they are all there.
                Registrations.Sort((a, b) =>
                {
                    int order = string.CompareOrdinal(a.Spec.ModId, b.Spec.ModId);
                    if (order == 0) order = b.Spec.Ingredients.Count.CompareTo(a.Spec.Ingredients.Count);
                    if (order == 0) order = Items(b.Spec).CompareTo(Items(a.Spec));
                    return order != 0 ? order : string.CompareOrdinal(a.Spec.Key, b.Spec.Key);
                });
            }
            return true;
        }

        private static int Items(CraftRecipeSpec spec) => spec.Ingredients.Sum(ingredient => ingredient.Count);

        private static string Validate(CraftRecipeSpec spec)
        {
            if (spec == null || string.IsNullOrWhiteSpace(spec.ModId) || string.IsNullOrWhiteSpace(spec.Key))
                return "A recipe needs a mod id and a key.";
            var kept = new HashSet<int>(spec.Reusable ?? Array.Empty<int>());
            if (spec.Transform != null)
            {
                if (spec.ResultCount != 1) return "A recipe that works on an item gives back that one item.";
                kept.Add(spec.ResultItemId);
            }
            else if (!ItemIds.TryGetOwner(spec.ResultItemId, out var owner) || owner.ModId != spec.ModId)
                return "The result item " + spec.ResultItemId + " is not reserved by " + spec.ModId + ".";
            if (spec.ResultCount is < 1 or > 4) return "A recipe makes 1 to 4 of its item.";
            if (spec.Ingredients.Count is < 1 or > MaximumRows) return "A recipe takes 1 to " + MaximumRows + " kinds of ingredient.";
            var seen = new HashSet<int>();
            foreach (var (itemId, count) in spec.Ingredients)
            {
                if (itemId <= 0 || count is < 1 or > 99 || !seen.Add(itemId)) return "Each ingredient needs its own item id and a count of 1 to 99.";
                if (kept.Contains(itemId) && count != 1) return "An ingredient given back is laid once.";
                if (!kept.Contains(itemId) && itemId == spec.ResultItemId) return "A recipe cannot use up its own result.";
            }
            foreach (var itemId in kept)
                if (!seen.Contains(itemId)) return "Item " + itemId + " is given back but is not one of the ingredients.";
            return null;
        }

        // The local crafting system's database is checked once a second, at the cost of a few field reads, so a new
        // player database is filled at once. Any other database, such as the one a dedicated server checks crafts
        // against, is filled when strict inventory first reads a recipe from it (Prepare), never by a search.
        internal static void Tick()
        {
            if (!GameRuntime.IsGameScene)
            {
                if (Known.Count != 0) Known.Clear();
                _placesOpened = _preparedAhead = IntPtr.Zero;
                return;
            }
            if (Time.unscaledTime < _nextCheck) return;
            _nextCheck = Time.unscaledTime + 1f;
            var system = CraftingSystem._Instance_k__BackingField;
            if (system == null || system.WasCollected)
            {
                using (Timings.MeasureCapture("CraftingRecipes.Ahead")) PrepareAhead();
                return;
            }
            using (Timings.MeasureCapture("CraftingRecipes.Prepare")) Prepare(system._recipeDatabase);
            using (Timings.MeasureCapture("CraftingRecipes.Places")) OpenPlaces(system);
        }

        // The game sets its crafting system up the first time the inventory opens, and the mod recipes went into its
        // database in that frame, 35 ms of it. Under the loading screen the system is already on the player's inventory,
        // inactive, so its database is filled there and the game reads the recipes in with its own.
        private static void PrepareAhead()
        {
            if (!WorldReveal.Covered) return;
            var inventory = LocalPlayer.Inventory;
            if (inventory == null || inventory.WasCollected || inventory.Pointer == _preparedAhead) return;
            var system = inventory.GetComponentInChildren<CraftingSystem>(true);
            if (system == null) return;
            _preparedAhead = inventory.Pointer;
            Prepare(system._recipeDatabase);
            // The game's own items that mod recipes lay get places once the mat is set up; the hook that lets them be laid
            // is put in here, not in that frame.
            lock (Registrations)
                if (Registrations.Count > 0) Crafting.HookNativeStaging();
        }

        // The mat can't hold an item without a place. The game leaves some places switched off, and the items none of its
        // own recipes lays or makes, its axes and blades among them, have none at all. Once the local mat is set up, the
        // items mod recipes lay or give back get their places switched on, and the game's own items without one get
        // places from the SDK when the inventory next opens (Crafting.AddNativeMatItem), so they can be laid by hand, pad
        // or console and handed back at their result place.
        private static void OpenPlaces(CraftingSystem system)
        {
            if (system.Pointer == _placesOpened || !system._isInitialized) return;
            Registration[] registrations;
            lock (Registrations) registrations = Registrations.ToArray();
            if (registrations.Length == 0) return;
            _placesOpened = system.Pointer;
            var laid = new HashSet<int>();
            var given = new HashSet<int>();
            foreach (var registration in registrations)
            {
                // A spec names the game's weapons; the mat holds whichever stands for each in this session.
                given.Add(WeaponItems.SessionIdOf(registration.Spec.ResultItemId));
                foreach (var itemId in registration.Spec.Reusable ?? Array.Empty<int>()) given.Add(WeaponItems.SessionIdOf(itemId));
                foreach (var (itemId, _) in registration.Spec.Ingredients) laid.Add(WeaponItems.SessionIdOf(itemId));
            }
            var items = new HashSet<int>(laid);
            items.UnionWith(given);
            try
            {
                var opened = 0;
                var placed = new HashSet<int>();
                var returned = new HashSet<int>();
                foreach (var group in system._ingredientLayoutItemGroups)
                {
                    if (group == null || group.WasCollected || !items.Contains(group._itemId)) continue;
                    placed.Add(group._itemId);
                    if (group.gameObject.activeSelf) continue;
                    group.gameObject.SetActive(true);
                    opened++;
                }
                foreach (var group in system._craftingResultLayoutItemGroups)
                {
                    if (group == null || group.WasCollected || !items.Contains(group._itemId)) continue;
                    returned.Add(group._itemId);
                    if (group.gameObject.activeSelf) continue;
                    group.gameObject.SetActive(true);
                    opened++;
                }
                var missing = new List<int>();
                foreach (var itemId in items)
                {
                    bool needsPlace = laid.Contains(itemId) && !placed.Contains(itemId),
                        needsReturn = given.Contains(itemId) && !returned.Contains(itemId);
                    // A modeled item brings its own places. A weapon that replaces one of the game's needs the
                    // place the game's would be given, and a weapon of a mod's own one where its donor has none.
                    if (!needsPlace && !needsReturn
                        || ItemIds.TryGetOwner(itemId, out _) && WeaponItems.GameIdOf(itemId) == itemId && !WeaponItems.HasOwnPlaces(itemId))
                        continue;
                    Crafting.AddNativeMatItem(itemId, laid.Contains(itemId), given.Contains(itemId));
                    missing.Add(itemId);
                }
                if (opened > 0) RuntimeEntryPoint.LogSource?.LogInfo("Crafting mat: " + opened + " place(s) for items of mod recipes switched on.");
                if (missing.Count > 0)
                    RuntimeEntryPoint.LogSource?.LogInfo("Crafting mat: the game's items " + string.Join(", ", missing)
                        + " lack a place and get one from the SDK.");
            }
            catch (Exception error) { Failed(error); }
        }

        /// <summary>Adds the weapon attachment and mod recipes to a database before a recipe is read from it by index.</summary>
        internal static void Prepare(CraftingRecipeDatabase database)
        {
            try
            {
                Registration[] registrations;
                lock (Registrations) registrations = Registrations.ToArray();
                if (registrations.Length == 0 && !WeaponAttachments.HasRecipes && !WeaponItems.Any) return;
                if (registrations.Length > 0) Hook();
                if (database == null || database.WasCollected) return;
                var list = database._recipes;
                if (list == null || list.WasCollected) return;
                // A database is checked for the mat's recipes once, not on every second's check.
                if (!Known.Exists(known => known.Pointer == database.Pointer))
                {
                    if (!IsMatDatabase(list)) return;
                    Known.Add(database);
                }
                Fill(database, list, registrations);
            }
            catch (Exception error) { Failed(error); }
        }

        private static void Fill(CraftingRecipeDatabase database, Il2CppSystem.Collections.Generic.List<CraftingRecipe> list,
            Registration[] registrations)
        {
            int attachments = WeaponAttachments.AppendRecipes(list), recipes = Append(list, registrations);
            // Last, so the recipes of mods keep their positions: a new weapon takes what fits its donor.
            var donors = WeaponItems.AppendDonorRecipes(list);
            if (donors > 0)
                RuntimeEntryPoint.LogSource?.LogInfo("Crafting mat: " + donors + " attachment recipe(s) of their donors copied for weapon items.");
            if (attachments + recipes + donors == 0) return;
            var system = CraftingSystem._Instance_k__BackingField;
            if (system != null && !system.WasCollected && system._isInitialized && system._recipeDatabase?.Pointer == database.Pointer)
                system.RefreshAvailableRecipes(false);
            RuntimeEntryPoint.LogSource?.LogInfo("Crafting mat: " + attachments + " weapon attachment and " + recipes
                + " mod recipe(s) added.");
        }

        private static void Failed(Exception error)
        {
            if (_loggedFailure) return;
            _loggedFailure = true;
            RuntimeEntryPoint.LogSource?.LogWarning("Mod recipes could not be added to the crafting mat: " + error.Message);
        }

        // The crafting mat's database is the one with the game's weapon dismantling; structure recipes live elsewhere.
        private static bool IsMatDatabase(Il2CppSystem.Collections.Generic.List<CraftingRecipe> list)
        {
            foreach (var recipe in list)
                if (recipe != null && !recipe.WasCollected && recipe._recipeType == CraftingRecipe.Type.DismantleWeaponMods) return true;
            return false;
        }

        private static int Append(Il2CppSystem.Collections.Generic.List<CraftingRecipe> list, Registration[] registrations)
        {
            int added = 0;
            foreach (var registration in registrations)
            {
                if (registration.Recipe != null && !registration.Recipe.WasCollected && list.Contains(registration.Recipe)) continue;
                var recipe = registration.Recipe != null && !registration.Recipe.WasCollected ? registration.Recipe : Build(list, registration.Spec);
                if (recipe == null) continue;
                if (registration.Recipe == null) WarnIfShadowed(list, registration.Spec);
                registration.Recipe = recipe;
                // A spec names the game's weapons; the mat lays whichever stands for each in this session.
                WeaponItems.ToSession(recipe);
                list.Add(recipe);
                added++;
            }
            return added;
        }

        private static void Hook()
        {
            if (_hooked) return;
            _hooked = true;
            try
            {
                var harmony = new HarmonyLib.Harmony(RuntimeEntryPoint.PluginGuid + ".sons-craft-recipes");
                harmony.Patch(HarmonyLib.AccessTools.Method(typeof(CraftingSystem), nameof(CraftingSystem.TryCombineIngredients)),
                    prefix: new HarmonyLib.HarmonyMethod(typeof(CraftingRecipeRegistration), nameof(BeforeCombine)));
                harmony.Patch(HarmonyLib.AccessTools.Method(typeof(CraftingSystem), nameof(CraftingSystem.OnCraftCompleteInternal),
                        new[] { typeof(CraftingRecipe) }),
                    prefix: new HarmonyLib.HarmonyMethod(typeof(CraftingRecipeRegistration), nameof(BeforeCraftComplete)),
                    postfix: new HarmonyLib.HarmonyMethod(typeof(CraftingRecipeRegistration), nameof(AfterCraftComplete)),
                    finalizer: new HarmonyLib.HarmonyMethod(typeof(CraftingRecipeRegistration), nameof(CraftCompleteFinished)));
                harmony.Patch(HarmonyLib.AccessTools.Method(typeof(global::Sons.Player.PlayerState), nameof(global::Sons.Player.PlayerState.IncCrafted),
                        new[] { typeof(int) }),
                    prefix: new HarmonyLib.HarmonyMethod(typeof(CraftingRecipeRegistration), nameof(BeforeCountCrafted)));
            }
            catch (Exception error)
            {
                RuntimeEntryPoint.LogSource?.LogWarning("Mod recipes are made even when their results do not fit or their mod refuses "
                    + "them, and transform recipes give their item back unchanged: " + error.Message);
            }
        }

        // With nothing that fits, the game still makes the last recipe it found, its results left on the mat, and a
        // smaller recipe whose ingredients are all among those laid is made when the larger one has no room. So a mod
        // recipe is made only while its results fit and its mod doesn't refuse it, and when the mat holds exactly one
        // mod recipe's ingredients it makes that recipe or nothing.
        private static bool BeforeCombine(CraftingSystem __instance)
        {
            try
            {
                var current = __instance?._CurrentIngredients_k__BackingField;
                var inventory = LocalPlayer.Inventory;
                if (current == null || current.Count == 0 || inventory == null) return true;
                Registration[] registrations;
                lock (Registrations) registrations = Registrations.ToArray();
                foreach (var registration in registrations)
                {
                    var recipe = registration.Recipe;
                    if (recipe == null || recipe.WasCollected || !LaysExactly(registration.Spec, current)) continue;
                    return Allowed(registration.Spec) && Placed(__instance, recipe) && (Fits(recipe, inventory) || Refuse(recipe));
                }
                if (!__instance.HasSatisfiedRecipeWithCurrentIngredients(out var chosen) || chosen == null) return true;
                foreach (var registration in registrations)
                    if (registration.Recipe != null && registration.Recipe.Pointer == chosen.Pointer)
                        return Allowed(registration.Spec) && Placed(__instance, chosen) && (Fits(chosen, inventory) || Refuse(chosen));
                return true;
            }
            catch (Exception error)
            {
                if (!_loggedGuardFailure)
                {
                    _loggedGuardFailure = true;
                    RuntimeEntryPoint.LogSource?.LogWarning("The crafting mat's mod recipe check failed: " + error.Message);
                }
                return true;
            }
        }

        private static bool LaysExactly(CraftRecipeSpec spec, Il2CppSystem.Collections.Generic.List<NativeIngredient> current)
        {
            if (current.Count != spec.Ingredients.Count) return false;
            foreach (var (itemId, count) in spec.Ingredients)
            {
                var laid = false;
                var carried = WeaponItems.SessionIdOf(itemId);
                foreach (var ingredient in current)
                    if (ingredient != null && ingredient.ItemId == carried) { laid = ingredient.Count >= count; break; }
                if (!laid) return false;
            }
            return true;
        }

        // An ingredient given back only returns what was carried, so it needs no room.
        private static bool Fits(CraftingRecipe recipe, PlayerInventory inventory)
        {
            var wanted = new Dictionary<int, int>();
            foreach (var result in recipe._resultingItems)
                if (result != null && !recipe.HasIngredient(result.Id))
                    wanted[result.Id] = wanted.TryGetValue(result.Id, out var count) ? count + 1 : 1;
            foreach (var (itemId, count) in wanted)
                if (!inventory.HasRoomFor(itemId, count)) return false;
            return true;
        }

        // The cog does nothing, so the player is told why, on the game's own message line.
        private static bool Refuse(CraftingRecipe recipe)
        {
            if (_lastRefused != recipe.Pointer)
            {
                _lastRefused = recipe.Pointer;
                RuntimeEntryPoint.LogSource?.LogInfo("Crafting mat: " + recipe.name + " is not made; its result does not fit the inventory.");
            }
            try
            {
                var result = recipe._resultingItems != null && recipe._resultingItems.Count > 0 ? recipe._resultingItems[0] : null;
                var item = result != null ? ItemDatabaseManager.ItemById(result.Id) : null;
                var name = item != null && !string.IsNullOrEmpty(item._name) ? item._name : "that";
                Tell("You can't carry another " + name + ".");
            }
            catch (Exception) { /* The message is a courtesy; the refusal stands without it. */ }
            return false;
        }

        // A mod that refuses its recipe now says why; one whose check throws refuses it, logged once.
        private static bool Allowed(CraftRecipeSpec spec)
        {
            string reason;
            try { reason = spec.Refusal?.Invoke(); }
            catch (Exception error)
            {
                if (!_loggedRefusalFailure)
                {
                    _loggedRefusalFailure = true;
                    RuntimeEntryPoint.LogSource?.LogWarning("Recipe " + spec.ModId + ":" + spec.Key + " could not be checked, so it is not made: "
                        + error.Message);
                }
                return false;
            }
            if (reason == null) return true;
            Tell(reason);
            return false;
        }

        private static void Tell(string message)
        {
            try
            {
                var hud = HudGui._instance;
                if (hud != null && hud) hud.DisplayGeneralMessage(message, 3f);
            }
            catch (Exception) { /* The message is a courtesy; the refusal stands without it. */ }
        }

        // The game gives every result back at that item's result place on the mat and fails half way, its ingredients
        // left on the mat, for an item without one. The game's own tools and the Loader's modeled items have one.
        private static bool Placed(CraftingSystem system, CraftingRecipe recipe)
        {
            var groups = system._craftingResultLayoutItemGroups;
            foreach (var result in recipe._resultingItems)
            {
                var found = false;
                if (result != null && groups != null)
                    foreach (var group in groups)
                        if (group != null && group._itemId == result.Id)
                        {
                            found = true;
                            break;
                        }
                if (found) continue;
                if (_lastUnplaced != recipe.Pointer)
                {
                    _lastUnplaced = recipe.Pointer;
                    RuntimeEntryPoint.LogSource?.LogWarning("Crafting mat: " + recipe.name + " is not made; item " + result?.Id
                        + " has no result place on this mat.");
                }
                return false;
            }
            return true;
        }

        // The item a transform works on is read from the mat before the game finishes the craft, which takes it off the mat.
        private static void BeforeCraftComplete(CraftingSystem __instance, CraftingRecipe __0, out CraftTransformed __state)
        {
            __state = default;
            try
            {
                if (TransformFor(__0) is not { } spec) return;
                // On the mat and in the game's crafted count the item goes by the session's id; the mod is told its own.
                var carried = WeaponItems.SessionIdOf(spec.ResultItemId);
                Transforming = carried;
                ItemInstance instance = null;
                foreach (var ingredient in __instance._CurrentIngredients_k__BackingField)
                    if (ingredient != null && ingredient.ItemId == carried)
                    {
                        instance = ingredient._ItemInstance_k__BackingField;
                        break;
                    }
                __state = new CraftTransformed(spec.ResultItemId, instance);
            }
            catch (Exception error) { TransformFailed("reading the mat", error); }
        }

        private static void AfterCraftComplete(CraftingRecipe __0, bool __runOriginal, CraftTransformed __state)
        {
            Transforming = 0;
            if (!__runOriginal || __state.ItemId == 0 || TransformFor(__0) is not { } spec) return;
            try { spec.Transform(__state); }
            catch (Exception error) { TransformFailed(spec.ModId + ":" + spec.Key, error); }
        }

        private static Exception CraftCompleteFinished(Exception __exception)
        {
            Transforming = 0;
            return __exception;
        }

        // A mend is no craft: the game's own crafted count leaves out the item a transform gives back.
        private static bool BeforeCountCrafted(int __0) => __0 == 0 || __0 != Transforming;

        private static CraftRecipeSpec TransformFor(CraftingRecipe recipe)
        {
            if (recipe == null) return null;
            lock (Registrations)
                foreach (var registration in Registrations)
                    if (registration.Spec.Transform != null && registration.Recipe != null && registration.Recipe.Pointer == recipe.Pointer)
                        return registration.Spec;
            return null;
        }

        private static void TransformFailed(string what, Exception error)
        {
            if (_loggedTransformFailure) return;
            _loggedTransformFailure = true;
            RuntimeEntryPoint.LogSource?.LogWarning("A transform recipe could not finish (" + what + "); the item stays as the mat gave it back: "
                + error);
        }

        // The mat makes the first recipe all of whose ingredients lie on it, so an earlier recipe that takes only
        // some of this one's ingredients, in no greater counts, is made instead whenever this one could be.
        private static void WarnIfShadowed(Il2CppSystem.Collections.Generic.List<CraftingRecipe> list, CraftRecipeSpec spec)
        {
            var counts = spec.Ingredients.ToDictionary(ingredient => WeaponItems.SessionIdOf(ingredient.ItemId), ingredient => ingredient.Count);
            foreach (var other in list)
            {
                if (other == null || other.WasCollected || other._recipeType != CraftingRecipe.Type.CraftNewItem
                    || other._ingredients is not { Count: > 0 } ingredients) continue;
                var within = true;
                foreach (var ingredient in ingredients)
                    if (ingredient == null || !counts.TryGetValue(ingredient.ItemId, out var count) || ingredient.Count > count)
                    {
                        within = false;
                        break;
                    }
                if (!within) continue;
                RuntimeEntryPoint.LogSource?.LogWarning("Recipe " + spec.ModId + ":" + spec.Key + " can never be made: "
                    + other.name + " comes first on the crafting mat and takes only ingredients this one lays down.");
                return;
            }
        }

        /// <summary>
        /// The "crafting check" console command: for each mod recipe, lays its ingredients on the mat in thought and
        /// asks the game's own matching which recipe it would make, then puts the mat back as it was. A recipe that
        /// makes nothing names the results the inventory has no room for.
        /// </summary>
        internal static string Check()
        {
            var system = CraftingSystem._Instance_k__BackingField;
            if (system == null || system.WasCollected || system._recipeDatabase == null || system._recipeDatabase._recipes == null)
                return "The crafting mat is not loaded; enter a world first.";
            Registration[] registrations;
            lock (Registrations) registrations = Registrations.ToArray();
            if (registrations.Length == 0) return "No mod recipes are registered.";
            var inventory = LocalPlayer.Inventory;
            var lines = new List<string>();
            var ingredients = system._CurrentIngredients_k__BackingField;
            var available = system._availableRecipes;
            try
            {
                foreach (var registration in registrations)
                {
                    var spec = registration.Spec;
                    var name = spec.ModId + ":" + spec.Key;
                    if (registration.Recipe == null || registration.Recipe.WasCollected
                        || !system._recipeDatabase._recipes.Contains(registration.Recipe))
                    {
                        lines.Add(name + ": not on this mat yet.");
                        continue;
                    }
                    var laid = new Il2CppSystem.Collections.Generic.List<NativeIngredient>();
                    foreach (var (itemId, count) in spec.Ingredients)
                        laid.Add(new NativeIngredient { ItemId = WeaponItems.SessionIdOf(itemId), Count = count, IsReusable = false });
                    // The game's own search reads each ingredient's item instance for arrow upgrades, which imagined
                    // ingredients lack, so the candidates are the craft-new-item recipes that hold every kind laid.
                    var candidates = new Il2CppSystem.Collections.Generic.List<CraftingRecipe>();
                    foreach (var recipe in system._recipeDatabase._recipes)
                    {
                        if (recipe == null || recipe.WasCollected || recipe._recipeType != CraftingRecipe.Type.CraftNewItem) continue;
                        var holdsAll = true;
                        foreach (var (itemId, _) in spec.Ingredients)
                            if (!recipe.HasIngredient(WeaponItems.SessionIdOf(itemId))) { holdsAll = false; break; }
                        if (holdsAll) candidates.Add(recipe);
                    }
                    system._CurrentIngredients_k__BackingField = laid;
                    system._availableRecipes = candidates;
                    if (inventory != null && !Fits(registration.Recipe, inventory))
                    {
                        lines.Add(name + ": not made, its result does not fit the inventory.");
                        continue;
                    }
                    try
                    {
                        lines.Add(name + (system.HasSatisfiedRecipeWithCurrentIngredients(out var made) && made != null
                            ? ": makes " + (made.Pointer == registration.Recipe.Pointer ? "it" : made.name + " instead") + "."
                            : ": makes nothing."));
                    }
                    catch (Exception)
                    {
                        // A recipe that lays a unique item has the game read that item's own instance, which a thought lacks.
                        lines.Add(name + ": can't be checked in thought; lay it with crafting lay.");
                    }
                }
            }
            finally
            {
                system._CurrentIngredients_k__BackingField = ingredients;
                system._availableRecipes = available;
            }
            return string.Join(" ", lines);
        }

        /// <summary>
        /// The "crafting try &lt;mod:key&gt;" console command for test runs: with the inventory open, lays the recipe's
        /// ingredients on the mat the way a click does and turns the cog.
        /// </summary>
        /// <summary>"crafting places": every ingredient place on the mat, in the mat root's own frame, for layout work.</summary>
        internal static string Places()
        {
            var system = CraftingSystem._Instance_k__BackingField;
            if (system == null || system.WasCollected || system._ingredientLayoutGroups == null) return "The crafting mat is not loaded.";
            var root = system._ingredientLayoutGroups;
            var lines = new List<string> { "root scale " + root.lossyScale.ToString("F3") + ", right " + root.right.ToString("F2") + ", forward " + root.forward.ToString("F2") };
            foreach (var group in system._ingredientLayoutItemGroups)
            {
                if (group == null || group.WasCollected) continue;
                var rows = group._layoutItems;
                var world = rows != null && rows.Count > 0 && rows[0] != null ? rows[0].transform.position : group.transform.position;
                var local = root.InverseTransformPoint(world);
                var camera = Camera.main;
                var screen = camera != null ? camera.WorldToScreenPoint(world) : Vector3.zero;
                lines.Add(group._itemId + " " + local.ToString("F3") + " screen (" + (int)screen.x + ", " + (int)(Screen.height - screen.y) + ")");
            }
            return string.Join(" | ", lines);
        }

        /// <summary>"crafting mat": what lies on the mat by count and instance, the player's own count of each, and the rows
        /// each of those items has.</summary>
        internal static string MatState()
        {
            var system = CraftingSystem._Instance_k__BackingField;
            if (system == null || system.WasCollected) return "The crafting mat is not loaded.";
            var lines = new List<string>();
            var laid = new HashSet<int>();
            var current = system._CurrentIngredients_k__BackingField;
            if (current != null && !current.WasCollected)
                foreach (var ingredient in current)
                {
                    if (ingredient == null) continue;
                    laid.Add(ingredient.ItemId);
                    Inventory.TryGetItemCount(ingredient.ItemId, out var carried, out _);
                    lines.Add(ingredient.ItemId + " x" + ingredient.Count + (ingredient._ItemInstance_k__BackingField == null ? " without" : " with")
                        + " instance, " + carried + " carried");
                }
            if (lines.Count == 0) lines.Add("nothing laid");
            foreach (var group in system._ingredientLayoutItemGroups)
            {
                if (group == null || group.WasCollected || group._layoutItems == null) continue;
                int active = 0, filled = 0;
                foreach (var row in group._layoutItems)
                {
                    if (row == null || row.WasCollected) continue;
                    if (row.gameObject.activeSelf) active++;
                    if (row.ItemInstance != null) filled++;
                }
                if (laid.Contains(group._itemId) || active > 0 || filled > 0)
                    lines.Add("place " + group._itemId + " (" + group.name + "): " + group._layoutItems.Count + " rows, " + active + " shown, "
                        + filled + " holding" + (group.isActiveAndEnabled ? "" : ", group off"));
            }
            return string.Join(" | ", lines);
        }

        /// <summary>"crafting stock &lt;mod:key&gt;": with the inventory closed, tops the player up with the recipe's ingredients.</summary>
        internal static string Stock(string name)
        {
            var spec = Find(name);
            if (spec == null) return "No mod recipe is called " + name + ".";
            var added = new List<string>();
            foreach (var (itemId, count) in spec.Ingredients)
            {
                Inventory.TryGetItemCount(itemId, out var have, out _);
                if (have >= count) continue;
                if (!Inventory.TryAddItem(itemId, count - have, out var result))
                    return "Item " + itemId + " could not be added to the inventory: " + result?.Detail;
                added.Add((count - have) + " x " + itemId);
            }
            return name + ": " + (added.Count == 0 ? "every ingredient is already carried." : "added " + string.Join(", ", added) + ".");
        }

        private static CraftRecipeSpec Find(string name)
        {
            lock (Registrations) return Registrations.Find(entry => entry.Spec.ModId + ":" + entry.Spec.Key == name)?.Spec;
        }

        internal static string TryCraft(string name, bool turnCog = true)
        {
            var spec = Find(name);
            if (spec == null) return "No mod recipe is called " + name + ".";
            var inventory = LocalPlayer.Inventory;
            if (inventory == null || inventory._currentView != PlayerInventory.PlayerViews.Inventory)
                return "Open the inventory first.";
            Inventory.TryGetItemCount(spec.ResultItemId, out var before, out _);
            var steps = new List<string>();
            foreach (var (written, count) in spec.Ingredients)
            {
                var error = Lay(inventory, WeaponItems.SessionIdOf(written), count, steps);
                if (error != null) return error;
            }
            Inventory.TrySetGearPage(false);
            var system = CraftingSystem._Instance_k__BackingField;
            var mat = string.Join(", ", spec.Ingredients.Select(ingredient => WeaponItems.SessionIdOf(ingredient.ItemId))
                .Select(itemId => itemId + " x" + system.GetIngredientCount(itemId)));
            if (!turnCog) return name + ": laid " + string.Join(", ", steps) + "; mat " + mat + ".";
            var room = inventory.HasRoomFor(spec.ResultItemId, 1);
            var amount = inventory.AmountOf(spec.ResultItemId, true, false);
            var begun = Crafting.TryBeginCurrentCraft(out var execution, out var status);
            var state = execution.ReadState();
            Inventory.TryGetItemCount(spec.ResultItemId, out var after, out _);
            return name + ": laid " + string.Join(", ", steps) + "; mat " + mat + "; room for " + spec.ResultItemId + " " + room
                + " (carried " + amount + ", counted " + before + "); cog " + (begun ? "accepted" : "refused") + " (" + status
                + "); recipe " + state.RecipeName + ", " + state.Outcome + "; counted after " + after + ".";
        }

        /// <summary>
        /// "crafting lay|try &lt;item id&gt; ...": lays carried items on the mat by id, as a click does, and for try turns
        /// the cog. Weapon attachments combine this way: the weapon and the attachment.
        /// </summary>
        internal static string TryCraftItems(IReadOnlyList<int> itemIds, bool turnCog)
        {
            var inventory = LocalPlayer.Inventory;
            if (inventory == null || inventory._currentView != PlayerInventory.PlayerViews.Inventory)
                return "Open the inventory first.";
            var steps = new List<string>();
            foreach (var written in itemIds)
            {
                var error = Lay(inventory, WeaponItems.SessionIdOf(written), 1, steps);
                if (error != null) return error;
            }
            Inventory.TrySetGearPage(false);
            var laid = "laid " + string.Join(", ", steps) + "; mat " + MatState();
            return turnCog ? laid + "; " + Cog() : laid + "; " + Offered() + ".";
        }

        /// <summary>"crafting cog": turns the cog on what lies on the mat and says what the mat offered and made.</summary>
        internal static string Cog()
        {
            var system = CraftingSystem._Instance_k__BackingField;
            if (system == null || system.WasCollected) return "The crafting mat is not loaded.";
            var offered = Offered();
            var begun = Crafting.TryBeginCurrentCraft(out var execution, out var status);
            var state = execution.ReadState();
            return offered + "; cog " + (begun ? "accepted" : "refused") + " (" + status + "); recipe " + state.RecipeName + ", "
                + state.Outcome + ".";
        }

        // The recipes the mat offers whose every ingredient lies on it; the rest are only counted.
        private static string Offered()
        {
            var system = CraftingSystem._Instance_k__BackingField;
            var laid = new HashSet<int>();
            var current = system?._CurrentIngredients_k__BackingField;
            if (current != null && !current.WasCollected)
                foreach (var ingredient in current)
                    if (ingredient != null) laid.Add(ingredient.ItemId);
            var complete = new List<string>();
            var others = 0;
            var available = system?._availableRecipes;
            if (available != null && !available.WasCollected)
                foreach (var recipe in available)
                {
                    if (recipe == null) continue;
                    var all = recipe._ingredients != null && recipe._ingredients.Count > 0;
                    if (all)
                        foreach (var ingredient in recipe._ingredients)
                            if (ingredient == null || !laid.Contains(ingredient.ItemId)) { all = false; break; }
                    if (all) complete.Add(recipe.name + " (" + recipe._recipeType + ")");
                    else others++;
                }
            return "the mat offers " + (complete.Count == 0 ? "nothing it holds every ingredient of" : string.Join(", ", complete))
                + " and " + others + " recipe(s) that need more";
        }

        private static InventoryLayoutItem _hovered;

        /// <summary>
        /// "crafting hover &lt;item id&gt;|info|off" on the desktop console: hovers one of an item's rows as the pointer would,
        /// reads the item panel the game shows for it, or ends the hover.
        /// </summary>
        internal static string Hover(string argument)
        {
            var inventory = LocalPlayer._Inventory_k__BackingField;
            if (inventory == null || !inventory || inventory._currentView != PlayerInventory.PlayerViews.Inventory)
                return "Open the inventory first.";
            if (argument == "info")
            {
                var view = HudGui._instance != null ? HudGui._instance._inventoryItemInfoView : null;
                if (view == null || view._root == null || !view._root.activeInHierarchy) return "No item panel is shown.";
                return "Panel: title '" + view._title?.text + "', effect '" + view._effect?.text + "', description '"
                    + view._description?.text + "' (" + (view._description?.text?.Length ?? 0) + " characters). Layout: "
                    + Layout(view._title) + "; " + Layout(view._effect) + "; " + Layout(view._description) + "; "
                    + Layout(view._hotkeyGroup != null ? view._hotkeyGroup.transform : null) + "; " + Layout(view._leftClickText) + ".";
            }
            if (_hovered != null && !_hovered.WasCollected && _hovered) _hovered.OnMouseExit();
            _hovered = null;
            if (argument == "off") return "Hover ended.";
            if (!int.TryParse(argument, out var itemId)) return "Usage: crafting hover <item id>|info|off";
            for (var page = 0; page < Inventory.MatPageCount; page++)
            {
                Inventory.TrySetMatPage(page);
                foreach (var group in inventory.GetComponentsInChildren<InventoryLayoutItemGroup>(true))
                {
                    if (group == null || group._itemId != itemId || !group.isActiveAndEnabled) continue;
                    foreach (var row in group._layoutItems)
                    {
                        if (row == null || !row.isActiveAndEnabled) continue;
                        row.OnMouseEnter();
                        _hovered = row;
                        return "Hovering item " + itemId + " on page " + page + ".";
                    }
                }
            }
            return "Item " + itemId + " has no row in the inventory.";
        }

        // Where a panel part sits under its parent, how big it is, and what lays it out, for "crafting hover info".
        private static string Layout(Component part)
        {
            if (part == null || !part) return "none";
            var rect = part.GetComponent<RectTransform>();
            var parent = part.transform.parent;
            var text = part.TryCast<TMPro.TMP_Text>();
            return part.name + (part.gameObject.activeInHierarchy ? "" : " (off)") + " in " + (parent != null ? parent.name : "-")
                + " at " + rect.anchoredPosition.ToString("F0") + " size " + rect.rect.size.ToString("F0") + " anchors "
                + rect.anchorMin.ToString("F2") + "-" + rect.anchorMax.ToString("F2") + " pivot " + rect.pivot.ToString("F2")
                + (text != null ? ", font " + text.fontSize.ToString("F0") + (text.enableAutoSizing ? " auto" : "") + ", wrap "
                    + text.enableWordWrapping + ", overflow " + text.overflowMode + ", " + text.textInfo.lineCount + " lines" : "")
                + (parent != null && parent.GetComponent<UnityEngine.UI.LayoutGroup>() != null ? ", parent laid out by "
                    + parent.GetComponent<UnityEngine.UI.LayoutGroup>().GetIl2CppType().Name : "")
                + (part.GetComponent<UnityEngine.UI.LayoutElement>() != null ? ", has LayoutElement" : "")
                + (part.GetComponent<UnityEngine.UI.ContentSizeFitter>() != null ? ", has ContentSizeFitter" : "");
        }

        // Mod items lie on the gear page, mod weapons on the weapons pages, the game's own on its page; the page that
        // holds the item is shown and one of it is laid on the mat per count. Null when every one was laid.
        private static string Lay(PlayerInventory inventory, int itemId, int count, List<string> steps)
        {
            Inventory.TryGetItemCount(itemId, out var have, out _);
            if (have < count) return "Item " + itemId + " is short (" + have + " of " + count + "); give or stock it first.";
            InventoryLayoutItemGroup group = null;
            for (var page = 0; page < Inventory.MatPageCount; page++)
            {
                Inventory.TrySetMatPage(page);
                foreach (var candidate in inventory.GetComponentsInChildren<InventoryLayoutItemGroup>(true))
                    if (candidate != null && candidate._itemId == itemId && candidate.isActiveAndEnabled) { group = candidate; break; }
                if (group != null) break;
            }
            if (group == null) return "Item " + itemId + " has no place in the inventory.";
            for (var laid = 0; laid < count; laid++)
            {
                InventoryLayoutItem source = null;
                int rows = 0, active = 0, initialized = 0, instances = 0, valid = 0;
                foreach (var row in group._layoutItems)
                {
                    if (row == null) continue;
                    rows++;
                    if (!row.isActiveAndEnabled) continue;
                    active++;
                    if (row._isInitialized) initialized++;
                    if (row.ItemInstance != null) instances++;
                    if (row._isValidCraftingIngredient) valid++;
                    if (row._isInitialized && row._isValidCraftingIngredient) source ??= row;
                }
                // The game checks a row against the mat only when it holds an instance; one without stays refused.
                if (source == null)
                    return "Item " + itemId + " has no item on the inventory mat to lay down (group " + group.name + ": " + rows
                        + " rows, " + active + " active, " + initialized + " initialized, " + instances + " with an instance, " + valid
                        + " valid ingredients; " + (group._isOneToOneCollection ? "keeps" : "does not keep") + " instances).";
                Crafting.TryStageIngredient(group, source, out var moved);
                steps.Add(itemId + ": " + (moved?.Outcome.ToString() ?? "none"));
                if (moved == null || !moved.Completed) return "Laying item " + itemId + " on the mat failed: " + moved?.Detail;
            }
            return null;
        }

        // A copy of one of the game's craft-new-item recipes, for its sounds and settings. It keeps the craft animation
        // only when it is the recipe that makes AnimationFromItemId; any other completes at once, as the weapon
        // attachment recipes do, since a game animation plays its own recipe's parts in the player's hands.
        private static CraftingRecipe Build(Il2CppSystem.Collections.Generic.List<CraftingRecipe> list, CraftRecipeSpec spec)
        {
            CraftingRecipe chosen = null, first = null;
            foreach (var candidate in list)
            {
                if (candidate == null || candidate.WasCollected || candidate._recipeType != CraftingRecipe.Type.CraftNewItem
                    || candidate._useContainerDataForResultingItems) continue;
                first ??= candidate;
                if (spec.AnimationFromItemId == 0) break;
                if (string.IsNullOrEmpty(candidate._animationStateName) || candidate._resultingItems == null) continue;
                foreach (var result in candidate._resultingItems)
                    if (result != null && result.Id == spec.AnimationFromItemId) { chosen = candidate; break; }
                if (chosen != null) break;
            }
            var template = chosen ?? first;
            if (template == null)
            {
                if (!_loggedNoTemplate)
                {
                    _loggedNoTemplate = true;
                    RuntimeEntryPoint.LogSource?.LogWarning("The crafting mat has no craft-new-item recipe to copy, so mod recipes cannot be added.");
                }
                return null;
            }
            if (spec.AnimationFromItemId != 0 && chosen == null)
                RuntimeEntryPoint.LogSource?.LogWarning("Recipe " + spec.ModId + ":" + spec.Key + " found no animated recipe that makes item "
                    + spec.AnimationFromItemId + ", so it completes at once.");
            RuntimeEntryPoint.LogSource?.LogInfo("Recipe " + spec.ModId + ":" + spec.Key + " copies the game's " + template.name
                + (chosen != null ? " with its craft animation " + chosen._animationStateName + "." : " and completes at once."));
            var recipe = Object.Instantiate(template);
            recipe.name = spec.ModId + ":" + spec.Key;
            recipe.hideFlags |= HideFlags.DontUnloadUnusedAsset;
            recipe._recipeType = CraftingRecipe.Type.CraftNewItem;
            if (chosen == null) recipe._animationStateName = "";
            recipe._hasCustomName = false;
            recipe._useContainerDataForResultingItems = false;
            recipe._containerItemData = null;
            recipe._forceNewItemInstance = false;
            recipe._weaponMod = null;
            recipe._ingredients = new();
            foreach (var (itemId, count) in spec.Ingredients)
                recipe._ingredients.Add(new NativeIngredient { ItemId = itemId, Count = count, IsReusable = false });
            recipe._resultingItems = new();
            for (int i = 0; i < spec.ResultCount; i++)
                recipe._resultingItems.Add(new CraftingRecipe.ResultingItem { Id = spec.ResultItemId });
            // A result that is an ingredient takes that ingredient's instance, as the game's own recharge recipes do.
            foreach (var itemId in spec.Reusable ?? Array.Empty<int>())
                recipe._resultingItems.Add(new CraftingRecipe.ResultingItem { Id = itemId });
            recipe._generatedResultingItems = new();
            return recipe;
        }
    }
}
