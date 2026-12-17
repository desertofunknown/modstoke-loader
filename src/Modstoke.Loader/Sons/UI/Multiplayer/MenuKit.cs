// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace Modstoke.Loader
{
    /// <summary>
    /// The pieces Modstoke's menus are built from: the game's Roboto Condensed fonts, its brush stroke for primary
    /// actions and its soft brush for glows, in a bone-on-black palette whose surfaces are all the text color at
    /// low opacity laid over a deep veil.
    /// </summary>
    internal static class MenuKit
    {
        // Colors are written as they should look. Modstoke's menus draw on their own screen layer, which shows
        // them exactly; the game's own menu canvas runs through its camera's tone curve and would not.
        // Secondary text and every surface below are read each time: high contrast (Accessibility) brightens the text,
        // firms up lines and surfaces and deepens the veil, and screens are built again when it changes.
        internal static readonly Color Ink = Hex(0xECEBE6);
        internal static Color Soft => Contrast ? Hex(0xE4E2DC) : Hex(0xCFCCC3);
        internal static Color Muted => Contrast ? Hex(0xCDCAC2) : Hex(0xA9A69D);
        internal static Color Faint => Contrast ? Hex(0xB2AFA7) : Hex(0x85837C);
        internal static readonly Color Dark = Hex(0x0B0C0C);
        internal static readonly Color Green = Hex(0xA7DCB8);
        internal static readonly Color Amber = Hex(0xF1C674);
        internal static readonly Color Red = Hex(0xF0A08A);
        // Surfaces are the text color made faint, never a grey of their own, so they sit on whatever is behind
        // the veil without turning flat or washed out. Hairlines keep their plain opacity: a line a pixel or two
        // thin, drawn as faint as a surface, would be lost.
        internal static Color Cell => Surface(0.06f);
        internal static Color Line => Faded(Contrast ? 0.28f : 0.10f);
        internal static Color Rule => Faded(Contrast ? 0.45f : 0.20f);
        internal static Color BarOff => Surface(0.22f);
        internal static Color RowSelected => Surface(0.07f);
        internal static Color RowHover => Surface(0.045f);
        internal static Color FocusFill => Surface(0.11f);
        internal static Color ChipOff => Surface(0.07f);
        internal static Color Field => Surface(0.07f);
        internal static Color Disabled => Surface(0.14f);
        // How dark the veil behind a full screen of menus looks: the world shows through at about a quarter, or barely
        // at all in high contrast.
        private static float VeilLook => Contrast ? 0.93f : 0.76f;
        internal static Color Scrim => Hex(0x050606, Deep(VeilLook));
        // A plate over the play view for a message or a status: the world shows through at about a fifth, or barely at
        // all in high contrast, where its quiet edge and running meter firm up too.
        internal static Color HudPlate => Hex(0x050606, Deep(Contrast ? 0.93f : 0.78f));
        internal static Color QuietEdge => Faded(Contrast ? 0.7f : 0.45f);
        internal static Color Meter => Faded(Contrast ? 0.8f : 0.55f);

        /// <summary>Whether high contrast is on, as every color here reads it.</summary>
        internal static bool Contrast
        {
            get
            {
                Access.Ensure();
                return Access.HighContrast;
            }
        }

        // A surface lifts the veil nearly twice as far in high contrast.
        private static Color Surface(float look) => Lifted(Contrast ? Mathf.Min(1f, look * 1.8f) : look);
        // The band a question or the on-screen keyboard sits on. The screen layer blends in linear light, so at 0.92 a
        // third of the screen underneath still showed through, and even at 0.985 a list behind could be read; it is solid.
        internal static readonly Color Band = Hex(0x050606);
        // What holds focus sits on a bone plate edged in the logo's red, with its text dark on it.
        internal static readonly Color Plate = Hex(0xE9E7E1, 0.97f);
        internal static readonly Color Accent = Hex(0xD9262C);
        internal static readonly Color OnPlate = Hex(0x111212);
        internal static readonly Color OnPlateSoft = Hex(0x33332F);
        internal static readonly Color OnPlateMuted = Hex(0x5F5D57);
        // A plate mark that is not the chosen one: an unchosen pip, an arrow at the end of its list.
        internal static readonly Color OnPlateTrack = Hex(0x111212, Deep(0.22f));
        private const int UiLayer = 5;
        private const float FontSearchSeconds = 0.25f;
        private static Sprite _brush, _fade, _across, _bump, _glow, _veilEdge, _veilAcross, _veilFoot, _deepEdge, _deepAcross;
        private static TMP_FontAsset _bold, _regular;
        private static float _nextFontSearch;

        internal static Sprite Brush => Live(ref _brush, "Brush Wide");
        /// <summary>
        /// A soft shadow, full in the middle and easing to nothing at its edge: a dark one behind a word keeps it readable
        /// over the bright world. Drawn here, as the game's radial brush has a painted, torn edge that shows as a smudge
        /// once the world behind is bright.
        /// </summary>
        internal static Sprite Glow
        {
            get
            {
                if (_glow != null && _glow) return _glow;
                const int side = 128;
                var colors = new Color32[side * side];
                for (var y = 0; y < side; y++)
                for (var x = 0; x < side; x++)
                {
                    // A rounded square, so a wide plate keeps its shadow along its length, eased with a smooth step.
                    var u = MathF.Abs((x + 0.5f) / side * 2f - 1f);
                    var v = MathF.Abs((y + 0.5f) / side * 2f - 1f);
                    var reach = MathF.Pow(u * u * u * u + v * v * v * v, 0.25f);
                    var t = Math.Clamp((reach - 0.42f) / 0.58f, 0f, 1f);
                    var alpha = 1f - t * t * (3f - 2f * t);
                    colors[y * side + x] = new Color32(255, 255, 255, (byte)MathF.Round(alpha * alpha * 255f));
                }
                var texture = new Texture2D(side, side, TextureFormat.RGBA32, true)
                {
                    wrapMode = TextureWrapMode.Clamp,
                    filterMode = FilterMode.Trilinear,
                    hideFlags = HideFlags.HideAndDontSave
                };
                texture.SetPixels32(colors);
                texture.Apply(true, true);
                _glow = Sprite.Create(texture, new Rect(0, 0, side, side), new Vector2(0.5f, 0.5f), 100f, 0, SpriteMeshType.FullRect);
                _glow.hideFlags = HideFlags.HideAndDontSave;
                return _glow;
            }
        }

        internal static TMP_FontAsset Bold
        {
            get
            {
                FindFonts();
                return _bold != null && _bold ? _bold : null;
            }
        }

        internal static TMP_FontAsset Regular
        {
            get
            {
                FindFonts();
                return _regular != null && _regular ? _regular : Bold;
            }
        }

        /// <summary>
        /// Whether the game's Roboto Condensed is loaded. It arrives with the title scene's interface a moment after
        /// the scene itself, and text made before then is drawn in Unity's plain default font.
        /// </summary>
        internal static bool FontsReady => Bold != null;

        /// <summary>White that fades from solid at its top edge to clear at its bottom, for soft edges.</summary>
        internal static Sprite Fade => Ramp(ref _fade, true, t => t * t * (3f - 2f * t));

        /// <summary>White that fades from solid at its left edge to clear at its right.</summary>
        internal static Sprite Across => Ramp(ref _across, false, t => 1f - t * t * (3f - 2f * t));

        /// <summary>A soft band of white across its width, clear at both ends, for a sheen passing over a surface.</summary>
        internal static Sprite Bump => Ramp(ref _bump, false, t => Mathf.Sin(t * Mathf.PI) * Mathf.Sin(t * Mathf.PI));

        /// <summary>
        /// The opacity a dark layer needs on this screen layer to darken what is under it as much as
        /// <paramref name="look"/> says. The layer blends in linear light, where black at 0.76 leaves about half of a
        /// bright scene showing instead of a quarter, and a dark mark on the plate at 0.22 all but vanishes.
        /// </summary>
        internal static float Deep(float look) => 1f - Mathf.Pow(1f - Mathf.Clamp01(look), 2.2f);

        /// <summary>The veil's soft upper edge: as deep as the veil at its top, easing to clear at its foot.</summary>
        internal static Sprite VeilEdge
        {
            get
            {
                var look = VeilLook;
                return Ramp(ref Contrast ? ref _deepEdge : ref _veilEdge, true, t => Deep(look * Smooth(t)));
            }
        }

        /// <summary>A veil deep at its left edge that eases to clear at its right, behind a column over the world.</summary>
        internal static Sprite VeilAcross
        {
            get
            {
                var look = Contrast ? 0.94f : 0.8f;
                return Ramp(ref Contrast ? ref _deepAcross : ref _veilAcross, false, t => Deep(look * (1f - Smooth(t))));
            }
        }

        /// <summary>
        /// Dark at its foot, easing to clear at its top: where a list runs out above the bottom strip, and the soft top
        /// of the band that takes the strip's place over the world.
        /// </summary>
        internal static Sprite VeilFoot => Ramp(ref _veilFoot, true, t => Deep(0.9f * (1f - Smooth(t))));

        private static float Smooth(float t) => t * t * (3f - 2f * t);

        // A one-pixel strip of white whose opacity follows the curve along it, eased so it has no visible start or end.
        private static Sprite Ramp(ref Sprite cached, bool vertical, Func<float, float> alpha)
        {
            if (cached != null && cached) return cached;
            const int steps = 64;
            var texture = new Texture2D(vertical ? 1 : steps, vertical ? steps : 1, TextureFormat.RGBA32, false)
                { wrapMode = TextureWrapMode.Clamp };
            texture.hideFlags = HideFlags.HideAndDontSave;
            for (var i = 0; i < steps; i++)
            {
                var color = new Color(1, 1, 1, alpha(i / (steps - 1f)));
                if (vertical) texture.SetPixel(0, i, color);
                else texture.SetPixel(i, 0, color);
            }
            texture.Apply(false, true);
            cached = Sprite.Create(texture, new Rect(0, 0, texture.width, texture.height), new Vector2(0.5f, 0.5f));
            cached.hideFlags = HideFlags.HideAndDontSave;
            return cached;
        }

        internal static Color Hex(int rgb, float alpha = 1f)
            => new(((rgb >> 16) & 255) / 255f, ((rgb >> 8) & 255) / 255f, (rgb & 255) / 255f, alpha);

        private const float PlateDilate = 0.4f;
        private static readonly int FaceDilate = Shader.PropertyToID("_FaceDilate");
        private static readonly Dictionary<int, Material> PlateMaterials = new();

        /// <summary>
        /// A font's material for text on the focus plate, shared by every such text. The screen layer blends in linear
        /// light, where dark strokes on the bright plate come out thinner than light ones on the veil, so the face is
        /// dilated a little there. Null when the font has no material yet.
        /// </summary>
        internal static Material PlateMaterial(TMP_FontAsset font)
        {
            var source = font != null && font ? font.material : null;
            if (source == null || !source) return null;
            var id = font.GetInstanceID();
            if (PlateMaterials.TryGetValue(id, out var made) && made != null && made) return made;
            made = new Material(source) { name = source.name + " (plate)", hideFlags = HideFlags.HideAndDontSave };
            made.SetFloat(FaceDilate, PlateDilate);
            PlateMaterials[id] = made;
            return made;
        }

        /// <summary>Gives a text the plate's heavier face while it sits on the focus plate, and its font's own otherwise.</summary>
        internal static void PlateFace(TextMeshProUGUI text, bool plate)
        {
            var font = text != null && text ? text.font : null;
            if (font == null || !font) return;
            var wanted = (plate ? PlateMaterial(font) : null) ?? font.material;
            if (wanted != null && text.fontSharedMaterial != wanted) text.fontSharedMaterial = wanted;
        }

        // How bright the veil looks where surfaces sit on it, and the text color's own brightness.
        private const float VeilFloor = 0.06f, InkTone = 0.925f;

        /// <summary>
        /// The opacity a light layer of the given brightness needs on this screen layer to lift the veil as much as
        /// <paramref name="look"/> says, the light counterpart of <see cref="Deep"/>. In linear light the text color
        /// at 0.07 lifts the veil more than twice as far as it should, and fields, chips and cells came out as flat grey
        /// boxes.
        /// </summary>
        internal static float Lift(float look, float tone = InkTone)
        {
            var floor = Mathf.Pow(VeilFloor, 2.2f);
            var seen = Mathf.Pow(Mathf.Lerp(VeilFloor, tone, Mathf.Clamp01(look)), 2.2f);
            return Mathf.Clamp01((seen - floor) / (Mathf.Pow(tone, 2.2f) - floor));
        }

        /// <summary>The text color laid thinly over the veil: the surface every row, field and cell is drawn with.</summary>
        internal static Color Lifted(float look) => Hex(0xECEBE6, Lift(look));

        /// <summary>The text color at a plain opacity, for hairlines and for layers that do not sit on the veil.</summary>
        internal static Color Faded(float alpha) => Hex(0xECEBE6, alpha);

        /// <summary>An accent laid thinly over the veil, for notices and tinted boxes.</summary>
        internal static Color Toned(int accentRgb, float amount)
        {
            var tone = (((accentRgb >> 16) & 255) + ((accentRgb >> 8) & 255) + (accentRgb & 255)) / (3f * 255f);
            return Hex(accentRgb, Lift(amount * 0.6f, Mathf.Max(tone, VeilFloor * 2f)));
        }

        /// <summary>A thin horizontal rule at y below the parent's top, inset left and right.</summary>
        internal static Image Hairline(Transform parent, string name, float y, float left = 0, float right = 0)
            => Fill(Box(parent, name).Strip(y, Mathf.Max(1f, FrontEnd.U(1)), left, right), null, Rule);

        /// <summary>
        /// A dark soft glow behind a box, spilling past it by <paramref name="spill"/> on every side, deeper in high
        /// contrast.
        /// </summary>
        internal static Image GlowBehind(RectTransform rect, float spill, float alpha = 0.6f)
        {
            var sprite = Glow;
            if (sprite == null) return null;
            var glow = Box(rect, "Glow").Place(0, 0, 1, 1, -spill, -spill, -spill, -spill);
            glow.SetAsFirstSibling();
            return Fill(glow, sprite, new Color(0, 0, 0, Contrast ? Mathf.Min(0.85f, alpha * 1.6f) : alpha));
        }

        /// <summary>
        /// Dims what is behind a full screen of panels. At the title it eases out above the game's bottom strip
        /// (<paramref name="bottom"/> from the screen's lower edge), which stays as the game draws it. The game has no
        /// strip over the world, so there the veil runs to the screen's foot and a dark band of Modstoke's own, solid
        /// to the same height and soft above it, holds the key prompts instead of the bright world.
        /// </summary>
        internal static void Backdrop(RectTransform root, float bottom, float fade)
        {
            if (!FrontEnd.AtTitle)
            {
                Fill(Box(root, "Backdrop").Place(0, 0, 1, 1), null, Scrim);
                Fill(Box(root, "Band").Place(0, 0, 1, 0, 0, 0, 0, -bottom), null, Band);
                Fill(Box(root, "Band edge").Place(0, 0, 1, 0, 0, bottom, 0, -(bottom + fade)), VeilFoot, Band);
                return;
            }
            Fill(Box(root, "Backdrop").Place(0, 0, 1, 1, 0, bottom + fade, 0, 0), null, Scrim);
            Fill(Box(root, "Backdrop edge").Place(0, 0, 1, 0, 0, bottom, 0, -(bottom + fade)), VeilEdge, Band);
        }

        /// <summary>A color as a rich-text tag value, for text that changes color mid-line.</summary>
        internal static string Html(Color color) => "#" + ColorUtility.ToHtmlStringRGB(color);

        internal static RectTransform Box(Transform parent, string name)
        {
            var go = new GameObject(name);
            go.layer = UiLayer;
            var rect = go.AddComponent<RectTransform>();
            rect.SetParent(parent, false);
            rect.localScale = Vector3.one;
            return rect;
        }

        /// <summary>Anchors a box inside its parent: anchor fractions, then insets from those anchors in canvas units.</summary>
        internal static RectTransform Place(this RectTransform rect, float xMin, float yMin, float xMax, float yMax,
            float left = 0, float bottom = 0, float right = 0, float top = 0)
        {
            rect.anchorMin = new Vector2(xMin, yMin);
            rect.anchorMax = new Vector2(xMax, yMax);
            rect.pivot = new Vector2(0.5f, 0.5f);
            rect.offsetMin = new Vector2(left, bottom);
            rect.offsetMax = new Vector2(-right, -top);
            return rect;
        }

        /// <summary>A box of fixed size whose top-left corner sits at (x, y) below its parent's top-left corner.</summary>
        internal static RectTransform At(this RectTransform rect, float x, float y, float width, float height)
        {
            rect.anchorMin = rect.anchorMax = new Vector2(0, 1);
            rect.pivot = new Vector2(0, 1);
            rect.anchoredPosition = new Vector2(x, -y);
            rect.sizeDelta = new Vector2(width, height);
            return rect;
        }

        /// <summary>A box of fixed size whose top-right corner sits at (x, y) inside its parent's top-right corner.</summary>
        internal static RectTransform AtRight(this RectTransform rect, float x, float y, float width, float height)
        {
            rect.anchorMin = rect.anchorMax = new Vector2(1, 1);
            rect.pivot = new Vector2(1, 1);
            rect.anchoredPosition = new Vector2(-x, -y);
            rect.sizeDelta = new Vector2(width, height);
            return rect;
        }

        /// <summary>A box of fixed height spanning its parent's width, its top at y, inset left and right.</summary>
        internal static RectTransform Strip(this RectTransform rect, float y, float height, float left = 0, float right = 0)
        {
            rect.anchorMin = new Vector2(0, 1);
            rect.anchorMax = new Vector2(1, 1);
            rect.pivot = new Vector2(0.5f, 1);
            rect.offsetMin = new Vector2(left, -y - height);
            rect.offsetMax = new Vector2(-right, -y);
            return rect;
        }

        internal static Image Fill(RectTransform rect, Sprite sprite, Color color)
        {
            var image = rect.gameObject.AddComponent<Image>();
            image.sprite = sprite;
            image.type = sprite != null && sprite.border != Vector4.zero ? Image.Type.Sliced : Image.Type.Simple;
            image.color = color;
            image.raycastTarget = false;
            return image;
        }

        /// <summary>One line of text. It runs past its box unless <paramref name="ellipsis"/> cuts it with "…".</summary>
        internal static TextMeshProUGUI Text(Transform parent, string name, string text, float size, bool bold, Color color,
            TextAlignmentOptions align = TextAlignmentOptions.MidlineLeft, bool ellipsis = false)
        {
            var label = Box(parent, name).gameObject.AddComponent<TextMeshProUGUI>();
            var font = bold ? Bold : Regular;
            if (font != null) label.font = font;
            label.text = text;
            label.fontSize = size;
            label.fontStyle = FontStyles.Normal;
            label.color = color;
            label.alignment = align;
            label.enableWordWrapping = false;
            // An ellipsis box shorter than a line of text hides the whole line, so it is opt-in.
            label.overflowMode = ellipsis ? TextOverflowModes.Ellipsis : TextOverflowModes.Overflow;
            label.richText = true;
            label.raycastTarget = false;
            return label;
        }

        /// <summary>
        /// Where a caret before character <paramref name="index"/> of <paramref name="line"/> sits in <paramref name="text"/>.
        /// Measured against a closing mark, since a text's own width leaves out the spaces at its end.
        /// </summary>
        internal static float Advance(TextMeshProUGUI text, string line, int index)
            => index <= 0 ? 0 : text.GetPreferredValues(line.Substring(0, index) + "|").x - text.GetPreferredValues("|").x;

        /// <summary>The width of a key's tag: its name's width with some room, never narrower than it is tall.</summary>
        internal static float TagWidth(TextMeshProUGUI text, string label, float height)
            => Mathf.Max(height, text.GetPreferredValues(label).x + height * 0.55f);

        /// <summary>A small "^" drawn from two strokes; flip it with a negative y scale to point down.</summary>
        internal static RectTransform Chevron(Transform parent, string name, float size, Color color)
        {
            var rect = Box(parent, name);
            rect.sizeDelta = new Vector2(size, size);
            foreach (var side in new[] { -1f, 1f })
            {
                var stroke = Box(rect, side < 0 ? "Left" : "Right");
                stroke.anchorMin = stroke.anchorMax = stroke.pivot = new Vector2(0.5f, 0.5f);
                stroke.sizeDelta = new Vector2(size * 0.22f, size * 0.72f);
                stroke.anchoredPosition = new Vector2(side * size * 0.2f, 0);
                stroke.localEulerAngles = new Vector3(0, 0, side * 40f);
                Fill(stroke, null, color);
            }
            return rect;
        }

        /// <summary>Finds the game's brush, and draws the glow, while a world comes up, so that no panel built in play has to.</summary>
        internal static void WarmSprites()
        {
            _ = Glow;
            if (Brush != null) return;
            RuntimeEntryPoint.LogSource?.LogInfo("Menus: the game's brush stroke isn't loaded in this world; panels built in it go without.");
        }

        // A sprite the game's list lacks, or one that went with the title scene, is looked for among everything loaded:
        // 20 to 60 ms in a world, where it once landed in the opening toast and the first pause menu. In play that only
        // happens through WarmSprites, as the world comes up.
        private static Sprite Live(ref Sprite cached, string name)
        {
            if (cached != null && cached) return cached;
            try { cached = SUI.SUI.GetSprite(name); }
            catch (Exception) { cached = null; }
            if (cached != null && cached) return cached;
            if (Modstoke.Sons.GameRuntime.IsWorldLoaded && !Modstoke.Sons.GameRuntime.IsWorldStarting && !LoadingScreen.Covering) return null;
            foreach (var sprite in Resources.FindObjectsOfTypeAll<Sprite>())
                if (sprite != null && sprite.name == name) return cached = sprite;
            return null;
        }

        // Both fonts in one pass over what is loaded, a few times a second at most until the bold one is found; the
        // regular one loads with it, and without it text falls back to the bold.
        private static void FindFonts()
        {
            if (_bold != null && _bold) return;
            var now = Time.unscaledTime;
            if (now < _nextFontSearch) return;
            _nextFontSearch = now + FontSearchSeconds;
            foreach (var font in Resources.FindObjectsOfTypeAll<TMP_FontAsset>())
            {
                if (font == null || !font) continue;
                if (font.name == MenuTheme.BoldFontName) _bold = font;
                else if (font.name == MenuTheme.RegularFontName) _regular = font;
            }
        }
    }
}
