// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using HarmonyLib;
using Modstoke.Loader;
using global::Sons.Gameplay;
using global::Sons.Inventory;
using global::Sons.Items.Core;
using TheForest.Items.Inventory;
using TheForest.Utils;
using UnityEngine;
using UnityEngine.ResourceManagement.AsyncOperations;

namespace Modstoke.Sons
{
    /// <summary>Where a weapon's model was loaded.</summary>
    public enum WeaponModelUse
    {
        /// <summary>In a hand: the local player's, another player's or a companion's.</summary>
        Held,
        /// <summary>A pickup in the world.</summary>
        Pickup,
        /// <summary>A row of the inventory mat, the crafting mat or the backpack's quick select.</summary>
        Mat,
        /// <summary>Anything else that shows the item, such as a weapon rack or the plating station.</summary>
        Other
    }

    /// <summary>One model instance the game loaded for a weapon item or a watched game item.</summary>
    public readonly struct WeaponModel
    {
        internal WeaponModel(int itemId, GameObject root, GameObject owner, WeaponModelUse use, bool local)
        {
            ItemId = itemId;
            Root = root;
            Owner = owner;
            Use = use;
            Local = local;
        }

        /// <summary>
        /// The weapon item, also when the model was loaded for the donor it replaces; for a watched game item, its own
        /// id.
        /// </summary>
        public int ItemId { get; }

        /// <summary>The loaded model, with the weapon's animator, attachment slots and meshes as the game made them.</summary>
        public GameObject Root { get; }

        /// <summary>
        /// What the model was loaded into: the held item's object, the pickup or the mat row. For any other use it is
        /// the model itself.
        /// </summary>
        public GameObject Owner { get; }

        public WeaponModelUse Use { get; }

        /// <summary>Whether it is in the local player's own hand or on their mat.</summary>
        public bool Local { get; }
    }

    /// <summary>
    /// The game's own step where a weapon gets its model. A weapon's held prefab, pickup and mat row carry no meshes:
    /// each loads the item's model into itself when it appears. An arrow or a bolt gets its model the same way, on
    /// the weapon, in flight, where it sticks and as a pickup.
    /// </summary>
    public static class WeaponModels
    {
        private static readonly HashSet<int> Raised = new();
        private static readonly HashSet<int> Failed = new();
        // Mat rows whose models were handed to Ready, by the row's instance id, with the outliners AfterOutline lit for
        // the hover in progress (null when the row is not hovered).
        private static readonly Dictionary<int, List<MeshOutliner>> MatRows = new();
        private static readonly object Gate = new();
        // The id a model is announced under, by the item it was loaded for: a weapon item's own, its replacement's for
        // a donor, a watched game item's own. Swapped whole on a change, so the hook reads it unlocked.
        private static volatile Dictionary<int, int> _announced = new();
        private static bool _hookAttempted, _outlineFailed;

        /// <summary>
        /// Raised on the Unity thread once per loaded model instance of a registered weapon item, of a donor it
        /// replaces, with <see cref="WeaponModel.ItemId"/> already the weapon item's, and of a game item named to
        /// <see cref="Watch"/>.
        /// </summary>
        /// <remarks>
        /// Subscribe before registering the weapon. The game has finished its own setup of the instance; the handler
        /// prepares it, for example by binding the mod's meshes to the model's parts. A handler that throws is
        /// reported once per item and does not stop the others.
        /// </remarks>
        public static event Action<WeaponModel> Ready;

        /// <summary>
        /// Has <see cref="Ready"/> raised for every model instance the game loads for one of its own items, which
        /// stays the game's item: the arrows a remastered bow shoots, for example.
        /// </summary>
        /// <remarks>
        /// Call it at startup, beside the subscription: a model loaded before the call is not announced afterwards.
        /// Watching an item again, or one that is a weapon item, changes nothing. A watched item that a weapon item
        /// replaces is announced under the replacement's id, as its models are without the watch.
        /// </remarks>
        public static void Watch(int itemId) => Announce(itemId, itemId, replace: false);

        // A donor's models are its replacement's, also where a mod watched the donor first.
        internal static void Announce(int modelItemId, int itemId, bool replace = true)
        {
            lock (Gate)
            {
                if (!_announced.TryGetValue(modelItemId, out var known) || (replace && known != itemId))
                    _announced = new Dictionary<int, int>(_announced) { [modelItemId] = itemId };
                EnsureHook();
            }
        }

        private static void EnsureHook()
        {
            if (_hookAttempted) return;
            _hookAttempted = true;
            // Nothing is drawn on a dedicated server.
            if (GameBuild.IsDedicatedServer) return;
            var harmony = new HarmonyLib.Harmony(RuntimeEntryPoint.PluginGuid + ".sons-weapon-models");
            try
            {
                harmony.Patch(AccessTools.Method(typeof(ItemRenderable), nameof(ItemRenderable.OnLoadDone),
                        new[] { typeof(AsyncOperationHandle<GameObject>) }),
                    postfix: new HarmonyMethod(typeof(WeaponModels), nameof(AfterLoadDone)));
                // Instance ids are never reused, so the sets only have to forget what an unloaded world held.
                GameRuntime.WorldChanged += _ =>
                {
                    Raised.Clear();
                    MatRows.Clear();
                };
            }
            catch (Exception error)
            {
                RuntimeEntryPoint.LogSource?.LogWarning("Item models are not announced, so weapon items keep their donors' "
                    + "models: " + error.Message);
                return;
            }
            try
            {
                harmony.Patch(AccessTools.Method(typeof(LayoutItem), nameof(LayoutItem.OutlineMesh), new[] { typeof(bool) }),
                    postfix: new HarmonyMethod(typeof(WeaponModels), nameof(AfterOutline)));
            }
            catch (Exception error)
            {
                RuntimeEntryPoint.LogSource?.LogWarning("Parts added to weapon models on the mat are not outlined on hover: "
                    + error.Message);
            }
        }

