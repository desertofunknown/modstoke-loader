// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Globalization;
using Modstoke.Sons;
using Modstoke.Sons.Combat;
using Modstoke.Sons.Gameplay;
using Sons.Gui;
using TheForest.Items.Inventory;
using TheForest.Utils;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Modstoke.Loader
{
    /// <summary>
    /// Lays mods' HUD widgets out by region on one overlay canvas and hides them all wherever the HUD should be out of
    /// the way: photo mode, menus, dialogs, the inventory, cutscenes, and while the game's own HUD is off. A widget is
    /// built the first time it would show, and nothing runs while none is registered. Game thread only.
    /// </summary>
    internal static class HudComposer
    {
        // Under the toasts' 120, so a toast passing over a widget stays readable, and under the front end's 4500.
        private const int SortingOrder = 110;
        // The reads that call into the game, as the HUD canvas and the inventory view, are refreshed this often.
        private const float SlowSeconds = 0.1f, DialogSeconds = 0.25f, MeasureSeconds = 0.5f, FadeInSeconds = 0.15f;
        // The toasts' foot in the opposite corner, and the weapon corner's room from the dial, in design units.
        private const float ToastFoot = 112f, WeaponGap = 28f;
        private static readonly List<Slot> Slots = new();
        private static readonly RectTransform[] Regions = new RectTransform[(int)HudRegion.Weapon + 1];
        private static GameObject _canvas;
        private static RectTransform _root;
        private static CanvasGroup _fade;
        private static HudContext _context = HudContext.Hidden, _play = HudContext.Hidden;
        private static int _contextFrame = -1, _playFrame = -1;
        // Hidden for a reason other than the player turning the HUD off.
        private static bool _playHidden = true;
        private static float _unit, _last, _nextSlow, _nextDialog, _nextMeasure;
        private static int _width, _height;
        private static Vector2 _statusRow = new(float.NaN, 0f);
        private static float _weaponRow = float.NaN;
        private static bool _hidden = true, _cutscene, _inventory, _vehicle, _dialog, _menuList, _failed, _contrast;
        private static string _hiddenBy = "no world";

        private sealed class Slot(string id, IHudWidget widget)
        {
            internal readonly string Id = id;
            // Each widget's step is a scope of its own in captures.
            internal readonly string Scope = "Sons.Hud." + id;
            internal readonly IHudWidget Widget = widget;
            internal readonly HudRegion Region = widget.Region;
            internal readonly int Order = widget.Order;
            internal RectTransform Root;
            internal bool Shown, Warmed;
        }

        internal static HudProfile Profile { get; set; } = HudProfile.Field;

        /// <summary>Read once a frame, by the composer's tick or by the first mod that asks.</summary>
        internal static HudContext Context
        {
            get
            {
                if (_contextFrame == Time.frameCount) return _context;
                _contextFrame = Time.frameCount;
                return _context = Read(Time.unscaledTime, false);
            }
        }

        /// <summary>
        /// The context play is in, as <see cref="Context"/> but going on as usual while the player has the HUD turned off:
        /// what controls answer depends on what the player is doing, not on what the HUD shows.
        /// </summary>
        internal static HudContext PlayContext
        {
            get
            {
                if (_playFrame == Time.frameCount) return _play;
                _playFrame = Time.frameCount;
                return _play = Read(Time.unscaledTime, true);
            }
        }

        internal static bool Add(string id, IHudWidget widget)
        {
            if (GameBuild.IsDedicatedServer || _failed || Find(id) != null) return false;
            var slot = new Slot(id, widget);
            var index = Slots.FindIndex(other => other.Region == slot.Region && other.Order > slot.Order);
            Slots.Insert(index < 0 ? Slots.Count : index, slot);
            return true;
        }

        internal static bool Remove(string id)
        {
            var slot = Find(id);
            if (slot == null) return false;
            Slots.Remove(slot);
            HudVitals.Release(id);
            Destroy(slot);
            return true;
        }

        /// <summary>Runs every frame; returns at once while no widget is registered.</summary>
        internal static void Tick()
        {
            HudVitals.Apply();
            if (Slots.Count == 0 || _failed) return;
            try { Step(); }
            catch (Exception error)
            {
                // Reading the game's state or laying out the canvas failed, which no widget can fix: the HUD stops here,
                // and the game's dial comes back for any widget that drew the vitals in its place.
                _failed = true;
                HudVitals.ReleaseAll();
                if (_canvas != null && _canvas) Object.Destroy(_canvas);
                RuntimeEntryPoint.LogSource?.LogWarning("HUD: mods' widgets stopped: " + error);
            }
        }

        private static void Step()
        {
            var now = Time.unscaledTime;
            var dt = Math.Min(now - _last, 0.1f);
            _last = now;
            HudContext context;
            using (Timings.MeasureCapture("Sons.Hud.Read")) context = Context;
            if (context > HudContext.Vehicle || !MenuKit.FontsReady)
            {
                if (_root != null && _root && _root.gameObject.activeSelf) _root.gameObject.SetActive(false);
                return;
            }
            var root = Root();
            if (!root.gameObject.activeSelf)
            {
                root.gameObject.SetActive(true);
                _fade.alpha = 0f;
            }
            if (_fade.alpha < 1f) _fade.alpha = Mathf.Min(1f, _fade.alpha + dt / FadeInSeconds);
            if (now >= _nextMeasure)
            {
                _nextMeasure = now + MeasureSeconds;
                Measure();
            }
            // Backwards, so a faulted widget can leave the list mid-loop; a widget's own calls may add or remove others.
            for (var i = Slots.Count - 1; i >= 0; i--)
            {
                if (i >= Slots.Count) continue;
                var slot = Slots[i];
                using var capture = Timings.MeasureCapture(slot.Scope);
                try
                {
                    var wanted = slot.Widget.WantsVisible(context, Profile);
                    if (wanted != slot.Shown)
                    {
                        slot.Shown = wanted;
                        if (slot.Root != null) slot.Root.gameObject.SetActive(wanted);
                    }
                    if (!wanted) continue;
                    if (slot.Root == null)
                        using (Timings.MeasureCapture("Sons.Hud.Build")) Build(slot);
                    slot.Widget.Tick(dt);
                }
                catch (Exception error)
                {
                    Fault(slot, error);
                }
            }
        }

        /// <summary>
        /// Builds one widget that has none yet, hidden, as while the loading screen covers the world, so the first time it
        /// shows costs nothing; false once each has had its turn. One that can't be built yet is built when it first shows.
        /// </summary>
        internal static bool Prewarm()
        {
            if (Slots.Count == 0 || _failed || !MenuKit.FontsReady) return false;
            foreach (var slot in Slots)
            {
                if (slot.Root != null || slot.Warmed) continue;
                slot.Warmed = true;
                Root();
                try { Build(slot); }
                catch (Exception)
                {
                    Destroy(slot);
                }
                return true;
            }
            return false;
        }

        private static void Fault(Slot slot, Exception error)
        {
            Slots.Remove(slot);
            HudVitals.Release(slot.Id);
            Destroy(slot);
            RuntimeEntryPoint.LogSource?.LogWarning("HUD: the widget \"" + slot.Id + "\" failed and was taken off the HUD: " + error);
        }

        // Photo mode and the menus are this frame's own flags; what needs a call into the game is read a few times a
        // second. The cutscene comes from the gameplay gate, which follows the game's own cutscene mode.
        private static HudContext Read(float now, bool play)
        {
            if (PhotoMode.Active) return HudContext.Photo;
            if (now >= _nextSlow)
            {
                _nextSlow = now + SlowSeconds;
                ReadSlow();
            }
            if (play ? _playHidden : _hidden) return HudContext.Hidden;
            if (_cutscene) return HudContext.Cutscene;
            if (GameRuntime.State.PauseMenuOpen || MenuController.IsVisible || ScreenHost.IsOpen || FrontEnd.Top != null || _menuList)
                return HudContext.Menu;
            if (now >= _nextDialog)
            {
                _nextDialog = now + DialogSeconds;
                _dialog = FrontEnd.ModalShowing;
            }
            if (_dialog || SystemDialogs.Open) return HudContext.Dialog;
            if (_inventory) return HudContext.Inventory;
            if (_vehicle) return HudContext.Vehicle;
            return WeaponHandling.Held.Aiming ? HudContext.Aiming : HudContext.InWorld;
        }

        private static void ReadSlow()
        {
            var gate = GameplayGate.Local;
            _cutscene = (gate & GateReason.Cutscene) != 0;
            var inventory = LocalPlayer._Inventory_k__BackingField;
            var view = Toast.Alive(inventory) ? inventory._currentView : PlayerInventory.PlayerViews.Loading;
            _inventory = view is PlayerInventory.PlayerViews.Inventory or PlayerInventory.PlayerViews.ClosingInventory
                or PlayerInventory.PlayerViews.GrabBag or PlayerInventory.PlayerViews.Loot;
            _menuList = view == PlayerInventory.PlayerViews.PlayerList;
            // Asleep, dead or between views the screen belongs to the game.
            var playBlock = (gate & GateReason.Loading) != 0 ? "loading"
                : !GameRuntime.IsWorldLoaded ? "no world"
                // From the first frame of dying: the player view stays World through the fade to black.
                : (gate & GateReason.Dead) != 0 ? "dying or dead"
                : !HudShowing() ? "the game has no HUD"
                : view is not (PlayerInventory.PlayerViews.World or PlayerInventory.PlayerViews.PlayerList) && !_inventory ? "player view " + view
                : null;
            _playHidden = playBlock != null;
            _hiddenBy = playBlock is "loading" or "no world" ? playBlock
                : UiManager._allOffUserOverride || UiManager._hudOffUserOverride ? "the player turned the HUD off"
                : playBlock;
            _hidden = _hiddenBy != null;
            _vehicle = LocalPlayer._IsInGolfCart_k__BackingField || LocalPlayer._IsGliding_k__BackingField;
        }

        // Whether the game has its HUD in this world. The canvas HudGui sits under reads inactive while the HUD shows,
        // so its state says nothing; the times the HUD really goes away are the overrides, views and contexts above.
        private static bool HudShowing() => Toast.Alive(HudGui._instance);

        private static RectTransform Root()
        {
            if (_root != null && _root) return _root;
            if (_canvas == null || !_canvas)
            {
                _canvas = new GameObject("Modstoke HUD");
                Object.DontDestroyOnLoad(_canvas);
                var canvas = _canvas.AddComponent<Canvas>();
                canvas.renderMode = RenderMode.ScreenSpaceOverlay;
                canvas.sortingOrder = SortingOrder;
            }
            _root = MenuKit.Box(_canvas.transform, "Widgets").Place(0, 0, 1, 1);
            _fade = _root.gameObject.AddComponent<CanvasGroup>();
            _fade.interactable = false;
            _fade.blocksRaycasts = false;
            for (var i = 0; i < Regions.Length; i++) Regions[i] = MenuKit.Box(_root, ((HudRegion)i).ToString());
            foreach (var slot in Slots) slot.Root = null;
            _unit = 0f;
            _width = _height = 0;
            Measure();
            return _root;
        }

        // Scaled as the front end is. A new screen size, scale or contrast lays the regions out again and builds every
        // widget afresh, so a widget that measured the screen or read a color in Build sees the new one.
        private static void Measure()
        {
            var (width, height) = (Screen.width, Screen.height);
            // The front end follows the screen every frame while Modstoke's menus run; without them (classic menus, or after
            // a fault) its scale stands still, so the same rule is worked out here at the default menu size, which is a
            // front end option.
            var unit = FrontEnd.Enabled ? FrontEnd.S : Mathf.Max(0.25f, height / FrontEnd.DesignHeight);
            var contrast = MenuKit.Contrast;
            if (unit == _unit && width == _width && height == _height && contrast == _contrast)
            {
                StatusRow();
                WeaponRow();
                return;
            }
            (_unit, _width, _height, _contrast) = (unit, width, height, contrast);
            Region(HudRegion.TopCenter, 0.5f, 1f, 0f, -48f, 960f, 200f);
            Region(HudRegion.Center, 0.5f, 0.5f, 0f, 0f, 640f, 400f);
            Regions[(int)HudRegion.ScreenEdge].Place(0, 0, 1, 1);
            Region(HudRegion.RightCenter, 1f, 0.5f, -40f, 0f, 440f, 640f);
            // Clear of a line of subtitles and the skip prompt, as the toasts are.
            Region(HudRegion.BottomCenter, 0.5f, 0f, 0f, 150f, 960f, 200f);
            // Above the toasts, which stack up from 112 in the same corner.
            Region(HudRegion.BottomLeft, 0f, 0f, 34f, 372f, 460f, 240f);
            _statusRow = new Vector2(float.NaN, 0f);
            Region(HudRegion.StatusRow, 1f, 0f, -40f, 0f, 560f, 48f);
            StatusRow();
            _weaponRow = float.NaN;
            Region(HudRegion.Weapon, 1f, 0f, -400f, ToastFoot, 440f, 200f);
            WeaponRow();
            // A copy, since a widget's Build may add or remove widgets, and one that throws leaves the rest standing.
            foreach (var slot in Slots.ToArray())
            {
                if (slot.Root == null) continue;
                Destroy(slot);
                slot.Warmed = false;
                if (!slot.Shown) continue;
                try { Build(slot); }
                catch (Exception error) { Fault(slot, error); }
            }
        }

        // The status row stands on the game's vitals dial, above its highest icon, wherever the dial is drawn.
        private static void StatusRow()
        {
            var dial = VitalsDial.Current;
            var row = new Vector2(-40f * _unit, Mathf.Round(dial.Centre.y + dial.Orbit + dial.Badge + 12f * _unit));
            if (row == _statusRow) return;
            _statusRow = row;
            Regions[(int)HudRegion.StatusRow].anchoredPosition = row;
        }

        // The weapon corner stands left of the dial and of a widget drawing the vitals in its place, at the toasts' foot.
        private static void WeaponRow()
        {
            var right = Mathf.Round(HudVitals.Left() - Screen.width - WeaponGap * _unit);
            if (right == _weaponRow) return;
            _weaponRow = right;
            Regions[(int)HudRegion.Weapon].anchoredPosition = new Vector2(Mathf.Min(right, -40f * _unit), ToastFoot * _unit);
        }

        // A box of design size at an anchor, its pivot on the same point, offset in design units.
        private static void Region(HudRegion region, float x, float y, float offsetX, float offsetY, float width, float height)
        {
            var rect = Regions[(int)region];
            rect.anchorMin = rect.anchorMax = rect.pivot = new Vector2(x, y);
            rect.anchoredPosition = new Vector2(offsetX * _unit, offsetY * _unit);
            rect.sizeDelta = new Vector2(width * _unit, height * _unit);
        }

        private static void Build(Slot slot)
        {
            var root = MenuKit.Box(Regions[(int)slot.Region], slot.Id).Place(0, 0, 1, 1);
            // Siblings follow the slots' order, which is sorted by region and then by Order.
            var index = 0;
            foreach (var other in Slots)
            {
                if (other == slot) break;
                if (other.Region == slot.Region && other.Root != null) index++;
            }
            root.SetSiblingIndex(index);
            slot.Root = root;
            slot.Widget.Build(new HudCanvas(root, _unit));
            root.gameObject.SetActive(slot.Shown);
        }

        private static void Destroy(Slot slot)
        {
            if (slot.Root != null && slot.Root) Object.Destroy(slot.Root.gameObject);
            slot.Root = null;
        }

        private static Slot Find(string id)
        {
            foreach (var slot in Slots)
                if (slot.Id == id) return slot;
            return null;
        }

        internal static int Count => Slots.Count;

        /// <summary>
        /// <c>gameplay.hud</c> lists the context, profile and widgets, where the game's vitals dial stands, the status badges
        /// and the toasts; <c>gameplay.hud profile &lt;name&gt;</c> sets the profile for this session, for testing widgets
        /// until the profile is an option.
        /// </summary>
        internal static ServerHostReply Command(string[] args)
        {
            // gameplay.hud banner <text> queues a milestone banner, for checking it waits out fights and menus.
            if (args.Length > 1 && args[0] == "banner")
                return Hud.Banner(new BannerSpec(string.Join(" ", args, 1, args.Length - 1), LocalizationStartup.Text["objectives.bannerTest"], Key: "test"))
                    ? ServerHostReply.Ok(null, "Banner queued: " + HudBanner.Describe() + ".")
                    : ServerHostReply.Fail("unavailable", "No HUD to show a banner on.");
            // gameplay.hud toast <text> posts a line as a mod would, for checking where mods' lines go.
            if (args.Length > 1 && args[0] == "toast")
            {
                var posted = Hud.Toast(new ToastSpec(string.Join(" ", args, 1, args.Length - 1), 5f, "modstoke.test"));
                var toasts = new List<string> { posted ? "Toast posted." : "No toast could show." };
                HudToasts.Describe(toasts);
                return ServerHostReply.Ok(null, string.Join("\n", toasts));
            }
            // gameplay.hud back presses Back on the page in front, for test runs that can't send keys to the game.
            if (args.Length == 1 && args[0] == "back")
            {
                if (FrontEnd.Top is not PageScreen page) return ServerHostReply.Fail("unavailable", "No page is in front.");
                if (!page.OnBack()) FrontEnd.Pop();
                return ServerHostReply.Ok(null, "Back on " + page.PageId + ".");
            }
            if (args.Length is 1 or 2 && args[0] == "prompts") return ServerHostReply.Ok(null, PromptLabel.Describe(args.Length == 2 && args[1] == "all"));
            // gameplay.hud device pad|keys|auto holds the game's prompts on one device's glyphs, through the game's own
            // force flags, for test runs that can't send a controller's input to a game in the background.
            if (args.Length is 1 or 2 && args[0] == "device")
            {
                if (!global::Sons.Input.InputManager.TryGetInstance(out var input) || input == null || !input)
                    return ServerHostReply.Fail("unavailable", "The game's input manager isn't up.");
                if (args.Length == 2)
                {
                    if (args[1] is not ("pad" or "keys" or "auto")) return ServerHostReply.Fail("invalid-arguments", "gameplay.hud device [pad | keys | auto]");
                    input._forceGamePadActive = args[1] == "pad";
                    input._forceKeyboardActive = args[1] == "keys";
                }
                return ServerHostReply.Ok(null, "Prompts on " + (input._isGamepadActive ? "the pad" : "keys") + (input._forceGamePadActive ? ", held on the pad"
                    : input._forceKeyboardActive ? ", held on keys" : ", following the last device used") + ".");
            }
            if (args.Length == 1 && args[0] == "vitals")
            {
                var vitals = new List<string>();
                HudVitals.Describe(vitals);
                return ServerHostReply.Ok(null, string.Join("\n", vitals));
            }
            if (args.Length == 2 && args[0] == "profile" && Enum.TryParse<HudProfile>(args[1], true, out var profile))
                Profile = profile;
            else if (args.Length > 0)
                return ServerHostReply.Fail("invalid-arguments", "gameplay.hud [profile <Immersive|Field|Full> | banner <text> | toast <text> | vitals | prompts [all] | device [pad | keys | auto] | back]");
            var lines = new List<string>
            {
                "context " + Context + (_hidden && _hiddenBy != null ? " (" + _hiddenBy + ")" : "") + ", profile " + Profile + ", unit "
                    + _unit.ToString("0.###", CultureInfo.InvariantCulture) + ", " + Slots.Count + " widget(s)"
            };
            foreach (var slot in Slots)
                lines.Add("  " + slot.Id + " " + slot.Region + " order " + slot.Order
                    + (slot.Root == null ? ", not built" : slot.Shown ? ", showing" : ", hidden"));
            VitalsDial.Describe(lines);
            StatusBadges.Describe(lines);
            HudToasts.Describe(lines);
            return ServerHostReply.Ok(null, string.Join("\n", lines));
        }
    }
}
