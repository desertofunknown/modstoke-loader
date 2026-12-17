// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Globalization;
using Modstoke.Sons.Gameplay;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace Modstoke.Loader
{
    /// <summary>
    /// Mods' states and the player's shown effects as badges on the game's vitals dial: on the circle its own icons stand
    /// on, past its eye and cooking slots, the same size, with a dark disc, a ring in the state's tone and a white glyph.
    /// A badge's label stands beside it for a few seconds when the state starts or changes (always with the Full HUD),
    /// clear of every other badge and label. Badges slide along the circle as others come and go.
    /// </summary>
    internal sealed class StatusBadges : IHudWidget
    {
        internal const string Id = "modstoke.status";
        // Steps round the dial from the game's strength icon: its eye is one, its cooking two, and mods' badges start
        // after those so they never move when the player crouches or cooks.
        private const int StealthSlot = 1, FirstSlot = 3, Slots = 8;
        private const float LabelSeconds = 5f, ReadSeconds = 0.25f, Slide = 0.07f, FadeSeconds = 0.2f, PulseSeconds = 0.5f;
        // Design units.
        private const float TextSize = 15f, Gap = 8f, Spill = 12f, Shift = 10f;
        // The rings' colours at the saturation of the game's own: its vitals teal for quiet badges, its health red for urgent
        // ones. The front end's softer accents read washed out beside them.
        internal static readonly Color Teal = new(0.16f, 0.86f, 0.86f), Green = new(0.36f, 0.88f, 0.46f), Amber = new(1f, 0.68f, 0.16f),
            Red = new(0.93f, 0.17f, 0.35f);
        private static StatusBadges _instance;
        private readonly List<Badge> _badges = new(), _spare = new(), _placed = new();
        private readonly List<ActiveEffect> _effects = new();
        private HudCanvas _canvas;
        private RectTransform _labels, _marks;
        private int _meters = -1, _effectsHash, _synced = -1;
        private float _nextRead;
        private bool _full, _effectsDue;

        private sealed class Badge
        {
            internal string Key;
            internal RectTransform Rect, Body, Label, Leader;
            internal CanvasGroup Group, LabelGroup;
            internal Image Track, Ring;
            internal RawImage Mark;
            internal TextMeshProUGUI Text;
            internal StatusPlate Plate;
            internal bool Styled, Leaving, Stealth;
            internal int Effect = -1, Slot;
            internal float Angle = float.NaN, Alpha, LabelUntil, LabelAlpha, Pulse, TextWidth, Side, Scale = -1f, Leaned = -1f;
            internal Vector2 At = new(float.NaN, 0f), LabelAt = new(float.NaN, 0f), Spot;
            internal float Right, Left, LabelY;
        }

        /// <summary>Puts the badges on the HUD the first time there is something for them.</summary>
        internal static void Ensure()
        {
            if (_instance != null || GameBuild.IsDedicatedServer) return;
            HudGlyphs.Warm();
            _instance = new StatusBadges();
            if (!Hud.TryRegister(Id, _instance)) _instance = null;
        }

        public HudRegion Region => HudRegion.ScreenEdge;
        public int Order => 50;

        public bool WantsVisible(HudContext context, HudProfile profile)
        {
            // A watch face or another display holding the vitals shows the states itself.
            if (profile == HudProfile.Immersive || HudVitals.Claimed) return false;
            _full = profile == HudProfile.Full;
            var now = Time.unscaledTime;
            if (now >= _nextRead)
            {
                _nextRead = now + ReadSeconds;
                ReadEffects();
            }
            return HudStatus.Current.Count > 0 || _effects.Count > 0 || _badges.Count > 0;
        }

        public void Build(HudCanvas canvas)
        {
            _canvas = canvas;
            // Labels under the badges, so a leader line passes behind a disc rather than over it.
            _labels = canvas.Box(canvas.Root, "Labels");
            _labels.Place(0, 0, 1, 1);
            _marks = canvas.Box(canvas.Root, "Badges");
            _marks.Place(0, 0, 1, 1);
            _badges.Clear();
            _spare.Clear();
            _synced = -1;
        }

        public void Tick(float deltaTime)
        {
            if (_canvas == null) return;
            var now = Time.unscaledTime;
            var version = HudStatus.Version * 31 + _effectsHash;
            if (version != _synced)
            {
                _synced = version;
                _meters = HudStatus.Meters;
                _effectsDue = false;
                Sync(now);
            }
            else if (_meters != HudStatus.Meters)
            {
                _meters = HudStatus.Meters;
                foreach (var badge in _badges)
                    if (badge.Effect < 0 && !badge.Leaving && Find(badge.Key, out var plate))
                    {
                        badge.Plate = plate;
                        Fill(badge.Ring, plate.Meter ?? 1f);
                    }
            }
            if (_effectsDue)
            {
                _effectsDue = false;
                var hours = Modstoke.Sons.Gameplay.GameClock.GameHours;
                foreach (var badge in _badges)
                    if (badge.Effect >= 0 && badge.Effect < _effects.Count && !badge.Leaving) Fill(badge.Ring, _effects[badge.Effect].Left(hours));
            }
            Animate(VitalsDial.Current, deltaTime, now);
        }

        // Shown effects only; a changed list, not a ticking clock, sorts the badges again.
        private void ReadEffects()
        {
            if (!GameplayAuthority.TryGetLocalKey(out var local)) return;
            Effects.CopyActive(local, _effects);
            _effects.RemoveAll(effect => !effect.Shown);
            var hash = 17;
            foreach (var effect in _effects) hash = hash * 31 + (int)effect.Handle.Id * 7 + effect.Stacks;
            _effectsHash = hash * 31 + _effects.Count;
            _effectsDue = true;
        }

        private static bool Find(string key, out StatusPlate plate)
        {
            foreach (var pair in HudStatus.Current)
                if (pair.Key == key)
                {
                    plate = pair.Value;
                    return true;
                }
            plate = default;
            return false;
        }

        // Matches the states up now to badges by id: a new one comes in, a changed one restyles, a gone one fades out.
        private void Sync(float now)
        {
            foreach (var badge in _badges) badge.Leaving = true;
            var statuses = HudStatus.Current;
            var orbit = 0;
            foreach (var pair in statuses)
                if (pair.Value.Place == StatusPlace.Orbit) orbit++;
            var total = orbit + _effects.Count;
            // More than fit: the last place sums up the rest.
            var room = total > Slots ? Slots - 1 : Slots;
            var slot = 0;
            var stealth = false;
            foreach (var pair in statuses)
            {
                if (pair.Value.Place == StatusPlace.Stealth)
                {
                    if (stealth) continue;
                    stealth = true;
                    Take(pair.Key, pair.Value, -1, -1, now);
                    continue;
                }
                if (slot < room) Take(pair.Key, pair.Value, -1, slot++, now);
            }
            var hours = Modstoke.Sons.Gameplay.GameClock.GameHours;
            for (var i = 0; i < _effects.Count && slot < room; i++)
            {
                var effect = _effects[i];
                var name = effect.Stacks > 1 ? effect.Name + " ×" + effect.Stacks : effect.Name;
                Take("effect:" + effect.Handle.Id.ToString(CultureInfo.InvariantCulture),
                    new StatusPlate(name) { Glyph = StatusGlyph.Star, Meter = effect.Left(hours) }, i, slot++, now);
            }
            if (total > room)
                Take("more", new StatusPlate("+" + (total - room).ToString(CultureInfo.InvariantCulture)) { Glyph = StatusGlyph.Plus }, -1, slot, now);
        }

        private void Take(string key, in StatusPlate plate, int effect, int slot, float now)
        {
            Badge badge = null;
            foreach (var shown in _badges)
                if (shown.Key == key)
                {
                    badge = shown;
                    break;
                }
            if (badge == null)
            {
                if (_spare.Count > 0)
                {
                    badge = _spare[^1];
                    _spare.RemoveAt(_spare.Count - 1);
                }
                else badge = Create();
                badge.Key = key;
                badge.Styled = false;
                badge.Alpha = badge.LabelAlpha = 0f;
                badge.Angle = float.NaN;
                badge.Rect.gameObject.SetActive(true);
                _badges.Add(badge);
            }
            badge.Leaving = false;
            badge.Effect = effect;
            badge.Stealth = slot < 0;
            badge.Slot = Math.Max(0, slot);
            Style(badge, plate, now);
        }

        private Badge Create()
        {
            var badge = new Badge { Rect = _canvas.Box(_marks, "Badge") };
            badge.Rect.anchorMin = badge.Rect.anchorMax = Vector2.zero;
            badge.Rect.pivot = new Vector2(0.5f, 0.5f);
            badge.Group = badge.Rect.gameObject.AddComponent<CanvasGroup>();
            badge.Group.interactable = badge.Group.blocksRaycasts = false;
            badge.Body = _canvas.Box(badge.Rect, "Body").Place(0, 0, 1, 1);
            MenuKit.Fill(MenuKit.Box(badge.Body, "Disc").Place(0, 0, 1, 1), HudGlyphs.Disc, MenuKit.HudPlate);
            badge.Track = MenuKit.Fill(MenuKit.Box(badge.Body, "Track").Place(0, 0, 1, 1), HudGlyphs.Ring, Color.clear);
            badge.Ring = MenuKit.Fill(MenuKit.Box(badge.Body, "Ring").Place(0, 0, 1, 1), HudGlyphs.Ring, Teal);
            badge.Ring.type = Image.Type.Filled;
            badge.Ring.fillMethod = Image.FillMethod.Radial360;
            badge.Ring.fillOrigin = (int)Image.Origin360.Top;
            badge.Ring.fillClockwise = true;
            badge.Ring.fillAmount = 1f;
            // The glyph at the share of the disc the game gives its own icons' marks.
            badge.Mark = MenuKit.Box(badge.Body, "Glyph").Place(0.22f, 0.22f, 0.78f, 0.78f).gameObject.AddComponent<RawImage>();
            badge.Mark.raycastTarget = false;
            badge.Mark.color = MenuKit.Ink;

            var u = _canvas.Unit;
            badge.Label = _canvas.Box(_labels, "Label");
            badge.Label.anchorMin = badge.Label.anchorMax = Vector2.zero;
            badge.Label.pivot = new Vector2(1f, 0.5f);
            badge.LabelGroup = badge.Label.gameObject.AddComponent<CanvasGroup>();
            badge.LabelGroup.interactable = badge.LabelGroup.blocksRaycasts = false;
            MenuKit.GlowBehind(badge.Label, Spill * u, 0.55f);
            badge.Text = MenuKit.Text(badge.Label, "Text", "", TextSize * u, true, MenuKit.Ink, TextAlignmentOptions.MidlineRight);
            badge.Text.rectTransform.Place(0, 0, 1, 1);
            // A hairline to the badge when another badge or label pushed the label along.
            badge.Leader = MenuKit.Box(badge.Label, "Leader");
            badge.Leader.anchorMin = badge.Leader.anchorMax = new Vector2(1f, 0.5f);
            badge.Leader.pivot = new Vector2(0f, 0.5f);
            MenuKit.Fill(badge.Leader, null, MenuKit.Faded(0.5f));
            badge.Label.gameObject.SetActive(false);
            return badge;
        }

        private void Style(Badge badge, in StatusPlate plate, float now)
        {
            var before = badge.Plate;
            var fresh = !badge.Styled;
            badge.Styled = true;
            badge.Plate = plate;
            var text = plate.Text ?? "";
            if (fresh || before.Text != text)
            {
                badge.Text.text = text;
                badge.TextWidth = text.Length == 0 ? 0f : badge.Text.GetPreferredValues(text).x;
            }
            if (fresh || before.Glyph != plate.Glyph) badge.Mark.texture = HudGlyphs.Glyph(plate.Glyph);
            if (fresh || before.Tone != plate.Tone)
            {
                var tone = Tone(plate.Tone);
                badge.Ring.color = tone;
                badge.Track.color = new Color(tone.r, tone.g, tone.b, 0.28f);
                // Coming up as, or turning into, something to act on.
                if (plate.Tone >= StatusTone.Warning && (fresh || plate.Tone > before.Tone)) badge.Pulse = 1f;
            }
            Fill(badge.Ring, plate.Meter ?? 1f);
            if (text.Length > 0 && (fresh || before.Text != text || before.Tone != plate.Tone || before.Glyph != plate.Glyph))
                badge.LabelUntil = now + LabelSeconds;
        }

        private static Color Tone(StatusTone tone) => StatusArt.Tone(tone);

        private static void Fill(Image ring, float amount)
        {
            if (Mathf.Abs(ring.fillAmount - amount) > 0.002f) ring.fillAmount = amount;
        }

        private void Animate(VitalsDial.Frame frame, float dt, float now)
        {
            var u = _canvas.Unit;
            var calm = HudBanner.ReduceMotion;
            // A box whose ring's outer edge is the game's own icon radius.
            var side = Mathf.Round(frame.Badge * 2f * (HudGlyphs.Side / 2f) / HudGlyphs.RingOuter);
            var radius = frame.Badge;
            var follow = 1f - Mathf.Exp(-dt / Slide);
            for (var i = _badges.Count - 1; i >= 0; i--)
            {
                var badge = _badges[i];
                var wanted = badge.Leaving || badge.Stealth && frame.Stealth ? 0f : 1f;
                badge.Alpha = Mathf.MoveTowards(badge.Alpha, wanted, dt / FadeSeconds);
                if (badge.Leaving && badge.Alpha <= 0f)
                {
                    badge.Rect.gameObject.SetActive(false);
                    badge.Label.gameObject.SetActive(false);
                    _badges.RemoveAt(i);
                    _spare.Add(badge);
                    continue;
                }
                Vector2 at;
                if (badge.Stealth) at = frame.Slot(StealthSlot);
                else
                {
                    float target = FirstSlot + badge.Slot;
                    badge.Angle = float.IsNaN(badge.Angle) || calm || Mathf.Abs(target - badge.Angle) < 0.002f
                        ? target : badge.Angle + (target - badge.Angle) * follow;
                    at = frame.Slot(badge.Angle);
                }
                badge.Spot = at;
                badge.Pulse = Mathf.MoveTowards(badge.Pulse, 0f, dt / PulseSeconds);
                // Coming in it grows to size; a pulse kicks out and settles.
                var scale = calm ? 1f : Mathf.Lerp(0.7f, 1f, EaseOut(badge.Alpha)) * (1f + 0.2f * badge.Pulse * badge.Pulse);
                Write(badge, at, side, scale);
            }
            Labels(radius, u, dt, now, calm);
        }

        private static void Write(Badge badge, Vector2 at, float side, float scale)
        {
            at = new Vector2(Mathf.Round(at.x), Mathf.Round(at.y));
            if (at != badge.At)
            {
                badge.At = at;
                badge.Rect.anchoredPosition = at;
            }
            if (side != badge.Side)
            {
                badge.Side = side;
                badge.Rect.sizeDelta = new Vector2(side, side);
            }
            if (Mathf.Abs(scale - badge.Scale) > 0.002f)
            {
                badge.Scale = scale;
                badge.Body.localScale = new Vector3(scale, scale, 1f);
            }
            if (Mathf.Abs(badge.Group.alpha - badge.Alpha) > 0.002f) badge.Group.alpha = badge.Alpha;
        }

        // Each label left of its badge, top down. Where the circle runs flat near its foot a label would sit on the one
        // above, so it drops a little below its badge's middle first; failing that it is pushed further left past what is
        // in its way, with a hairline back to its badge, and left out when that would take it too far.
        private void Labels(float radius, float u, float dt, float now, bool calm)
        {
            _placed.Clear();
            var height = Mathf.Round(TextSize * u * 1.35f);
            var gap = Gap * u;
            var reach = radius * 6f;
            var floor = height / 2f + 4f;
            _badges.Sort((a, b) => b.Spot.y.CompareTo(a.Spot.y));
            foreach (var badge in _badges)
            {
                var wanted = !badge.Leaving && badge.Alpha > 0.5f && badge.TextWidth > 0f && (_full || now < badge.LabelUntil);
                var home = badge.Spot.x - radius - gap;
                var right = home;
                var y = badge.Spot.y;
                if (wanted)
                {
                    var width = badge.TextWidth;
                    var found = false;
                    for (var drop = 0f; drop <= radius * 2f && !found; drop += 2f)
                    {
                        var at = badge.Spot.y - drop;
                        if (drop > 0f && at < floor) break;
                        var clear = PastBadges(badge, home, at, width, radius, height, gap);
                        if (home - clear > 0.5f || Crossing(clear, at, width, height, gap) != null) continue;
                        (right, y, found) = (clear, at, true);
                    }
                    if (!found)
                    {
                        right = home;
                        for (var pass = 0; pass < 6; pass++)
                        {
                            right = PastBadges(badge, right, y, width, radius, height, gap);
                            var other = Crossing(right, y, width, height, gap);
                            if (other == null) break;
                            right = other.Left - gap;
                        }
                        found = home - right < reach && Crossing(right, y, width, height, gap) == null;
                    }
                    wanted = found && right - width > 0f;
                    if (wanted)
                    {
                        badge.Right = right;
                        badge.Left = right - width;
                        badge.LabelY = y;
                        _placed.Add(badge);
                    }
                }
                badge.LabelAlpha = Mathf.MoveTowards(badge.LabelAlpha, wanted ? 1f : 0f, dt / FadeSeconds);
                if (badge.LabelAlpha <= 0f)
                {
                    if (badge.Label.gameObject.activeSelf) badge.Label.gameObject.SetActive(false);
                    continue;
                }
                if (!badge.Label.gameObject.activeSelf) badge.Label.gameObject.SetActive(true);
                if (wanted)
                {
                    var lean = home - right;
                    if (Mathf.Abs(lean - badge.Leaned) > 0.5f)
                    {
                        badge.Leaned = lean;
                        var line = lean > 4f;
                        badge.Leader.gameObject.SetActive(line);
                        if (line)
                        {
                            badge.Leader.anchoredPosition = new Vector2(gap * 0.4f, 0f);
                            badge.Leader.sizeDelta = new Vector2(lean + gap * 0.2f, Mathf.Max(1f, Mathf.Round(u)));
                        }
                    }
                    var size = new Vector2(badge.TextWidth, height);
                    if (badge.Label.sizeDelta != size) badge.Label.sizeDelta = size;
                }
                // Sliding out from its badge as it fades in; on its way out it stays where it was.
                var slide = calm ? 0f : (1f - EaseOut(badge.LabelAlpha)) * Shift * u;
                var spot = wanted ? new Vector2(Mathf.Round(badge.Right + slide), Mathf.Round(badge.LabelY)) : badge.LabelAt;
                if (spot != badge.LabelAt)
                {
                    badge.LabelAt = spot;
                    badge.Label.anchoredPosition = spot;
                }
                if (Mathf.Abs(badge.LabelGroup.alpha - badge.LabelAlpha) > 0.002f) badge.LabelGroup.alpha = badge.LabelAlpha;
            }
        }

        // How far right a label can end at height y, from right and pushed left past any badge in its way.
        private float PastBadges(Badge self, float right, float y, float width, float radius, float height, float gap)
        {
            for (var pass = 0; pass < 6; pass++)
            {
                var moved = false;
                foreach (var other in _badges)
                {
                    if (other == self || other.Leaving || other.Alpha <= 0.01f || Mathf.Abs(other.Spot.y - y) >= radius + height / 2f) continue;
                    if (right > other.Spot.x - radius - gap && right - width < other.Spot.x + radius + gap)
                    {
                        right = other.Spot.x - radius - gap;
                        moved = true;
                    }
                }
                if (!moved) break;
            }
            return right;
        }

        // A label already placed that this one would run into.
        private Badge Crossing(float right, float y, float width, float height, float gap)
        {
            foreach (var other in _placed)
                if (Mathf.Abs(other.LabelY - y) < height + 2f && right > other.Left - gap && right - width < other.Right + gap) return other;
            return null;
        }

        private static float EaseOut(float t) => 1f - (1f - t) * (1f - t) * (1f - t);

        /// <summary>For <c>gameplay.hud</c>.</summary>
        internal static void Describe(List<string> lines)
        {
            var badges = _instance?._badges;
            if (badges == null || badges.Count == 0)
            {
                lines.Add("status badges: none");
                return;
            }
            var now = Time.unscaledTime;
            foreach (var badge in badges)
            {
                var plate = badge.Plate;
                lines.Add("  badge " + badge.Key + (badge.Stealth ? " stealth" : " slot " + (FirstSlot + badge.Slot)) + " \"" + plate.Text + "\" "
                    + plate.Tone + " " + plate.Glyph + (plate.Meter is { } meter ? " meter " + meter.ToString("0.##", CultureInfo.InvariantCulture) : "")
                    + " at " + badge.Spot.x.ToString("0", CultureInfo.InvariantCulture) + "," + badge.Spot.y.ToString("0", CultureInfo.InvariantCulture)
                    + (badge.Leaving ? ", leaving" : "") + (badge.LabelAlpha > 0f ? ", label shown" : now < badge.LabelUntil ? ", label waiting" : ""));
            }
        }
    }
}
