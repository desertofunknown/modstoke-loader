// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using Modstoke.Loader;
using UnityEngine.LowLevel;
using UnityEngine.PlayerLoop;

namespace Modstoke.Sons
{
    /// <summary>
    /// Ordered pose layers that run once a frame after the game's animation, its LateUpdate arm IK and the camera, and
    /// before PostLateUpdate skins the meshes, so a pose written there is the one the frame draws.
    /// </summary>
    /// <remarks>
    /// Layers run on the game thread in ascending order. A layer that throws is taken out and logged once; the others
    /// keep running. The step joins the player loop with the first layer and leaves it with the last. A mod that still
    /// installs its own step (the Client tablet) runs beside it.
    /// </remarks>
    public static class AfterAnimation
    {
        /// <summary>The held weapon's kick and inertia, which move both arms and the weapon together.</summary>
        public const int WeaponPoseOrder = 100;

        /// <summary>
        /// The baked hand layer (<see cref="HandAnimation"/>): after the layers that pose a weapon's parts, so a capture for a
        /// bake reads them where they are drawn, and before the weapon pose, which carries the hands with the arms.
        /// </summary>
        public const int HandOrder = WeaponPoseOrder - 5;

        private static readonly List<Layer> Layers = new(), Before = new();
        private static Layer[] _running = Array.Empty<Layer>(), _before = Array.Empty<Layer>();
        private static PlayerLoopSystem.UpdateFunction _update, _beforeUpdate;
        private static bool _installed, _beforeInstalled;

        /// <summary>Adds a layer; dispose the returned handle to take it out again.</summary>
        public static bool TryAddLayer(string id, int order, Action apply, out IDisposable layer, out string status)
        {
            layer = null;
            if (string.IsNullOrWhiteSpace(id) || apply == null)
            {
                status = "A layer needs an id and an apply callback.";
                return false;
            }
            foreach (var existing in Layers)
                if (string.Equals(existing.Id, id, StringComparison.Ordinal))
                {
                    status = "A layer named '" + id + "' is already added.";
                    return false;
                }
            if (!_installed && !TryInstall(false, out status)) return false;
            var added = new Layer(id, order, apply, false);
            var index = 0;
            while (index < Layers.Count && Layers[index].Order <= order) index++;
            Layers.Insert(index, added);
            _running = Layers.ToArray();
            layer = added;
            status = "";
            return true;
        }

        /// <summary>
        /// Adds a step that runs once a frame right before the animators update, after the game's Update and physics;
        /// dispose the returned handle to take it out again.
        /// </summary>
        /// <remarks>
        /// For an animator input the frame's animation has to see though the game writes it earlier in the frame, such as
        /// a capture holding a blend parameter the game moves with the view. Steps run in the order they were added.
        /// </remarks>
        public static bool TryAddBeforeAnimation(string id, Action apply, out IDisposable step, out string status)
        {
            step = null;
            if (string.IsNullOrWhiteSpace(id) || apply == null)
            {
                status = "A step needs an id and an apply callback.";
                return false;
            }
            foreach (var existing in Before)
                if (string.Equals(existing.Id, id, StringComparison.Ordinal))
                {
                    status = "A step named '" + id + "' is already added.";
                    return false;
                }
            if (!_beforeInstalled && !TryInstall(true, out status)) return false;
            var added = new Layer(id, 0, apply, true);
            Before.Add(added);
            _before = Before.ToArray();
            step = added;
            status = "";
            return true;
        }

        private static void Remove(Layer layer)
        {
            var list = layer.Before ? Before : Layers;
            if (!list.Remove(layer)) return;
            if (layer.Before) _before = Before.ToArray();
            else _running = Layers.ToArray();
            if (list.Count == 0) Uninstall(layer.Before);
        }

        private static void Run() => Run("Sons.AfterAnimation", _running);

        private static void RunBefore() => Run("Sons.BeforeAnimation", _before);

