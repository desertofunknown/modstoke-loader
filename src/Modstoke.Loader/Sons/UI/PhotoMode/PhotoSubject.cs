// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using TheForest.Utils;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace Modstoke.Loader
{
    /// <summary>
    /// The player in the shot. Only for the main camera's cull, and put back as soon as it has rendered: what
    /// hangs off the camera (a held tablet, the rebreather, overlay quads and their lights) is hidden, the held
    /// item and the player can be, and with the player in view the head, hair and hats the first-person view
    /// only casts shadows with are drawn, unless the camera is still inside the head.
    /// </summary>
    internal sealed class PhotoSubject
    {
        private const float HeadClearance = 0.35f;
        private readonly List<Renderer> _cameraParts = new(), _held = new(), _body = new(), _shadowOnly = new();
        private readonly List<Light> _cameraLights = new();
        // What the gate changed, put back only where the value is still the one set here.
        private readonly List<Renderer> _hidden = new(), _shown = new();
        private readonly List<Light> _dimmed = new();
        // The player's own renderers are listed a branch of the player a frame, after the camera's and the held item's:
        // all 900 of them at once took up to 3 ms of the opening. The camera starts at the eye, where they are not needed.
        private readonly Queue<Transform> _branches = new();
        private readonly HashSet<IntPtr> _seen = new();
        private bool _open;

        internal bool ShowPlayer { get; set; } = true;
        internal bool ShowHeld { get; set; } = true;
        /// <summary>Whether the camera is far enough from the player's eye to draw the head.</summary>
        internal bool HeadClear { get; set; }

        internal static bool IsClear(Vector3 camera, Vector3 eye) => (camera - eye).sqrMagnitude > HeadClearance * HeadClearance;

        /// <summary>
        /// Lists the renderers the gate works on; again whenever the player's gear may have changed. The player's own follow
        /// in <see cref="Step"/>, or here with <paramref name="whole"/>, for a player hidden from the first frame.
        /// </summary>
        internal void Collect(bool whole)
        {
            CloseGate();
            _cameraParts.Clear();
            _cameraLights.Clear();
            _held.Clear();
            _body.Clear();
            _shadowOnly.Clear();
            _branches.Clear();
            _seen.Clear();
            var camera = LocalPlayer.MainCamTr;
            if (Live(camera))
            {
                foreach (var renderer in camera.GetComponentsInChildren<Renderer>(true))
                {
                    if (!Live(renderer) || !_seen.Add(renderer.Pointer)) continue;
                    // The game's low-resolution stencil quad belongs to the frame itself.
                    if (renderer.name.Contains("LowResStencil", StringComparison.OrdinalIgnoreCase)) continue;
                    _cameraParts.Add(renderer);
                }
                foreach (var light in camera.GetComponentsInChildren<Light>(true))
                    if (Live(light)) _cameraLights.Add(light);
            }
            var inventory = LocalPlayer.Inventory;
            if (Live(inventory))
            {
                AddHeld(inventory.RightHandItem?.ItemObject);
                AddHeld(inventory.LeftHandItem?.ItemObject);
            }
            var player = LocalPlayer.Transform;
            if (!Live(player)) return;
            foreach (var renderer in player.GetComponents<Renderer>()) AddBody(renderer);
            for (var i = 0; i < player.childCount; i++) _branches.Enqueue(player.GetChild(i));
            while (whole && _branches.Count > 0) Step();
        }

        /// <summary>Lists the renderers of one more branch of the player; true on the step that lists the last.</summary>
        internal bool Step()
        {
            if (_branches.Count == 0) return false;
            var branch = _branches.Dequeue();
            if (Live(branch))
                foreach (var renderer in branch.GetComponentsInChildren<Renderer>(true)) AddBody(renderer);
            return _branches.Count == 0;
        }

        private void AddBody(Renderer renderer)
        {
            if (!Live(renderer) || !_seen.Add(renderer.Pointer)) return;
            _body.Add(renderer);
            if (renderer.shadowCastingMode == ShadowCastingMode.ShadowsOnly) _shadowOnly.Add(renderer);
        }

        /// <summary>The middle of what the player holds, from its drawn parts' centres, or null with empty hands.</summary>
        internal Vector3? HeldCentre()
        {
            var sum = Vector3.zero;
            var count = 0;
            foreach (var renderer in _held)
            {
                if (!Live(renderer) || !renderer.enabled || !renderer.gameObject.activeInHierarchy) continue;
                sum += renderer.bounds.center;
                count++;
            }
            return count > 0 ? sum / count : null;
        }

        /// <summary>What the gate works on, with the shadow-only renderers it draws for the player, for checking in game.</summary>
        internal string Describe()
        {
            var names = new List<string>();
            foreach (var renderer in _shadowOnly)
            {
                if (names.Count == 12)
                {
                    names.Add("...");
                    break;
                }
                if (Live(renderer)) names.Add(renderer.name);
            }
            return _cameraParts.Count + " renderer(s) on the camera, " + _cameraLights.Count + " camera light(s), " + _held.Count
                + " held, " + _body.Count + " on the player (shadow-only: " + string.Join(", ", names) + ")";
        }

        /// <summary>Opens the gate for the main camera's cull and closes it for any other camera.</summary>
        internal void Gate(bool main)
        {
            if (!main)
            {
                CloseGate();
                return;
            }
            if (_open) return;
            _open = true;
            foreach (var renderer in _cameraParts) Hide(renderer);
            foreach (var light in _cameraLights)
            {
                if (!Live(light) || !light.enabled) continue;
                light.enabled = false;
                _dimmed.Add(light);
            }
            if (!ShowHeld) foreach (var renderer in _held) Hide(renderer);
            if (!ShowPlayer)
            {
                foreach (var renderer in _body) Hide(renderer);
                return;
            }
            if (!HeadClear) return;
            foreach (var renderer in _shadowOnly)
            {
                if (!Live(renderer) || renderer.shadowCastingMode != ShadowCastingMode.ShadowsOnly) continue;
                renderer.shadowCastingMode = ShadowCastingMode.On;
                _shown.Add(renderer);
            }
        }

        internal void CloseGate()
        {
            if (!_open) return;
            _open = false;
            foreach (var renderer in _hidden)
                if (Live(renderer) && renderer.forceRenderingOff) renderer.forceRenderingOff = false;
            foreach (var renderer in _shown)
                if (Live(renderer) && renderer.shadowCastingMode == ShadowCastingMode.On) renderer.shadowCastingMode = ShadowCastingMode.ShadowsOnly;
            foreach (var light in _dimmed)
                if (Live(light) && !light.enabled) light.enabled = true;
            _hidden.Clear();
            _shown.Clear();
            _dimmed.Clear();
        }

        private void AddHeld(GameObject item)
        {
            if (!Live(item)) return;
            foreach (var renderer in item.GetComponentsInChildren<Renderer>(true))
                if (Live(renderer) && _seen.Add(renderer.Pointer)) _held.Add(renderer);
        }

        private void Hide(Renderer renderer)
        {
            if (!Live(renderer) || renderer.forceRenderingOff) return;
            renderer.forceRenderingOff = true;
            _hidden.Add(renderer);
        }

        // The native pointer, read in place: Unity's own test is a call into the game that boxes its answer on the game's
        // heap, and the gate asks it of every renderer on the player.
        private static bool Live(Object value) => value is not null && !value.WasCollected && value.m_CachedPtr != IntPtr.Zero;
    }
}
