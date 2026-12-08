// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using Modstoke.Localization;
using RedLoader;
using SonsSdk;
using SonsSdk.Private;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace Modstoke.Loader
{
    /// <summary>
    /// The screen the shared SDK shows while it and the mods start, in Modstoke's look: the front end's near-black, a
    /// quiet progress line along the foot as on the world loading screen, and what is starting above it. It is built
    /// hidden at the application's late start and raised only when the title scene arrives, so it never covers the
    /// Endnight video that plays before it. Old mods still reach its parts through GlobalOverlays.
    /// </summary>
    internal sealed class SdkOverlay : ISdkOverlayDriver
    {
        internal static readonly SdkOverlay Instance = new();

        // Design units, as the loading screen's at the front end's 860-unit height.
        private const float Side = 60, BarBottom = 72, LabelMiddle = 40;

        private TextMeshProUGUI _label;

        private SdkOverlay() { }

        internal static ISdkOverlayDriver Create() => Instance;

        public GameObject CreateBlackScreen()
        {
            var createdObjects = new List<GameObject>(6);
            try
            {
                var root = new GameObject("Modstoke Starting");
                createdObjects.Add(root);
                root.DontDestroyOnLoad().HideAndDontSave();
                root.layer = 5;
                root.SetActive(false);

                var canvas = root.AddComponent<Canvas>();
                canvas.renderMode = RenderMode.ScreenSpaceOverlay;
                canvas.sortingOrder = 999;
                var rect = root.GetComponent<RectTransform>();

                var background = CreateChild("Base", rect, createdObjects);
                var backgroundRect = background.AddComponent<RectTransform>();
                backgroundRect.anchorMin = Vector2.zero;
                backgroundRect.anchorMax = Vector2.one;
                backgroundRect.offsetMin = backgroundRect.offsetMax = Vector2.zero;
                var backgroundImage = background.AddComponent<Image>();
                backgroundImage.color = MenuKit.Band;
                backgroundImage.raycastTarget = false;

                // A mod's own message, centred, as the SDK's overlay text always was.
                var text = CreateChild("Message", background.transform, createdObjects);
                var textRect = text.AddComponent<RectTransform>();
                textRect.anchorMin = Vector2.zero;
                textRect.anchorMax = Vector2.one;
                textRect.offsetMin = textRect.offsetMax = Vector2.zero;
                var overlayText = text.AddComponent<TextMeshProUGUI>();
                overlayText.fontSize = 26;
                overlayText.color = MenuKit.Soft;
                overlayText.alignment = TextAlignmentOptions.Center;
                overlayText.raycastTarget = false;

                var progressBar = CreateProgressbar(rect, createdObjects);
                _label = MenuKit.Text(rect, "Starting", "", 14, true, MenuKit.Muted);
                _label.characterSpacing = 14;
                createdObjects.Add(_label.gameObject);

                // Publish only complete overlays; failed attempts keep the previous references.
                GlobalOverlays.BlackScreenImage = backgroundImage;
                GlobalOverlays.OverlayText = overlayText;
                GlobalOverlays.ProgressBar = progressBar;
                GlobalOverlays.OverlayContainer = root;
                return root;
            }
            catch
            {
                _label = null;
                DiscardCreatedObjects(createdObjects);
                throw;
            }
        }

        public void ToggleOverlay(bool enable)
        {
            if (!GlobalOverlays.OverlayContainer)
                return;

            if (enable)
                Lay();
            GlobalOverlays.OverlayContainer.SetActive(enable);
        }

        public void SetProgressbarOffset(float y)
        {
            if (GlobalOverlays.ProgressBar == null)
                return;

            GlobalOverlays.ProgressBar.ProgressbarBackground.anchoredPosition = new Vector2(0, y);
        }

        public void ToggleBackground(bool enable)
        {
            if (!GlobalOverlays.BlackScreenImage)
                return;

            GlobalOverlays.BlackScreenImage.enabled = enable;
        }

        public void SetProgress(RectTransform foreground, float progress)
        {
            foreground.anchorMax = new Vector2(progress, 1);
        }

        // Sizes, fonts and the line's text as they are when the screen goes up: at the application's late start the
        // front end has not measured the screen or loaded its fonts yet.
        private void Lay()
        {
            var bar = GlobalOverlays.ProgressBar;
            if (bar != null && bar.ProgressbarBackground)
            {
                var thickness = Mathf.Max(2f, FrontEnd.U(2));
                var track = bar.ProgressbarBackground;
                track.offsetMin = new Vector2(FrontEnd.U(Side), FrontEnd.U(BarBottom));
                track.offsetMax = new Vector2(-FrontEnd.U(Side), FrontEnd.U(BarBottom) + thickness);
            }

            if (_label == null || !_label)
                return;
            if (MenuKit.Bold != null)
                _label.font = MenuKit.Bold;
            if (GlobalOverlays.OverlayText && MenuKit.Regular != null)
                GlobalOverlays.OverlayText.font = MenuKit.Regular;
            _label.fontSize = FrontEnd.U(14);
            _label.text = FrontEnd.Text["loading.phase.prepare"].ToUpper(Languages.CultureOf(Languages.Current));
            var labelRect = _label.rectTransform;
            labelRect.anchorMin = labelRect.anchorMax = Vector2.zero;
            labelRect.pivot = new Vector2(0, 0.5f);
            labelRect.sizeDelta = new Vector2(FrontEnd.U(700), FrontEnd.U(20));
            labelRect.anchoredPosition = new Vector2(FrontEnd.U(Side), FrontEnd.U(LabelMiddle));
        }

        // The loading screen's line: a faint track the width of the screen less its margins, filled in bone.
        private static GlobalOverlays.ProgressBarContainer CreateProgressbar(RectTransform container, List<GameObject> createdObjects)
        {
            var background = CreateChild("Track", container, createdObjects);
            var backgroundRect = background.AddComponent<RectTransform>();
            backgroundRect.anchorMin = Vector2.zero;
            backgroundRect.anchorMax = new Vector2(1, 0);
            backgroundRect.pivot = new Vector2(0.5f, 0);
            backgroundRect.offsetMin = new Vector2(Side, BarBottom);
            backgroundRect.offsetMax = new Vector2(-Side, BarBottom + 2);
            var backgroundImage = background.AddComponent<Image>();
            backgroundImage.color = MenuKit.Line;
            backgroundImage.raycastTarget = false;

            var foreground = CreateChild("Fill", background.transform, createdObjects);
            var foregroundRect = foreground.AddComponent<RectTransform>();
            foregroundRect.anchorMin = Vector2.zero;
            foregroundRect.anchorMax = new Vector2(0, 1);
            foregroundRect.sizeDelta = Vector2.zero;
            foregroundRect.pivot = new Vector2(0, 0.5f);
            var foregroundImage = foreground.AddComponent<Image>();
            foregroundImage.color = MenuKit.Faded(0.9f);
            foregroundImage.raycastTarget = false;

            return new GlobalOverlays.ProgressBarContainer
            {
                ProgressbarBackground = backgroundRect,
                ProgressbarBackgroundImage = backgroundImage,
                ProgressbarForeground = foregroundRect,
                ProgressbarForegroundImage = foregroundImage
            };
        }

        private static GameObject CreateChild(string name, Transform parent, List<GameObject> createdObjects)
        {
            var child = new GameObject(name);
            createdObjects.Add(child);
            child.transform.SetParent(parent, false);
            return child;
        }

        private static void DiscardCreatedObjects(List<GameObject> createdObjects)
        {
            for (var i = createdObjects.Count - 1; i >= 0; i--)
            {
                var gameObject = createdObjects[i];
                try { gameObject.SetActive(false); }
                catch (Exception exception) { ReportCleanupFailure(exception); }

                try { UnityEngine.Object.Destroy(gameObject); }
                catch (Exception exception) { ReportCleanupFailure(exception); }
            }
        }

        private static void ReportCleanupFailure(Exception exception)
        {
            try { RLog.Warning("Failed to clean up an incomplete startup overlay: " + exception); }
            catch { /* Keep the original construction failure. */ }
        }
    }
}
