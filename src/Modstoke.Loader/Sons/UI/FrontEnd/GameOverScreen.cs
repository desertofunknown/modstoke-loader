// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using Modstoke.Localization;
using Sons.Gameplay.GameSetup;
using TMPro;
using UnityEngine;

namespace Modstoke.Loader
{
    /// <summary>
    /// The game-over screen after a final death, in place of the game's: the game's tip under the title, a column of
    /// choices (load the last save, the list of saves, a new game, leaving for the title or the desktop) and beside it
    /// how long the player survived. Each choice is the game's own, the list of saves in Modstoke's design; a new game
    /// asks first.
    /// </summary>
    internal sealed class GameOverScreen : FrontScreen
    {
        private const float StripHeight = 143, ColumnWidth = 420, EntryHeight = 52, EntryGap = 6, PanelWidth = 440;

        private sealed class Entry
        {
            internal string Key;
            internal Action Run;
            internal Func<bool> Enabled;
            internal Focusable Item;
            internal TextMeshProUGUI Label;
        }

        private readonly List<Entry> _entries = new();
        private readonly List<RectTransform> _rects = new();
        private TextMeshProUGUI _heading, _title, _line, _survivedLabel, _days, _time;
        private float _nextRefresh;

        protected override void Build()
        {
            _entries.Clear();
            _rects.Clear();
            var pad = U(60);
            MenuKit.Backdrop(Root, U(StripHeight - 24), U(110));
            _heading = MenuKit.Text(Root, "Heading", "", U(14), true, MenuKit.Muted);
            _heading.characterSpacing = 32;
            _heading.rectTransform.At(pad, U(30), U(900), U(18));
            _title = MenuKit.Text(Root, "Title", "", U(50), true, MenuKit.Ink, TextAlignmentOptions.MidlineLeft, true);
            _title.characterSpacing = 5;
            _title.rectTransform.At(pad, U(39), U(1100), U(80));
            _line = MenuKit.Text(Root, "Line", "", U(17), false, MenuKit.Soft, TextAlignmentOptions.MidlineLeft, true);
            _line.rectTransform.At(pad, U(112), U(1100), U(26));

            var column = MenuKit.Box(Root, "Choices").Place(0, 0, 0, 1, pad, U(StripHeight), -(pad + U(ColumnWidth)), U(160));
            MenuKit.Hairline(column, "Top", 0);
            var mark = new Glide(column, false);
            // Read once: the check opens the save's file, and nothing saves while this screen stands.
            var hasLast = GameOverHost.TryLastSave(out _, out _);
            AddEntry(column, mark, "gameover.loadLast", GameOverHost.LoadLast, () => hasLast);
            AddEntry(column, mark, "gameover.saves", () => FrontEnd.Push(new InWorldSavesScreen(GameOverHost.LoadSave)));
            AddEntry(column, mark, "gameover.newGame", () => FrontEnd.Push(new ConfirmScreen("gameover.newGameTitle",
                "gameover.newGameBody", "gameover.newGame", "common.cancel", GameOverHost.NewGame, cautious: true)));
            AddEntry(column, mark, "pause.quitTitle", GameOverHost.ExitToTitle);
            AddEntry(column, mark, "pause.quitDesktop", () =>
            {
                // The game leaves through the title, where its quitting work runs, and closes from there.
                FrontEnd.QuitWhenTitleLoads();
                GameOverHost.ExitToTitle();
            });

            var panel = MenuKit.Box(Root, "Survived").Place(1, 0, 1, 1, -(pad + U(PanelWidth)), U(StripHeight), pad, U(160));
            _rects.Add(panel);
            MenuKit.Hairline(panel, "Top", 0);
            _survivedLabel = MenuKit.Text(panel, "Label", "", U(13), true, MenuKit.Muted);
            _survivedLabel.characterSpacing = 28;
            _survivedLabel.rectTransform.Strip(U(16), U(20), 0, 0);
            _days = MenuKit.Text(panel, "Days", "", U(46), true, MenuKit.Ink);
            _days.characterSpacing = 4;
            _days.rectTransform.Strip(U(42), U(58), 0, 0);
            _time = MenuKit.Text(panel, "Time", "", U(20), false, MenuKit.Soft);
            _time.rectTransform.Strip(U(102), U(28), 0, 0);
            new Cascade(_rects);
        }

