// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using Modstoke.Loader;
using global::Sons.Crafting;
using global::Sons.Inventory;
using global::Sons.Items.Core;
using TheForest.Items.Inventory;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Modstoke.Sons
{
    public static partial class Crafting
    {
        private delegate bool AuthoredLayoutPublisher<TGroup>(ItemData item, TGroup group, out CraftingLayoutRegistrationResult result);

        // Where modeled items lie on the mat, in the frame of its ingredient root (metres; X to the player's right,
        // Z away from the player, Y up; the cloth lies about 35 mm above the root, where the game's own flat items
        // rest, and spans about X -0.5..0.35 and Z 0..0.45). Weapon
        // attachments take the weapon mods' own spots in the column on the left, where the game lays its laser
        // sight, flashlight and rails; other parts go side by side along two rows through the middle, clear of
        // that column and the cog; a crafted result lies in the middle once its ingredients are gone. The game's own
        // tools are long, so one lies along the middle of the mat, its end against the right, between the duct tape
        // the game lays at the near left and the cloth at the far left, and clear of the cog at the far right.
        private static readonly Vector2[] AttachmentSpots = { new(-0.397f, 0.110f), new(-0.389f, 0.229f), new(-0.390f, 0.361f), new(-0.470f, 0.082f) };
        private static readonly float[] LayoutRows = { 0.29f, 0.17f };
        private const float LayoutStart = -0.30f, LayoutEnd = 0.22f, LayoutGap = 0.035f, MatCloth = 0.036f, MatLeft = -0.5f,
            ToolRight = 0.30f, ToolRow = 0.23f;
        private static readonly Vector2 ResultSpot = new(-0.04f, 0.23f);
        private static int _attachments;

        private static readonly List<MatIngredient> MatIngredients = new();
        private static readonly HashSet<int> NativeMatItems = new();
        private static IntPtr _modelMat;
        private static bool _modelMatSettled, _modelMatFailureLogged;
        private static float _layoutCursor = LayoutStart;
        private static int _layoutRow;
        // Holds the stripped copies of mod items' models the mat's places are copied from, kept for the session. It
        // stays inactive, so nothing under it ever wakes.
        private static GameObject _matTemplates;

        private static Transform MatTemplates()
        {
            if (CraftExecutionLive(_matTemplates)) return _matTemplates.transform;
            _matTemplates = new GameObject("Modstoke crafting mat models");
            _matTemplates.SetActive(false);
            Object.DontDestroyOnLoad(_matTemplates);
            return _matTemplates.transform;
        }

        internal static void AddItemModel(ItemData item, ItemModel model)
        {
            if (model.MatAction != ItemMatAction.Combine) return;
            MatIngredients.Add(new MatIngredient(item, model));
            _modelMatSettled = false;
        }

        // The game's mat has no place for items none of its own recipes lays or makes, its axes and blades among them.
        // When a mod recipe needs one, it gets places like a modeled item's, showing a still copy of the model the
        // item's own inventory row has loaded; a place the game has, switched off or not, stays the game's.
        internal static void AddNativeMatItem(int itemId, bool laid, bool given)
        {
            if (!NativeMatItems.Add(itemId)) return;
            MatIngredients.Add(new MatIngredient(itemId, laid, given));
            _modelMatSettled = false;
            if (laid) HookNativeStaging();
        }

        private static bool _nativeStagingHooked;

        internal static void HookNativeStaging()
        {
            if (_nativeStagingHooked) return;
            _nativeStagingHooked = true;
            try
            {
                var harmony = new HarmonyLib.Harmony(RuntimeEntryPoint.PluginGuid + ".sons-craft-native-places");
                harmony.Patch(HarmonyLib.AccessTools.Method(typeof(InventoryLayoutItemGroup), nameof(InventoryLayoutItemGroup.OnAddItemToMat)),
                    prefix: new HarmonyLib.HarmonyMethod(typeof(Crafting), nameof(BeforeNativeStaging)),
                    finalizer: new HarmonyLib.HarmonyMethod(typeof(Crafting), nameof(AfterNativeStaging)));
            }
            catch (Exception error)
            {
                RuntimeEntryPoint.LogSource?.LogWarning("The game's tools get places on the crafting mat but can't be laid there: " + error.Message);
            }
        }

        // The game lays an item from the inventory only when its definition calls it a crafting material, which its tools
        // aren't. An item with a place from the SDK counts as one for just that call, so nothing else treats it as one.
        private static void BeforeNativeStaging(InventoryLayoutItemGroup __instance, out ItemData __state)
        {
            __state = null;
            try
            {
                if (__instance is null || __instance.WasCollected || !NativeMatItems.Contains(__instance._itemId)) return;
                var data = __instance.GetItemData();
                if (!CraftExecutionLive(data) || (data._type & global::Sons.Items.Core.Types.CraftingMaterial) != 0) return;
                data._type |= global::Sons.Items.Core.Types.CraftingMaterial;
                __state = data;
            }
            catch (Exception) { __state = null; }
        }

        private static Exception AfterNativeStaging(Exception __exception, ItemData __state)
        {
            if (__state is not null && CraftExecutionLive(__state)) __state._type &= ~global::Sons.Items.Core.Types.CraftingMaterial;
            return __exception;
        }

        // The next free place along the rows for an item this wide; once the rows are full, places repeat.
        private static Vector2 TakeLayoutSpot(float width)
        {
            if (_layoutCursor + width > LayoutEnd && _layoutCursor > LayoutStart)
            {
                _layoutRow = (_layoutRow + 1) % LayoutRows.Length;
                _layoutCursor = LayoutStart;
            }
            var spot = new Vector2(_layoutCursor + width * 0.5f, LayoutRows[_layoutRow]);
            _layoutCursor += width + LayoutGap;
            return spot;
        }

        /// <summary>Gives combinable modeled items their places on the current crafting mat.</summary>
        internal static void TickItemModels()
        {
            if (MatIngredients.Count == 0 || !OnCraftExecutionThread) return;
            try
            {
                // Under the loading screen the mod items' models are stripped for the mat, one a frame, so its first
                // opening only copies them.
                if (WorldReveal.Covered)
                {
                    foreach (var ingredient in MatIngredients)
                        if (ingredient.PrepareTemplate()) break;
                    return;
                }
                if (!TryGetCraftExecutionContext(out _, out var inventory, out var system, out _)) return;
                if (system.Pointer != _modelMat)
                {
                    // A new player brings a new mat; the groups made for the last one went with it.
                    _modelMat = system.Pointer;
                    _modelMatSettled = false;
                    _layoutCursor = LayoutStart;
                    _layoutRow = 0;
                    _attachments = 0;
                    foreach (var ingredient in MatIngredients) ingredient.Forget();
                }
                // Groups are published into an open, idle mat, as publication requires.
                if (_modelMatSettled || inventory._currentView != PlayerInventory.PlayerViews.Inventory || !system.isActiveAndEnabled)
                    return;
                // One item is placed a frame: the whole set together took 27 ms over the mat's first two frames.
                var settled = true;
                var placed = false;
                foreach (var ingredient in MatIngredients)
                {
                    if (!placed) placed = ingredient.Update(system, inventory);
                    settled &= ingredient.Settled;
                }
                _modelMatSettled = settled;
            }
            catch (Exception error)
            {
                if (_modelMatFailureLogged) return;
                _modelMatFailureLogged = true;
                RuntimeEntryPoint.LogSource?.LogWarning("Modeled items could not be placed on the crafting mat: " + error);
            }
        }

        // One combinable modeled item on one crafting mat: a group where it lies as an ingredient and a group
        // where it lies when a craft hands it back, each with a single row that carries the model. The rows borrow
        // the laser sight's settings; the item lies as on the inventory mat, turned lengthwise across the mat, on
        // the cloth at its own place along the layout rows, or in the middle as a result.
        private sealed class MatIngredient
        {
            private readonly int _itemId;
            // A mod item's model; none for one of the game's own items, whose definition is read from the database.
            private readonly ItemModel _model;
            private ItemData _item;
            private InventoryLayoutItemGroup _source;
            // A mod item's model stripped once for the session; a game item's copy laid on this mat, which its result copies.
            private GameObject _template, _laidCopy;
            // Which places a recipe needs: one to lay the item, one to hand it back.
            private readonly bool _laid = true, _given = true;
            private bool _ingredient, _result, _abandoned, _reported, _templateTried;
            private float _retryAt;
            private string _status;

            internal MatIngredient(ItemData item, ItemModel model)
            {
                _itemId = item._id;
                _item = item;
                _model = model;
            }

            internal MatIngredient(int nativeItemId, bool laid, bool given)
            {
                _itemId = nativeItemId;
                _laid = laid;
                _given = given;
            }

            private Vector2? _spot;

            internal bool Settled => _abandoned || _ingredient && _result;

            internal void Forget()
            {
                _ingredient = _result = _abandoned = _reported = false;
                _retryAt = 0;
                _status = null;
                _spot = null;
                _source = null;
                _laidCopy = null;
            }

            // Turns the item lengthwise across the mat (its longer side along X) and sets it on the cloth at its
            // place. Bounds are taken in the holder's frame, which is the mat root's.
            private void Lay(Transform space, Transform place, GameObject visual, bool result)
            {
                var bounds = ItemModelCopies.LocalBounds(space, visual);
                var native = _model is null;
                if (native) bounds = Straighten(space, place, visual, bounds);
                else if (bounds.size.z > bounds.size.x * 1.1f)
                {
                    place.localRotation = Quaternion.Euler(0, 90, 0) * place.localRotation;
                    bounds = ItemModelCopies.LocalBounds(space, visual);
                }
                var target = result ? ResultSpot : _spot ??= native
                    ? new Vector2(Math.Max(ToolRight - bounds.size.x * 0.5f, MatLeft + bounds.size.x * 0.5f), ToolRow)
                    : WeaponAttachments.IsAttachment(_itemId)
                    ? AttachmentSpots[_attachments++ % AttachmentSpots.Length] : TakeLayoutSpot(bounds.size.x);
                place.localPosition += new Vector3(target.x - bounds.center.x, MatCloth - bounds.min.y, target.y - bounds.center.z);
            }

            // A place's model, copied from one already stripped where there is one: a mod item's session copy, or the copy a
            // game item laid as its ingredient on this mat. Stripping a model of its scripts, bodies and colliders and boxing
            // each renderer took most of the 4-9 ms an item's places cost.
            private GameObject Copy(Func<GameObject> model, Transform place, int layer)
            {
                var source = _model is null ? _laidCopy : _template;
                if (!CraftExecutionLive(source)) return _laidCopy = ItemModelCopies.CreateForMat(model, place, layer);
                var copy = Object.Instantiate(source, place, false);
                if (copy.layer != layer)
                    foreach (var part in copy.GetComponentsInChildren<Transform>(true)) part.gameObject.layer = layer;
                return copy;
            }

            // The game's own items lie as their inventory row holds them, often at a slant. Turned about the mat's up
            // axis to where they take the least depth, their length runs along the mat.
            private static Bounds Straighten(Transform space, Transform place, GameObject visual, Bounds bounds)
            {
                var start = place.localRotation;
                float best = bounds.size.z, bestAngle = 0;
                for (var angle = 5; angle < 180; angle += 5)
                {
                    place.localRotation = Quaternion.Euler(0, angle, 0) * start;
                    var depth = ItemModelCopies.LocalBounds(space, visual).size.z;
                    if (depth >= best - 0.001f) continue;
                    best = depth;
                    bestAngle = angle;
                }
                place.localRotation = Quaternion.Euler(0, bestAngle, 0) * start;
                return ItemModelCopies.LocalBounds(space, visual);
            }

            // True when it stripped its model this frame. Tried once ahead; a model not ready then is stripped as the mat opens.
            internal bool PrepareTemplate()
            {
                if (_model is null || _templateTried || CraftExecutionLive(_template) || !ItemRegistration.IsPublishedRuntimeItem(_item))
                    return false;
                _templateTried = true;
                try { MakeTemplate(); }
                catch (Exception error)
                {
                    RuntimeEntryPoint.LogSource?.LogInfo("Item " + _itemId + "'s crafting mat model is made when the mat opens: " + error.Message);
                }
                return true;
            }

            private void MakeTemplate()
            {
                using (Timings.MeasureCapture("CraftingModels.Template"))
                    _template = ItemModelCopies.CreateForMat(_model.Model, MatTemplates(), 0);
            }

            // True when it built a place this frame.
            internal bool Update(CraftingSystem system, PlayerInventory inventory)
            {
                if (Settled || Time.unscaledTime < _retryAt) return false;
                Transform stance;
                Func<GameObject> model;
                var native = _model is null;
                if (!native)
                {
                    if (!ItemRegistration.IsPublishedRuntimeItem(_item)) return false;
                    if (!Inventory.TryGetItemModelRow(_itemId, out stance))
                    {
                        Wait("its inventory mat layout is not built yet.");
                        return false;
                    }
                    model = _model.Model;
                    if (!CraftExecutionLive(_template))
                    {
                        MakeTemplate();
                        return true;
                    }
                }
                else
                {
                    _item = ItemDatabaseManager.ItemById(_itemId);
                    if (!IsCurrentNativeItem(_item))
                    {
                        Wait("it is not one of the game's items in the current item database.");
                        return false;
                    }
                    _ingredient |= !_laid || HasPlace<IngredientLayoutItemGroup, IngredientLayoutItem>(system._ingredientLayoutItemGroups);
                    _result |= !_given || HasPlace<CraftingResultLayoutItemGroup, CraftingResultLayoutItem>(system._craftingResultLayoutItemGroups);
                    if (Settled) return false;
                    // An item's inventory model loads once the player carries one, which is also when it can be laid.
                    if (!TryGetNativeModel(inventory, out stance, out var loaded))
                    {
                        Wait("its inventory model is not loaded.", quiet: true);
                        return false;
                    }
                    model = () => loaded;
                }
                // One place a frame: the ingredient's, then the result's.
                if (!_ingredient)
                    _ingredient = Place<IngredientLayoutItemGroup, IngredientLayoutItem>(system._ingredientLayoutItemGroups,
                        system._ingredientLayoutGroups, stance, model, "ingredient",
                        native ? TryRegisterNativeIngredientLayout : TryRegisterAuthoredIngredientLayout);
                else if (!_result)
                    _result = Place<CraftingResultLayoutItemGroup, CraftingResultLayoutItem>(system._craftingResultLayoutItemGroups,
                        system._craftingResultLayoutGroups, stance, model, "result",
                        native ? TryRegisterNativeResultLayout : TryRegisterAuthoredResultLayout);
                if (_ingredient && _result)
                    RuntimeEntryPoint.LogSource?.LogInfo("Item " + _itemId + " has its places on the crafting mat.");
                return true;
            }

            private bool HasPlace<TGroup, TLayout>(Il2CppSystem.Collections.Generic.List<TGroup> groups)
                where TGroup : LayoutItemGroup<TLayout> where TLayout : LayoutItem
            {
                if (groups is null || groups.WasCollected) return false;
                foreach (var group in groups)
                    if (CraftExecutionLive(group) && group._itemId == _itemId) return true;
                return false;
            }

            // The model the item's own inventory row has loaded, and the renderable it hangs from, which sets how it lies.
            private bool TryGetNativeModel(PlayerInventory inventory, out Transform stance, out GameObject loaded)
            {
                stance = null;
                loaded = null;
                if (!CraftExecutionLive(_source))
                {
                    // From the mat's own lists of its groups: a search of the whole inventory took 2-4 ms, and an item
                    // whose model had not loaded searched again every two seconds while the inventory was open.
                    var cutscene = inventory._inventoryCutscene;
                    _source = CraftExecutionLive(cutscene)
                        ? Find(cutscene._inventoryLayoutItemGroups) ?? Find(cutscene._creativeModeLayoutItemGroups) : null;
                    // A weapon item's row may lie on the mod gear page, which is not always below the player.
                    if (_source is null && WeaponItems.TryGetMatGroup(_itemId, out var own)) _source = own;
                    if (_source is null) return false;
                }
                var rows = _source._layoutItems;
                if (rows is null || rows.WasCollected) return false;
                foreach (var row in rows)
                {
                    if (!CraftExecutionLive(row)) continue;
                    foreach (var renderable in row.GetComponentsInChildren<ItemRenderable>(true))
                        if (CraftExecutionLive(renderable) && CraftExecutionLive(renderable._cachedLoadedObject))
                        {
                            stance = renderable.transform;
                            loaded = renderable._cachedLoadedObject;
                            return true;
                        }
                }
                return false;
            }

            private InventoryLayoutItemGroup Find(Il2CppSystem.Collections.Generic.List<InventoryLayoutItemGroup> groups)
            {
                if (groups is null || groups.WasCollected) return null;
                foreach (var group in groups)
                    if (group is not null && group._itemId == _itemId && CraftExecutionLive(group)) return group;
                return null;
            }

            private bool Place<TGroup, TLayout>(Il2CppSystem.Collections.Generic.List<TGroup> groups, Transform root, Transform stance,
                Func<GameObject> model, string role, AuthoredLayoutPublisher<TGroup> publish)
                where TGroup : LayoutItemGroup<TLayout> where TLayout : LayoutItem
            {
                TGroup donor = null;
                if (groups is not null && !groups.WasCollected)
                    foreach (var group in groups)
                        if (CraftExecutionLive(group) && group._itemId == ItemDatabase.LaserSightMod
                            && group._layoutItems is { Count: > 0 } rows && CraftExecutionLive(rows[0]))
                        {
                            donor = group;
                            break;
                        }
                var donorRows = donor?._layoutItems;
                if (!CraftExecutionLive(root) || donorRows is null || donorRows.WasCollected || donorRows.Count == 0
                    || !CraftExecutionLive(donorRows[0]))
                {
                    Wait("the mat has no laser sight " + role + " group to take its settings from.");
                    return false;
                }
                var donorRow = donorRows[0];
                GameObject holder = null;
                try
                {
                    holder = new GameObject(_item._name + " " + role + " group");
                    holder.SetActive(false);
                    holder.layer = donor.gameObject.layer;
                    holder.transform.SetParent(root, false);
                    holder.transform.localPosition = Vector3.zero;
                    holder.transform.localRotation = Quaternion.identity;
                    var group = holder.AddComponent<TGroup>();
                    group._itemId = _item._id;
                    group._itemData = _item;
                    // A unique item (each carried one an instance of its own) lies one to a row, as the native check requires.
                    group._isOneToOneCollection = _item._eachInstanceIsUnique;
                    group._layoutItems = new();
                    group._onInteractAudioEvent = donor._onInteractAudioEvent;
                    group._animationClip = null;
                    group._animationSpeedMultiplier = 1;
                    group._delayTime = 0;

                    var place = new GameObject(_item._name + " " + role);
                    place.SetActive(false);
                    place.layer = donorRow.gameObject.layer;
                    place.transform.SetParent(holder.transform, false);
                    place.transform.rotation = stance.rotation;
                    var parent = holder.transform.lossyScale;
                    var wanted = stance.lossyScale;
                    if (Math.Abs(parent.x) > 1e-5f && Math.Abs(parent.y) > 1e-5f && Math.Abs(parent.z) > 1e-5f)
                        place.transform.localScale = new Vector3(wanted.x / parent.x, wanted.y / parent.y, wanted.z / parent.z);
                    var row = place.AddComponent<TLayout>();
                    row._doNotSnap = true;
                    row._setToInventoryLayer = donorRow._setToInventoryLayer;
                    row._uiTriggerDelay = donorRow._uiTriggerDelay;
                    GameObject visual;
                    using (Timings.MeasureCapture("CraftingModels.Copy")) visual = Copy(model, place.transform, place.layer);
                    using (Timings.MeasureCapture("CraftingModels.Lay")) Lay(holder.transform, place.transform, visual, role == "result");
                    group._layoutItems.Add(row);
                    // The group wakes with its row still off: an empty place, as the game's own are.
                    holder.SetActive(true);

                    bool published;
                    CraftingLayoutRegistrationResult result;
                    using (Timings.MeasureCapture("CraftingModels.Publish")) published = publish(_item, group, out result);
                    if (published) return true;
                    if (result.NativeStateUncertain)
                    {
                        // Its entry may still be in the mat's list, so the objects stay and nothing is retried.
                        _abandoned = true;
                        RuntimeEntryPoint.LogSource?.LogWarning("Item " + _itemId + " cannot be combined on this mat: " + result.Detail);
                        return false;
                    }
                    Object.Destroy(holder);
                    Wait(result.Detail);
                    return false;
                }
                catch (Exception error)
                {
                    if (CraftExecutionLive(holder)) Object.Destroy(holder);
                    Wait("its " + role + " group could not be built: " + error.Message);
                    _retryAt = Time.unscaledTime + 30;
                    return false;
                }
            }

            // The first try often lands while the inventory is still opening, so a wait is only reported once
            // it has repeated. A quiet wait is an ordinary state, such as a tool the player doesn't carry.
            private void Wait(string status, bool quiet = false)
            {
                _retryAt = Math.Max(_retryAt, Time.unscaledTime + 2);
                if (status != _status)
                {
                    _status = status;
                    _reported = false;
                    return;
                }
                if (_reported || quiet) return;
                _reported = true;
                RuntimeEntryPoint.LogSource?.LogWarning("Item " + _itemId + " is waiting for the crafting mat: " + status);
            }
        }
    }
}
