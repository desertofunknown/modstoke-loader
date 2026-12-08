// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Linq;
using Modstoke.Sons;
using UnityEngine;

namespace Modstoke.Loader
{
    /// <summary>A tab of the Survivor hub, added by the mod that owns its page.</summary>
    public sealed class HubTab
    {
        /// <param name="order">Where the tab stands in the hub's list, lowest first.</param>
        /// <param name="build">Makes the tab's page each time it opens.</param>
        public HubTab(string id, Func<string> title, int order, Func<ListDetailPage> build)
        {
            if (string.IsNullOrWhiteSpace(id)) throw new ArgumentException("A tab needs an id.", nameof(id));
            Id = id;
            Title = title ?? throw new ArgumentNullException(nameof(title));
            Order = order;
            Build = build ?? throw new ArgumentNullException(nameof(build));
        }

        public string Id { get; }
        public Func<string> Title { get; }
        public int Order { get; }
        public Func<ListDetailPage> Build { get; }
        /// <summary>Whether the tab shows now, as only while its mod has something for this player; null for always.</summary>
        public Func<bool> Visible { get; init; }
        /// <summary>What the tab holds, in the hub's details column while it has focus.</summary>
        public Func<string> About { get; init; }
        /// <summary>A short summary of the tab's page for the hub's details column.</summary>
        public Func<IReadOnlyList<PageFact>> Facts { get; init; }
    }

    /// <summary>
    /// The Survivor hub: one place for the survivor's own pages, such as their character, journal and body, opened from
    /// Pause > Survivor or its key in the world (J; none on a controller, where the pause menu leads to it). Mods add its
    /// tabs, and each tab opens as a page of its own. The hub shows only while a tab does.
    /// </summary>
    public static class SurvivorHub
    {
        /// <summary>The hub's keybind, which a player can rebind on the Keys and buttons screen.</summary>
        public const string KeybindId = "openacai.survivor.toggle";
        private static readonly object Sync = new();
        private static readonly List<HubTab> Tabs = new();
        private static string _lastTab;
        private static bool _keyed;

        /// <summary>Adds a tab; false when one with this id is already there, or on a dedicated server.</summary>
        /// <param name="tab">Its id is unique across mods; start it with the mod's id.</param>
        /// <remarks>A hub already open lists the tab once it is opened again.</remarks>
        public static bool TryRegisterTab(HubTab tab)
        {
            if (tab == null) throw new ArgumentNullException(nameof(tab));
            if (GameBuild.IsDedicatedServer) return false;
            lock (Sync)
            {
                if (Tabs.Any(existing => existing.Id == tab.Id)) return false;
                Tabs.Add(tab);
            }
            // The key exists from the first tab on, so a game without hub pages keeps J free and lists nothing for it.
            if (!_keyed)
                _keyed = InputBindings.TryRegisterKeybind(KeybindId, "Survivor hub", "Modstoke Loader", KeyCode.J, PadBinding.None,
                        InputContexts.InWorld, false, "Open the Survivor hub from the world, or close it again.")
                    || InputBindings.Snapshot().ContainsKey(KeybindId);
            return true;
        }

        public static bool TryRemoveTab(string id)
        {
            lock (Sync) return Tabs.RemoveAll(tab => tab.Id == id) > 0;
        }

        /// <summary>Makes the hub's key open this tab's page next, as when a mod's toast names the key as the way to it.</summary>
        public static void Prefer(string tabId) => _lastTab = tabId;

        /// <summary>
        /// Opens the hub over the pause menu, or from the world over the pause menu brought up for it; with a tab id, that
        /// tab's page opens on top. False where the hub can't open now, as in a cutscene, or for a tab that isn't showing.
        /// </summary>
        /// <remarks>Game thread only.</remarks>
        public static bool Open(string tabId = null)
        {
            HubTab tab = null;
            if (tabId != null && (tab = Visible().FirstOrDefault(candidate => candidate.Id == tabId)) == null) return false;
            return FrontEnd.OverPauseMenu(fromWorld =>
            {
                FrontEnd.Push(new HubScreen(fromWorld));
                global::Modstoke.Sons.Gameplay.GameplayEvents.Publish(new() { Kind = global::Modstoke.Sons.Gameplay.GameplayEventKind.Custom, Key = "hub.opened" });
                if (tab != null) OpenTab(tab);
            });
        }

        /// <summary>Whether any tab shows now, for the pause menu's entry.</summary>
        internal static bool Any => Visible().Count > 0;