        private void AddEntry(RectTransform column, Glide mark, string key, Action run, Func<bool> enabled = null)
        {
            var rect = MenuKit.Box(column, key).Strip(U(22 + _entries.Count * (EntryHeight + EntryGap)), U(EntryHeight), 0, 0);
            var entry = new Entry { Key = key, Run = run, Enabled = enabled };
            _rects.Add(rect);
            entry.Label = MenuKit.Text(rect, "Label", "", U(24), true, MenuKit.Soft);
            entry.Label.characterSpacing = 12;
            entry.Label.rectTransform.Place(0, 0, 1, 1, U(20), 0, U(16), 0);
            _entries.Add(entry);
            var item = entry.Item = Add(rect, () => Run(entry),
                focused => entry.Label.color = focused ? MenuKit.OnPlate : Usable(entry) ? MenuKit.Soft : MenuKit.Faint, enabled: enabled);
            item.Mark = mark;
            item.Flash = Flashing(entry.Label);
        }

        private static bool Usable(Entry entry)
        {
            try { return entry.Enabled == null || entry.Enabled(); }
            catch (Exception) { return false; }
        }

        internal override void Tick()
        {
            foreach (var entry in _entries)
                if (entry.Enabled != null && !ReferenceEquals(entry.Item, Focused)) entry.Label.color = Usable(entry) ? MenuKit.Soft : MenuKit.Faint;
            // The game counts the time up for a moment before it settles.
            if (Time.unscaledTime < _nextRefresh) return;
            _nextRefresh = Time.unscaledTime + 0.25f;
            PaintSurvived();
        }

        private void PaintSurvived()
        {
            if (_days == null) return;
            var culture = Languages.CultureOf(Languages.Current);
            if (!GameOverHost.TryReadSurvived(out var survived))
            {
                _days.text = _time.text = "";
                return;
            }
            _days.text = Text.Count("gameover.days", survived.Days).ToUpper(culture);
            _time.text = Text.Get("gameover.time", ("hours", survived.Hours), ("minutes", survived.Minutes));
        }

        internal override void Retext()
        {
            var culture = Languages.CultureOf(Languages.Current);
            var mode = ModeName();
            _heading.text = (Text["title.singlePlayer"] + (mode.Length == 0 ? "" : "  ·  " + mode)).ToUpper(culture);
            _title.text = Text["gameover.title"].ToUpper(culture);
            _line.text = GameOverHost.Tip();
            foreach (var entry in _entries) entry.Label.text = Text[entry.Key].ToUpper(culture);
            _survivedLabel.text = Text["gameover.survived"].ToUpper(culture);
            PaintSurvived();
        }

        internal override void Opened()
        {
            Focus(First());
            RuntimeEntryPoint.LogSource?.LogInfo("Game over: load last save " + GameOverHost.DescribeLastSave() + ".");
        }

        // There is nothing to go back to; Escape and the controller's Back do nothing here.
        internal override bool OnBack() => true;

        internal override bool Blurs => false;

        internal override IReadOnlyList<PromptSpec> Prompts => new[] { new PromptSpec(Text["common.select"], "A", "ENTER", null) };

        private static string ModeName()
        {
            try
            {
                var mode = GameSetupManager.GetMode(Mode.Normal).ToString();
                var key = "mode." + char.ToLowerInvariant(mode[0]) + mode.Substring(1);
                return Text.Has(key) ? Text[key] : mode;
            }
            catch (Exception)
            {
                return "";
            }
        }

        private static void Run(Entry entry)
        {
            try
            {
                entry.Run();
            }
            catch (Exception error)
            {
                RuntimeEntryPoint.LogSource?.LogWarning("The game-over screen could not run " + entry.Key + ": " + error.Message);
            }
        }
    }
}
