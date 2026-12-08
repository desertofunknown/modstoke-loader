// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Modstoke.Localization;
using Modstoke.Sons;
using Sons.Save;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace Modstoke.Loader
{
    /// <summary>
    /// The player's single-player saves from inside a world, over the pause menu or after a final death: newest first,
    /// the game being played marked, each row as the title's saved games show it. Loading one asks first, then goes
    /// through the game's own load page, unseen, under the loading screen.
    /// </summary>
    internal sealed class InWorldSavesScreen : FrontScreen
    {
        private const float PanelTop = 120, StripHeight = 143, RowsTop = 22, RowHeight = 78, RowGap = 4, DetailsWidth = 440;
        private const float TagWidth = 170;

        private sealed class Save
        {
            internal uint Id;
            internal string Name = "", Mode = "";
            internal int Days;
            internal DateTime Saved;
            internal bool Read, Unreadable, DidNotLoad;
        }

        private sealed class RowView
        {
            internal RectTransform Rect;
            internal Focusable Focus;
            internal Image Highlight;
            internal RawImage Thumbnail;
            internal TextMeshProUGUI Title, Detail, Tag;
        }

        private readonly Func<uint, GameStateData, bool> _load;
        private readonly List<Save> _saves = new();
        private readonly Queue<Save> _unread = new();
        private readonly Dictionary<uint, Texture2D> _thumbnails = new();
        private RowView[] _rows = Array.Empty<RowView>();
        private Glide _rowMark;
        private TextMeshProUGUI _section, _title, _count, _note, _saveTitle, _saveLine, _saveWhen, _saveTag, _loadLabel;
        private RectTransform _details, _scrollThumb;
        private RawImage _bigThumbnail;
        private float _lineTop;
        private Image _loadFill;
        private Focusable _loadButton;
        private string _currentTag = "", _problem;
        private uint _current;
        private int _top, _selected;
        private float _trackHeight;
        // _chosen once the player has picked a row; until then the selection follows the game being played.
        private bool _built, _listed, _chosen, _loading;

        /// <param name="load">Loads a save through the game's own load page; false when nothing was asked of the game.</param>
        internal InWorldSavesScreen(Func<uint, GameStateData, bool> load) => _load = load;

        /// <summary>Whether there is a single-player save to load, for the choice that opens this screen.</summary>
        internal static bool AnySaves()
        {
            try { return GameMenus.SaveIds(SaveGameType.SinglePlayer).Count > 0; }
            catch (Exception) { return false; }
        }

        protected override void Build()
        {
            _built = false;
            var pad = U(60);
            MenuKit.Backdrop(Root, U(StripHeight - 24), U(110));
            _section = MenuKit.Text(Root, "Section", "", U(14), true, MenuKit.Muted);
            _section.characterSpacing = 32;
            _section.rectTransform.At(pad, U(30), U(700), U(18));
            _title = MenuKit.Text(Root, "Title", "", U(50), true, MenuKit.Ink);
            _title.characterSpacing = 5;
            _title.rectTransform.At(pad, U(39), U(1000), U(80));

            var list = MenuKit.Box(Root, "Saves").Place(0, 0, 1, 1, pad, U(StripHeight), pad + U(DetailsWidth + 40), U(PanelTop));
            MenuKit.Hairline(list, "Top", 0);
            var panelHeight = Root.rect.height - U(StripHeight) - U(PanelTop);
            var visible = Mathf.Clamp(Mathf.FloorToInt((panelHeight - U(RowsTop) - U(46)) / U(RowHeight + RowGap)), 3, 9);
            _rowMark = new Glide(list, false);
            _rows = new RowView[visible];
            for (var i = 0; i < visible; i++) _rows[i] = Row(list, i);
            new Cascade(_rows.Select(row => row.Rect));
            _trackHeight = visible * U(RowHeight + RowGap) - U(RowGap);
            var track = MenuKit.Box(list, "Scroll").AtRight(U(8), U(RowsTop), U(3), _trackHeight);
            _scrollThumb = MenuKit.Box(track, "Thumb");
            MenuKit.Fill(_scrollThumb, null, MenuKit.Rule);
            _note = MenuKit.Text(list, "Note", "", U(15), false, MenuKit.Muted, TextAlignmentOptions.MidlineLeft, true);
            _note.rectTransform.Place(0, 0, 1, 0, U(8), U(12), U(240), -U(34));
            _count = MenuKit.Text(list, "Count", "", U(14), false, MenuKit.Muted, TextAlignmentOptions.MidlineRight);
            _count.rectTransform.Place(1, 0, 1, 0, -U(260), U(12), U(8), -U(34));

            _details = MenuKit.Box(Root, "Details").Place(1, 0, 1, 1, -(pad + U(DetailsWidth)), U(StripHeight), pad, U(PanelTop));
            MenuKit.Hairline(_details, "Top", 0);
            BuildDetails(panelHeight);
            _built = true;
        }

        // The picture shrinks to leave room for the lines under it and the button at the foot, at large menu text.
        private void BuildDetails(float panelHeight)
        {
            var height = Mathf.Max(0f, Mathf.Min(U(DetailsWidth) * 9f / 16f, panelHeight - U(248)));
            var thumb = MenuKit.Box(_details, "Thumbnail").At(0, U(22), height * 16f / 9f, height);
            _bigThumbnail = thumb.gameObject.AddComponent<RawImage>();
            _bigThumbnail.raycastTarget = false;
            var y = U(22) + height + U(16);
            _saveTitle = MenuKit.Text(_details, "Title", "", U(28), true, MenuKit.Ink, TextAlignmentOptions.MidlineLeft, true);
            _saveTitle.rectTransform.Strip(y, U(40), 0, 0);
            _saveLine = MenuKit.Text(_details, "Line", "", U(16), false, MenuKit.Soft, TextAlignmentOptions.MidlineLeft, true);
            _lineTop = y + U(42);
            _saveLine.rectTransform.Strip(_lineTop, U(24), 0, 0);
            _saveWhen = MenuKit.Text(_details, "When", "", U(15), false, MenuKit.Muted);
            _saveWhen.rectTransform.Strip(_lineTop + U(24), U(22), 0, 0);
            _saveTag = MenuKit.Text(_details, "Tag", "", U(13), true, MenuKit.Muted);
            _saveTag.characterSpacing = 14;
            _saveTag.rectTransform.Strip(_lineTop + U(54), U(20), 0, 0);

            var load = MenuKit.Box(_details, "Load").Place(0, 0, 1, 0, 0, U(20), 0, -U(78));
            _loadFill = MenuKit.Fill(load, MenuKit.Brush, MenuKit.Soft);
            _loadLabel = MenuKit.Text(load, "Label", "", U(21), true, MenuKit.Dark, TextAlignmentOptions.Center);
            _loadLabel.characterSpacing = 16;
            _loadLabel.rectTransform.Place(0, 0, 1, 1);
            _loadButton = Add(load, () => Confirm(SelectedSave()), _ => PaintLoad(), enabled: () => Loadable(SelectedSave()));
        }

        private RowView Row(RectTransform list, int slot)
        {
            var rect = MenuKit.Box(list, "Row " + slot).Strip(U(RowsTop + slot * (RowHeight + RowGap)), U(RowHeight), 0, U(16));
            var view = new RowView { Rect = rect };
            // The selected row keeps a faint fill while focus is elsewhere; the focus mark glides over it.
            view.Highlight = MenuKit.Fill(MenuKit.Box(rect, "Selected").Place(0, 0, 1, 1), null, MenuKit.RowSelected);
            var thumb = MenuKit.Box(rect, "Thumbnail").At(U(14), U((RowHeight - 63) / 2), U(112), U(63));
            view.Thumbnail = thumb.gameObject.AddComponent<RawImage>();
            view.Thumbnail.raycastTarget = false;
            view.Title = MenuKit.Text(rect, "Title", "", U(19), true, MenuKit.Ink, TextAlignmentOptions.MidlineLeft, true);
            view.Title.rectTransform.Place(0, 0.5f, 1, 1, U(140), -U(4), U(16), U(8));
            view.Detail = MenuKit.Text(rect, "Detail", "", U(14), false, MenuKit.Muted, TextAlignmentOptions.MidlineLeft, true);
            view.Detail.rectTransform.Place(0, 0, 1, 0.5f, U(140), U(8), U(16), -U(4));
            // The game being played is marked at the row's end, as the lobby marks the player.
            view.Tag = MenuKit.Text(rect, "Tag", "", U(13), true, MenuKit.Muted, TextAlignmentOptions.MidlineRight);
            view.Tag.characterSpacing = 14;
            view.Tag.rectTransform.Place(1, 0.5f, 1, 1, -U(TagWidth), -U(4), U(16), U(8));
            view.Focus = Add(rect, () => ActivateRow(slot), _ => PaintHighlights());
            view.Focus.Mark = _rowMark;
            view.Focus.Flash = Flashing(view.Title);
            return view;
        }

        internal override void Retext()
        {
            var culture = Languages.CultureOf(Languages.Current);
            _section.text = Text["title.singlePlayer"].ToUpper(culture);
            _title.text = Text["loadGame.title"].ToUpper(culture);
            _loadLabel.text = Text["loadGame.load"].ToUpper(culture);
            _currentTag = Text["loadGame.current"].ToUpper(culture);
            Paint();
        }

        internal override void Opened()
        {
            if (!_listed) List();
            FocusSelectedRow();
        }

        internal override void Closed()
        {
            foreach (var texture in _thumbnails.Values)
                if (texture != null && texture) Object.Destroy(texture);
            _thumbnails.Clear();
        }

        internal override IReadOnlyList<PromptSpec> Prompts
        {
            get
            {
                var prompts = new List<PromptSpec> { new(Text["common.back"], "B", "ESC", () => { if (!OnBack()) FrontEnd.Pop(); }) };
                if (Loadable(SelectedSave())) prompts.Add(new PromptSpec(Text["loadGame.load"], "A", "ENTER", null));
                return prompts;
            }
        }

        // From the Load button, Back returns to the list before it leaves the screen.
        internal override bool OnBack()
        {
            if (Focused == null || !ReferenceEquals(Focused, _loadButton)) return false;
            MenuSound.Play(MenuCue.Back);
            FocusSelectedRow();
            return true;
        }

        internal override void Tick()
        {
            // Saves are read a couple per frame, so a long list never stalls the menu.
            var read = false;
            for (var i = 0; i < 2 && _unread.Count > 0; i++)
            {
                ReadSave(_unread.Dequeue());
                read = true;
            }
            if (read) Sort();
            else LoadOneThumbnail();
            // Back here with the world still loaded means the game never started the load.
            if (_loading && !InWorldLoad.Waiting && !LoadingScreen.Covering)
            {
                _loading = false;
                _problem = Text["loadGame.failed"];
                RuntimeEntryPoint.LogSource?.LogWarning("The game did not start loading the save picked in the world.");
                PaintNote();
                PaintLoad();
                FrontEnd.RefreshPrompts();
            }
            if (FrontInput.Scroll != 0 && _saves.Count > _rows.Length)
            {
                _top = Mathf.Clamp(_top - Math.Sign(FrontInput.Scroll), 0, _saves.Count - _rows.Length);
                Paint();
            }
        }

        // A list longer than the screen scrolls when focus reaches its first or last row.
        protected override void Navigate(int dx, int dy)
        {
            _chosen = true;
            var slot = Focused != null ? SlotOf(Focused) : -1;
            if (slot < 0 || dy == 0 || _saves.Count == 0)
            {
                base.Navigate(dx, dy);
                return;
            }
            var index = Mathf.Clamp(_top + slot + dy, 0, _saves.Count - 1);
            if (index == _selected && index == _top + slot) return;
            Select(index);
            FocusSelectedRow();
        }

        // Moving focus with keys or a controller selects; the mouse only highlights until it clicks.
        protected override void FocusChanged(Focusable previous, Focusable current)
        {
            if (FromPointer || current == null) return;
            var slot = SlotOf(current);
            if (slot >= 0 && _top + slot < _saves.Count && _selected != _top + slot) Select(_top + slot);
        }

        private Save SelectedSave() => _selected >= 0 && _selected < _saves.Count ? _saves[_selected] : null;

        private int SlotOf(Focusable item)
        {
            for (var i = 0; i < _rows.Length; i++)
                if (_rows[i] != null && ReferenceEquals(_rows[i].Focus, item)) return i;
            return -1;
        }

        private bool Loadable(Save save) => save is { Read: true } && !_loading && !InWorldLoad.Waiting;

        private void List()
        {
            _listed = true;
            _current = GameOverHost.CurrentSlot;
            try
            {
                foreach (var id in GameMenus.SaveIds(SaveGameType.SinglePlayer))
                {
                    var save = new Save { Id = id };
                    _saves.Add(save);
                    _unread.Enqueue(save);
                }
            }
            catch (Exception error)
            {
                RuntimeEntryPoint.LogSource?.LogWarning("Saved games could not be listed in the world: " + error.Message);
            }
            _selected = Preferred();
        }

        private static void ReadSave(Save save)
        {
            try
            {
                var data = SaveGameManager.GetData<GameStateData>(SaveGameType.SinglePlayer, (int)save.Id);
                if (data == null)
                {
                    save.Unreadable = true;
                    return;
                }
                save.Mode = data.GameType ?? "";
                save.Name = SavedGamesScreen.ChosenName(data.GameName, save.Mode);
                save.Days = data.GameDays;
                // The save's own time, written in the round-trip format.
                if (DateTime.TryParse(data.SaveTime, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var saved))
                    save.Saved = saved.ToLocalTime();
                var folder = SaveHistory.SlotDirectory(SaveGameType.SinglePlayer, save.Id);
                save.DidNotLoad = folder != null && SaveHistory.LoadFailed(folder);
                save.Read = true;
            }
            catch (Exception)
            {
                save.Unreadable = true;
            }
        }

        // Newest first, saves not read yet last. Until the player picks a row the selection follows the game being
        // played, else the newest; afterwards it stays on the save picked.
        private void Sort()
        {
            var selected = SelectedSave();
            _saves.Sort(Newest);
            _selected = !_chosen || selected == null ? Preferred() : _saves.IndexOf(selected);
            if (Focused != null && SlotOf(Focused) >= 0) FocusSelectedRow();
            else Paint();
        }

        private static int Newest(Save a, Save b)
        {
            var order = b.Saved.CompareTo(a.Saved);
            return order != 0 ? order : a.Id.CompareTo(b.Id);
        }

        private int Preferred()
        {
            for (var i = 0; i < _saves.Count; i++)
                if (_saves[i].Id == _current) return i;
            return 0;
        }

        private void Select(int index)
        {
            _selected = index;
            _problem = null;
            PaintHighlights();
            PaintDetails();
            PaintNote();
            FrontEnd.RefreshPrompts();
        }

        private void FocusSelectedRow()
        {
            if (_rows.Length == 0) return;
            if (_saves.Count == 0)
            {
                Paint();
                Focus(null);
                return;
            }
            _selected = Mathf.Clamp(_selected, 0, _saves.Count - 1);
            if (_selected < _top) _top = _selected;
            else if (_selected >= _top + _rows.Length) _top = _selected - _rows.Length + 1;
            Paint();
            Focus(_rows[_selected - _top].Focus);
        }

        // Enter or the controller asks at once; the mouse selects first and asks on a second click.
        private void ActivateRow(int slot)
        {
            var index = _top + slot;
            if (index >= _saves.Count) return;
            _chosen = true;
            if (index != _selected)
            {
                Select(index);
                if (FromPointer) return;
            }
            Confirm(SelectedSave());
        }

        private void Confirm(Save save)
        {
            if (!Loadable(save)) return;
            FrontEnd.Push(new ConfirmScreen("loadGame.confirmTitle", "loadGame.confirmBody", "loadGame.load", "common.cancel",
                () => Load(save), cautious: true));
        }

        private void Load(Save save)
        {
            if (!Loadable(save)) return;
            GameStateData data = null;
            try
            {
                data = SaveGameManager.GetData<GameStateData>(SaveGameType.SinglePlayer, (int)save.Id);
            }
            catch (Exception error)
            {
                RuntimeEntryPoint.LogSource?.LogWarning("Save " + save.Id + " could not be read to load it: " + error.Message);
            }
            _loading = data != null && _load(save.Id, data);
            _problem = _loading ? null : Text["loadGame.failed"];
            PaintNote();
            PaintLoad();
            FrontEnd.RefreshPrompts();
            FrontInput.Pause(0.5f);
        }

        // One thumbnail per frame, for the rows on screen first.
        private void LoadOneThumbnail()
        {
            for (var i = 0; i < _rows.Length; i++)
            {
                var index = _top + i;
                if (index >= _saves.Count) return;
                var save = _saves[index];
                if (_thumbnails.ContainsKey(save.Id)) continue;
                Texture2D texture = null;
                try
                {
                    texture = SaveGameManager.LoadThumbnail(SaveGameType.SinglePlayer, save.Id);
                }
                catch (Exception)
                {
                    // The row keeps its plain box.
                }
                _thumbnails[save.Id] = texture;
                PaintRow(_rows[i], index);
                if (ReferenceEquals(save, SelectedSave())) PaintDetails();
                return;
            }
        }

        private void Paint()
        {
            if (!_built || Root == null || !Root) return;
            for (var i = 0; i < _rows.Length; i++) PaintRow(_rows[i], _top + i);
            PaintHighlights();
            PaintDetails();
            PaintNote();
            _count.text = _saves.Count > 0 ? Text.Count("games.saves", _saves.Count) : "";
            var scrolls = _saves.Count > _rows.Length;
            _scrollThumb.gameObject.SetActive(scrolls);
            if (!scrolls) return;
            var size = _trackHeight * _rows.Length / _saves.Count;
            _scrollThumb.At(0, (_trackHeight - size) * _top / (_saves.Count - _rows.Length), U(3), size);
        }

        private void PaintNote()
        {
            if (!_built) return;
            _note.color = _problem != null ? MenuKit.Red : MenuKit.Muted;
            _note.text = _problem ?? (_unread.Count > 0 ? Text["games.reading"] : _saves.Count == 0 ? Text["games.none"] : "");
        }

        private void PaintRow(RowView view, int index)
        {
            var shown = index < _saves.Count;
            if (view.Rect.gameObject.activeSelf != shown) view.Rect.gameObject.SetActive(shown);
            if (!shown) return;
            var save = _saves[index];
            var texture = _thumbnails.TryGetValue(save.Id, out var loaded) ? loaded : null;
            view.Thumbnail.texture = texture;
            view.Thumbnail.color = texture != null ? Color.white : MenuKit.Cell;
            view.Title.text = TitleOf(save);
            view.Detail.text = Flagged(save, SubtitleOf(save));
            var current = save.Id == _current;
            view.Tag.text = current ? _currentTag : "";
            var title = view.Title.rectTransform;
            title.offsetMax = new Vector2(-U(current ? TagWidth + 16 : 16), title.offsetMax.y);
        }

        private void PaintHighlights()
        {
            if (!_built) return;
            for (var i = 0; i < _rows.Length; i++)
            {
                var view = _rows[i];
                var focused = ReferenceEquals(view.Focus, Focused);
                // The focus plate covers the focused row, its text dark on it; the selection shows only while focus
                // is elsewhere.
                view.Highlight.enabled = _top + i == _selected && !focused;
                view.Title.color = focused ? MenuKit.OnPlate : MenuKit.Ink;
                view.Detail.color = view.Tag.color = focused ? MenuKit.OnPlateSoft : MenuKit.Muted;
                // The small lines thinned to hairlines on the bright plate in linear-light blending.
                MenuKit.PlateFace(view.Title, focused);
                MenuKit.PlateFace(view.Detail, focused);
                MenuKit.PlateFace(view.Tag, focused);
            }
            _rowMark.Follow();
        }

        private void PaintDetails()
        {
            if (!_built) return;
            var save = SelectedSave();
            _details.gameObject.SetActive(save != null);
            if (save == null) return;
            var texture = _thumbnails.TryGetValue(save.Id, out var loaded) ? loaded : null;
            _bigThumbnail.texture = texture;
            _bigThumbnail.color = texture != null ? Color.white : MenuKit.Cell;
            var title = TitleOf(save);
            // Cut only when it is wider than the pane: measured while the pane was hidden, the ellipsis cut
            // "Custom · Day 0" to "Custom…" with room to spare.
            _saveTitle.overflowMode = _saveTitle.GetPreferredValues(title).x > U(DetailsWidth)
                ? TextOverflowModes.Ellipsis : TextOverflowModes.Overflow;
            _saveTitle.text = title;
            // Mode and day stand under a save's own name; a save known by them already has them as its title.
            _saveLine.text = Flagged(save, save.Read && save.Name.Length > 0 ? ModeAndDay(save) : "");
            _saveWhen.text = WhenOf(save);
            _saveTag.text = save.Id == _current ? _currentTag : "";
            var lift = _saveLine.text.Length > 0 ? 0 : U(24);
            _saveWhen.rectTransform.Strip(_lineTop + U(24) - lift, U(22), 0, 0);
            _saveTag.rectTransform.Strip(_lineTop + U(54) - lift, U(20), 0, 0);
            PaintLoad();
        }

        // A save that can't be loaded now (not read yet, unreadable, or a load already asked for) dims the button.
        private void PaintLoad()
        {
            if (!_built) return;
            var usable = Loadable(SelectedSave());
            _loadFill.color = !usable ? MenuKit.Disabled : ReferenceEquals(Focused, _loadButton) ? MenuKit.Ink : MenuKit.Soft;
            _loadLabel.color = usable ? MenuKit.Dark : MenuKit.Faint;
        }

        // As the title's saved games: a save the player named is known by its name, others by mode and day.
        private static string TitleOf(Save save)
        {
            if (save.Unreadable) return Text["games.unreadable"];
            if (!save.Read) return "…";
            return save.Name.Length > 0 ? save.Name : ModeAndDay(save);
        }

        private static string SubtitleOf(Save save)
            => save.Read && save.Name.Length > 0 ? ModeAndDay(save) + " · " + WhenOf(save) : WhenOf(save);

        private static string Flagged(Save save, string text)
            => !save.DidNotLoad ? text : text.Length == 0 ? Text["saves.didNotLoad"] : Text["saves.didNotLoad"] + " · " + text;

        private static string ModeAndDay(Save save)
        {
            var key = "mode." + (save.Mode.Length == 0 ? "" : char.ToLowerInvariant(save.Mode[0]) + save.Mode.Substring(1));
            return Text.Get("games.modeAndDay", ("mode", Text.Has(key) ? Text[key] : save.Mode), ("days", save.Days));
        }

        private static string WhenOf(Save save) => save.Read ? SavedGamesScreen.WhenOf(save.Saved) : "";
    }
}
