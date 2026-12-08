// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using UnityEngine;

namespace Modstoke.Loader
{
    /// <summary>
    /// Photo mode's panel: the settings screen docked at the side over the live world, its tabs for the camera,
    /// lens, look, world, frame and capture, and Take photo at its foot. The interface can be hidden for a clear
    /// view, leaving only the frame's mask; Back first brings it back, then leaves.
    /// </summary>
    internal sealed class PhotoScreen : SettingsScreen
    {
        private const float KeyDelay = 0.25f;
        // Built once and kept between visits, hidden when photo mode closes: building it took 3-6 ms of each opening.
        private static PhotoScreen _kept;
        private PhotoSession _session;
        private (bool Online, string World, bool Sheltered, int Grain) _shape;
        private KeyCode _key = KeyCode.None;
        private float _openedAt;
        private bool _hidden, _busy, _leaving, _reshape;

        private PhotoScreen() : base(0) { }

        internal override bool Kept => true;

        /// <summary>
        /// Sets photo mode up and shows its panel; false, with the reason on the pause screen, when it could not.
        /// <paramref name="fromWorld"/> is the photo key's way in, which leaves straight back to the game.
        /// </summary>
        internal static bool Open(bool fromWorld)
        {
            // Named parts for captures: opening once held its frame for 213 ms.
            PhotoSession session;
            string reason;
            using (Timings.MeasureCapture("Photo.Open.Session")) session = PhotoSession.Begin(fromWorld, out reason);
            if (session == null)
            {
                PauseScreen.Notice(reason);
                MenuSound.Play(MenuCue.Back);
                return false;
            }
            var screen = _kept ??= new PhotoScreen();
            screen.Bind(session);
            session.Screen = screen;
            try
            {
                using (Timings.MeasureCapture("Photo.Open.Screen")) FrontEnd.Push(screen);
                return true;
            }
            catch (Exception error)
            {
                Release();
                session.Fail(error);
                return false;
            }
        }

        /// <summary>
        /// Builds the panel ahead, under the first world's loading screen, on a visit that never opens: its first opening
        /// built it and took 30-34 ms.
        /// </summary>
        internal static void Prepare(PhotoSession standIn)
        {
            var screen = _kept ??= new PhotoScreen();
            screen._session = standIn;
            FrontEnd.Prepare(screen);
        }

        /// <summary>Lets the kept panel go, with the front end or after a fault.</summary>
        internal static void Release()
        {
            var screen = _kept;
            _kept = null;
            if (screen?.Root != null && screen.Root) UnityEngine.Object.Destroy(screen.Root.gameObject);
        }

        // A new visit: the rows read it from now on, and the heading and a tab it shapes differently are made again when
        // it shows.
        private void Bind(PhotoSession session)
        {
            _session = session;
            _hidden = _busy = _leaving = false;
            var shape = PhotoCatalog.Shape(session);
            _reshape = shape.Online != _shape.Online || TabIds[TabIndex] switch
            {
                "world" => shape.World != _shape.World || shape.Sheltered != _shape.Sheltered,
                "look" => shape.Grain != _shape.Grain,
                _ => false
            };
        }

        protected override SettingsLayout Layout => SettingsLayout.Docked;
        protected override IReadOnlyList<string> TabIds => PhotoCatalog.TabIds;

        protected override OptionTab BuildTab(string id)
        {
            _shape = PhotoCatalog.Shape(_session);
            _reshape = false;
            return PhotoCatalog.Tab(id, () => _session);
        }
        // Online is all the heading has room for; the overlay's hint says the world keeps going.
        protected override string Heading => _session.Online ? Text["photo.title"] + "  ·  " + Text["photo.onlineShort"] : Text["photo.title"];
        protected override string TabName(string id) => Text["photo.tab." + id];
        protected override string SectionName(string id) => Text["photo.section." + id];
        protected override string ItemName(OptionRow row) => Text["photo.item." + row.Id + ".name"];
        protected override string ItemAbout(OptionRow row) => Text["photo.item." + row.Id + ".about"];
        protected override string PrimaryLabel => _session.Busy ? Text["photo.developing"] : Text["photo.capture"];
        protected override string Summary => _session.CaptureNote;
        protected override void Primary() => Shoot();
        protected override void RowChanged(OptionRow row) => _session.RowChanged(row.Id);
        protected override void Save() => _session.Settings.SaveCapture();
        // The World tab is empty online and on game builds whose clocks cannot be held; it says which.
        protected override string EmptyText => PhotoCatalog.TabIds[TabIndex] == "world" && _session.World.Unavailable is { } reason
            ? Text[reason]
            : base.EmptyText;

