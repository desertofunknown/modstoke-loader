// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Linq;

namespace Modstoke.Loader
{
    /// <summary>
    /// A full-screen page in the front end's own layout: tabs along the top, rows under section headings, and beside them
    /// a column naming the focused row, with a table of facts and what the row means.
    /// </summary>
    /// <remarks>
    /// Every text is read each time it is drawn, so it follows the player's language and live values. Callbacks run on the
    /// game thread; one that throws is logged once and its row carries on blank.
    /// </remarks>
    public sealed class ListDetailPage
    {
        public ListDetailPage(string id, Func<string> title, IReadOnlyList<PageTab> tabs)
        {
            if (string.IsNullOrWhiteSpace(id)) throw new ArgumentException("A page needs an id.", nameof(id));
            if (tabs == null || tabs.Count == 0 || tabs.Any(tab => tab == null)) throw new ArgumentException("A page needs its tabs.", nameof(tabs));
            if (tabs.Select(tab => tab.Id).Distinct(StringComparer.Ordinal).Count() != tabs.Count)
                throw new ArgumentException("Tab ids repeat within the page.", nameof(tabs));
            Id = id;
            Title = title ?? throw new ArgumentNullException(nameof(title));
            Tabs = tabs.ToArray();
        }

        public string Id { get; }
        public Func<string> Title { get; }
        public IReadOnlyList<PageTab> Tabs { get; }
        /// <summary>The small line over the title, such as where the page belongs; null for none.</summary>
        public Func<string> Heading { get; init; }
        /// <summary>The tab the page opens on; null for the first.</summary>
        public string OpenTab { get; init; }
    }

    /// <summary>One tab of a page. Its rows are built each time the tab opens.</summary>
    public sealed class PageTab
    {
        public PageTab(string id, Func<string> name, Func<IReadOnlyList<PageSection>> build)
        {
            if (string.IsNullOrWhiteSpace(id)) throw new ArgumentException("A tab needs an id.", nameof(id));
            Id = id;
            Name = name ?? throw new ArgumentNullException(nameof(name));
            Build = build ?? throw new ArgumentNullException(nameof(build));
        }

        public string Id { get; }
        public Func<string> Name { get; }
        public Func<IReadOnlyList<PageSection>> Build { get; }
        /// <summary>What the tab says while it has no rows; null for the front end's own line.</summary>
        public Func<string> Empty { get; init; }
        /// <summary>
        /// A number that changes when the open tab's rows should be built again, as when an entry moves to another section;
        /// read once a second, and focus stays on the row it was on. Null when the rows only change between openings.
        /// </summary>
        public Func<int> Revision { get; init; }
    }

    /// <summary>Rows under one heading. An empty section is left out.</summary>
    public sealed class PageSection
    {
        public PageSection(string id, Func<string> name, IReadOnlyList<PageItem> items)
        {
            if (string.IsNullOrWhiteSpace(id)) throw new ArgumentException("A section needs an id.", nameof(id));
            Id = id;
            Name = name ?? throw new ArgumentNullException(nameof(name));
            Items = items?.Where(item => item != null).ToArray() ?? Array.Empty<PageItem>();
        }

        public string Id { get; }
        public Func<string> Name { get; }
        public IReadOnlyList<PageItem> Items { get; }
    }

    /// <summary>One row: a thing to read about, a value to watch, or something to open or confirm.</summary>
    public sealed class PageItem
    {
        public PageItem(string id, Func<string> name)
        {
            if (string.IsNullOrWhiteSpace(id)) throw new ArgumentException("A row needs an id.", nameof(id));
            Id = id;
            Name = name ?? throw new ArgumentNullException(nameof(name));
        }

        public string Id { get; }
        public Func<string> Name { get; }
        /// <summary>The value at the row's right end.</summary>
        public Func<string> Value { get; init; }
        /// <summary>A quieter second line under the name; the row is drawn taller for it.</summary>
        public Func<string> Detail { get; init; }
        /// <summary>From 0 to 1: a hairline under the value fills to it, as progress toward the next level.</summary>
        public Func<float> Progress { get; init; }
        /// <summary>Up to two letters on a small tile at the row's start, for a thing with no picture.</summary>
        public string Monogram { get; init; }
        /// <summary>What the row means, under the facts in the details column.</summary>
        public Func<string> About { get; init; }
        /// <summary>A ruled table under the row's name in the details column; values may carry color tags.</summary>
        public Func<IReadOnlyList<PageFact>> Facts { get; init; }
        /// <summary>Runs on a click or the confirm button, as opening a page of its own.</summary>
        public Action Open { get; init; }
        /// <summary>A choice that is held to confirm rather than pressed; it takes the place of <see cref="Open"/>.</summary>
        public HoldToConfirm Hold { get; init; }
        /// <summary>When the row can be used; otherwise it stays in view, dimmed, and focus passes over it. Null for always.</summary>
        public Func<bool> When { get; init; }
        /// <summary>A second thing the focused row does, as tracking an objective: Y on a controller, T on a keyboard.</summary>
        public PageAction Secondary { get; init; }
    }

