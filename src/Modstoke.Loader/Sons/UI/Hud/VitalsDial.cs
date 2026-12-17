// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Globalization;
using Sons.Gui;
using UnityEngine;
using UnityEngine.UI;
using VitalsGui = global::Sons.VitalsGui;

namespace Modstoke.Loader
{
    /// <summary>
    /// Where the game's vitals dial stands on the screen: the minimap ringed by health and stamina, with its vital icons on
    /// a circle around it. The game draws the dial in a world-space rig of its own into a render texture that a raw image
    /// shows in its HUD canvas, so a point of the rig is found on screen through the rig's camera and that image. Read a
    /// couple of times a second, and whenever it can't be read a dial is assumed where the game puts it at its defaults, so
    /// what stands around it keeps its place.
    /// </summary>
    internal static class VitalsDial
    {
        private const float ReadSeconds = 0.5f, SearchSeconds = 2f;
        // The rig's own layout (read 12-09): its icons on a circle of 105.8 rig units about the dial's middle, one every
        // 20.4 degrees, each a disc of about 14.4 units. Used for the default dial and for any piece the rig doesn't name.
        private const float Orbit = 105.8f, Step = 20.4f * Mathf.Deg2Rad, BadgeShare = 14.4f / Orbit;
        // The dial at the game's defaults, as shares of the screen's height: its middle from the lower right corner, and
        // the orbit's radius (2340, 1235 and 147 pixels at 2560 x 1440).
        private const float DefaultRight = 220f / 1440f, DefaultBottom = 205f / 1440f, DefaultOrbit = 147f / 1440f;
        private static VitalsGui _gui;
        private static Transform _ui, _rig, _strength, _hydration, _stealth, _cooking;
        private static RawImage _image;
        private static Camera _camera;
        private static float _nextRead, _nextSearch;
        private static int _width, _height;
        private static Frame _frame;
        private static string _problem = "not read yet";

        /// <summary>The dial on screen, in pixels from the lower left.</summary>
        internal readonly struct Frame
        {
            internal Frame(Vector2 centre, float orbit, float badge, float strength, float step, bool read, bool stealth, bool cooking)
            {
                Centre = centre;
                Orbit = orbit;
                Badge = badge;
                Strength = strength;
                Step = step;
                Read = read;
                Stealth = stealth;
                Cooking = cooking;
            }

            internal Vector2 Centre { get; }
            /// <summary>The radius the game's icons stand at.</summary>
            internal float Orbit { get; }
            /// <summary>The radius of one of the game's icon discs.</summary>
            internal float Badge { get; }
            /// <summary>The angle of the game's strength icon, the last of its lasting icons counting anticlockwise, in radians.</summary>
            internal float Strength { get; }
            internal float Step { get; }
            /// <summary>Whether the game's own dial was found and showing, rather than assumed.</summary>
            internal bool Read { get; }
            /// <summary>Whether the game's stealth eye is up (it shows while crouching), in the slot after strength.</summary>
            internal bool Stealth { get; }
            /// <summary>Whether the game's cooking progress is up, in the slot after the eye.</summary>
            internal bool Cooking { get; }

            /// <summary>The middle of the slot <paramref name="index"/> steps anticlockwise from the strength icon.</summary>
            internal Vector2 Slot(float index)
            {
                var angle = Strength + index * Step;
                return Centre + Orbit * new Vector2(Mathf.Cos(angle), Mathf.Sin(angle));
            }
        }

        /// <summary>The game's vitals behind the dial, bound when found; null outside a world.</summary>
        internal static VitalsGui Gui
        {
            get
            {
                if (!Bound() && Time.unscaledTime >= _nextSearch)
                {
                    _nextSearch = Time.unscaledTime + SearchSeconds;
                    Bind();
                }
                return Bound() ? _gui : null;
            }
        }

        /// <summary>The picture of the dial in the game's HUD canvas.</summary>
        internal static RawImage Image => Gui != null ? _image : null;

        internal static Transform StrengthPivot => Gui != null ? _strength : null;

        /// <summary>The canvas of the game's minimap, drawn in the dial's middle while the game's option shows it.</summary>
        internal static Canvas MapCanvas
        {
            get
            {
                if (Gui == null || !Toast.Alive(_ui)) return null;
                if (!Toast.Alive(_mapCanvas)) _mapCanvas = _ui.Find("PlayerMiniMap/GPSTrackerSystem/Canvas")?.GetComponent<Canvas>();
                return _mapCanvas;
            }
        }

        private static Canvas _mapCanvas;

