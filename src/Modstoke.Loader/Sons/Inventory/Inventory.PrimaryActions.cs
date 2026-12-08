// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using HarmonyLib;
using Modstoke.Loader;
using global::Sons.Inventory;
using global::Sons.Items.Core;
using TheForest.Items.Inventory;
using UnityEngine;
using UnityEngine.InputSystem;

namespace Modstoke.Sons
{
    public static partial class Inventory
    {
        private static readonly Dictionary<IntPtr, InventoryPrimaryActionBinding> PrimaryActionBindings = new();
        private static bool _primaryActionHookAttempted, _primaryActionHookInstalled;
        private static string _primaryActionHookFailure = "";
        // Frames the game's own per-group call gets to arrive after a press before the Loader hands the press on itself.
        private const int GameCallFrames = 2;
        private static int _pressFrame = -1;
        private static bool _interactUnreadable;
        private static InputAction _interact;
        private static IntPtr _interactMapping;

        // The game hands each press of its InteractWithItem (the left button, or the left trigger on a pad, as the player
        // binds it) to every group through a per-group call, and the bindings answer that call. A pad's trigger was seen
        // not to arrive that way on the gear page, so presses are also read here: one that no binding answered through the
        // game's call within a couple of frames is handed to each bound group as the game would have.
        private static void TickPrimaryActions()
        {
            if (PrimaryActionBindings.Count == 0 || _interactUnreadable) return;
            var frame = Time.frameCount;
            try
            {
                // Only the open inventory has groups to press. Each read allocates on the game's heap, and an allocation
                // there can run the game's 3 ms collection step in this tick.
                if (TryGetCurrentInventory(out var inventory, out _) && inventory._currentView == PlayerInventory.PlayerViews.Inventory
                    && InteractAction() is { } action && action.WasPressedThisFrame())
                {
                    _pressFrame = frame;
                    var live = 0;
                    foreach (var binding in PrimaryActionBindings.Values) live += binding.Answerable ? 1 : 0;
                    if (live > 0) RuntimeEntryPoint.LogSource?.LogInfo("Inventory interact pressed with " + live + " bound mod items live.");
                }
            }
            catch (Exception error)
            {
                _interactUnreadable = true;
                RuntimeEntryPoint.LogSource?.LogWarning("Inventory primary actions answer only the game's own call: " + error.Message);
                return;
            }
            if (_pressFrame < 0 || frame - _pressFrame < GameCallFrames) return;
            var pressFrame = _pressFrame;
            _pressFrame = -1;
            var handed = 0;
            foreach (var binding in new List<InventoryPrimaryActionBinding>(PrimaryActionBindings.Values))
                handed += binding.TakeUnansweredPress(pressFrame) ? 1 : 0;
            if (handed > 0)
                RuntimeEntryPoint.LogSource?.LogInfo("Inventory interact press reached no bound item through the game's call; "
                    + "handed it to " + handed + ".");
        }

        // The action lasts as long as its mapping; the group the game hands it back in is a new box each time.
        private static InputAction InteractAction()
        {
            var mapping = global::Sons.Input.InputSystem.InputMapping;
            if (mapping == null) return null;
            if (mapping.Pointer != _interactMapping || _interact == null)
            {
                _interact = mapping.Inventory.InteractWithItem;
                _interactMapping = mapping.Pointer;
            }
            return _interact;
        }

