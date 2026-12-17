// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using Modstoke.Localization;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace Modstoke.Loader
{
    /// <summary>One line for the HUD's toasts, on the same plates as the game's own messages.</summary>
    /// <param name="Text">What the toast says, already in the player's language.</param>
    /// <param name="Seconds">How long it stays up, from 1 to 30.</param>
    /// <param name="Key">
    /// Toasts with the same key share one plate: a new line replaces the text of one still up and keeps it there, as the
    /// game's pickups count up. Null for a toast of its own.
    /// </param>
    /// <param name="Milestone">
    /// Something worth a moment, as a level reached: the front end's red edge and its forward sound. Otherwise the plate is
    /// quiet, with a faint edge and no sound.
    /// </param>
    public readonly record struct ToastSpec(string Text, float Seconds = 4f, string Key = null, bool Milestone = false)
    {
        /// <summary>
        /// A Modstoke keybind the toast names at its end, as the game's hints name their key: the keycap, or the
        /// controller button while a pad is in use. A keybind with no button on the pad shows the pause button, since
        /// the pause menu leads to every Modstoke page. Null for none.
        /// </summary>
        public string Keybind { get; init; }
    }

    /// <summary>A milestone line at the top centre, as a chapter of the story closing.</summary>
    /// <param name="Title">The large line, already in the player's language.</param>
    /// <param name="Line">A quieter line under it; null for none.</param>
    /// <param name="Seconds">How long it stays up, from 1 to 8.</param>
    /// <param name="Key">A banner with the key of one still waiting replaces it; null for a banner of its own.</param>
    public readonly record struct BannerSpec(string Title, string Line = null, float Seconds = 2.4f, string Key = null);

    /// <summary>Where on the screen a HUD widget stands.</summary>
    public enum HudRegion : byte
    {
        TopCenter,
        /// <summary>Around the crosshair.</summary>
        Center,
        /// <summary>The whole screen, for marks at its edges such as the direction of a threat.</summary>
        ScreenEdge,
        RightCenter,
        BottomCenter,
        /// <summary>The toasts' corner; a widget here stands above them.</summary>
        BottomLeft,
        /// <summary>
        /// A row at the lower right above the game's vitals dial, clear of its icons wherever the game draws it. States go on
        /// the dial itself as badges, through <see cref="HudStatus"/>.
        /// </summary>
        StatusRow,
        /// <summary>
        /// The lower right, left of the vitals dial or of whatever draws the vitals in its place, for what is in the player's
        /// hands, as a gun's rounds. Its right edge keeps clear of the dial, and its foot is level with the toasts' in the
        /// opposite corner.
        /// </summary>
        Weapon
    }

    /// <summary>How much the HUD shows, the player's choice.</summary>
    public enum HudProfile : byte
    {
        /// <summary>Nothing lasting: toasts only, the rest on the watch and tablet.</summary>
        Immersive,
        /// <summary>What matters now, fading in while it changes.</summary>
        Field,
        /// <summary>Everything, all the time.</summary>
        Full
    }

    /// <summary>What the player is doing, as far as the HUD cares. Widgets show only in the first three.</summary>
    public enum HudContext : byte
    {
        InWorld,
        Aiming,
        /// <summary>Driving the golf cart or gliding.</summary>
        Vehicle,
        Inventory,
        /// <summary>One of the game's or Modstoke's dialogs is up.</summary>
        Dialog,
        /// <summary>The pause menu, a Modstoke page or the mods menu.</summary>
        Menu,
        Cutscene,
        Photo,
        /// <summary>The game's HUD is switched off or gone, as while loading.</summary>
        Hidden
    }

    /// <summary>A HUD element a mod adds through <see cref="Hud.TryRegister"/>.</summary>
    /// <remarks>
    /// Everything runs on the game thread. The composer hides every widget in the inventory, dialogs, menus, cutscenes,
    /// photo mode and while the game's HUD is off; a widget only says whether it wants to show in play.
    /// </remarks>
    public interface IHudWidget
    {
        HudRegion Region { get; }

        /// <summary>Drawing order within the region, lowest first (and so lowest underneath).</summary>
        int Order { get; }

        /// <summary>Whether the widget shows now. Asked every frame the HUD is up, so keep it to a few reads.</summary>
        bool WantsVisible(HudContext context, HudProfile profile);

        /// <summary>Builds the widget's objects under <see cref="HudCanvas.Root"/>.</summary>
        /// <remarks>
        /// Called before the widget first shows, and again from scratch after the screen size changes, when the old
        /// objects are already gone.
        /// </remarks>
        void Build(HudCanvas canvas);

        /// <summary>Called every frame the widget shows, with the unscaled frame time.</summary>
        void Tick(float deltaTime);
    }

    /// <summary>A widget's place on the HUD, with the front end's fonts and colors.</summary>
    public sealed class HudCanvas
    {
        /// <summary>The front end's bone white, its quieter shade, and its red.</summary>
        public static readonly Color Ink = MenuKit.Ink, Muted = MenuKit.Muted, Accent = MenuKit.Accent;

        internal HudCanvas(RectTransform root, float unit)
        {
            Root = root;
            Unit = unit;
        }

        /// <summary>The widget's own box, stretched over its region.</summary>
        public RectTransform Root { get; }

        /// <summary>Pixels per design unit, as the front end scales its own layout (1 at 1080p with the menu size at 100 %).</summary>
        public float Unit { get; }

        public RectTransform Box(Transform parent, string name) => MenuKit.Box(parent, name);

        /// <summary>A plain or sliced image that never takes clicks.</summary>
        public Image Fill(RectTransform rect, Color color, Sprite sprite = null) => MenuKit.Fill(rect, sprite, color);

        /// <summary>A line of text in the front end's font, <paramref name="size"/> in design units.</summary>
        public TextMeshProUGUI Text(Transform parent, string name, float size, bool bold = false)
            => MenuKit.Text(parent, name, "", size * Unit, bold, MenuKit.Ink);

        /// <summary>
        /// A dark soft shadow under a box, spilling <paramref name="spill"/> design units past it on every side, so light
        /// marks read against snow and sunlit sand. Deeper in high contrast.
        /// </summary>
        public Image Shade(RectTransform rect, float spill, float alpha = 0.6f) => MenuKit.GlowBehind(rect, spill * Unit, alpha);

        /// <summary>
        /// The key a game action is bound to, as the player has it: a keycap, or the controller's button while a pad is in
        /// use. <paramref name="action"/> is the game's binding name, as "Reload"; <paramref name="height"/> is in design units.
        /// </summary>
        public HudKey GameKey(Transform parent, string name, string action, float height) => new(parent, name, action, height * Unit);
    }

    /// <summary>A game action's key on the HUD; see <see cref="HudCanvas.GameKey"/>.</summary>
    /// <remarks>Game thread only. Its box sits where the widget puts <see cref="Rect"/>; its size follows the key.</remarks>
    public sealed class HudKey
    {
        private const float ReadSeconds = 0.5f;
        private readonly KeyTag _tag;
        private readonly string _action;
        private ControlKey _shown;
        private bool _pad, _read;
        private float _readAt = float.NegativeInfinity;

        internal HudKey(Transform parent, string name, string action, float height)
        {
            _action = action ?? "";
            _tag = new KeyTag(parent, name, height);
            _tag.Set(null, false);
        }

        public RectTransform Rect => _tag.Rect;

        public Vector2 Size => _tag.Size;

        /// <summary>Whether the action has a key on the device in use; the box is hidden while it has none.</summary>
        public bool Bound => _shown.Bound;

        /// <summary>
        /// Reads the binding again: at once when the player switches between keys and a pad, else twice a second for a
        /// rebind. Returns whether the key or its size changed.
        /// </summary>
        public bool Refresh()
        {
            var pad = FrontInput.PadActive;
            var now = Time.unscaledTime;
            if (_read && pad == _pad && now - _readAt < ReadSeconds) return false;
            (_pad, _readAt, _read) = (pad, now, true);
            if (!GameBindings.Ready && !GameBindings.Load()) return false;
            var key = ControlGlyphs.Game(_action, pad ? BindingDevice.Pad : BindingDevice.Keyboard);
            if (key == _shown) return false;
            _shown = key;
            if (key.Bound) ControlGlyphs.Show(_tag, key, Languages.CultureOf(Languages.Current));
            else _tag.Set(null, false);
            return true;
        }

        /// <summary>Colors the keycap and its letters, and a controller icon.</summary>
        public void Tint(Color cap, Color label, Color icon) => _tag.Tint(cap, label, icon);
    }

    /// <summary>The HUD as mods reach it: toasts, and widgets laid out by region and hidden where the HUD should be.</summary>
    public static class Hud
    {
        /// <summary>Shows a toast over the world; false where none can show, as on a dedicated server or with no HUD up.</summary>
        /// <remarks>
        /// Game thread only. Toasts keep out of menus, photo mode and dialogs like the game's own messages. With Modstoke's
        /// menus off the line goes to the game's message list instead.
        /// </remarks>
        public static bool Toast(in ToastSpec spec) => HudToasts.Post(spec);

        /// <summary>Shows a milestone banner at the top centre; false where none can show, as on a dedicated server.</summary>
        /// <remarks>
        /// Game thread only. A banner waits while the player is fighting, in a menu or a dialog, and shows once play is
        /// calm again; at most four wait, the oldest giving way.
        /// </remarks>
        public static bool Banner(in BannerSpec spec) => HudBanner.Post(spec);

        /// <summary>Banners arrive with a plain fade rather than a jolt; for an accessibility mod's Reduce motion.</summary>
        public static bool ReduceMotion
        {
            get => HudBanner.ReduceMotion;
            set => HudBanner.ReduceMotion = value;
        }

        /// <summary>Adds a widget; false when the id is taken or on a dedicated server.</summary>
        /// <param name="id">Unique across mods; start it with the mod's id.</param>
        /// <remarks>Game thread only. A widget that throws is logged once and taken off the HUD.</remarks>
        public static bool TryRegister(string id, IHudWidget widget)
        {
            if (string.IsNullOrWhiteSpace(id)) throw new ArgumentException("A widget needs an id.", nameof(id));
            if (widget == null) throw new ArgumentNullException(nameof(widget));
            return HudComposer.Add(id, widget);
        }

        /// <summary>Takes a widget off the HUD and destroys its objects.</summary>
        public static bool Remove(string id) => HudComposer.Remove(id);

        /// <summary>The player's HUD profile; Field unless chosen otherwise.</summary>
        public static HudProfile Profile => HudComposer.Profile;

        /// <summary>What the player is doing now, as of this frame.</summary>
        public static HudContext Context => HudComposer.Context;

        /// <summary>Whether widgets can show now: in play, aiming or in a vehicle.</summary>
        public static bool Showing => HudComposer.Context <= HudContext.Vehicle;
    }
}
