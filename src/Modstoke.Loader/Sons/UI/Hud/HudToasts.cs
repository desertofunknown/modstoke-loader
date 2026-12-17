// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using HarmonyLib;
using Modstoke.Sons;
using Modstoke.Sons.Gameplay;
using Sons.Gui;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Modstoke.Loader
{
    /// <summary>
    /// The game's message list at the bottom left drawn as Modstoke toasts: tutorial hints with the key they name,
    /// pickups, "can't carry" lines and every general message, mods' SonsTools.ShowMessage among them. The game still
    /// decides what shows, for how long and in what order: its list keeps running under a CanvasGroup that hides it, and
    /// each toast follows one of its entries. The toasts keep out of photo mode, the pause and mods menus and dialogs, and
    /// go with the list when the game hides it. With classicMenus, or after a failure, the game's own list shows again.
    /// Lines mods post through <see cref="Hud.Toast"/> stand under the game's, newest at the foot.
    /// </summary>
    internal static class HudToasts
    {
        // With mods' HUDs, under the front end's 4500, so photo mode's and the mods menu's sweeps put the toasts away too.
        private const int SortingOrder = 120;
        // Past any index in the game's list, which holds a handful of entries.
        private const int MessageOrder = 1 << 20, PrewarmedPlates = 3;
        private const float MinimumSeconds = 1f, MaximumSeconds = 30f;
        // Design units from the lower left: the microphone's margin, and clear of a line of subtitles and the skip prompt.
        private const float Left = 34f, Bottom = 112f;
        private const float DeviceSeconds = 0.25f, MeasureSeconds = 0.5f, DialogSeconds = 0.25f;
        private static readonly List<Toast> Toasts = new();
        // Mods' lines are built at the next step, one a frame, rather than inside the mod's own work: the story's
        // opening posted its toast from the world's first read of the save, which then took the build too.
        private static readonly List<(ToastSpec Spec, int Order)> Waiting = new();
        // What became of the last few lines mods posted, for gameplay.hud.
        private static readonly Queue<string> Recent = new();
        private static int _installationAttempted;
        private static GameObject _canvas;
        private static RectTransform _root;
        private static Transform _list;
        private static CanvasGroup _veil;
        private static Canvas _hudCanvas;
        private static float _unit, _last, _nextDevice, _nextMeasure, _nextDialog;
        private static bool _dirty, _failed, _pad, _shown = true, _dialog, _described, _spritesWarmed, _contrast;
        private static int _posted;
        private static string _coveredBy;

        internal static void InstallHarmonyPatch(HarmonySupportSnapshot support, Action<string> warning)
        {
            if (Interlocked.Exchange(ref _installationAttempted, 1) != 0 || GameBuild.IsDedicatedServer) return;
            if (support == null || !support.SafeForHarmonyPatches)
            {
                warning?.Invoke("HUD toasts are unavailable, so the game's own hints show: Harmony support is not ready.");
                return;
            }
            var harmony = new HarmonyLib.Harmony(RuntimeEntryPoint.PluginGuid + ".sons-hud-toasts");
            try
            {
                var shown = new HarmonyMethod(typeof(HudToasts), nameof(EntryShown));
                foreach (var name in new[] { nameof(AnimateSidebarElement.OnEnable), nameof(AnimateSidebarElement.SlideIn) })
                    harmony.Patch(AccessTools.Method(typeof(AnimateSidebarElement), name, Type.EmptyTypes)
                        ?? throw new MissingMethodException(nameof(AnimateSidebarElement), name), postfix: shown);
            }
            catch (Exception error)
            {
                harmony.UnpatchSelf();
                warning?.Invoke("HUD toasts are unavailable, so the game's own hints show: " + error.Message);
            }
        }

        /// <summary>
        /// Runs every frame: mods' widgets first, then the toasts, which return at once while none is up and nothing new
        /// was shown.
        /// </summary>
        internal static void Tick()
        {
            using (Timings.MeasureCapture("Sons.Hud")) HudComposer.Tick();
            // The first toasts' plates and then the mods' widgets are built, one a frame, while a loading screen still
            // covers the world: Modstoke's, or the game's own when a load comes without ours.
            var covered = LoadingScreen.Covering || GameRuntime.IsLoadingScene;
            if (!_failed && covered && FrontEnd.Enabled && MenuKit.FontsReady && !GameBuild.IsDedicatedServer)
            {
                try
                {
                    var root = Root();
                    Measure();
                    if (Toast.SpareCount(_unit) < PrewarmedPlates) Toast.Prewarm(root, _unit);
                    else HudComposer.Prewarm();
                }
                catch (Exception error)
                {
                    Fail(error);
                }
            }
            // The game's brushes the menus draw with are found once the world is up behind the black, before the fade.
            if (covered) _spritesWarmed = false;
            else if (!_spritesWarmed && !GameBuild.IsDedicatedServer && GameRuntime.IsWorldStarting)
            {
                _spritesWarmed = true;
                MenuKit.WarmSprites();
            }
            if (_failed || !_dirty && Toasts.Count == 0 && Waiting.Count == 0) return;
            try
            {
                if (!FrontEnd.Enabled)
                {
                    Release();
                    return;
                }
                if (_dirty) Scan();
                if (Waiting.Count > 0) Arrive();
                if (Toasts.Count > 0) Step();
            }
            catch (Exception error)
            {
                Fail(error);
            }
        }

        /// <summary>
        /// A mod's line on the toasts; one with the key of a line still up takes that plate over. Without Modstoke's toasts
        /// the line goes to the game's own message list. False where neither can show it.
        /// </summary>
        internal static bool Post(in ToastSpec spec)
        {
            if (GameBuild.IsDedicatedServer || string.IsNullOrWhiteSpace(spec.Text)) return false;
            var text = spec.Text.Trim();
            var seconds = Mathf.Clamp(float.IsFinite(spec.Seconds) ? spec.Seconds : 0f, MinimumSeconds, MaximumSeconds);
            if (_failed || !FrontEnd.Enabled)
            {
                Note(text, spec.Key, _failed ? "to the game's list, the toasts having stopped" : "to the game's list, with classic menus");
                return GameMessage(text, seconds);
            }
            try
            {
                if (!Adopt())
                {
                    Note(text, spec.Key, "to the game's list, which isn't up yet");
                    return GameMessage(text, seconds);
                }
                var now = Time.unscaledTime;
                if (spec.Keybind != null) _pad = FrontInput.PadActive;
                if (spec.Key != null)
                    foreach (var toast in Toasts)
                        if (toast.Key == spec.Key)
                        {
                            // The sound marks a milestone arriving, not a milestone plate counting up.
                            if (spec.Milestone && toast.Quiet) MenuSound.Play(MenuCue.Forward);
                            toast.Replace(text, seconds, !spec.Milestone, spec.Keybind, _pad, now);
                            Note(text, spec.Key, "took over the toast up with its key");
                            return true;
                        }
                var line = spec with { Text = text, Seconds = seconds };
                if (spec.Key != null)
                    for (var i = 0; i < Waiting.Count; i++)
                        if (Waiting[i].Spec.Key == spec.Key)
                        {
                            Waiting[i] = (line, Waiting[i].Order);
                            Note(text, spec.Key, "took over a waiting line with its key");
                            return true;
                        }
                Waiting.Add((line, MessageOrder + ++_posted));
                Note(text, spec.Key, "waiting");
                return true;
            }
            catch (Exception error)
            {
                Fail(error);
                return GameMessage(text, seconds);
            }
        }

        private static bool GameMessage(string text, float seconds)
        {
            var hud = HudGui._instance;
            if (hud == null || !hud) return false;
            hud.DisplayGeneralMessage(text, seconds);
            return true;
        }

        // Any of the game's sidebar entries switched on (the HUD coming back included), or slid back in while still on, as
        // another pickup of the same item does. The list goes out of sight here, before the frame the entry would first be
        // drawn in; its toast follows on the next tick.
        private static void EntryShown()
        {
            if (_failed) return;
            _dirty = true;
            try
            {
                Adopt();
            }
            catch (Exception error)
            {
                Fail(error);
            }
        }

        // Hides the HUD's list under a CanvasGroup of its own, once per HUD; false while toasts can't be drawn.
        private static bool Adopt()
        {
            if (_list != null && _list && _veil != null && _veil) return true;
            _list = null;
            if (GameBuild.IsDedicatedServer || !FrontEnd.Enabled || !MenuKit.FontsReady) return false;
            var hud = HudGui._instance;
            var list = hud != null && hud ? hud._taskMessagesContainer : null;
            var canvas = list != null && list ? list.GetComponentInParent<Canvas>() : null;
            if (canvas == null || !canvas) return false;
            _hudCanvas = canvas.rootCanvas;
            _veil = list.gameObject.AddComponent<CanvasGroup>();
            _veil.alpha = 0f;
            _veil.interactable = false;
            _veil.blocksRaycasts = false;
            _list = list;
            if (!_described)
            {
                _described = true;
                RuntimeEntryPoint.LogSource?.LogInfo("HUD toasts draw the game's message list (" + list.childCount + " entries).");
            }
            return true;
        }

        // Every entry the game shows now; called when one was shown, so it never runs on a quiet frame.
        private static void Scan()
        {
            _dirty = false;
            if (!Adopt()) return;
            var root = Root();
            Measure();
            var now = Time.unscaledTime;
            _pad = FrontInput.PadActive;
            var count = _list.childCount;
            for (var i = 0; i < count; i++)
            {
                var entry = _list.GetChild(i);
                if (!entry.gameObject.activeSelf) continue;
                var toast = Find(entry);
                if (toast != null)
                {
                    toast.Refresh(now);
                    continue;
                }
                // An entry this can't draw would be invisible under the veil, so the game's list comes back whole.
                var motion = entry.GetComponentInChildren<AnimateSidebarElement>(true);
                if (motion == null) throw new InvalidOperationException("the entry \"" + entry.name + "\" has no sidebar animation");
                // One still on but already sliding out gets no toast: it would only fade at once. If the game slides
                // it back in, that comes here again.
                if (!motion._isActive) continue;
                toast = Toast.Create(root, entry, motion, _unit, _pad, now)
                    ?? throw new InvalidOperationException("the entry \"" + entry.name + "\" has no text where the game's entries keep it");
                Toasts.Add(toast);
            }
        }

        // The line waits until its plate is built, so a failed build sends it to the game's own list with the rest (Release).
        private static void Arrive()
        {
            var (spec, order) = Waiting[0];
            using var capture = Timings.MeasureCapture("Sons.Toasts.Build");
            if (spec.Milestone) MenuSound.Play(MenuCue.Forward);
            var root = Root();
            Measure();
            Toasts.Add(Toast.Message(root, spec.Text, spec.Seconds, !spec.Milestone, order, spec.Key, spec.Keybind, _unit, _pad, Time.unscaledTime));
            Waiting.RemoveAt(0);
            Note(spec.Text, spec.Key, "built" + (_coveredBy != null ? " while " + _coveredBy + " covers the toasts" : ""));
        }

        private static Toast Find(Transform entry)
        {
            foreach (var toast in Toasts)
                if (toast.Entry is not null && toast.Entry.Pointer == entry.Pointer) return toast;
            return null;
        }

        private static void Step()
        {
            var now = Time.unscaledTime;
            var dt = Math.Min(now - _last, 0.1f);
            _last = now;
            if (now >= _nextDevice)
            {
                _nextDevice = now + DeviceSeconds;
                _pad = FrontInput.PadActive;
            }
            if (now >= _nextMeasure)
            {
                _nextMeasure = now + MeasureSeconds;
                Measure();
            }
            var covered = Covered(now);
            Show(!covered);
            if (covered)
                foreach (var toast in Toasts) toast.Hold(dt);
            Sort();
            // From the bottom up: the game's list ends at its foot.
            var y = 0f;
            for (var i = Toasts.Count - 1; i >= 0; i--)
            {
                var toast = Toasts[i];
                if (!toast.Step(now, dt, _pad))
                {
                    toast.Destroy();
                    Toasts.RemoveAt(i);
                    continue;
                }
                y += toast.Place(y);
            }
        }

        // The game's order, first entry on top; it changes only when an entry is added, so this rarely moves anything.
        private static void Sort()
        {
            for (var i = 1; i < Toasts.Count; i++)
            {
                var toast = Toasts[i];
                var j = i - 1;
                for (; j >= 0 && Toasts[j].Sibling > toast.Sibling; j--) Toasts[j + 1] = Toasts[j];
                Toasts[j + 1] = toast;
            }
        }

        // Photo mode, the menus and dialogs over the world, cutscenes (the gameplay gate follows the game's cutscene mode, which
        // hides the game's own list but not mods' lines), the game's own HUD switches, and its HUD canvas swept off by
        // anyone. A game dialog is looked for a few times a second only, as that is a call into the game.
        private static bool Covered(float now)
        {
            _coveredBy = PhotoMode.Active ? "photo mode"
                : GameRuntime.State.PauseMenuOpen || MenuController.IsVisible || ScreenHost.IsOpen ? "a menu"
                : SystemDialogs.Open ? "a dialog"
                : (GameplayGate.Local & GateReason.Cutscene) != 0 ? "a cutscene"
                : UiManager._allOffUserOverride || UiManager._hudOffUserOverride ? "the HUD switched off"
                : !Toast.Alive(_hudCanvas) || !_hudCanvas.isActiveAndEnabled ? "the game's HUD canvas being off"
                : null;
            if (_coveredBy != null) return true;
            if (now >= _nextDialog)
            {
                _nextDialog = now + DialogSeconds;
                _dialog = FrontEnd.ModalShowing;
            }
            if (_dialog) _coveredBy = "a dialog";
            return _dialog;
        }

        private static void Note(string text, string key, string outcome)
        {
            if (Recent.Count == 8) Recent.Dequeue();
            if (text.Length > 48) text = text.Substring(0, 47) + "…";
            Recent.Enqueue(Time.unscaledTime.ToString("0.0", CultureInfo.InvariantCulture) + " s \"" + text + "\"" + (key != null ? " [" + key + "]" : "")
                + ": " + outcome);
        }

        /// <summary>For <c>gameplay.hud</c>: the toasts up, what covers them, and what became of mods' last lines.</summary>
        internal static void Describe(List<string> lines)
        {
            var now = Time.unscaledTime;
            lines.Add("toasts: " + Toasts.Count + " up, " + Waiting.Count + " waiting" + (_failed ? ", stopped" : "")
                + (!FrontEnd.Enabled ? ", classic menus" : "") + (_root == null || !_root ? ", not built" : _shown ? "" : ", covered by " + (_coveredBy ?? "something")));
            foreach (var toast in Toasts) lines.Add("  " + toast.Describe(now));
            if (Recent.Count > 0) lines.Add("mods' last lines:");
            foreach (var line in Recent) lines.Add("  " + line);
        }

        private static void Show(bool shown)
        {
            if (shown == _shown) return;
            _shown = shown;
            _root.gameObject.SetActive(shown);
            // Bindings may have changed in the menu that was over the toasts.
            if (shown)
                foreach (var toast in Toasts) toast.Rekey(_pad);
        }

        // Scaled as the front end is, its menu size included, and laid out again when that or high contrast changes.
        private static void Measure()
        {
            var unit = FrontEnd.S;
            var contrast = MenuKit.Contrast;
            if (unit == _unit && contrast == _contrast) return;
            (_unit, _contrast) = (unit, contrast);
            _root.anchoredPosition = new Vector2(Left * unit, Bottom * unit);
            foreach (var toast in Toasts) toast.Resize(unit);
        }

        private static RectTransform Root()
        {
            if (_root != null && _root) return _root;
            if (_canvas == null || !_canvas)
            {
                _canvas = new GameObject("Modstoke Toasts");
                Object.DontDestroyOnLoad(_canvas);
                var canvas = _canvas.AddComponent<Canvas>();
                canvas.renderMode = RenderMode.ScreenSpaceOverlay;
                canvas.sortingOrder = SortingOrder;
            }
            _root = MenuKit.Box(_canvas.transform, "Toasts");
            _root.anchorMin = _root.anchorMax = _root.pivot = Vector2.zero;
            _root.sizeDelta = Vector2.zero;
            _shown = true;
            _unit = 0f;
            return _root;
        }

        // The game's own list shows again, with the mods' lines still waiting, and every toast goes at once.
        private static void Release()
        {
            foreach (var toast in Toasts) toast.Destroy();
            Toasts.Clear();
            foreach (var (spec, _) in Waiting) GameMessage(spec.Text, spec.Seconds);
            Waiting.Clear();
            if (_veil != null && _veil)
            {
                _veil.alpha = 1f;
                Object.Destroy(_veil);
            }
            _veil = null;
            _list = null;
            _hudCanvas = null;
            _dirty = false;
        }

        private static void Fail(Exception error)
        {
            _failed = true;
            RuntimeEntryPoint.LogSource?.LogWarning("HUD toasts stopped and the game's own hints are back: " + error);
            try
            {
                Release();
            }
            catch (Exception)
            {
                // Nothing further to undo.
            }
        }
    }
}
