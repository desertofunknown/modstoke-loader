// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using Modstoke.Sons.Gameplay;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace Modstoke.Loader
{
    /// <summary>How a status plate reads at a glance. The plate's shape changes with it, not only its colour.</summary>
    public enum StatusTone : byte
    {
        /// <summary>A dark plate with a faint edge: worth knowing.</summary>
        Quiet,
        /// <summary>A dark plate with a green edge: something is helping.</summary>
        Good,
        /// <summary>A dark plate with an amber edge: act soon.</summary>
        Warning,
        /// <summary>The bone plate with dark text and a red edge: act now.</summary>
        Urgent
    }

    /// <summary>A state shown as a plate in the HUD's effect row while it lasts, such as Cold or Wet.</summary>
    /// <param name="Text">Already in the player's language; keep it to a word or two.</param>
    /// <param name="Order">Left to right, lowest first.</param>
    public readonly record struct StatusPlate(string Text, StatusTone Tone = StatusTone.Quiet, int Order = 0);

    /// <summary>The HUD's effect row: mods' status plates and the player's shown effects, above the game's vitals.</summary>
    /// <remarks>
    /// Game thread only. The row stands in the status row with the Field and Full HUD and is hidden with Immersive, where the
    /// watch carries the same states. Effects from <see cref="Effects"/> marked shown join it on their own with the time they
    /// have left.
    /// </remarks>
    public static class HudStatus
    {
        private static readonly Dictionary<string, StatusPlate> Plates = new(StringComparer.Ordinal);
        private static readonly List<KeyValuePair<string, StatusPlate>> Ordered = new();
        private static int _version;

        /// <summary>Shows a plate, or changes the one with this id; false on a dedicated server.</summary>
        /// <param name="id">Unique across mods; start it with the mod's id.</param>
        public static bool Set(string id, in StatusPlate plate)
        {
            if (string.IsNullOrWhiteSpace(id)) throw new ArgumentException("A status needs an id.", nameof(id));
            if (GameBuild.IsDedicatedServer) return false;
            if (Plates.TryGetValue(id, out var shown) && shown == plate) return true;
            Plates[id] = plate;
            Changed();
            EffectRow.Ensure();
            return true;
        }

        public static bool Clear(string id)
        {
            if (id == null || !Plates.Remove(id)) return false;
            Changed();
            return true;
        }

        /// <summary>The plates up now in row order, for other displays of the same states such as the watch.</summary>
        public static int CopyActive(List<StatusPlate> into)
        {
            ArgumentNullException.ThrowIfNull(into);
            into.Clear();
            foreach (var pair in Ordered) into.Add(pair.Value);
            return into.Count;
        }

        internal static int Version => _version;

        internal static IReadOnlyList<KeyValuePair<string, StatusPlate>> Current => Ordered;

        private static void Changed()
        {
            _version++;
            Ordered.Clear();
            Ordered.AddRange(Plates);
            Ordered.Sort((a, b) => a.Value.Order != b.Value.Order ? a.Value.Order.CompareTo(b.Value.Order) : string.CompareOrdinal(a.Key, b.Key));
        }
    }

    /// <summary>
    /// The plates of the effect row, right-aligned in the status row and clear of its end, where glyphs such as Wilds'
    /// eye stand. Laid out again only when a plate changes; between that, only effect time bars move, four times a second.
    /// </summary>
    internal sealed class EffectRow : IHudWidget
    {
        internal const string Id = "modstoke.effects";
        // Design units. The row's end is left to glyphs of the status row.
        private const float End = 56f, Height = 30f, Pad = 10f, Gap = 6f, TextSize = 15f, Edge = 2f, Bar = 2f, Spill = 10f;
        private const float BarSeconds = 0.25f;
        private static EffectRow _row;
        private readonly List<Plate> _plates = new();
        private readonly List<ActiveEffect> _effects = new();
        private HudCanvas _canvas;
        private int _laidOut = -1, _effectsSeen;
        private float _nextBars, _nextEffects;

        private sealed class Plate
        {
            internal RectTransform Rect, Fill;
            internal Image Back, Side;
            internal TextMeshProUGUI Text;
            internal string Shown;
            internal StatusTone Tone;
            internal bool Styled;
            internal int Effect = -1;
        }

        /// <summary>Puts the row on the HUD the first time there is something for it.</summary>
        internal static void Ensure()
        {
            if (_row != null || GameBuild.IsDedicatedServer) return;
            _row = new EffectRow();
            if (!Hud.TryRegister(Id, _row)) _row = null;
        }

        public HudRegion Region => HudRegion.StatusRow;
        public int Order => 0;

        public bool WantsVisible(HudContext context, HudProfile profile)
        {
            if (profile == HudProfile.Immersive) return false;
            var now = Time.unscaledTime;
            if (now >= _nextEffects)
            {
                _nextEffects = now + BarSeconds;
                ReadEffects();
            }
            return HudStatus.Current.Count > 0 || _effects.Count > 0;
        }

        public void Build(HudCanvas canvas)
        {
            _canvas = canvas;
            _plates.Clear();
            _laidOut = -1;
        }

        public void Tick(float deltaTime)
        {
            if (_canvas == null) return;
            var version = HudStatus.Version * 31 + _effectsSeen;
            if (version != _laidOut)
            {
                _laidOut = version;
                Layout();
            }
            var now = Time.unscaledTime;
            if (now < _nextBars) return;
            _nextBars = now + BarSeconds;
            var hours = Modstoke.Sons.Gameplay.GameClock.GameHours;
            foreach (var plate in _plates)
                if (plate.Effect >= 0 && plate.Effect < _effects.Count && plate.Fill != null)
                    plate.Fill.anchorMax = new Vector2(_effects[plate.Effect].Left(hours), plate.Fill.anchorMax.y);
        }

        // Shown effects only; a changed list (not a ticking clock) lays the row out again.
        private void ReadEffects()
        {
            if (!GameplayAuthority.TryGetLocalKey(out var local)) return;
            var before = _effects.Count;
            var hash = 17;
            Effects.CopyActive(local, _effects);
            _effects.RemoveAll(effect => !effect.Shown);
            foreach (var effect in _effects) hash = hash * 31 + (int)effect.Handle.Id * 7 + effect.Stacks;
            if (hash != _effectsSeen || before != _effects.Count) _effectsSeen = hash;
        }

        private void Layout()
        {
            var u = _canvas.Unit;
            var statuses = HudStatus.Current;
            var count = statuses.Count + _effects.Count;
            while (_plates.Count < count) _plates.Add(Create(u));
            for (var i = count; i < _plates.Count; i++) _plates[i].Rect.gameObject.SetActive(false);
            // Laid out from the row's end backwards, so the first plate stands furthest left.
            var x = -End * u;
            for (var i = count - 1; i >= 0; i--)
            {
                var plate = _plates[i];
                var effect = i - statuses.Count;
                if (effect >= 0) Show(plate, Label(_effects[effect]), StatusTone.Quiet, effect, u);
                else Show(plate, statuses[i].Value.Text, statuses[i].Value.Tone, -1, u);
                var width = plate.Text.GetPreferredValues(plate.Shown).x + 2 * Pad * u + Edge * u;
                plate.Rect.sizeDelta = new Vector2(width, Height * u);
                plate.Rect.anchoredPosition = new Vector2(x, 0f);
                x -= width + Gap * u;
            }
        }

        private Plate Create(float u)
        {
            var plate = new Plate { Rect = _canvas.Box(_canvas.Root, "Plate") };
            plate.Rect.anchorMin = plate.Rect.anchorMax = plate.Rect.pivot = new Vector2(1f, 0.5f);
            MenuKit.GlowBehind(plate.Rect, Spill * u, 0.4f);
            plate.Back = MenuKit.Fill(MenuKit.Box(plate.Rect, "Back").Place(0, 0, 1, 1), null, MenuKit.HudPlate);
            plate.Side = MenuKit.Fill(MenuKit.Box(plate.Rect, "Edge").Place(0, 0, 0, 1, 0, 0, -Math.Max(1f, Edge * u), 0), null, MenuKit.Accent);
            plate.Text = MenuKit.Text(plate.Rect, "Text", "", TextSize * u, true, MenuKit.Ink, TextAlignmentOptions.Center);
            plate.Text.rectTransform.Place(0, 0, 1, 1, Edge * u, 0, 0, 0);
            plate.Fill = MenuKit.Box(plate.Rect, "Time");
            plate.Fill.anchorMin = new Vector2(0f, 0f);
            plate.Fill.anchorMax = new Vector2(1f, 0f);
            plate.Fill.pivot = new Vector2(0f, 0f);
            plate.Fill.offsetMin = new Vector2(Edge * u, 0f);
            plate.Fill.offsetMax = new Vector2(0f, Math.Max(1f, Bar * u));
            MenuKit.Fill(plate.Fill, null, MenuKit.Meter);
            return plate;
        }

        private static void Show(Plate plate, string text, StatusTone tone, int effect, float u)
        {
            plate.Rect.gameObject.SetActive(true);
            plate.Effect = effect;
            plate.Fill.gameObject.SetActive(effect >= 0);
            if (plate.Shown != text)
            {
                plate.Shown = text ?? "";
                plate.Text.text = plate.Shown;
            }
            if (plate.Styled && plate.Tone == tone) return;
            plate.Styled = true;
            plate.Tone = tone;
            // Urgent is the front end's focus plate: bone with dark text in the plate's heavier face.
            var urgent = tone == StatusTone.Urgent;
            plate.Back.color = urgent ? MenuKit.Plate : MenuKit.HudPlate;
            plate.Text.color = urgent ? MenuKit.OnPlate : MenuKit.Ink;
            MenuKit.PlateFace(plate.Text, urgent);
            plate.Side.color = tone switch
            {
                StatusTone.Good => MenuKit.Green,
                StatusTone.Warning => MenuKit.Amber,
                StatusTone.Urgent => MenuKit.Accent,
                _ => MenuKit.QuietEdge
            };
        }

        private static string Label(in ActiveEffect effect) => effect.Stacks > 1 ? effect.Name + " ×" + effect.Stacks : effect.Name;
    }
}
