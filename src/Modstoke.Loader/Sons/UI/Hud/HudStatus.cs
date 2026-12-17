// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Globalization;
using Modstoke.Sons.Gameplay;

namespace Modstoke.Loader
{
    /// <summary>How a status reads at a glance: the colour of its badge's ring. The glyph carries the meaning without it.</summary>
    public enum StatusTone : byte
    {
        /// <summary>The game's own teal, as its vitals: worth knowing.</summary>
        Quiet,
        /// <summary>Green: something is helping.</summary>
        Good,
        /// <summary>Amber, with a pulse as it comes up: act soon.</summary>
        Warning,
        /// <summary>Red, with a pulse as it comes up: act now.</summary>
        Urgent
    }

    /// <summary>Where a status badge stands on the game's vitals dial.</summary>
    public enum StatusPlace : byte
    {
        /// <summary>On the dial's circle after the game's own icons, in <see cref="StatusPlate.Order"/>.</summary>
        Orbit,
        /// <summary>
        /// The game's stealth slot beside its strength icon, for a mod's own reading of how hidden the player is. The game
        /// shows its eye there while the player crouches, and the badge steps aside meanwhile. One badge at a time: the
        /// lowest order.
        /// </summary>
        Stealth
    }

    /// <summary>A state shown as a badge on the game's vitals dial while it lasts, such as Cold or Wet.</summary>
    /// <param name="Text">
    /// The badge's label in the player's language; keep it to a word or two. It stands beside the badge for a few seconds
    /// when the state starts or changes, and always with the Full HUD. Empty for a badge alone, which other displays of the
    /// same states leave out.
    /// </param>
    /// <param name="Order">Along the dial from the game's icons, lowest first.</param>
    public readonly record struct StatusPlate(string Text, StatusTone Tone = StatusTone.Quiet, int Order = 0)
    {
        /// <summary>The mark inside the badge; a plain dot unless one is given.</summary>
        public StatusGlyph Glyph { get; init; }

        /// <summary>
        /// How full the badge's ring is, from 0 to 1, as the game's vitals fill theirs; null for a whole ring. A plate that
        /// changes only this redraws only the ring, so it can follow a number every frame.
        /// </summary>
        public float? Meter { get; init; }

        public StatusPlace Place { get; init; }
    }

    /// <summary>A state as <see cref="HudStatus.CopyShown"/> gives it, under the key it was set with.</summary>
    public readonly record struct StatusEntry(string Key, StatusPlate Plate);

    /// <summary>Mods' states on the game's vitals dial, as badges in the game's own icon style, with the player's shown effects.</summary>
    /// <remarks>
    /// Game thread only. The badges show with the Field and Full HUD and hide with Immersive, where the watch carries the
    /// same states. Effects from <see cref="Modstoke.Sons.Gameplay.Effects"/> marked shown join them on their own, their
    /// rings running down with the time they have left.
    /// </remarks>
    public static class HudStatus
    {
        private static readonly Dictionary<string, StatusPlate> Plates = new(StringComparer.Ordinal);
        private static readonly List<KeyValuePair<string, StatusPlate>> Ordered = new();
        private static int _version, _meters;

        /// <summary>Shows a badge, or changes the one with this id; false on a dedicated server.</summary>
        /// <param name="id">Unique across mods; start it with the mod's id.</param>
        public static bool Set(string id, in StatusPlate plate)
        {
            if (string.IsNullOrWhiteSpace(id)) throw new ArgumentException("A status needs an id.", nameof(id));
            if (GameBuild.IsDedicatedServer) return false;
            var clean = plate.Meter is { } meter ? plate with { Meter = float.IsFinite(meter) ? Math.Clamp(meter, 0f, 1f) : 1f } : plate;
            if (Plates.TryGetValue(id, out var shown))
            {
                if (shown == clean) return true;
                if (shown with { Meter = clean.Meter } == clean)
                {
                    Plates[id] = clean;
                    for (var i = 0; i < Ordered.Count; i++)
                        if (Ordered[i].Key == id) Ordered[i] = new KeyValuePair<string, StatusPlate>(id, clean);
                    _meters++;
                    return true;
                }
            }
            Plates[id] = clean;
            Changed();
            StatusBadges.Ensure();
            return true;
        }

        public static bool Clear(string id)
        {
            if (id == null || !Plates.Remove(id)) return false;
            Changed();
            return true;
        }

        /// <summary>The states up now in dial order, for other displays of the same states such as the watch; badges with no text are left out.</summary>
        public static int CopyActive(List<StatusPlate> into)
        {
            ArgumentNullException.ThrowIfNull(into);
            into.Clear();
            foreach (var pair in Ordered)
                if (!string.IsNullOrEmpty(pair.Value.Text)) into.Add(pair.Value);
            return into.Count;
        }

        /// <summary>
        /// Everything the HUD shows as a state now, in dial order with a key each: the plates, the stealth one included, then
        /// the player's shown effects as plates with a sparkle, their meters the time they have left.
        /// </summary>
        /// <remarks>For a display that stands in for the badges, as a watch face does while it holds <see cref="HudVitals"/>.</remarks>
        public static int CopyShown(List<StatusEntry> into)
        {
            ArgumentNullException.ThrowIfNull(into);
            into.Clear();
            foreach (var pair in Ordered) into.Add(new StatusEntry(pair.Key, pair.Value));
            if (!GameplayAuthority.TryGetLocalKey(out var local)) return into.Count;
            Effects.CopyActive(local, ShownEffects);
            var hours = Modstoke.Sons.Gameplay.GameClock.GameHours;
            foreach (var effect in ShownEffects)
            {
                if (!effect.Shown) continue;
                var name = effect.Stacks > 1 ? effect.Name + " ×" + effect.Stacks : effect.Name;
                into.Add(new StatusEntry("effect:" + effect.Handle.Id.ToString(CultureInfo.InvariantCulture),
                    new StatusPlate(name) { Glyph = StatusGlyph.Star, Meter = effect.Left(hours) }));
            }
            ShownEffects.Clear();
            return into.Count;
        }

        private static readonly List<ActiveEffect> ShownEffects = new();

        /// <summary>Counts every change but a meter's.</summary>
        internal static int Version => _version;

        internal static int Meters => _meters;

        internal static IReadOnlyList<KeyValuePair<string, StatusPlate>> Current => Ordered;

        private static void Changed()
        {
            _version++;
            Ordered.Clear();
            Ordered.AddRange(Plates);
            Ordered.Sort((a, b) => a.Value.Order != b.Value.Order ? a.Value.Order.CompareTo(b.Value.Order) : string.CompareOrdinal(a.Key, b.Key));
        }
    }
}