        /// <summary>Replaces primary input for one caller-owned inventory group on the Unity lifecycle thread.</summary>
        /// <remarks>
        /// The group must belong to the current inventory and reference its exact published item definition.
        /// Bind before activating it. Only performed input invokes the callback; every input phase suppresses
        /// the group's native primary action. An earlier patch suppressing the original also suppresses this
        /// callback. The caller still checks selection, item counts and action permissions. No items are
        /// granted or consumed, and no equipment, save or server authority is provided. Retain the handle,
        /// deactivate the group before releasing it, and bind anew for each inventory lifetime.
        /// </remarks>
        public static bool TryBindPrimaryAction(InventoryLayoutItemGroup group,
            Action<InventoryLayoutItemGroup> callback, out InventoryPrimaryActionBinding binding, out string status)
        {
            binding = null;
            if (!TryGetCurrentInventory(out var inventory, out status)) return false;
            if (callback == null)
            {
                status = "An inventory primary-action callback is required.";
                return false;
            }

            try
            {
                if (!InventoryPrimaryActionBinding.Live(group) || group.gameObject.activeSelf)
                {
                    status = "A live, explicitly inactive inventory group is required.";
                    return false;
                }
                var pending = new InventoryPrimaryActionBinding(inventory, group, callback, _ownerThreadId);
                if (!pending.MatchesInventory(inventory))
                {
                    status = "The group must belong to the current inventory and its exact published item definition.";
                    return false;
                }
                if (PrimaryActionBindings.ContainsKey(group.Pointer))
                {
                    status = "This inventory group already has a primary-action binding. Release its handle first.";
                    return false;
                }
                if (!EnsurePrimaryActionHook(out status)) return false;
                if (!TryGetCurrentInventory(out var current, out status)) return false;
                if (!pending.MatchesInventory(current) || group.gameObject.activeSelf)
                {
                    status = "The inventory group changed before its primary action could be bound.";
                    return false;
                }
                PrimaryActionBindings.Add(group.Pointer, pending);
                binding = pending;
                status = "";
                return true;
            }
            catch (Exception error)
            {
                status = "Could not bind the inventory primary action: " + error.Message;
                return false;
            }
        }

        private static bool EnsurePrimaryActionHook(out string status)
        {
            if (!_primaryActionHookAttempted)
            {
                if (HarmonySupport.CreateState()?.SafeForHarmonyPatches != true)
                {
                    status = "Harmony support is not ready for inventory primary actions.";
                    return false;
                }
                _primaryActionHookAttempted = true;
                try
                {
                    var target = AccessTools.DeclaredMethod(typeof(InventoryLayoutItemGroup),
                        nameof(InventoryLayoutItemGroup.OnInteractWithItem), new[] { typeof(InputAction.CallbackContext) })
                        ?? throw new MissingMethodException(typeof(InventoryLayoutItemGroup).FullName,
                            nameof(InventoryLayoutItemGroup.OnInteractWithItem));
                    var harmony = new HarmonyLib.Harmony(RuntimeEntryPoint.PluginGuid + ".sons-inventory-primary-actions");
                    harmony.Patch(target, prefix: new HarmonyMethod(typeof(Inventory), nameof(BeforePrimaryAction))
                        { priority = Priority.Last });
                    _primaryActionHookInstalled = true;
                }
                catch (Exception error)
                {
                    _primaryActionHookFailure = "Could not install the inventory primary-action hook: " + error.Message;
                    RuntimeEntryPoint.LogSource?.LogWarning(_primaryActionHookFailure + "\n" + error);
                }
            }
            status = _primaryActionHookFailure;
            return _primaryActionHookInstalled;
        }

        private static bool BeforePrimaryAction(InventoryLayoutItemGroup __instance,
            InputAction.CallbackContext __0, bool __runOriginal)
        {
            if (__instance is null || !PrimaryActionBindings.TryGetValue(__instance.Pointer, out var binding))
                return true;
            return binding.BeforeInteract(__instance, __0, __runOriginal);
        }

        internal static bool PrimaryActionInventoryCurrent(InventoryPrimaryActionBinding binding)
            => TryGetCurrentInventory(out var inventory, out _) && binding.MatchesInventory(inventory);

        internal static void ReleasePrimaryAction(IntPtr key, InventoryPrimaryActionBinding binding)
        {
            if (PrimaryActionBindings.TryGetValue(key, out var owner) && ReferenceEquals(owner, binding))
                PrimaryActionBindings.Remove(key);
        }
    }

    /// <summary>Exclusive local input binding for one exact native inventory group and item definition.</summary>
    public sealed class InventoryPrimaryActionBinding : IDisposable
    {
        private PlayerInventory _inventory;
        private InventoryLayoutItemGroup _group;
        private ItemData _definition;
        private readonly IntPtr _key;
        private readonly int _instanceId, _threadId;
        private Action<InventoryLayoutItemGroup> _callback;
        private int _answeredFrame = -1;
        private bool _failureReported;

        internal InventoryPrimaryActionBinding(PlayerInventory inventory, InventoryLayoutItemGroup group,
            Action<InventoryLayoutItemGroup> callback, int threadId)
        {
            _inventory = inventory;
            _group = group;
            _definition = group._itemData;
            _key = group.Pointer;
            _instanceId = group.GetInstanceID();
            _threadId = threadId;
            _callback = callback;
            ItemId = group._itemId;
        }