        /// <summary>Drops the binding after a read failed, as when a world closes under it.</summary>
        internal static void Forget() => _gui = null;

        /// <summary>The dial as last read, read again when due.</summary>
        internal static Frame Current
        {
            get
            {
                var now = Time.unscaledTime;
                if (now >= _nextRead || Screen.width != _width || Screen.height != _height)
                {
                    _nextRead = now + ReadSeconds;
                    (_width, _height) = (Screen.width, Screen.height);
                    _frame = Measure(now);
                }
                return _frame;
            }
        }

        private static Frame Measure(float now)
        {
            try
            {
                if (!Bound() && now >= _nextSearch)
                {
                    _nextSearch = now + SearchSeconds;
                    Bind();
                }
                if (!Bound()) return Default();
                if (!_image.isActiveAndEnabled || !_image.gameObject.activeInHierarchy)
                {
                    _problem = "the game's vitals are hidden";
                    return Default();
                }
                if (!TryScreen(Vector3.zero, out var centre) || !TryScreen(_strength.localPosition, out var strength)
                    || !TryScreen(_hydration.localPosition, out var hydration))
                    return Default();
                var orbit = (strength - centre).magnitude;
                if (!(orbit > 4f) || !float.IsFinite(orbit))
                {
                    _problem = "the dial measured " + orbit.ToString("0.#", CultureInfo.InvariantCulture) + " pixels across";
                    return Default();
                }
                var at = Mathf.Atan2(strength.y - centre.y, strength.x - centre.x);
                var step = Mathf.DeltaAngle(Mathf.Atan2(hydration.y - centre.y, hydration.x - centre.x) * Mathf.Rad2Deg, at * Mathf.Rad2Deg) * Mathf.Deg2Rad;
                if (!(step > 0.1f && step < 0.7f)) step = Step;
                _problem = null;
                return new Frame(centre, orbit, orbit * BadgeShare, at, step, true, Showing(_stealth), Showing(_cooking));
            }
            catch (Exception error)
            {
                // A world closing under the read; the next one binds again.
                _gui = null;
                _problem = error.GetType().Name + ": " + error.Message;
                return Default();
            }
        }

        // Where the game puts the dial at its defaults, scaled with the screen's height.
        private static Frame Default()
        {
            var height = (float)Screen.height;
            var centre = new Vector2(Screen.width - DefaultRight * height, DefaultBottom * height);
            var orbit = DefaultOrbit * height;
            return new Frame(centre, orbit, orbit * BadgeShare, Mathf.Atan2(104f, -19.35f), Step, false, false, false);
        }

        private static bool Bound()
            => Toast.Alive(_gui) && Toast.Alive(_image) && Toast.Alive(_camera) && Toast.Alive(_rig) && Toast.Alive(_strength)
               && Toast.Alive(_hydration);

        // The rig and the image hang off the player's UI, beside the HUD the game keeps one of.
        private static void Bind()
        {
            _gui = null;
            var hud = HudGui._instance;
            if (!Toast.Alive(hud))
            {
                _problem = "no HUD";
                return;
            }
            var ui = hud.transform;
            for (var i = 0; i < 8 && ui != null && ui.name != "PlayerUI"; i++) ui = ui.parent;
            var gui = ui != null ? ui.Find("PlayerVitalsUiWorldSpace/VitalsGuiManager")?.GetComponent<VitalsGui>() : null;
            var image = ui != null ? ui.Find("ScreenSpaceCanvas/ToggleableHUD/PlayerVitalUiRenderTextureGroup/MaskVitals/VitalsRenderTexture")?.GetComponent<RawImage>() : null;
            if (gui == null || image == null)
            {
                _problem = gui == null ? "the game's vitals rig wasn't found" : "the game's vitals image wasn't found";
                return;
            }
            var rig = gui.transform.parent;
            var camera = gui._referenceCamera;
            var strength = rig.Find("StrengthPiv");
            var hydration = rig.Find("HydrationPiv");
            if (camera == null || strength == null || hydration == null)
            {
                _problem = "the vitals rig is laid out differently";
                return;
            }
            (_gui, _image, _camera, _ui, _rig, _strength, _hydration) = (gui, image, camera, ui, rig, strength, hydration);
            _stealth = gui._stealthGroup?.transform;
            _cooking = gui._cookingGroup?.transform;
        }