    /// <summary>A row's second action, named in the prompts while the row has focus.</summary>
    public sealed class PageAction
    {
        public PageAction(Func<string> label, Action run)
        {
            Label = label ?? throw new ArgumentNullException(nameof(label));
            Run = run ?? throw new ArgumentNullException(nameof(run));
        }

        /// <summary>What the prompt says, read each time it is drawn, such as "Track" or "Untrack".</summary>
        public Func<string> Label { get; }
        public Action Run { get; }
    }

    /// <summary>A line of an item's fact table.</summary>
    public readonly record struct PageFact(string Label, string Value);

    /// <summary>
    /// A choice that can't be undone: the confirm button, Enter or the mouse is held while a bar fills, and letting go early
    /// cancels it, as deleting a save does.
    /// </summary>
    public sealed class HoldToConfirm
    {
        /// <summary>How long the hold takes.</summary>
        public const float Seconds = 1.1f;

        public HoldToConfirm(Func<string> label, Action confirmed)
        {
            Label = label ?? throw new ArgumentNullException(nameof(label));
            Confirmed = confirmed ?? throw new ArgumentNullException(nameof(confirmed));
        }

        /// <summary>What the bar says, such as "Hold to choose".</summary>
        public Func<string> Label { get; }
        public Action Confirmed { get; }
    }

    /// <summary>Opens mods' pages in the front end.</summary>
    public static class Pages
    {
        private static readonly HashSet<string> Faulted = new();
        private static readonly List<PageScreen> Prepared = new();

        /// <summary>
        /// Opens a page over the pause menu, or from the world over the pause menu brought up for it, as the Mods key
        /// does; Back then returns to play. False where neither can happen now, as in a cutscene or with Modstoke's menus off.
        /// </summary>
        /// <remarks>Game thread only.</remarks>
        public static bool Open(ListDetailPage page)
        {
            if (page == null) throw new ArgumentNullException(nameof(page));
            var kept = Prepared.Find(screen => ReferenceEquals(screen.Page, page) && !screen.IsOpen);
            // Back from a page opened from the world returns to play, so the pause screen is not built under it.
            return FrontEnd.OverPauseMenu(fromWorld => FrontEnd.Push(kept?.Reopen(fromWorld) ?? new PageScreen(page, fromWorld)), alone: true);
        }

        /// <summary>
        /// Builds a page ahead, hidden, under the next loading screen, so that its first opening in a world only shows it:
        /// for a page that opens itself in play. <see cref="Open"/> with the same page shows what was built.
        /// </summary>
        /// <remarks>
        /// Game thread only. The page is kept, and built again under each loading screen after it was shown, until
        /// <see cref="Release"/> lets it go; call that as the mod stops. A page with the id of one prepared before takes its
        /// place.
        /// </remarks>
        public static void Prepare(ListDetailPage page)
        {
            if (page == null) throw new ArgumentNullException(nameof(page));
            if (GameBuild.IsDedicatedServer || Prepared.Exists(screen => ReferenceEquals(screen.Page, page))) return;
            var index = Prepared.FindIndex(screen => screen.PageId == page.Id);
            if (index >= 0)
            {
                Prepared[index].Release();
                Prepared.RemoveAt(index);
            }
            Prepared.Add(new PageScreen(page, false, kept: true));
        }

        /// <summary>Lets go of a page <see cref="Prepare"/> built; one open now goes when it closes.</summary>
        /// <remarks>Game thread only. Nothing happens for a page that was not prepared.</remarks>
        public static void Release(ListDetailPage page)
        {
            var index = Prepared.FindIndex(screen => ReferenceEquals(screen.Page, page));
            if (index < 0) return;
            Prepared[index].Release();
            Prepared.RemoveAt(index);
        }

        // Under a loading screen, one page a frame.
        internal static void Warm()
        {
            foreach (var screen in Prepared)
                if (screen.Warm()) return;
        }

        /// <summary>
        /// Closes the page with this id while it is the screen in front, the way Back does, so one opened from the world
        /// returns to play. False when it isn't in front.
        /// </summary>
        /// <remarks>Game thread only.</remarks>
        public static bool Close(string id)
        {
            if (FrontEnd.Top is not PageScreen screen || screen.PageId != id) return false;
            if (!screen.OnBack()) FrontEnd.Pop();
            return true;
        }

        // A mod's callbacks are its own code: a throw is logged once per row and the row reads blank.
        internal static T Call<T>(string id, Func<T> read, T fallback)
        {
            if (read == null) return fallback;
            try { return read(); }
            catch (Exception error)
            {
                Fault(id, error);
                return fallback;
            }
        }

        internal static void Call(string id, Action action)
        {
            try { action(); }
            catch (Exception error) { Fault(id, error); }
        }

        private static void Fault(string id, Exception error)
        {
            if (!Faulted.Add(id)) return;
            RuntimeEntryPoint.LogSource?.LogWarning("Pages: \"" + id + "\" failed in its mod: " + error);
        }
    }
}