        private static void Run(string scope, Layer[] running)
        {
            using var all = Timings.MeasureCapture(scope);
            // A copy, so a layer may remove itself or another while the frame runs.
            foreach (var layer in running)
            {
                if (layer.Removed) continue;
                try
                {
                    using (Timings.MeasureCapture(layer.Scope)) layer.Apply();
                }
                catch (Exception error)
                {
                    // Nothing may escape through Unity's native player-loop delegate.
                    RuntimeEntryPoint.LogSource?.LogWarning((layer.Before ? "Before-animation step '" : "After-animation layer '") + layer.Id + "' stopped: " + error);
                    layer.Dispose();
                }
            }
        }

        // The after step goes in just after the game's LateUpdate stage; the before step just ahead of the animators.
        private static bool TryInstall(bool before, out string status)
        {
            try
            {
                // The interop's public tree helpers are incomplete; the internal flat array is what Unity reads.
                var current = PlayerLoop.GetCurrentPlayerLoopInternal();
                if (!TryParents(current, out var parents))
                {
                    status = "The game's player loop could not be read.";
                    return false;
                }
                var late = FindType<PreLateUpdate.ScriptRunBehaviourLateUpdate>(current);
                var preLate = FindType<PreLateUpdate>(current);
                var postLate = FindType<PostLateUpdate>(current);
                if (preLate < 0 || postLate <= preLate || late <= preLate || parents[preLate] != 0 || parents[postLate] != 0)
                {
                    status = "The boundary between animation and rendering was not found.";
                    return false;
                }
                var insertion = preLate + current[preLate].numSubSystems + 1;
                if (late >= insertion || insertion > postLate)
                {
                    status = "The game's animation steps overlap its rendering stage.";
                    return false;
                }
                var sibling = preLate;
                if (before)
                {
                    sibling = insertion = FindType<PreLateUpdate.DirectorUpdateAnimationBegin>(current);
                    if (insertion <= preLate || insertion >= late)
                    {
                        status = "The game's animation step was not found ahead of its LateUpdate.";
                        return false;
                    }
                }

                var update = before ? _beforeUpdate ??= (Action)RunBefore : _update ??= (Action)Run;
                // The length overload; an int would bind to the native-pointer constructor.
                var updated = new Il2CppReferenceArray<PlayerLoopSystemInternal>((long)current.Length + 1);
                for (var i = 0; i < current.Length; i++)
                    updated[i < insertion ? i : i + 1] = current[i];
                for (var ancestor = parents[sibling]; ancestor >= 0; ancestor = parents[ancestor])
                {
                    // Value-type reads are copies; write each change back.
                    var node = updated[ancestor];
                    node.numSubSystems++;
                    updated[ancestor] = node;
                }
                updated[insertion] = new PlayerLoopSystemInternal
                {
                    type = Il2CppType.Of<PlayerLoopSystem.UpdateFunction>(),
                    updateDelegate = update,
                    updateFunction = IntPtr.Zero,
                    loopConditionFunction = IntPtr.Zero,
                    numSubSystems = 0
                };
                // Marked first, so even a failed set is looked for on removal.
                if (before) _beforeInstalled = true;
                else _installed = true;
                PlayerLoop.SetPlayerLoopInternal(updated);
                status = "";
                return true;
            }
            catch (Exception error)
            {
                RuntimeEntryPoint.LogSource?.LogWarning("The " + Step(before) + " step could not be added: " + error);
                Uninstall(before);
                status = "The " + Step(before) + " step could not be added (" + error.GetType().Name + ").";
                return false;
            }
        }

        private static string Step(bool before) => before ? "before-animation" : "after-animation";

