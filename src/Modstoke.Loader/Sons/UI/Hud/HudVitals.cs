// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Globalization;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace Modstoke.Loader
{
    /// <summary>The player's vitals as the game's own dial shows them, each from 0 to 1 unless it says otherwise.</summary>
    /// <remarks>These are the dial's eased values, so a widget drawing them moves as the game's dial would.</remarks>
    public readonly struct VitalsReading
    {
        public float Health { get; init; }
        /// <summary>Where health is heading while it mends, at or above <see cref="Health"/>.</summary>
        public float TargetHealth { get; init; }
        public float Stamina { get; init; }
        /// <summary>How far stamina can fill now; below 1 while the body is run down.</summary>
        public float StaminaCeiling { get; init; }
        public float Fullness { get; init; }
        public float Hydration { get; init; }
        public float Rest { get; init; }
        /// <summary>A meal's lift above <see cref="Fullness"/>, and the same for the other two.</summary>
        public float FullnessBuff { get; init; }
        public float HydrationBuff { get; init; }
        public float RestBuff { get; init; }
        public float Cold { get; init; }
        public float Sickness { get; init; }
        /// <summary>The strength level the game shows by its arm icon; 0 when it can't be read.</summary>
        public int Strength { get; init; }
        /// <summary>How hidden the player is while crouching; <see cref="StealthShown"/> says whether the game shows it.</summary>
        public float Stealth { get; init; }
        public bool StealthShown { get; init; }
        public float Cooking { get; init; }
        public bool CookingShown { get; init; }
    }

    /// <summary>
    /// The game's vitals for a widget that draws them its own way, such as a watch face. A widget that does claims them, and
    /// while any claim stands the game's vitals dial and the minimap inside it are hidden and the states on the dial step
    /// aside, the widget showing them through <see cref="HudStatus.CopyShown"/>.
    /// </summary>
    /// <remarks>
    /// Game thread only. The game keeps drawing its dial while it is hidden, so a release shows it again at once. A widget
    /// should claim under its own HUD id: if it fails and the HUD takes it off, or it is removed, its claim goes with it.
    /// </remarks>
    public static class HudVitals
    {
        private const float LabelSeconds = 0.5f;
        private static readonly HashSet<string> Claims = new(StringComparer.Ordinal);
        private static readonly Dictionary<string, Rect> Covers = new(StringComparer.Ordinal);
        private static RawImage _hidden;
        private static Color _shown;
        private static Canvas _map;
        private static TMP_Text _strengthLabel;
        private static float _nextLabel;
        private static int _strength;

        /// <summary>Hides the game's vitals dial for <paramref name="owner"/> until it releases them.</summary>
        public static void Claim(string owner)
        {
            if (string.IsNullOrWhiteSpace(owner)) throw new ArgumentException("A claim needs an owner.", nameof(owner));
            if (!GameBuild.IsDedicatedServer) Claims.Add(owner);
        }

        public static void Release(string owner)
        {
            if (owner != null) Covers.Remove(owner);
            if (owner != null && Claims.Remove(owner) && Claims.Count == 0) Restore();
        }

        internal static void ReleaseAll()
        {
            Claims.Clear();
            Covers.Clear();
            Restore();
        }

        /// <summary>
        /// Where <paramref name="owner"/> draws the vitals, in screen pixels from the lower left, so what stands beside the
        /// dial (<see cref="HudRegion.Weapon"/>) keeps clear of it. Only a standing claim's area counts; a release forgets it.
        /// Call it again when the widget moves or changes size.
        /// </summary>
        public static void Cover(string owner, Rect area)
        {
            if (owner != null && Claims.Contains(owner) && float.IsFinite(area.xMin) && float.IsFinite(area.width)) Covers[owner] = area;
        }

        /// <summary>The leftmost pixel of the dial and of every claimed widget's area.</summary>
        internal static float Left()
        {
            DialArea(out var centre, out var radius);
            var left = centre.x - radius;
            foreach (var (owner, area) in Covers)
                if (Claims.Contains(owner)) left = Mathf.Min(left, area.xMin);
            return left;
        }

        /// <summary>Whether a widget draws the vitals now in place of the game's dial.</summary>
        public static bool Claimed => Claims.Count > 0;

        /// <summary>Whether <paramref name="owner"/>'s claim stands; false once the HUD took its widget off.</summary>
        public static bool Holds(string owner) => owner != null && Claims.Contains(owner);

        /// <summary>
        /// Where the game's dial is on screen, in pixels from the lower left: its middle, and the radius out to the far edge
        /// of its icons. While the dial can't be read, where the game puts it at its defaults, scaled with the screen.
        /// </summary>
        public static void DialArea(out Vector2 centre, out float radius)
        {
            var frame = VitalsDial.Current;
            centre = frame.Centre;
            radius = frame.Orbit + frame.Badge;
        }

        /// <summary>The dial's values this frame; false while the game's vitals can't be read, as outside a world.</summary>
        public static bool TryRead(out VitalsReading reading)
        {
            reading = default;
            var gui = VitalsDial.Gui;
            if (gui == null) return false;
            try
            {
                var now = Time.unscaledTime;
                if (now >= _nextLabel)
                {
                    _nextLabel = now + LabelSeconds;
                    _strength = ReadStrength();
                }
                reading = new VitalsReading
                {
                    Health = Share(gui._currentHealthFactor),
                    TargetHealth = Math.Max(Share(gui._currentTargetHealthFactor), Share(gui._currentHealthFactor)),
                    Stamina = Share(gui._currentEnergyFactor),
                    StaminaCeiling = Share(gui._currentVitalityFactor, 1f),
                    Fullness = Share(gui._currentFullnessFactor),
                    Hydration = Share(gui._currentHydrationFactor),
                    Rest = Share(gui._currentRestedFactor),
                    FullnessBuff = Share(gui._currentFullnessBuffFactor),
                    HydrationBuff = Share(gui._currentHydrationBuffFactor),
                    RestBuff = Share(gui._currentRestedBuffFactor),
                    Cold = Share(gui._currentColdFactor),
                    Sickness = Share(gui._currentSicknessFactor),
                    Strength = _strength,
                    Stealth = Share(gui._shownStealthFactor),
                    StealthShown = gui._stealthGroupVisibilityGoal,
                    Cooking = Share(gui._shownCookingFactor),
                    CookingShown = gui._cookingGroupVisibilityGoal
                };
                return true;
            }
            catch (Exception)
            {
                // A world closing under the read: the dial binds again next time.
                VitalsDial.Forget();
                return false;
            }
        }

        private static float Share(float value, float fallback = 0f) => float.IsFinite(value) ? Mathf.Clamp01(value) : fallback;

        private static int ReadStrength()
        {
            if (!Toast.Alive(_strengthLabel))
            {
                var strength = VitalsDial.StrengthPivot;
                _strengthLabel = strength != null ? strength.Find("StrengthLevelLabel")?.GetComponent<TMP_Text>() : null;
            }
            return _strengthLabel != null && int.TryParse(_strengthLabel.text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var level) ? level : 0;
        }

        /// <summary>Hides or shows the game's dial picture to match the claims; every frame the HUD runs.</summary>
        internal static void Apply()
        {
            if (Claims.Count == 0)
            {
                if (_hidden != null || _map != null) Restore();
                return;
            }
            try { Hide(); }
            catch (Exception)
            {
                // A world closing under the read: the dial binds again next time.
                VitalsDial.Forget();
            }
        }

        private static void Hide()
        {
            var image = VitalsDial.Image;
            if (image == null) return;
            if (!ReferenceEquals(image, _hidden))
            {
                Restore();
                _hidden = image;
                _shown = image.color;
            }
            // By its colour rather than switching it off: the game toggles its HUD's objects, and the dial's camera keeps
            // drawing behind a clear picture, so a release shows it current.
            if (image.color.a > 0f) image.color = new Color(_shown.r, _shown.g, _shown.b, 0f);
            // The minimap is a canvas of its own over the dial's middle; the game turns it on with its option.
            var map = VitalsDial.MapCanvas;
            if (map != null && map.enabled)
            {
                map.enabled = false;
                _map = map;
            }
        }

        private static void Restore()
        {
            if (_hidden != null && Toast.Alive(_hidden) && _hidden.color.a == 0f) _hidden.color = _shown;
            _hidden = null;
            if (_map != null && Toast.Alive(_map) && !_map.enabled) _map.enabled = true;
            _map = null;
        }

        /// <summary>For <c>gameplay.hud vitals</c>.</summary>
        internal static void Describe(List<string> lines)
        {
            lines.Add("vitals " + (Claimed ? "claimed by " + string.Join(", ", Claims) : "shown by the game"));
            if (TryRead(out var v))
            {
                string F(float value) => value.ToString("0.00", CultureInfo.InvariantCulture);
                lines.Add("  health " + F(v.Health) + " (to " + F(v.TargetHealth) + "), stamina " + F(v.Stamina) + " of " + F(v.StaminaCeiling)
                    + ", fullness " + F(v.Fullness) + "+" + F(v.FullnessBuff) + ", hydration " + F(v.Hydration) + "+" + F(v.HydrationBuff)
                    + ", rest " + F(v.Rest) + "+" + F(v.RestBuff) + ", cold " + F(v.Cold) + ", sickness " + F(v.Sickness)
                    + ", strength " + v.Strength + ", stealth " + F(v.Stealth) + (v.StealthShown ? " shown" : "")
                    + ", cooking " + F(v.Cooking) + (v.CookingShown ? " shown" : ""));
            }
            else lines.Add("  the game's vitals can't be read now");
            VitalsDial.DescribeMap(lines);
        }
    }
}