        // A point of the rig, in the rig's own space, to screen pixels: through the rig's camera to the render texture, and
        // from the texture through the image that shows it.
        private static bool TryScreen(Vector3 local, out Vector2 screen)
        {
            screen = default;
            var view = _camera.transform.InverseTransformPoint(_rig.TransformPoint(local));
            var texture = _image.texture;
            var aspect = texture != null && texture.height > 0 ? (float)texture.width / texture.height : _camera.aspect;
            Vector2 half;
            if (_camera.orthographic) half = new Vector2(_camera.orthographicSize * aspect, _camera.orthographicSize);
            else
            {
                if (view.z <= 0f)
                {
                    _problem = "the dial is behind its camera";
                    return false;
                }
                var tan = view.z * Mathf.Tan(_camera.fieldOfView * 0.5f * Mathf.Deg2Rad);
                half = new Vector2(tan * aspect, tan);
            }
            var uv = new Vector2(0.5f + 0.5f * view.x / half.x, 0.5f + 0.5f * view.y / half.y);
            var crop = _image.uvRect;
            if (crop.width == 0f || crop.height == 0f) return false;
            uv = new Vector2((uv.x - crop.x) / crop.width, (uv.y - crop.y) / crop.height);
            var rect = _image.rectTransform;
            var box = rect.rect;
            var world = rect.TransformPoint(new Vector3(box.xMin + uv.x * box.width, box.yMin + uv.y * box.height, 0f));
            var canvas = _image.canvas != null ? _image.canvas.rootCanvas : null;
            screen = canvas == null || canvas.renderMode == RenderMode.ScreenSpaceOverlay
                ? (Vector2)world
                : RectTransformUtility.WorldToScreenPoint(canvas.worldCamera, world);
            return float.IsFinite(screen.x) && float.IsFinite(screen.y);
        }

        private static bool Showing(Transform group) => Toast.Alive(group) && group.gameObject.activeInHierarchy;

        /// <summary>Where the game's minimap is drawn and how, for working out how another display can show it.</summary>
        internal static void DescribeMap(List<string> lines)
        {
            if (Gui == null || !Toast.Alive(_ui))
            {
                lines.Add("  minimap: no vitals bound");
                return;
            }
            var canvas = MapCanvas;
            if (canvas == null)
            {
                lines.Add("  minimap: no canvas at PlayerMiniMap/GPSTrackerSystem/Canvas");
                return;
            }
            var mask = canvas.transform.Find("ScreenMask") as RectTransform;
            var line = "  minimap canvas " + (canvas.gameObject.activeInHierarchy ? "on" : "off") + (canvas.enabled ? "" : " (disabled)") + ", " + canvas.renderMode + ", camera "
                + (canvas.worldCamera != null ? canvas.worldCamera.name + (canvas.worldCamera == _camera ? " (the dial's)" : "") : "none")
                + ", order " + canvas.sortingOrder + ", layer " + canvas.gameObject.layer + " (dial rig " + _rig.gameObject.layer + ")";
            if (mask != null)
            {
                var corners = new Vector3[4];
                mask.GetWorldCorners(corners);
                line += "; mask " + mask.rect.width.ToString("0.#", CultureInfo.InvariantCulture) + " x "
                    + mask.rect.height.ToString("0.#", CultureInfo.InvariantCulture) + " at world " + corners[0].ToString("F3") + " to " + corners[2].ToString("F3");
                if (TryScreen(_rig.InverseTransformPoint(corners[0]), out var low) && TryScreen(_rig.InverseTransformPoint(corners[2]), out var high))
                    line += ", through the dial's camera on screen " + low.ToString("F0") + " to " + high.ToString("F0");
            }
            lines.Add(line);
        }

        /// <summary>For <c>gameplay.hud</c>.</summary>
        internal static void Describe(List<string> lines)
        {
            var frame = Current;
            string P(Vector2 v) => "(" + v.x.ToString("0", CultureInfo.InvariantCulture) + ", " + v.y.ToString("0", CultureInfo.InvariantCulture) + ")";
            lines.Add("vitals dial " + (frame.Read ? "read" : "assumed (" + _problem + ")") + ": middle " + P(frame.Centre) + ", orbit "
                + frame.Orbit.ToString("0.#", CultureInfo.InvariantCulture) + " px, icon radius " + frame.Badge.ToString("0.#", CultureInfo.InvariantCulture)
                + " px, strength at " + (frame.Strength * Mathf.Rad2Deg).ToString("0.#", CultureInfo.InvariantCulture) + " deg, step "
                + (frame.Step * Mathf.Rad2Deg).ToString("0.#", CultureInfo.InvariantCulture) + " deg"
                + (frame.Stealth ? ", the game's eye up" : "") + (frame.Cooking ? ", cooking up" : ""));
        }
    }
}
