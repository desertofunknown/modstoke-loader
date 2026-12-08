// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Linq;
using Modstoke.Localization;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace Modstoke.Loader
{
    /// <summary>One row of a mod's page, read through the mod's callbacks each time it is drawn.</summary>
    internal sealed class ItemRow : OptionRow
    {
        internal ItemRow(string pageId, PageItem item) : base(item.Id)
        {
            Item = item;
            Key = pageId + "/" + item.Id;
            // The names the row's callbacks are logged by are made once: the screen reads the row every second.
            _value = Key + "/value";
            _detail = Key + "/detail";
            HoldKey = Key + "/hold";
            ProgressKey = Key + "/progress";
            Ready = true;
            if (item.When != null)
            {
                var when = Key + "/when";
                When = () => Pages.Call(when, item.When, false);
            }
            if (item.Open != null && !Custom) Open = () => Pages.Call(Key, item.Open);
        }

        private readonly string _value, _detail;

        internal PageItem Item { get; }
        /// <summary>The page and row, for the log when one of the row's callbacks fails.</summary>
        internal string Key { get; }
        internal string HoldKey { get; }
        internal string ProgressKey { get; }
        /// <summary>The screen draws this row's control itself: a progress hairline or a hold bar.</summary>
        internal bool Custom => Item.Progress != null || Item.Hold != null;
        internal override Action Open { get; }
        internal override string Value => Pages.Call(_value, Item.Value, "") ?? "";
        internal override string DefaultValue => "";
        internal override bool IsDefault => true;
        internal override bool ReadOnly => true;
        internal override string Detail => Item.Detail == null ? null : Pages.Call(_detail, Item.Detail, "") ?? "";
        internal override string Monogram => Item.Monogram;
        internal override bool Step(int direction, bool wrap) => false;
        internal override bool Reset() => false;
    }

    /// <summary>
    /// A mod's <see cref="ListDetailPage"/> drawn as the front end's settings screen: its tabs, rows and details column,
    /// with a progress hairline or a hold bar where a row asks for one. Values and facts are read again every second.
    /// </summary>
    internal sealed class PageScreen : SettingsScreen
    {
        private const float RefreshSeconds = 1f;
        private static readonly Color HoldFill = MenuKit.Lifted(0.2f);
        private static readonly Color TrackLine = MenuKit.Faded(0.12f);

        private sealed class Bar
        {
            internal RectTransform Fill;
            internal Image Track, FillImage;
            internal TextMeshProUGUI Value, Label;
        }

        private readonly ListDetailPage _page;
        private readonly string[] _tabIds;
        private readonly Dictionary<string, PageSection> _sections = new();
        private readonly Dictionary<OptionRow, Bar> _bars = new();
        private readonly bool _kept;
        private ItemRow _holding;
        private HoldToConfirm _prompted;
        private PageAction _secondary;
        private float _hold, _nextRefresh;
        private int _revision;
        private bool _awaitRelease, _fresh, _open, _released;

        /// <param name="fromWorld">Opened from the world over the pause menu brought up for it; Back returns to play.</param>
        /// <param name="kept">Built ahead under a loading screen and kept between openings (<see cref="Pages.Prepare"/>).</param>
        internal PageScreen(ListDetailPage page, bool fromWorld, bool kept = false) : base(OpenIndex(page))
        {
            _page = page;
            _tabIds = page.Tabs.Select(tab => tab.Id).ToArray();
            FromWorld = fromWorld;
            _kept = kept;
        }

        internal bool FromWorld { get; private set; }

        internal ListDetailPage Page => _page;

        internal string PageId => _page.Id;

        // Let go of while open, it closes as any other page does.
        internal override bool Kept => _kept && !_released;

        internal bool IsOpen => _open;

        private static int OpenIndex(ListDetailPage page)
            => Math.Max(0, page.Tabs.Select(tab => tab.Id).ToList().IndexOf(page.OpenTab));

        private PageTab Tab(string id) => _page.Tabs.First(tab => tab.Id == id);

        protected override IReadOnlyList<string> TabIds => _tabIds;
        protected override string Heading => Pages.Call(_page.Id + "/heading", _page.Heading, "") ?? "";
        protected override string Title => Pages.Call(_page.Id + "/title", _page.Title, "") ?? "";
        protected override bool CanReset => false;
        // A row closes for good once its choice is made, so focus moves on rather than resting on a dimmed row.
        protected override bool FocusLeavesUnusable => true;

        protected override string EmptyText
        {
            get
            {
                var tab = Tab(TabIds[TabIndex]);
                return tab.Empty == null ? base.EmptyText : Pages.Call(_page.Id + "/" + tab.Id + "/empty", tab.Empty, "") ?? "";
            }
        }

        protected override string TabName(string id) => Pages.Call(_page.Id + "/" + id, Tab(id).Name, id) ?? "";

        protected override string SectionName(string id)
            => _sections.TryGetValue(id, out var section) ? Pages.Call(_page.Id + "/" + id, section.Name, "") ?? "" : "";

        protected override string ItemName(OptionRow row) => row is ItemRow page ? Pages.Call(page.Key, page.Item.Name, "") ?? "" : "";

        protected override string ItemAbout(OptionRow row) => row is ItemRow page ? Pages.Call(page.Key + "/about", page.Item.About, "") ?? "" : "";

        protected override IReadOnlyList<(string Label, string Value)> ItemFacts(OptionRow row)
        {
            if (row is not ItemRow { Item.Facts: not null } page) return null;
            return Pages.Call(page.Key + "/facts", page.Item.Facts, null)?.Select(fact => (fact.Label ?? "", fact.Value ?? "")).ToArray();
        }

        protected override OptionTab BuildTab(string id)
        {
            EndHold();
            _bars.Clear();
            _sections.Clear();
            _revision = Revision(id, 0);
            var sections = new List<OptionSection>();
            foreach (var section in Pages.Call(_page.Id + "/" + id, Tab(id).Build, null) ?? Array.Empty<PageSection>())
            {
                // A section's name is found by its id, so a repeated id would read the first one's.
                if (section == null || !_sections.TryAdd(section.Id, section)) continue;
                sections.Add(new OptionSection(section.Id, section.Items.Select(item => (OptionRow)new ItemRow(_page.Id, item)).ToArray()));
            }
            return new OptionTab(id, sections);
        }

        protected override void Build()
        {
            base.Build();
            _fresh = true;
        }

        /// <summary>A kept page opened again, from the world or over the pause menu.</summary>
        internal PageScreen Reopen(bool fromWorld)
        {
            FromWorld = fromWorld;
            return this;
        }

        // A kept page shows the rows built for it under the loading screen the first time, and builds them again at each
        // later opening, as a tab's rows are. Its values are read again either way.
        internal override void Opened()
        {
            _open = true;
            if (_kept)
            {
                if (!_fresh) ShowTab(OpenIndex(_page));
                _fresh = false;
                Refresh();
            }
            base.Opened();
        }

        internal override void Closed()
        {
            _open = false;
            base.Closed();
        }

        /// <summary>
        /// Under a loading screen: builds a kept page, or its rows again once it has been shown; false when there was nothing to do.
        /// </summary>
        internal bool Warm()
        {
            if (_open) return false;
            if (!CanShowAgain)
            {
                FrontEnd.Prepare(this);
                if (!CanShowAgain) return false;
            }
            else if (_fresh) return false;
            else ShowTab(OpenIndex(_page));
            _fresh = true;
            // A first focus builds the details column's fact lines and runs the rows' details for the first time: 2.9 ms in
            // the frame a prepared page first showed. Focus is let go again, so the page still lands on its row when shown.
            base.Opened();
            Focus(null);
            return true;
        }

        internal void Release()
        {
            _released = true;
            if (!_open && Root != null && Root) UnityEngine.Object.Destroy(Root.gameObject);
        }

        internal override bool OnBack()
        {
            if (!FromWorld) return false;
            MenuSound.Play(MenuCue.Back);
            PauseHost.Resume();
            return true;
        }

        internal override IReadOnlyList<PromptSpec> Prompts
        {
            get
            {
                var prompts = new List<PromptSpec>
                {
                    new(Text[FromWorld ? "pause.resume" : "common.back"], "B", "ESC", () => { if (!OnBack()) FrontEnd.Pop(); })
                };
                if (FocusedRow is ItemRow { Item.Hold: { } hold } row && row.Available)
                    prompts.Add(new PromptSpec(Pages.Call(row.HoldKey, hold.Label, ""), "A", "ENTER", null));
                if (FocusedRow is ItemRow { Item.Secondary: { } secondary } focused)
                    prompts.Add(new PromptSpec(Pages.Call(focused.Key + "/secondary", secondary.Label, ""), "Y", "T", RunSecondary));
                return prompts;
            }
        }

        // The focused row's second action answers the screens' own Y (and F2), and T, which no menu reads otherwise. A page
        // has no main action of its own, so nothing else listens to them here.
        internal override void OnAlt2()
        {
            if (FocusedRow is ItemRow { Item.Secondary: not null }) Sounding(MenuCue.Forward, RunSecondary);
        }

        private void RunSecondary()
        {
            if (FocusedRow is not ItemRow { Item.Secondary: { } secondary } row || !row.Available) return;
            Pages.Call(row.Key + "/secondary", secondary.Run);
            Refresh();
            FrontEnd.RefreshPrompts();
        }

        internal override void Tick()
        {
            base.Tick();
            TickHold();
            if (UnityEngine.Input.GetKeyDown(KeyCode.T) && !FrontInput.Listening && ReferenceEquals(FrontEnd.Top, this)) OnAlt2();
            var now = Time.unscaledTime;
            if (now < _nextRefresh) return;
            _nextRefresh = now + RefreshSeconds;
            // A tab whose rows moved is built again; otherwise only values and facts are read again.
            if (_holding == null && Revision(TabIds[TabIndex], _revision) != _revision) Rebuild();
            else Refresh();
        }

        private int Revision(string tabId, int fallback)
        {
            var tab = Tab(tabId);
            return tab.Revision == null ? fallback : Pages.Call(_page.Id + "/" + tabId + "/revision", tab.Revision, fallback);
        }

        // The confirm prompt names what the focused row's hold does, so it follows focus onto and off such a row.
        protected override void FocusChanged(Focusable previous, Focusable current)
        {
            base.FocusChanged(previous, current);
            var item = (FocusedRow as ItemRow)?.Item;
            if (ReferenceEquals(item?.Hold, _prompted) && ReferenceEquals(item?.Secondary, _secondary)) return;
            _prompted = item?.Hold;
            _secondary = item?.Secondary;
            FrontEnd.RefreshPrompts();
        }

        // A value over a hairline that fills to the row's progress, or a bar that fills while the row is held.
        protected override bool BuildControl(OptionRow row, RectTransform control)
        {
            if (row is not ItemRow { Custom: true } page) return false;
            var bar = new Bar();
            if (page.Item.Hold != null)
            {
                MenuKit.Fill(MenuKit.Box(control, "Field").Place(0, 0, 1, 1, 0, U(6), 0, U(6)), null, MenuKit.Field);
                bar.Fill = MenuKit.Box(control, "Hold").Place(0, 0, 0, 1, 0, U(6), 0, U(6));
                bar.FillImage = MenuKit.Fill(bar.Fill, null, HoldFill);
                bar.Label = MenuKit.Text(control, "Label", "", U(14), true, MenuKit.Muted, TextAlignmentOptions.Center, true);
                bar.Label.characterSpacing = 12;
                bar.Label.rectTransform.Place(0, 0, 1, 1);
            }
            else
            {
                bar.Value = MenuKit.Text(control, "Value", "", U(17), true, MenuKit.Ink, TextAlignmentOptions.MidlineRight, true);
                bar.Value.rectTransform.Place(0, 0, 1, 1, 0, U(5), U(14), 0);
                // A thin line under a thicker fill, so an empty bar never reads as a full one.
                var band = Mathf.Max(3f, U(3));
                var line = Mathf.Max(1f, U(1));
                var track = MenuKit.Box(control, "Track").Place(0, 0, 1, 0, U(8), U(6), U(14), -(U(6) + band));
                bar.Track = MenuKit.Fill(MenuKit.Box(track, "Line").Place(0, 0.5f, 1, 0.5f, 0, -line / 2, 0, -line / 2), null, TrackLine);
                bar.Fill = MenuKit.Box(track, "Fill").Place(0, 0, 0, 1);
                bar.FillImage = MenuKit.Fill(bar.Fill, null, MenuKit.Soft);
            }
            _bars[row] = bar;
            return true;
        }

        protected override void PaintControl(OptionRow row, bool plate, bool available)
        {
            if (!_bars.TryGetValue(row, out var bar)) return;
            var page = (ItemRow)row;
            if (bar.Label != null)
            {
                bar.Label.text = (Pages.Call(page.HoldKey, page.Item.Hold.Label, "") ?? "").ToUpper(Languages.CultureOf(Languages.Current));
                bar.Label.color = !available ? MenuKit.Faint : plate ? MenuKit.OnPlate : ReferenceEquals(_holding, row) ? MenuKit.Ink : MenuKit.Muted;
                bar.FillImage.color = plate ? MenuKit.OnPlateTrack : HoldFill;
                PaintHold(row, bar);
                return;
            }
            bar.Value.text = row.Value;
            bar.Value.color = !available ? MenuKit.Faint : plate ? MenuKit.OnPlate : MenuKit.Ink;
            MenuKit.PlateFace(bar.Value, plate);
            var progress = Pages.Call(page.ProgressKey, page.Item.Progress, 0f);
            bar.Fill.anchorMax = new Vector2(float.IsFinite(progress) ? Mathf.Clamp01(progress) : 0f, 1);
            bar.Track.color = plate ? MenuKit.OnPlateMuted : TrackLine;
            bar.FillImage.color = plate ? MenuKit.OnPlate : available ? MenuKit.Ink : MenuKit.Faint;
        }

        // A held row starts filling its bar; a row with a control of its own that opens something opens it here.
        protected override bool ActivateControl(OptionRow row)
        {
            if (row is not ItemRow { Custom: true } page) return false;
            if (page.Item.Hold == null)
            {
                if (page.Item.Open != null) Pages.Call(page.Key, page.Item.Open);
                return true;
            }
            if (_awaitRelease || !row.Available) return true;
            _holding = page;
            _hold = 0;
            MenuSound.Play(MenuCue.Move);
            return true;
        }

        // The confirm button, Enter or the mouse held on the row fills its bar; letting go or moving off cancels, and a
        // full bar confirms once, after which the button must be let go before another hold starts.
        private void TickHold()
        {
            var held = FrontInput.ConfirmHeld || FrontInput.Held;
            if (!held) _awaitRelease = false;
            if (_holding == null) return;
            if (!held || !ReferenceEquals(FocusedRow, _holding) || !_holding.Available)
            {
                EndHold();
                return;
            }
            _hold += Time.unscaledDeltaTime / HoldToConfirm.Seconds;
            if (_bars.TryGetValue(_holding, out var bar)) PaintHold(_holding, bar);
            if (_hold < 1f) return;
            var row = _holding;
            EndHold();
            _awaitRelease = true;
            MenuSound.Play(MenuCue.Activate);
            Pages.Call(row.HoldKey, row.Item.Hold.Confirmed);
            Refresh();
        }

        private void EndHold()
        {
            var row = _holding;
            _holding = null;
            _hold = 0;
            if (row != null && _bars.TryGetValue(row, out var bar)) PaintHold(row, bar);
        }

        private void PaintHold(OptionRow row, Bar bar)
            => bar.Fill.anchorMax = new Vector2(ReferenceEquals(_holding, row) ? Mathf.Clamp01(_hold) : 0f, 1);
    }
}