        private static void Uninstall(bool before)
        {
            if (!(before ? _beforeInstalled : _installed)) return;
            var update = before ? _beforeUpdate : _update;
            try
            {
                // Other mods may have changed the loop since the step went in.
                var current = PlayerLoop.GetCurrentPlayerLoopInternal();
                if (!TryParents(current, out var parents))
                    throw new InvalidOperationException("the current player loop has invalid subtree counts");
                var index = -1;
                for (var i = 0; i < current.Length; i++)
                {
                    if (current[i].updateDelegate?.Pointer != update.Pointer) continue;
                    if (index >= 0) throw new InvalidOperationException("the " + Step(before) + " step appears more than once");
                    index = i;
                }
                if (index >= 0)
                {
                    var owned = current[index];
                    if (index == 0 || owned.numSubSystems != 0 || owned.updateFunction != IntPtr.Zero
                        || owned.loopConditionFunction != IntPtr.Zero
                        || owned.type?.Pointer != Il2CppType.Of<PlayerLoopSystem.UpdateFunction>().Pointer)
                        throw new InvalidOperationException("the " + Step(before) + " step is no longer an unchanged leaf");
                    var updated = new Il2CppReferenceArray<PlayerLoopSystemInternal>((long)current.Length - 1);
                    for (var i = 0; i < current.Length; i++)
                        if (i != index) updated[i < index ? i : i - 1] = current[i];
                    for (var ancestor = parents[index]; ancestor >= 0; ancestor = parents[ancestor])
                    {
                        var node = updated[ancestor];
                        node.numSubSystems--;
                        updated[ancestor] = node;
                    }
                    PlayerLoop.SetPlayerLoopInternal(updated);
                }
                if (before) _beforeInstalled = false;
                else _installed = false;
            }
            catch (Exception error)
            {
                // The step stays in, running no layers; the delegate is kept alive, so Unity never calls a collected one.
                RuntimeEntryPoint.LogSource?.LogWarning("The idle " + Step(before) + " step could not be removed: " + error);
            }
        }

        private static int FindType<T>(Il2CppReferenceArray<PlayerLoopSystemInternal> loop)
        {
            var pointer = Il2CppType.Of<T>().Pointer;
            var found = -1;
            for (var i = 0; i < loop.Length; i++)
            {
                if (loop[i].type?.Pointer != pointer) continue;
                if (found >= 0) return -1;
                found = i;
            }
            return found;
        }

        private static bool TryParents(Il2CppReferenceArray<PlayerLoopSystemInternal> loop, out int[] parents)
        {
            parents = Array.Empty<int>();
            if (loop == null || loop.Length == 0 || loop[0].numSubSystems != loop.Length - 1) return false;
            parents = new int[loop.Length];
            var ancestors = new List<int>();
            for (var i = 0; i < loop.Length; i++)
            {
                while (ancestors.Count > 0 && i > ancestors[^1] + loop[ancestors[^1]].numSubSystems)
                    ancestors.RemoveAt(ancestors.Count - 1);
                var count = loop[i].numSubSystems;
                if (count < 0 || count > loop.Length - i - 1 || (i > 0 && ancestors.Count == 0)) return false;
                var parent = ancestors.Count > 0 ? ancestors[^1] : -1;
                if (parent >= 0 && i + count > parent + loop[parent].numSubSystems) return false;
                parents[i] = parent;
                if (count > 0) ancestors.Add(i);
            }
            return true;
        }

        private sealed class Layer : IDisposable
        {
            internal Layer(string id, int order, Action apply, bool before)
            {
                Id = id;
                Order = order;
                Apply = apply;
                Before = before;
                Scope = (before ? "Sons.BeforeAnimation." : "Sons.AfterAnimation.") + id;
            }

            internal string Id { get; }
            internal bool Before { get; }
            // The layer's own name in a performance capture, beside the step's.
            internal string Scope { get; }
            internal int Order { get; }
            internal Action Apply { get; }
            internal bool Removed { get; private set; }

            public void Dispose()
            {
                if (Removed) return;
                Removed = true;
                Remove(this);
            }
        }
    }
}
