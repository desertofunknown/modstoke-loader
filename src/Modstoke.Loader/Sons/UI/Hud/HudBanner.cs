// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using Modstoke.Sons.Gameplay;
using TMPro;
using UnityEngine;

namespace Modstoke.Loader
{
    /// <summary>
    /// The milestone banner: a title and a quieter line at the top centre, over a soft veil with the front end's red rule,
    /// arriving with the game's forward sound and the title's split-colour jolt. It is a HUD widget, so menus, dialogs,
    /// photo mode and cutscenes keep it away; a banner waits while the player fights or is anywhere but in the world, and
    /// at most four wait. Nothing is built until the first banner, and text is set once per banner.
    /// </summary>
    internal sealed class HudBanner : IHudWidget
    {
        private const string Id = "modstoke.banner";
        private const int Waiting = 4;
        private const float MinimumSeconds = 1f, MaximumSeconds = 8f, InSeconds = 0.22f, OutSeconds = 0.4f, Rise = 10f;
        private const float TitleSize = 34f, LineSize = 18f, RuleWidth = 72f, Spill = 40f;
        private static readonly LinkedList<BannerSpec> Queue = new();
        private static HudBanner _instance;
        private static bool _registered, _failed;
        private RectTransform _block;
        private CanvasGroup _group;
        private TextMeshProUGUI _title, _line;
        private Glitch _glitch;
        private BannerSpec _shown;
        private float _since, _unit = 1f;
        private bool _showing, _fresh;

        /// <summary>Banners skip the jolt and only fade, as for players who asked for less motion.</summary>
        internal static bool ReduceMotion { get; set; }

        /// <summary>A world closed: what it had waiting, or up, doesn't carry into the next one.</summary>
        internal static void Reset()
        {
            Queue.Clear();
            if (_instance != null) _instance._showing = false;
        }

        internal static bool Post(in BannerSpec spec)
        {
            if (GameBuild.IsDedicatedServer || _failed || string.IsNullOrWhiteSpace(spec.Title)) return false;
            if (!_registered)
            {
                _instance = new HudBanner();
                _registered = HudComposer.Add(Id, _instance);
                if (!_registered)
                {
                    _failed = true;
                    return false;
                }
            }
            var banner = spec with
            {
                Title = spec.Title.Trim(), Line = string.IsNullOrWhiteSpace(spec.Line) ? null : spec.Line.Trim(),
                Seconds = Mathf.Clamp(float.IsFinite(spec.Seconds) ? spec.Seconds : 0f, MinimumSeconds, MaximumSeconds)
            };
            // One still waiting under the same key gives its place to the newer.
            if (banner.Key != null)
                for (var node = Queue.First; node != null; node = node.Next)
                    if (node.Value.Key == banner.Key)
                    {
                        node.Value = banner;
                        return true;
                    }
            if (Queue.Count == Waiting) Queue.RemoveFirst();
            Queue.AddLast(banner);
            return true;
        }

        public HudRegion Region => HudRegion.TopCenter;
        public int Order => 0;

        // Asked every frame the HUD is up: a banner showing stays to its end; the next starts only in calm play.
        public bool WantsVisible(HudContext context, HudProfile profile)
        {
            if (_showing && Time.unscaledTime - _since < _shown.Seconds + OutSeconds) return true;
            _showing = false;
            if (Queue.Count == 0 || context != HudContext.InWorld || Hints.Fighting) return false;
            _shown = Queue.First.Value;
            Queue.RemoveFirst();
            _showing = _fresh = true;
            _since = Time.unscaledTime;
            Narration.Message(_shown.Line == null ? _shown.Title : _shown.Title.TrimEnd('.') + ". " + _shown.Line);
            return true;
        }

        public void Build(HudCanvas canvas)
        {
            _unit = canvas.Unit;
            _block = canvas.Box(canvas.Root, "Banner");
            _block.anchorMin = _block.anchorMax = new Vector2(0.5f, 1f);
            _block.pivot = new Vector2(0.5f, 1f);
            _block.sizeDelta = new Vector2(880f * _unit, 110f * _unit);
            _group = _block.gameObject.AddComponent<CanvasGroup>();
            _group.interactable = false;
            _group.blocksRaycasts = false;
            MenuKit.GlowBehind(_block, Spill * _unit, 0.5f);
            _title = MenuKit.Text(_block, "Title", "", TitleSize * _unit, true, MenuKit.Ink, TextAlignmentOptions.Center);
            _title.rectTransform.Place(0, 1, 1, 1, 0, -54f * _unit, 0, 6f * _unit);
            _title.characterSpacing = 6;
            MenuKit.Fill(MenuKit.Box(_block, "Rule").Place(0.5f, 1, 0.5f, 1, -RuleWidth / 2 * _unit, -(62f * _unit + Math.Max(2f, 2f * _unit)),
                -RuleWidth / 2 * _unit, 62f * _unit), null, MenuKit.Accent);
            _line = MenuKit.Text(_block, "Line", "", LineSize * _unit, false, MenuKit.Muted, TextAlignmentOptions.Center);
            _line.rectTransform.Place(0, 1, 1, 1, 0, -100f * _unit, 0, 70f * _unit);
            _glitch = new Glitch(_title);
            // A rebuild mid-banner (a new screen size) sets the text again.
            _fresh = _showing;
        }

        public void Tick(float deltaTime)
        {
            if (_group == null || !_group) return;
            var t = Time.unscaledTime - _since;
            if (_fresh)
            {
                _fresh = false;
                _title.text = _shown.Title;
                _line.text = _shown.Line ?? "";
                if (t < InSeconds)
                {
                    MenuSound.Play(MenuCue.Forward);
                    // The jolt is stepped by the front end, so without it the title simply fades in.
                    if (!ReduceMotion && FrontEnd.Enabled) _glitch.Pulse(false);
                }
            }
            float alpha, lift;
            if (t < InSeconds)
            {
                var e = Moving.EaseOut(t / InSeconds);
                alpha = e;
                lift = ReduceMotion ? 0f : (1f - e) * Rise;
            }
            else if (t < _shown.Seconds)
            {
                alpha = 1f;
                lift = 0f;
            }
            else
            {
                var o = Mathf.Clamp01((t - _shown.Seconds) / OutSeconds);
                alpha = 1f - o * o;
                lift = 0f;
            }
            if (_group.alpha != alpha) _group.alpha = alpha;
            var y = -lift * _unit;
            if (_block.anchoredPosition.y != y) _block.anchoredPosition = new Vector2(0f, y);
        }

        internal static string Describe() => !_registered ? "no banner yet" : (_instance._showing ? "showing \"" + _instance._shown.Title + "\", " : "")
            + Queue.Count + " waiting";
    }
}