        // Every item's model passes through here, so anything nobody asked about leaves after a lookup or two.
        private static void AfterLoadDone(ItemRenderable __instance)
        {
            if (__instance == null) return;
            var modelItemId = __instance._itemId;
            if (!_announced.TryGetValue(modelItemId, out var itemId) && !WeaponItems.TryGetFlying(__instance, modelItemId, out itemId))
                return;
            try
            {
                // A load that failed leaves the object of an earlier one in place.
                var root = __instance._cachedLoadedObject;
                if (root == null || !root || !Raised.Add(root.GetInstanceID())) return;
                var use = UseOf(__instance.transform, out var owner, out var local);
                // A weapon item's own row on the mod gear page is seated by the first model it loads.
                if (use == WeaponModelUse.Mat)
                {
                    WeaponItems.MatModelLoaded(itemId, root, owner);
                    MatRows.TryAdd(owner.gameObject.GetInstanceID(), null);
                }
                else if (use == WeaponModelUse.Held) WeaponItems.HeldModelLoaded(itemId, owner.gameObject);
                var handlers = Ready;
                if (handlers == null) return;
                var model = new WeaponModel(itemId, root, owner != null ? owner.gameObject : root, use, local);
                foreach (Action<WeaponModel> handler in handlers.GetInvocationList())
                {
                    try { handler(model); }
                    catch (Exception error) { Report(itemId, "A WeaponModels.Ready handler failed for item " + itemId + ": " + error); }
                }
            }
            catch (Exception error)
            {
                Report(itemId, "The model of item " + itemId + " could not be announced: " + error.Message);
            }
        }

        // The game outlines a hovered row's renderers as it listed them when the row was set up, before a Ready handler
        // dressed the model, so a part the handler added since (a magazine, a brake, a part drawn apart) stays dark. Each
        // hover lights those too, in the row's own outline colour, and its end puts them out with the rest. The game asks
        // for the outline again every frame of a hover (OnMouseOver), so only a change of state does anything.
        private static void AfterOutline(LayoutItem __instance, bool __0)
        {
            var row = __instance != null ? __instance.gameObject.GetInstanceID() : 0;
            if (row == 0 || !MatRows.TryGetValue(row, out var lit) || __0 == (lit != null)) return;
            try
            {
                if (!__0)
                {
                    MatRows[row] = null;
                    foreach (var outliner in lit)
                        if (outliner != null && outliner) outliner.enabled = false;
                    return;
                }
                MatRows[row] = lit = new List<MeshOutliner>();
                var listed = new HashSet<IntPtr>();
                var known = __instance._renderers;
                for (var index = 0; known != null && index < known.Count; index++)
                    if (known[index] != null) listed.Add(known[index].Pointer);
                var own = __instance._meshOutliners;
                var colour = own != null && own.Count > 0 && own[0] != null && own[0] ? own[0]._color : LayoutItem.DefaultMeshOutlineColor;
                foreach (var renderer in __instance.GetComponentsInChildren<Renderer>())
                {
                    // A row laid inside this one outlines itself.
                    if (listed.Contains(renderer.Pointer)
                        || renderer.GetComponentInParent<LayoutItem>() is { } holder && holder.Pointer != __instance.Pointer)
                        continue;
                    // An outliner lights while enabled (its OnEnable), as the game turns its own on and off. One
                    // out since the last hover still holds the materials it saw then, which the handler may have changed.
                    var outliner = renderer.GetComponent<MeshOutliner>() ?? renderer.gameObject.AddComponent<MeshOutliner>();
                    if (outliner._isInitialised && !outliner._isEnabled) outliner.RefreshMaterials();
                    outliner.SetColor(colour);
                    outliner.enabled = true;
                    lit.Add(outliner);
                }
            }
            catch (Exception error)
            {
                if (_outlineFailed) return;
                _outlineFailed = true;
                RuntimeEntryPoint.LogSource?.LogWarning("Parts added to weapon models on the mat are not outlined on hover: " + error);
            }
        }

        private static void Report(int itemId, string message)
        {
            if (Failed.Add(itemId)) RuntimeEntryPoint.LogSource?.LogWarning(message);
        }

        // The renderable sits on, or just below, the object that says what the model is for.
        private static WeaponModelUse UseOf(Transform renderable, out Transform owner, out bool local)
        {
            local = false;
            owner = renderable;
            for (var level = 0; level < 4 && owner != null; level++, owner = owner.parent)
            {
                if (owner.GetComponent<PickUp>()) return WeaponModelUse.Pickup;
                var row = owner.GetComponent<LayoutItem>();
                if (row)
                {
                    if (row.TryCast<InWorldLayoutItem>() != null) break;
                    local = true;
                    return WeaponModelUse.Mat;
                }
                if (!owner.GetComponent<HeldItemIdentifier>()) continue;
                var player = LocalPlayer.Transform;
                local = player != null && player && owner.IsChildOf(player);
                return WeaponModelUse.Held;
            }
            owner = null;
            return WeaponModelUse.Other;
        }
    }
}