        public int ItemId { get; }
        public bool IsDisposed { get; private set; }

        internal static bool Live(UnityEngine.Object value)
            => value is not null && !value.WasCollected && value;

        internal bool MatchesInventory(PlayerInventory inventory)
        {
            if (!Live(_inventory) || !Live(inventory) || inventory.Pointer != _inventory.Pointer
                || !Live(_group) || _group.GetInstanceID() != _instanceId || !Live(_definition)
                || ItemId <= 0 || _group._itemId != ItemId || _definition._id != ItemId)
                return false;
            var owner = _group._inventory;
            var definition = _group._itemData;
            var cache = ItemDatabaseManager._itemsCache;
            return Live(owner) && owner.Pointer == _inventory.Pointer
                && (_group.transform.IsChildOf(_inventory.transform)
                    || Inventory.MatContainer(_inventory) is { } mat && _group.transform.IsChildOf(mat)
                    || Inventory.OnModPage(_inventory, _group.transform))
                && Live(definition) && definition.Pointer == _definition.Pointer
                && cache is not null && !cache.WasCollected
                && cache.TryGetValue(ItemId, out var published) && Live(published)
                && published.Pointer == _definition.Pointer;
        }

        internal bool BeforeInteract(InventoryLayoutItemGroup group, InputAction.CallbackContext context, bool runOriginal)
        {
            if (!Live(_group) || !Live(group) || group.GetInstanceID() != _instanceId) return true;
            try
            {
                // The game also calls this with an empty context every quarter second while the button stays down; only
                // the press counts.
                if (runOriginal && context.performed && Environment.CurrentManagedThreadId == _threadId) Answer();
            }
            catch (Exception error)
            {
                // A failed callback must never fall through into native use of a custom item.
                Fail(error);
            }
            return false;
        }

        internal bool Answerable => _callback != null && Live(_group) && _group.isActiveAndEnabled;

        // A press the game's call didn't bring here: answered unless this binding answered since just before it.
        internal bool TakeUnansweredPress(int pressFrame)
        {
            if (_answeredFrame >= pressFrame - 1 || !Answerable) return false;
            Answer();
            return true;
        }

        private void Answer()
        {
            if (_callback == null) return;
            try
            {
                if (!Live(_group) || !_group.isActiveAndEnabled) return;
                if (!Inventory.PrimaryActionInventoryCurrent(this))
                {
                    _callback = null;
                    return;
                }
                _answeredFrame = Time.frameCount;
                _callback(_group);
            }
            catch (Exception error)
            {
                Fail(error);
            }
        }

        private void Fail(Exception error)
        {
            _callback = null;
            if (_failureReported) return;
            _failureReported = true;
            RuntimeEntryPoint.LogSource?.LogWarning("Inventory primary action failed for item " + ItemId
                + "; the binding now suppresses input until released.\n" + error);
        }

        /// <summary>
        /// Stops callbacks and releases the binding on its creating Unity thread. A live group must have
        /// activeSelf=false, even if its parent inventory is closed. On failure, native input remains
        /// suppressed; retain this handle and retry after deactivation. Do not reactivate without rebinding.
        /// </summary>
        public bool TryUnbind(out string status)
        {
            status = "";
            if (IsDisposed) return true;
            if (Environment.CurrentManagedThreadId != _threadId)
            {
                status = "Inventory primary-action release requires its creating Unity lifecycle thread.";
                return false;
            }
            _callback = null;
            try
            {
                if (Live(_group) && _group.GetInstanceID() == _instanceId && _group.gameObject.activeSelf)
                {
                    status = "Deactivate the bound inventory group before releasing its primary action.";
                    return false;
                }
                Inventory.ReleasePrimaryAction(_key, this);
                _inventory = null;
                _group = null;
                _definition = null;
                IsDisposed = true;
                return true;
            }
            catch (Exception error)
            {
                status = "Could not release the inventory primary action: " + error.Message;
                return false;
            }
        }

        public void Dispose()
        {
            if (!TryUnbind(out var status)) throw new InvalidOperationException(status);
        }
    }
}