        // The world itself is the backdrop; the game's pause blur fades out instead.
        internal override bool Blurs => false;
        internal override bool ShowsPrompts => !_hidden;
        protected override bool Hidden => _hidden;

        internal override IReadOnlyList<PromptSpec> Prompts => new[]
        {
            new PromptSpec(Text["common.back"], "B", "ESC", Leave),
            new PromptSpec(Text["photo.capture"], "Y", "F2", Shoot),
            new PromptSpec(Text["options.reset"], "X", "DEL", OnAlt1),
            new PromptSpec(Text["photo.hide"], "VIEW", "H", () => SetHidden(true))
        };

        /// <summary>Paints the rows again, after something outside the panel changed a setting.</summary>
        internal void Repaint() => Refresh();

        /// <summary>A photo asked for could not be taken after all; the reason shows over Take photo.</summary>
        internal void Refused(string reason)
        {
            if (!string.IsNullOrEmpty(reason)) Problem(reason);
            MenuSound.Play(MenuCue.Back);
        }

        internal void ToggleHidden() => SetHidden(!_hidden);

        // Take photo plays its own sound, the shutter or a refusal, rather than the menu's step forward.
        internal override void OnAlt2() => Shoot();

        internal override void Opened()
        {
            // Kept from the last visit, the panel shows this one's values, and its heading and rows again where this
            // visit shapes them otherwise.
            if (_reshape)
            {
                Rebuild();
                Retext();
            }
            else Refresh();
            RefreshPrimary();
            base.Opened();
            _openedAt = Time.unscaledTime;
            // Built again at a new screen size, the panel stays hidden if it was.
            if (_hidden && Group != null && Group) Group.alpha = 0f;
            try
            {
                _key = InputBindings.Snapshot().TryGetValue(KeybindIds.PhotoMode, out var bind) && bind.Enabled ? bind.Key : KeyCode.None;
            }
            catch (Exception)
            {
                _key = KeyCode.None;
            }
        }

        internal override void Closed()
        {
            base.Closed();
            _session.EndNow("its screen closed");
        }

        internal override bool OnBack()
        {
            if (_hidden) SetHidden(false);
            else Leave();
            return true;
        }

        // While the interface is hidden only Back (to show it) and Take photo reach the panel.
        protected override bool CaptureInput()
        {
            if (!_hidden) return base.CaptureInput();
            if (FrontInput.Back) SetHidden(false);
            else if (FrontInput.Alt2) Shoot();
            return true;
        }

        internal override void Tick()
        {
            base.Tick();
            if (_session.Ended)
            {
                // Ended from elsewhere (the pause closing, a fault): back to the pause screen, or to play for a visit
                // from the world, which has none under it.
                if (_leaving) return;
                _leaving = true;
                if (_session.FromWorld) Resume();
                else FrontEnd.Pop(true);
                return;
            }
            if (_key != KeyCode.None && Time.unscaledTime - _openedAt > KeyDelay && UnityEngine.Input.GetKeyDown(_key))
            {
                Leave();
                return;
            }
            // A click on a prompt belongs to the prompt, as one on the panel does, and does not turn the camera.
            var overPanel = !_hidden && (FrontEnd.OverPrompt
                || PanelRect != null && RectTransformUtility.RectangleContainsScreenPoint(PanelRect, FrontInput.Pointer, null));
            _session.Tick(_hidden, overPanel, Dragging);
            if (_busy == _session.Busy) return;
            _busy = _session.Busy;
            RefreshPrimary();
        }

        // Back from the pause menu's entry returns to the pause screen; from the photo key it returns to the game.
        private void Leave()
        {
            if (_leaving) return;
            _leaving = true;
            var fromWorld = _session.FromWorld;
            _session.EndNow("closed by the player");
            using (Timings.MeasureCapture("Photo.Close.Sound")) MenuSound.Play(MenuCue.Back);
            if (fromWorld) Resume();
            else FrontEnd.Pop(true);
        }

        // The game's own pause menu closing, named apart in captures from photo mode's own work.
        private static void Resume()
        {
            using (Timings.MeasureCapture("Photo.Resume")) PauseHost.Resume();
        }

        // One photo at a time: while one develops the button already says so, and a press is simply refused.
        private void Shoot()
        {
            if (_session.Ended) return;
            if (_session.Busy) MenuSound.Play(MenuCue.Back);
            else if (_session.Shoot(out var reason)) Problem(null);
            else Refused(reason);
            _busy = _session.Busy;
            RefreshPrimary();
        }

        private void SetHidden(bool hidden)
        {
            if (_hidden == hidden) return;
            _hidden = hidden;
            if (Group != null && Group) Group.alpha = hidden ? 0f : 1f;
            MenuSound.Play(hidden ? MenuCue.Off : MenuCue.On);
        }
    }
}
