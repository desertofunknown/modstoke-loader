// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Linq;
using Modstoke.Localization;
using Sons.Gui;
using Sons.Save;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace Modstoke.Loader
{
    /// <summary>
    /// Modstoke's own menus, drawn on their own screen layer over the game's title scene: a stack of screens, one
    /// way of moving focus for mouse, keyboard and controller, a prompt bar that shows the device in use, and
    /// every text from the localization SDK. The game's own menus stay underneath as the way games are started,
    /// and come back whole with classicMenus=true in the Loader settings or if this layer ever fails.
    /// </summary>
    internal static class FrontEnd
    {
        /// <summary>Layouts are written as if the screen were this tall and scaled to the real height.</summary>
        internal const float DesignHeight = 860f;
        // Under the mods menu (4600), so it opens over these screens.
        private const int SortingOrder = 4500;
        private const float PromptHeight = 44f, TagHeight = 24f;
        // The game's fonts follow its title scene by a moment; the first screen waits up to this long for them.
        private const float FontWaitSeconds = 3f;

        private sealed class PromptView
        {
            internal RectTransform Rect;
            internal KeyTag Tag;
            internal TextMeshProUGUI Label;
            internal PromptSpec Spec;
        }

        private static readonly List<FrontScreen> Stack = new();
        private static readonly List<PromptView> PromptViews = new();
        private static GameObject _root;
        private static RectTransform _rect, _prompts;
        // What the prompt bar was built for: its prompts, its place and the language.
        private static string _promptBar;
        private static int _width, _height, _stackLayout;
        private static bool _failed, _pad, _retext, _subscribed, _promptsDirty, _shown, _hostWanted, _overPauseAlone;
        private static long _nextSettingRead;
        private static bool _classic, _plainFonts;
        private static float _asideUntil, _hostWantedAt, _overPauseAt, _fontWaitStart = -1;
        private static PromptView _hoverPrompt;
        private static Action _overPause;

        internal static float S { get; private set; } = 1f;
        internal static float U(float design) => design * S;
        internal static Strings Text => LocalizationStartup.Text;
        internal static bool PadActive => _pad;

        /// <summary>Goes up when the screen size changes, which every layout on this layer is scaled from.</summary>
        internal static int LayoutVersion { get; private set; }

        /// <summary>False with classicMenus=true (or the older classicMultiplayerMenu) in the Loader settings.</summary>
        internal static bool Enabled
        {
            get
            {
                var now = Environment.TickCount64;
                if (now < _nextSettingRead) return !_classic && !_failed;
                _nextSettingRead = now + 5000;
                _classic = RuntimePreferences.ReadBoolean("classicMenus", false)
                    || RuntimePreferences.ReadBoolean("classicMultiplayerMenu", false);
                return !_classic && !_failed;
            }
        }

        /// <summary>The menus setting was just changed; it is read again on the next frame.</summary>
        internal static void SettingChanged() => _nextSettingRead = 0;

        /// <summary>The layer every Modstoke menu draws on, created on first use.</summary>
        internal static RectTransform Canvas()
        {
            if (_root != null && _root) return _rect;
            _root = new GameObject("Modstoke Front End");
            Object.DontDestroyOnLoad(_root);
            var canvas = _root.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = SortingOrder;
            _rect = _root.GetComponent<RectTransform>();
            Measure();
            return _rect;
        }

        internal static void Push(FrontScreen screen)
        {
            var canvas = Canvas();
            if (Stack.Count == 0) _stackLayout = LayoutVersion;
            // A full screen arrives once the one it replaces has faded, so the two are never seen through each other;
            // a dialog comes straight in over the screen it belongs to.
            var replacing = Stack.Count > 0 && !screen.Overlay && _shown;
            using (Timings.MeasureCapture("Sons.FrontEnd.Push.Build"))
            {
                if (screen.Kept && screen.CanShowAgain) screen.Root.SetAsLastSibling();
                else
                {
                    if (screen.Root != null && screen.Root) Object.Destroy(screen.Root.gameObject);
                    screen.Create(canvas);
                }
            }
            Stack.Add(screen);
            ApplyVisibility(true);
            using (Timings.MeasureCapture("Sons.FrontEnd.Push.Opened")) screen.Opened();
            screen.Appear(replacing ? Fading.Seconds : 0f);
            Narration.Arrived(screen);
            FrontInput.Pause();
            _promptsDirty = true;
        }

        /// <summary>
        /// "frontend open custom|host", "frontend show <tab> [row]" and "frontend close" on the desktop console: opens the
        /// custom game or host page over the title, as their buttons do, shows a tab and row of the top settings screen, or
        /// closes the top screen, so test runs can see them without a mouse.
        /// </summary>
        internal static string RunCommand(string arguments)
        {
            var words = arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (!Enabled || _failed) return "The Modstoke front end is off.";
            if (words is ["close"])
            {
                if (Stack.Count < 2) return "Only the title is open.";
                Pop();
                return "Closed the top screen.";
            }
            if (words is ["show", var tab, ..] && words.Length <= 3)
                return Stack.Count > 0 && Stack[^1] is SettingsScreen settings ? settings.Show(tab, words.Length == 3 ? words[2] : null)
                    : "The top screen has no tabs.";
            if (words is not ["open", "custom" or "host"]) return "Usage: frontend open custom|host | frontend show <tab> [row] | frontend close";
            if (Stack.Count == 0 || Stack[0] is not TitleScreen) return "Open it from the title screen.";
            Push(words[1] == "custom" ? new CustomGameScreen(GameMenus.SetupType(SaveGameType.SinglePlayer)) : new HostSetupScreen());
            return "Opened the " + (words[1] == "custom" ? "custom game" : "host") + " page.";
        }

        /// <summary>Builds a kept screen ahead, hidden, so that its first opening only shows it.</summary>
        internal static void Prepare(FrontScreen screen)
        {
            if (_failed || !Enabled || screen.CanShowAgain) return;
            if (screen.Root != null && screen.Root) Object.Destroy(screen.Root.gameObject);
            screen.Create(Canvas());
            screen.Stow();
        }

        /// <summary>Closes the top screen; <paramref name="quiet"/> when the caller has played a sound of its own.</summary>
        internal static void Pop(bool quiet = false)
        {
            // The first screen is the title menu, which has nowhere to go back to.
            if (Stack.Count <= 1) return;
            if (!quiet) MenuSound.Play(MenuCue.Back);
            var overlay = Stack[Stack.Count - 1].Overlay;
            Remove(Stack.Count - 1, true);
            var top = Stack[Stack.Count - 1];
            ApplyVisibility();
            top.DeviceChanged();
            // Under a dialog the screen never left, so it does not arrive again.
            if (!overlay) top.Appear(Fading.Seconds);
            Narration.Arrived(top);
            FrontInput.Pause(0.15f);
            _promptsDirty = true;
        }

        /// <summary>The menu text size from the Loader settings changed; every layout is built again at it.</summary>
        internal static void ScaleChanged()
        {
            _width = _height = 0;
            ReadScale();
        }

        private static float _scale = 1f;

        private static void ReadScale()
        {
            Access.Read();
            var text = RuntimePreferences.ReadText("menuScale", "1");
            _scale = float.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var value)
                ? Mathf.Clamp(value, 0.8f, 1.3f)
                : 1f;
        }

        // The top screen shows; a dialog on top keeps the screen under it in view. With <paramref name="animate"/>
        // a screen going out of view fades rather than vanishing, as when another opens over it.
        private static void ApplyVisibility(bool animate = false)
        {
            var top = Stack.Count - 1;
            for (var i = 0; i < Stack.Count; i++)
            {
                var root = Stack[i].Root;
                if (root == null || !root) continue;
                var visible = _shown && (i == top || i == top - 1 && Stack[top].Overlay);
                if (root.gameObject.activeSelf == visible) continue;
                if (visible) root.gameObject.SetActive(true);
                else if (animate) Stack[i].Leave(false);
                else root.gameObject.SetActive(false);
            }
        }

        /// <summary>A screen's prompts changed, for instance with what is selected.</summary>
        internal static void RefreshPrompts() => _promptsDirty = true;

        /// <summary>
        /// Hides this layer while the game loads what was just asked for (a save, another scene), so the menu
        /// is not left drawn over the game's fade. It returns by itself if nothing ends up loading.
        /// </summary>
        internal static void StepAside(float seconds = 6f)
        {
            _asideStart = Time.unscaledTime;
            _asideUntil = _asideStart + seconds;
        }

        private const float BusyDelay = 0.25f, BusyFade = 0.2f, BusySweep = 1.1f;
        private static RectTransform _busy, _busyBand;
        private static CanvasGroup _busyGroup;
        private static float _asideStart;

        // While the game loads what was just asked for, a light runs along a line near the foot of the screen, so the
        // moment before the next screen reads as work going on rather than a stall. A quick change never shows it.
        private static void PaintBusy()
        {
            var now = Time.unscaledTime;
            var busy = _place == Place.Title && now < _asideUntil && !GameMenus.OtherSceneOpen && !GameMenus.DialogOpen && !LoadingScreen.Covering;
            if (!busy)
            {
                if (_busy != null && _busy && _busy.gameObject.activeSelf) _busy.gameObject.SetActive(false);
                return;
            }
            if (_busy == null || !_busy)
            {
                _busy = MenuKit.Box(Canvas(), "Busy").Place(0, 0, 1, 0, U(60), U(30), U(60), -(U(30) + Mathf.Max(2f, U(2))));
                _busyGroup = _busy.gameObject.AddComponent<CanvasGroup>();
                MenuKit.Fill(_busy, null, MenuKit.Faded(0.1f));
                _busy.gameObject.AddComponent<RectMask2D>();
                _busyBand = MenuKit.Box(_busy, "Light");
                _busyBand.anchorMin = Vector2.zero;
                _busyBand.anchorMax = new Vector2(0, 1);
                _busyBand.pivot = new Vector2(0, 0.5f);
                MenuKit.Fill(_busyBand, MenuKit.Bump, MenuKit.Ink);
            }
            if (!_busy.gameObject.activeSelf) _busy.gameObject.SetActive(true);
            _busyGroup.alpha = Mathf.Clamp01((now - _asideStart - BusyDelay) / BusyFade);
            var width = _busy.rect.width;
            var band = width * 0.22f;
            var t = (now - _asideStart) % BusySweep / BusySweep;
            _busyBand.sizeDelta = new Vector2(band, 0);
            _busyBand.anchoredPosition = new Vector2(Mathf.Lerp(-band, width, t * t * (3f - 2f * t)), 0);
        }

        /// <summary>Opens the Host screen as soon as the title scene is back, for Host chosen on the Join screen.</summary>
        internal static void HostWhenTitleLoads()
        {
            _hostWanted = true;
            _hostWantedAt = Time.unscaledTime;
        }

        internal static void CancelHost() => _hostWanted = false;

        /// <summary>
        /// Opens a screen straight over the pause menu a key is opening from the world, as photo mode and the Mods screen
        /// do, in the same frame, so the pause screen itself is never seen. A request the pause menu never picks up
        /// lapses after a second.
        /// </summary>
        /// <param name="alone">
        /// The screen stands on the paused world with no pause screen under it, for one whose every way out returns to
        /// play, as photo mode from the world does; building the pause screen for it took 5 ms of that frame.
        /// </param>
        internal static void OverPause(Action open, bool alone = false)
        {
            _overPause = open;
            _overPauseAlone = alone;
            _overPauseAt = Time.unscaledTime;
        }

        /// <summary>Whether one of the game's own dialogs is up.</summary>
        internal static bool ModalShowing => ModalOpen();

        /// <summary>Whether the Mods screen, or a page opened from it, is showing.</summary>
        internal static bool ModsOpen => _shown && Stack.Exists(screen => screen is ModsScreen);

        /// <summary>
        /// A scene just loaded, before its first frame is drawn: a game menu that Modstoke replaces is made
        /// invisible here, so it never shows even for a frame before Modstoke's screen takes its place.
        /// </summary>
        internal static void SceneLoaded(UnityEngine.SceneManagement.Scene scene)
        {
            if (GameBuild.IsDedicatedServer || _failed || !Enabled) return;
            LobbyHost.SceneLoaded(scene);
        }

        /// <summary>
        /// Opens the Mods screen over the title or the pause menu, or closes it with everything opened from it, as the
        /// Mods hotkey toggles. In the world it opens over the game's pause menu, brought up as the game's pause key
        /// would: the game then pauses in single player, puts its HUD away and frees the cursor, and online play
        /// carries on. False where none of that can happen, for the Mods menu to open on its own.
        /// </summary>
        internal static bool OpenModsScreen()
        {
            if (_failed || !Enabled) return false;
            if (_place == Place.None)
                return OverPauseMenu(_ =>
                {
                    MenuSound.Play(MenuCue.Forward);
                    Push(new ModsScreen(fromWorld: true));
                });
            if (!_shown || Stack.Count == 0 || _place != Place.Title && _place != Place.Pause) return false;
            var top = Stack[Stack.Count - 1];
            // Photo mode keeps the screen to itself and a question waits for its answer; the key does nothing there.
            if (top is PhotoScreen || top.Overlay) return true;
            var mods = Stack.FindIndex(screen => screen is ModsScreen);
            if (mods < 0)
            {
                MenuSound.Play(MenuCue.Forward);
                Push(new ModsScreen());
            }
            else if (top is ConfigScreen config) config.Leave(() => CloseMods(mods));
            else CloseMods(mods);
            return true;
        }

        /// <summary>
        /// Opens screens over the pause menu: at once while it shows, or from the world by bringing it up as its key would,
        /// as the Mods key does. <paramref name="open"/> is told which, for a screen whose Back returns to play. False where
        /// the pause menu can't take a screen now, as in a cutscene, a seat or photo mode.
        /// </summary>
        /// <param name="alone">From the world, the screen stands on the paused world with no pause screen under it (see
        /// <see cref="OverPause"/>).</param>
        internal static bool OverPauseMenu(Action<bool> open, bool alone = false)
        {
            if (_failed || !Enabled) return false;
            if (_place == Place.None)
            {
                OverPause(() => open(true), alone);
                if (PauseHost.TryOpen()) return true;
                _overPause = null;
                return false;
            }
            if (_place != Place.Pause || !_shown || Stack.Count == 0) return false;
            var top = Stack[Stack.Count - 1];
            if (top is PhotoScreen || top.Overlay) return false;
            open(false);
            return true;
        }

        /// <summary>The screen on top while these menus show, or null.</summary>
        internal static FrontScreen Top => _shown && Stack.Count > 0 ? Stack[Stack.Count - 1] : null;

        /// <summary>The open screen of a kind, or null; for a screen that its own key closes again.</summary>
        internal static T Showing<T>() where T : FrontScreen => _shown ? Stack.Find(screen => screen is T) as T : null;

        /// <summary>Closes a screen and every screen opened over it, back to the one it was opened from.</summary>
        internal static void Close(FrontScreen screen)
        {
            var index = Stack.IndexOf(screen);
            if (index < 1) return;
            for (var i = Stack.Count - 1; i > index; i--) Remove(i);
            Pop(true);
        }

        // Back to play for a Mods screen opened from the world, otherwise to the screen it was opened over.
        private static void CloseMods(int index)
        {
            if (Stack[index] is ModsScreen { FromWorld: true })
            {
                MenuSound.Play(MenuCue.Back);
                PauseHost.Resume();
                return;
            }
            for (var i = Stack.Count - 1; i > index; i--) Remove(i);
            Pop();
        }

        /// <summary>The game showed its choices after a final death; Modstoke's game-over screen takes their place.</summary>
        internal static void GameOverAvailable(global::Sons.Gui.DeadScreen.DeadScreenMenu menu)
        {
            if (GameBuild.IsDedicatedServer || _failed || !Enabled) return;
            GameOverHost.Adopt(menu);
        }

        /// <summary>The game's pause menu was created; its button bar is made invisible before it is ever opened.</summary>
        internal static void PauseMenuAvailable(PauseMenu menu)
        {
            if (GameBuild.IsDedicatedServer || _failed || !Enabled) return;
            PauseHost.Adopt(menu);
        }

        /// <summary>
        /// Opens Modstoke's screen for a page the game just opened (custom game rules or the host's options) and
        /// closes the game's; true when one was taken. A screen that starts something calls this at once, so the
        /// game's page is never drawn for a frame.
        /// </summary>
        internal static bool TakePages()
        {
            var page = GameMenus.TakePage();
            if (page == GamePage.None) return false;
            var top = Stack.Count > 0 ? Stack[Stack.Count - 1] : null;
            // The screen already standing for that page is the one that just started through it.
            if (page == GamePage.CustomGame && top is CustomGameScreen || page == GamePage.HostOptions && top is HostSetupScreen)
                return true;
            _asideUntil = 0;
            if (Stack.Count == 0) Push(new TitleScreen());
            Push(page == GamePage.CustomGame ? new CustomGameScreen(GameMenus.SetupType(SaveGameType.SinglePlayer)) : new HostSetupScreen());
            return true;
        }

        internal static void Tick()
        {
            // A capture nobody steps any more is ended, and the game's input comes back a moment after one.
            BindingListener.Watch();
            if (GameBuild.IsDedicatedServer || _failed) return;
            try
            {
                // Named parts for captures: the front end once took 3.1 ms in play with no screen open.
                var part = Timings.MeasureCapture("Sons.FrontEnd.Moving");
                Moving.TickAll();
                WorldBlur.Want(false);
                part.Dispose(); part = Timings.MeasureCapture("Sons.FrontEnd.Keys");
                // Before the menus run, so the key that closes photo mode does not open it again in the same frame.
                using (Timings.MeasureCapture("Sons.FrontEnd.Keys.Photo")) PhotoGate.PollHotkey();
                using (Timings.MeasureCapture("Sons.FrontEnd.Keys.Hub")) SurvivorHub.PollKey();
                part.Dispose(); part = Timings.MeasureCapture("Sons.FrontEnd.Run");
                Run();
                part.Dispose(); part = Timings.MeasureCapture("Sons.FrontEnd.Blur");
                WorldBlur.Tick();
                part.Dispose();
            }
            catch (Exception error)
            {
                // The game's own menus come back, so a fault here never leaves the player without a menu.
                _failed = true;
                RuntimeEntryPoint.LogSource?.LogError("Modstoke's menus stopped and the game's own are back: " + error);
                Shutdown();
            }
            // A photo still developing finishes and is filed after photo mode closes.
            var photo = Timings.MeasureCapture("Sons.FrontEnd.Photo");
            PhotoSession.TickCapture();
            try
            {
                PhotoLibrary.Tick();
                photo.Dispose();
            }
            catch (Exception error)
            {
                RuntimeEntryPoint.LogSource?.LogWarning("A photo could not be filed: " + error.Message);
            }
        }

        private static void Run()
        {
            var bind = Timings.MeasureCapture("Sons.FrontEnd.Run.Bind");
            var title = GameMenus.Bind();
            bind.Dispose();
            if (!Enabled)
            {
                if (Stack.Count > 0 || _shown) Shutdown();
                SystemDialogs.Release();
                return;
            }
            if (!_subscribed)
            {
                _subscribed = true;
                Languages.Changed += () => _retext = true;
            }
            var measure = Timings.MeasureCapture("Sons.FrontEnd.Run.Measure");
            Measure();
            _fontsSettled = FontsSettled();
            measure.Dispose();
            var dialogs = Timings.MeasureCapture("Sons.FrontEnd.Run.Dialogs");
            // Before the screens, which stand still under a dialog this frame rather than take its input.
            SystemDialogs.Tick(_fontsSettled);
            dialogs.Dispose();
            // A lobby can open while the title scene is still loaded underneath, and comes first.
            var placing = Timings.MeasureCapture("Sons.FrontEnd.Run.Place");
            var place = LobbyHost.Open ? Place.Lobby : title ? Place.Title : PauseHost.Open ? Place.Pause
                : GameOverHost.Open ? Place.GameOver : Place.None;
            placing.Dispose();
            if (place != _place)
            {
                // Each place has its own screens; leaving it closes them. The game's own lobby and pause bar stay
                // invisible all the while these menus are on, so they never show between one place and the next.
                if (Stack.Count > 0) Clear();
                if (_place == Place.Pause) PauseHost.HoldEscape(false);
                _place = place;
                _placeFrame = Time.frameCount;
                _asideUntil = 0;
            }
            if (place == Place.Title && _quitAtTitle)
            {
                Application.Quit();
                return;
            }
            switch (place)
            {
                case Place.Title:
                    using (Timings.MeasureCapture("Sons.FrontEnd.Run.Title")) RunTitle();
                    break;
                case Place.None:
                    using (Timings.MeasureCapture("Sons.FrontEnd.Run.Hide")) Show(false);
                    // Under the game's own loading scene too: a load can come without Modstoke's screen over it.
                    if (LoadingScreen.Covering || Modstoke.Sons.GameRuntime.IsLoadingScene)
                    {
                        if (!_pauseWarmed) WarmPause();
                        else if (MenuKit.FontsReady)
                            using (Timings.MeasureCapture("Sons.FrontEnd.Warm.Pages")) Pages.Warm();
                    }
                    break;
                default:
                    using (Timings.MeasureCapture(place == Place.Pause ? "Sons.FrontEnd.Run.Pause"
                        : place == Place.GameOver ? "Sons.FrontEnd.Run.GameOver" : "Sons.FrontEnd.Run.Lobby"))
                        RunElsewhere(place);
                    break;
            }
            // Photo mode lives only while its screen is on top of the pause menu and no game dialog is up.
            using (Timings.MeasureCapture("Sons.FrontEnd.Run.Photo"))
                PhotoSession.Watch(place == Place.Pause && Stack.Count > 0 && Stack[Stack.Count - 1] is PhotoScreen && !ModalOpen());
            using (Timings.MeasureCapture("Sons.FrontEnd.Run.Busy")) PaintBusy();
        }

        private enum Place { None, Title, Lobby, Pause, GameOver }

        private static Place _place;
        private static int _placeFrame;
        private static bool _quitAtTitle, _fontsSettled, _hungShown, _crashShown, _safeShown, _pauseWarmed;

        // Under the first world's loading screen: the pause screen and a mod's page over it, which the first pause of a
        // run compiled in its frame (19 to 23 ms when a page opened itself from the world).
        private static void WarmPause()
        {
            _pauseWarmed = true;
            using (Timings.MeasureCapture("Sons.FrontEnd.Warm"))
                Modstoke.Sons.Warmup.Prepare(typeof(PauseScreen), typeof(PageScreen), typeof(SettingsScreen), typeof(ItemRow), typeof(OptionRow));
        }

        // Screens are not built in Unity's plain font while the game's own is a moment away. If it never comes they
        // are built anyway, and built again in the game's font once it does.
        private static bool FontsSettled()
        {
            if (MenuKit.FontsReady)
            {
                if (_plainFonts)
                {
                    _plainFonts = false;
                    LayoutVersion++;
                }
                return true;
            }
            if (_fontWaitStart < 0) _fontWaitStart = Time.unscaledTime;
            if (Time.unscaledTime - _fontWaitStart < FontWaitSeconds) return false;
            _plainFonts = true;
            return true;
        }

        // Whether the place's first screen can be built yet; until then nothing of these menus shows.
        private static bool ReadyToBuild()
        {
            if (Stack.Count > 0 || _fontsSettled) return true;
            Show(false);
            return false;
        }

        /// <summary>Whether the screens showing belong to the title, rather than a lobby or a game in progress.</summary>
        internal static bool AtTitle => _place == Place.Title;

        /// <summary>Quits once the title is back, for leaving a game for the desktop through the game's own way out.</summary>
        internal static void QuitWhenTitleLoads() => _quitAtTitle = true;

        // Away from the title, the layer shows for the lobby and while the game is paused.
        private static void RunElsewhere(Place place)
        {
            // Over the pause screen, Escape steps back to it, or answers a dialog, rather than closing the game's whole menu;
            // a screen standing alone on the paused world takes it too.
            if (place == Place.Pause) PauseHost.HoldEscape(Stack.Count > 1 || Stack.Count == 1 && Stack[0] is not PauseScreen
                || SystemDialogs.Holding);
            if (UnderLoadingScreen()) return;
            if (SystemDialogs.GameStyleOpen || Time.unscaledTime < _asideUntil)
            {
                Show(false);
                FrontInput.Pause();
                return;
            }
            if (!ReadyToBuild()) return;
            Canvas();
            if (Stack.Count > 0 && _stackLayout != LayoutVersion) Rebuild();
            var fresh = _overPause != null && place == Place.Pause && Time.unscaledTime - _overPauseAt < 1f;
            var under = fresh && _overPauseAlone ? 0 : 1;
            if (Stack.Count == 0 && under == 1)
                Push(place == Place.Lobby ? new LobbyScreen() : place == Place.GameOver ? new GameOverScreen() : new PauseScreen());
            // A screen alone on the paused world opens the frame after the game's pause menu came up, which took up to
            // 10 ms of the frame it came up in; that one frame shows the paused world alone.
            if (_overPause != null && place == Place.Pause && !(under == 0 && Time.frameCount == _placeFrame))
            {
                var open = _overPause;
                _overPause = null;
                if (fresh && Stack.Count == under)
                {
                    using (Timings.MeasureCapture("Sons.FrontEnd.Run.Open")) open();
                    // From this first frame Escape steps back on the new screen, not out of the game's whole menu.
                    if (Stack.Count > under) PauseHost.HoldEscape(true);
                }
            }
            if (place == Place.Lobby) LobbyHost.HideNative();
            else if (place == Place.GameOver) GameOverHost.HideNative();
            else PauseHost.HideNative();
            if (CoveredByModsMenu() || Stack.Count == 0) return;
            using (Timings.MeasureCapture("Sons.FrontEnd.Run.Show")) Show(true);
            using (Timings.MeasureCapture("Sons.FrontEnd.Run.Drive")) Drive();
        }

        private static void RunTitle()
        {
            // Reaching the title means this start's graphics work.
            GraphicsApi.Confirm();
            // The game's bar stays hidden: every way into its menus is on Modstoke's screens.
            GameMenus.HideBar(true);
            TakePages();
            GameMenus.CloseReplaced();
            if (UnderLoadingScreen()) return;
            // The game's own pages are under this layer, so it steps aside while one is up; its dialogs show over it in
            // Modstoke's design, unless one has to keep the game's.
            if (GameMenus.DialogOpen || SystemDialogs.GameStyleOpen || GameMenus.OtherSceneOpen || Time.unscaledTime < _asideUntil)
            {
                Show(false);
                FrontInput.Pause();
                return;
            }
            if (!ReadyToBuild()) return;
            Canvas();
            GameMenus.KeepStrip();
            if (Stack.Count > 0 && _stackLayout != LayoutVersion) Rebuild();
            if (Stack.Count == 0) Push(new TitleScreen());
            // After DirectX 12 took the graphics card down last time, the title says so first and offers the restart
            // that brings DirectX 11 back.
            if (GraphicsApi.Hung && !_hungShown && Stack.Count == 1)
            {
                _hungShown = true;
                Push(new ConfirmScreen("confirm.hungTitle", "confirm.hungBody", "confirm.restart", "confirm.later", () => GameRestart.Now(null)));
            }
            // A safe start left mods out after two starts that closed before anyone could play: the title names them
            // and asks whether to turn them off or load them again next time.
            else if (HostRun.SafeStart && !_safeShown && Stack.Count == 1)
            {
                _safeShown = true;
                Push(new ConfirmScreen("confirm.safeTitle", "confirm.safeBody", "confirm.turnOff", "confirm.keep",
                    () => HostRun.Answer(true), () => HostRun.Answer(false), bodyText: Text.Get("confirm.safeBody", ("mods", HeldNames()))));
            }
            // A mod's error closed the game last time: the title names it and offers the Mods menu to turn it off.
            else if (HostRun.Previous is { Kind: "crash", ModName: not null } crash && !_crashShown && !_safeShown && Stack.Count == 1)
            {
                _crashShown = true;
                var mod = new string(crash.ModName.Where(c => c != '<' && c != '>').ToArray());
                Push(new ConfirmScreen("confirm.crashTitle", "confirm.crashBody", "confirm.openMods", "confirm.later",
                    () => Push(new ModsScreen()), bodyText: Text.Get("confirm.crashBody", ("mod", mod))));
            }
            if (_hostWanted)
            {
                // A request the title screen never picked up must not fire on some later visit.
                var fresh = Time.unscaledTime - _hostWantedAt < 30f;
                _hostWanted = false;
                if (fresh && Stack.Count == 1) Push(new SavedGamesScreen(SaveGameType.Multiplayer));
            }
            if (CoveredByModsMenu()) return;
            Show(true);
            Drive();
        }

        // Up to three names, then how many more.
        private static string HeldNames()
        {
            var names = HostRun.HeldLoads.Select(load => new string((load.Name ?? load.Id ?? "").Where(c => c != '<' && c != '>').ToArray()))
                .Where(name => name.Length > 0).ToArray();
            if (names.Length == 0) return Text["confirm.safeAll"];
            if (names.Length <= 4) return string.Join(", ", names);
            return string.Join(", ", names.Take(3)) + ", " + Text.Count("confirm.safeMore", names.Length - 3);
        }

        // While the loading screen fades in, the screen that started the load stays drawn under it, so the bare title or
        // lobby never shows between the menu and the black; once it covers everything, the screen goes.
        private static bool UnderLoadingScreen()
        {
            if (!LoadingScreen.Covering) return false;
            if (LoadingScreen.Opaque) Show(false);
            FrontInput.Pause();
            return true;
        }

        // The mods menu, a mod's own screen (opened from its page, as a character editor is) and a mod's live settings
        // or actions have a veil of their own; behind them the world shows, blurred, rather than these screens.
        private static bool CoveredByModsMenu()
        {
            if (!MenuController.IsVisible && !ScreenHost.IsOpen && !MenuController.LiveControlsOpen) return false;
            Show(false);
            WorldBlur.Want(true);
            FrontInput.Pause();
            return true;
        }

        // The top screen: device and language changes, its prompts, motion, and this frame's input.
        private static void Drive()
        {
            GameMenus.ClearSelection();
            var top = Stack[Stack.Count - 1];
            var pad = FrontInput.PadActive;
            if (pad != _pad)
            {
                _pad = pad;
                _promptsDirty = true;
                top.DeviceChanged();
            }
            if (_retext)
            {
                _retext = false;
                foreach (var screen in Stack) screen.Retext();
                _promptsDirty = true;
            }
            if (_promptsDirty) BuildPrompts(top);
            // A dialog over the screen shows prompts of its own.
            var prompts = _shown && top.ShowsPrompts && !SystemDialogs.Open;
            if (_prompts != null && _prompts && _prompts.gameObject.activeSelf != prompts) _prompts.gameObject.SetActive(prompts);
            top.Animate();
            // Every screen still drawn, as one under an overlay is, steps back while a dialog stands over them.
            foreach (var screen in Stack) screen.Recede(SystemDialogs.Open);
            // The lobby has its own blurred backdrop and the pause menu its own volume; the title's world is blurred here.
            WorldBlur.Want((top.Blurs || SystemDialogs.Open) && _place == Place.Title);
            GameMenus.FadeLogo(top.ShowsLogo, Time.unscaledDeltaTime);

            // The console draws over this layer and takes input while open, and so does a dialog over it.
            if (ConsoleOverlay.IsVisible || SystemDialogs.Open)
            {
                FrontInput.Pause();
                return;
            }
            FrontInput.Read();
            if (!PromptInput()) top.HandleInput();
            if (Stack.Count > 0)
            {
                Stack[Stack.Count - 1].Tick();
                Narration.Tick(Stack[Stack.Count - 1]);
            }
        }

        private static bool ModalOpen()
        {
            try
            {
                var manager = ModalDialogManager._instance;
                var current = manager != null && manager ? manager.Current : null;
                return current != null && current && current.gameObject.activeInHierarchy;
            }
            catch (Exception)
            {
                return false;
            }
        }

        // Follows the screen size, which every layout is scaled from.
        private static void Measure()
        {
            if (Screen.width == _width && Screen.height == _height) return;
            if (_width == 0) ReadScale();
            _width = Screen.width;
            _height = Screen.height;
            S = Mathf.Max(0.25f, _height / DesignHeight * _scale);
            LayoutVersion++;
        }

        private static void Rebuild()
        {
            _stackLayout = LayoutVersion;
            foreach (var screen in Stack)
            {
                if (screen.Root != null && screen.Root) Object.Destroy(screen.Root.gameObject);
                screen.Create(_rect);
                screen.Root.gameObject.SetActive(false);
            }
            var top = Stack[Stack.Count - 1];
            top.Root.gameObject.SetActive(true);
            // Focus goes back where the screen keeps it.
            top.Opened();
            Narration.Rebuilt(top);
            ApplyVisibility();
            if (_prompts != null && _prompts) Object.Destroy(_prompts.gameObject);
            _prompts = null;
            _promptsDirty = true;
            // The loading line is laid out at the old size too; it is made again when next needed.
            if (_busy != null && _busy) Object.Destroy(_busy.gameObject);
            _busy = null;
        }

        private static void Show(bool shown)
        {
            if (_shown == shown) return;
            _shown = shown;
            ApplyVisibility();
            // Coming back from the game's own pages, the menu fades in rather than popping up.
            if (shown && Stack.Count > 0) Stack[Stack.Count - 1].Appear();
            if (_prompts != null && _prompts) _prompts.gameObject.SetActive(shown);
            if (shown) FrontInput.Pause();
            else Narration.Silence();
        }

        private static void Remove(int index, bool animate = false)
        {
            var screen = Stack[index];
            Stack.RemoveAt(index);
            try { screen.Closed(); }
            catch (Exception error) { RuntimeEntryPoint.LogSource?.LogWarning("A menu screen did not close cleanly: " + error.Message); }
            if (screen.Kept) screen.Stow();
            else if (animate) screen.Leave(true);
            else if (screen.Root != null && screen.Root) Object.Destroy(screen.Root.gameObject);
        }

        private static void Clear()
        {
            for (var i = Stack.Count - 1; i >= 0; i--) Remove(i);
            FrontInput.StickNavigates = FrontInput.SpaceConfirms = true;
            FrontInput.Listening = false;
            if (_prompts != null && _prompts) Object.Destroy(_prompts.gameObject);
            _prompts = null;
            PromptViews.Clear();
        }

        private static void Shutdown()
        {
            // First and on its own, so a hidden game dialog always comes back.
            SystemDialogs.Release();
            try
            {
                PhotoSession.Shutdown();
                Clear();
                _shown = false;
                // After a failure nothing ticks its fade out.
                WorldBlur.Off();
                if (_busy != null && _busy) _busy.gameObject.SetActive(false);
                GameMenus.HideBar(false);
                GameMenus.FadeLogo(true, 1f);
                LobbyHost.Release();
                PauseHost.HoldEscape(false);
                PauseHost.Release();
                GameOverHost.Release();
            }
            catch (Exception)
            {
                // Nothing further to undo.
            }
        }

        // The prompt bar over the game's bottom strip: what each button or key does on the top screen.
        private static void BuildPrompts(FrontScreen top)
        {
            _promptsDirty = false;
            // On the line the game's own choices sat on, and clear of its logo where the logo shows.
            float left = U(60), right = U(60), middle = U(52);
            if (GameMenus.TryBar(out _, out var barMiddle) && barMiddle > U(30) && barMiddle < U(150)) middle = barMiddle;
            if (top.ShowsLogo && GameMenus.TryLogo(out var logoLeft, out var logoRight))
            {
                if ((logoLeft + logoRight) / 2f > _width / 2f) right = Mathf.Max(right, _width - logoLeft + U(30));
                else left = Mathf.Max(left, logoRight + U(30));
            }
            // A dialog over the title keeps the title's row in view on that same line, so its Back goes right too.
            var allRight = top.Overlay && Stack.Count >= 2 && Stack[Stack.Count - 2] is TitleScreen;
            // The same bar again, as for photo mode opened over and over, only takes the new screen's actions.
            var specs = top.Prompts;
            var bar = string.Join("\n", specs.Select(spec => spec.Label + "\t" + (_pad ? spec.Pad : spec.Key)))
                + "\n" + left + " " + right + " " + middle + " " + allRight + " " + LayoutVersion + " " + Languages.Current;
            if (_prompts != null && _prompts && bar == _promptBar)
            {
                var shown = specs.Where(spec => (_pad ? spec.Pad : spec.Key) != null).ToList();
                for (var i = 0; i < PromptViews.Count && i < shown.Count; i++) PromptViews[i].Spec = shown[i];
                _prompts.gameObject.SetActive(_shown);
                return;
            }
            _promptBar = bar;
            if (_prompts != null && _prompts) Object.Destroy(_prompts.gameObject);
            PromptViews.Clear();
            _hoverPrompt = null;
            var bottom = middle - U(PromptHeight) / 2f;
            _prompts = MenuKit.Box(_rect, "Prompts").Place(0, 0, 1, 0, left, bottom, right, -(bottom + U(PromptHeight)));
            _prompts.gameObject.SetActive(_shown);
            float fromLeft = 0, fromRight = 0;
            foreach (var spec in specs)
            {
                var key = _pad ? spec.Pad : spec.Key;
                // A prompt with no button on this device is not shown.
                if (key == null) continue;
                var view = new PromptView { Rect = MenuKit.Box(_prompts, spec.Label), Spec = spec };
                view.Tag = new KeyTag(view.Rect, "Key", U(TagHeight)).Set(key, _pad);
                view.Label = MenuKit.Text(view.Rect, "Label", spec.Label.ToUpper(Languages.CultureOf(Languages.Current)), U(19), true, MenuKit.Soft);
                view.Label.characterSpacing = 14;
                var tag = view.Tag.Size;
                var labelWidth = view.Label.GetPreferredValues(view.Label.text).x + U(4);
                var width = tag.x + U(10) + labelWidth;
                view.Tag.Rect.At(0, (U(PromptHeight) - tag.y) / 2, tag.x, tag.y);
                var tagWidth = tag.x;
                view.Label.rectTransform.At(tagWidth + U(10), 0, labelWidth, U(PromptHeight));
                // Back sits on the left as in the game; everything else on the right.
                if (PromptViews.Count == 0 && !allRight)
                {
                    view.Rect.At(fromLeft, 0, width, U(PromptHeight));
                    fromLeft += width + U(38);
                }
                else
                {
                    view.Rect.AtRight(fromRight, 0, width, U(PromptHeight));
                    fromRight += width + U(38);
                }
                PromptViews.Add(view);
            }
        }

        /// <summary>Whether the pointer is on a prompt in the bar, where a click belongs to the prompt.</summary>
        internal static bool OverPrompt => _hoverPrompt != null && _prompts != null && _prompts && _prompts.gameObject.activeInHierarchy;

        // Prompts are clickable; true when a click was used here.
        private static bool PromptInput()
        {
            // A hidden bar takes no clicks, as when photo mode has put its interface away.
            if (_prompts == null || !_prompts || !_prompts.gameObject.activeInHierarchy) return false;
            PromptView over = null;
            foreach (var view in PromptViews)
                if (view.Rect && RectTransformUtility.RectangleContainsScreenPoint(view.Rect, FrontInput.Pointer, null))
                    over = view;
            if (!ReferenceEquals(over, _hoverPrompt))
            {
                if (_hoverPrompt != null && _hoverPrompt.Label) _hoverPrompt.Label.color = MenuKit.Soft;
                _hoverPrompt = over;
                if (over != null)
                {
                    over.Label.color = MenuKit.Ink;
                    if (over.Spec.Click != null) MenuSound.Play(MenuCue.Move);
                }
            }
            if (!FrontInput.Click || over?.Spec.Click == null) return false;
            var before = MenuSound.Played;
            over.Spec.Click();
            if (MenuSound.Played == before) MenuSound.Play(MenuCue.Forward);
            return true;
        }
    }
}