        /// <summary>The tabs showing now, in order.</summary>
        internal static IReadOnlyList<HubTab> Visible()
        {
            HubTab[] tabs;
            lock (Sync) tabs = Tabs.ToArray();
            return tabs.Where(tab => tab.Visible == null || Pages.Call(tab.Id + "/visible", tab.Visible, false))
                .OrderBy(tab => tab.Order).ThenBy(tab => tab.Id, StringComparer.Ordinal).ToArray();
        }

        internal static void OpenTab(HubTab tab)
        {
            var page = Pages.Call(tab.Id + "/build", tab.Build, null);
            if (page == null) return;
            _lastTab = tab.Id;
            FrontEnd.Push(new PageScreen(page, false));
        }

        /// <summary>
        /// The hub's key: from the world it opens the hub on the tab last opened, and while the hub or one of its pages is
        /// on top it closes them again.
        /// </summary>
        internal static void PollKey()
        {
            if (!_keyed || !InputBindings.IsPressed(KeybindId)) return;
            if (ConsoleOverlay.IsVisible || MenuController.IsVisible) return;
            var hub = FrontEnd.Showing<HubScreen>();
            var top = FrontEnd.Top;
            if (hub != null)
            {
                // Only over the hub's own screens, so the letter typed into another screen's text field stays a letter.
                if (top is not (HubScreen or PageScreen)) return;
                MenuSound.Play(MenuCue.Back);
                if (hub.FromWorld) PauseHost.Resume();
                else FrontEnd.Close(hub);
                return;
            }
            if (top is not (null or PauseScreen)) return;
            var tabs = Visible();
            if (tabs.Count == 0) return;
            var tab = tabs.FirstOrDefault(candidate => candidate.Id == _lastTab) ?? tabs[0];
            if (Open(tab.Id)) MenuSound.Play(MenuCue.Forward);
        }
    }

    /// <summary>One of the hub's tabs as a row of its list.</summary>
    internal sealed class HubRow : OptionRow
    {
        internal HubRow(HubTab tab) : base(tab.Id)
        {
            Tab = tab;
            Ready = true;
        }

        internal HubTab Tab { get; }
        internal override Action Open => () => SurvivorHub.OpenTab(Tab);
        internal override string Value => Text["options.open"];
        internal override string DefaultValue => "";
        internal override bool IsDefault => true;
        internal override bool Step(int direction, bool wrap) => false;
        internal override bool Reset() => false;
    }

    /// <summary>
    /// The hub's first screen: the survivor's pages in a list, with what each holds beside it. Opened from the world, Back
    /// returns to play.
    /// </summary>
    internal sealed class HubScreen : SettingsScreen
    {
        private static readonly string[] Ids = { "survivor" };

        internal HubScreen(bool fromWorld) => FromWorld = fromWorld;

        internal bool FromWorld { get; }

        protected override IReadOnlyList<string> TabIds => Ids;

        protected override string Heading
            => EnvironmentReads.TryReadClock(out var clock, out _) ? Text.Get("pause.day", ("day", clock.EffectiveTime.Days)) : "";

        protected override string Title => Text["survivor.title"];
        protected override bool CanReset => false;
        protected override string EmptyText => Text["survivor.empty"];
        protected override string TabName(string id) => Text["survivor.title"];
        protected override string SectionName(string id) => Text["survivor.section"];
        protected override string ItemName(OptionRow row) => row is HubRow hub ? Pages.Call(hub.Tab.Id + "/title", hub.Tab.Title, hub.Tab.Id) ?? "" : "";
        protected override string ItemAbout(OptionRow row) => row is HubRow hub ? Pages.Call(hub.Tab.Id + "/about", hub.Tab.About, "") ?? "" : "";

        protected override IReadOnlyList<(string Label, string Value)> ItemFacts(OptionRow row)
        {
            if (row is not HubRow { Tab.Facts: not null } hub) return null;
            return Pages.Call(hub.Tab.Id + "/facts", hub.Tab.Facts, null)?.Select(fact => (fact.Label ?? "", fact.Value ?? "")).ToArray();
        }

        protected override OptionTab BuildTab(string id)
            => new(id, new[] { new OptionSection("pages", SurvivorHub.Visible().Select(tab => (OptionRow)new HubRow(tab)).ToArray()) });

        internal override bool OnBack()
        {
            if (!FromWorld) return false;
            MenuSound.Play(MenuCue.Back);
            PauseHost.Resume();
            return true;
        }

        internal override IReadOnlyList<PromptSpec> Prompts => new[]
        {
            new PromptSpec(Text[FromWorld ? "pause.resume" : "common.back"], "B", "ESC", () => { if (!OnBack()) FrontEnd.Pop(); }),
            new PromptSpec(Text["common.select"], "A", "ENTER", null)
        };
    }
}
