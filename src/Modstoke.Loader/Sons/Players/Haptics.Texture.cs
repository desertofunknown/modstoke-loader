// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;

namespace Modstoke.Sons
{
    public enum HapticTextureKind : byte
    {
        /// <summary>A crisp tick ringing at the frequency: a detent, a hammer, a latch.</summary>
        Click = 1,
        /// <summary>A blow, its tone falling from the frequency to the end frequency: recoil, a landing, an axe in wood.</summary>
        Thump,
        /// <summary>A steady tone sliding from the frequency to the end frequency: an engine, a saw, a drawn string.</summary>
        Buzz,
        /// <summary>Noise around the frequency: wind, water, gravel, a slide.</summary>
        Noise,
        /// <summary>Random ticks, the frequency a second on average, each ringing at the end frequency: rain, sand, sparks.</summary>
        Patter,
        /// <summary>A struck metal part, for the speaker: a sharp tick ringing a cluster of out-of-tune metal modes from the
        /// frequency up, with a knock of the body at the end frequency (0 for none). A little different every time.</summary>
        Strike,
        /// <summary>A radio's static between the frequency and the end frequency, with crackle and a wandering level:
        /// a squelch opening and closing, a carrier's hiss.</summary>
        Static,
    }

    public enum HapticSide : byte
    {
        Both,
        Left,
        Right,
        /// <summary>The pad's speaker (or a headset in its jack) rather than the coils: a sound from the hands, at the
        /// speaker's level. Frequencies here are what you hear, up to several kHz.</summary>
        Speaker,
    }

    /// <summary>A feel for the DualSense's voice coils, drawn as sound in the hands. Times are seconds, frequencies Hz;
    /// the coils carry about 20 to 1000 Hz, felt most around 80 to 300.</summary>
    public readonly record struct HapticTexture(HapticTextureKind Kind, float Hz, float HzEnd = 0, float Attack = .002f,
        float Hold = 0, float Release = .05f, HapticSide Side = HapticSide.Both)
    {
        /// <param name="ring">How long the tick takes to die away.</param>
        public static HapticTexture Click(float hz, float ring = .004f, HapticSide side = HapticSide.Both)
            => new(HapticTextureKind.Click, hz, 0, .0003f, 0, ring, side);

        public static HapticTexture Thump(float from, float to, float seconds, HapticSide side = HapticSide.Both)
            => new(HapticTextureKind.Thump, from, to, .002f, seconds * .3f, seconds * .7f, side);

        public static HapticTexture Buzz(float from, float to, float seconds, HapticSide side = HapticSide.Both)
            => new(HapticTextureKind.Buzz, from, to, .02f, Math.Max(0, seconds - .07f), .05f, side);

        public static HapticTexture Noise(float hz, float seconds, HapticSide side = HapticSide.Both)
            => new(HapticTextureKind.Noise, hz, 0, .005f, seconds * .4f, seconds * .6f, side);

        /// <param name="perSecond">How many ticks a second, on average.</param>
        /// <param name="ring">The ticks' own frequency.</param>
        public static HapticTexture Patter(float perSecond, float ring, float seconds, HapticSide side = HapticSide.Both)
            => new(HapticTextureKind.Patter, perSecond, ring, .002f, seconds * .8f, seconds * .2f, side);

        /// <param name="body">The frame's knock under the ring, Hz; 0 for none.</param>
        /// <param name="ring">How long the part's lowest mode takes to die away; the higher ones go sooner.</param>
        /// <param name="snap">How long the contact lasts: longer for a heavier part.</param>
        public static HapticTexture Strike(float hz, float body = 0, float ring = .003f, float snap = .0004f, HapticSide side = HapticSide.Both)
            => new(HapticTextureKind.Strike, hz, body, snap, 0, ring, side);

        /// <param name="low">The bottom of the band, Hz.</param>
        /// <param name="high">The top of the band, Hz.</param>
        public static HapticTexture Static(float low, float high, float seconds, HapticSide side = HapticSide.Both)
            => new(HapticTextureKind.Static, low, high, .001f, Math.Max(0, seconds - .02f), .02f, side);

        internal ControllerService.Texture Native(float strength, float delay, ushort id = 0) => new()
        {
            Kind = (byte)Kind,
            Side = (byte)Side,
            Id = id,
            Strength = Math.Clamp(strength, 0, 1),
            Hz = Finite(Hz),
            HzEnd = Finite(HzEnd),
            AttackMs = Finite(Attack) * 1000,
            HoldMs = Finite(Hold) * 1000,
            ReleaseMs = Finite(Release) * 1000,
            DelayMs = Finite(delay) * 1000,
        };

        private static float Finite(float value) => float.IsFinite(value) ? Math.Max(0, value) : 0;
    }

    /// <summary>A texture that plays for as long as <see cref="Play"/> is called each frame: rain, an engine, a saw. One
    /// frame without a call and it fades out, so a closed page or a failed mod never leaves it running.</summary>
    public sealed class HapticLoop
    {
        private static ushort _lastId;

        internal readonly ushort Id;
        internal float Strength, PlayedAt = float.NegativeInfinity;
        internal bool Listed;

        /// <param name="fallbackLow">The heavy motor's level at full strength on a pad without coils.</param>
        /// <param name="fallbackHigh">The light motor's level at full strength on a pad without coils.</param>
        public HapticLoop(HapticTexture texture, float fallbackLow = 0, float fallbackHigh = 0)
        {
            Texture = texture;
            FallbackLow = Math.Clamp(fallbackLow, 0, 1);
            FallbackHigh = Math.Clamp(fallbackHigh, 0, 1);
            Id = _lastId = (ushort)(_lastId == ushort.MaxValue ? 1 : _lastId + 1);
        }

        /// <summary>What it plays; a change, such as a saw's revs, slides over a few hundredths of a second.</summary>
        public HapticTexture Texture { get; set; }

        public float FallbackLow { get; }

        public float FallbackHigh { get; }

        /// <summary>Keeps it playing this frame at <paramref name="strength"/> (0 to 1).</summary>
        public void Play(float strength = 1) => Haptics.Hold(this, strength);

        /// <summary>Fades it out now rather than at the next frame without a call.</summary>
        public void Stop() => PlayedAt = float.NegativeInfinity;
    }

    // Textures for the DualSense's voice coils. Over USB the pad is also a sound card whose back channels drive the coils,
    // and the controller service feeds them; over Bluetooth it streams them in the pad's own reports. While the coils play,
    // the game's rumble is drawn there too. On an Xbox pad a texture plays its fallback rumble, if it has one. The game's
    // Rumble setting, the pad being in use and the player's rumble strength gate textures as they gate rumble, with a scale
    // of their own on top.
    public static partial class Haptics
    {
        // A loop not played for this long fades out: a frame at 15 fps, with room for a hitch.
        private const float LoopStaleSeconds = .2f;
        private const string TexturesKey = "padTextures";

        private static readonly List<HapticLoop> Loops = new();
        private static float _textureStrength = 1;

        /// <summary>The player's scale on textures, from 0 (none) to 1.</summary>
        public static float TextureStrength
        {
            get => _textureStrength;
            set => _textureStrength = float.IsFinite(value) ? Math.Clamp(value, 0, 1) : 1;
        }

        /// <summary>Whether a texture would be felt now: a DualSense in use, its coils fed, and rumble felt.</summary>
        public static bool TexturesFelt => ControllerService.Coils && RumbleSetting() && Application.isFocused && (ForcePad || IsGamePad());

        /// <summary>Plays a texture on the coils after <paramref name="delay"/> seconds, or the fallback pulse where the pad
        /// has none. True when the coils play it.</summary>
        public static bool Play(HapticTexture texture, float strength = 1, float delay = 0, HapticPulse? fallback = null, string name = null)
        {
            if (!float.IsFinite(strength) || strength <= 0) return false;
            name ??= texture.Kind.ToString().ToLowerInvariant();
            if (texture.Side == HapticSide.Speaker) return PlaySound(texture, strength, delay, name);
            if (!TexturesFelt)
            {
                if (fallback is { } pulse) Play(pulse, strength, delay, name);
                return false;
            }
            var scaled = strength * _strength * _textureStrength;
            if (scaled <= 0) return true;
            ControllerService.Haptic(texture.Native(scaled, Math.Max(0, delay)));
            Remember(string.Format(CultureInfo.InvariantCulture, "{0} on the coils ({1:0.##} s)", name, texture.Attack + texture.Hold + texture.Release));
            return true;
        }

        internal static void Hold(HapticLoop loop, float strength)
        {
            loop.Strength = float.IsFinite(strength) ? Math.Clamp(strength, 0, 1) : 0;
            loop.PlayedAt = Time.unscaledTime;
            if (loop.Listed) return;
            loop.Listed = true;
            Loops.Add(loop);
            EnsureTicking();
        }

        // Once a frame from the mixer: each loop on the coils while they're felt, its fallback into the motors otherwise.
        // A loop past its last call is sent at nothing once, which lets it go.
        private static void MixLoops(float now, ref float low, ref float high)
        {
            var coils = TexturesFelt;
            var speaker = SpeakerHeard;
            var scale = _strength * _textureStrength;
            for (var i = Loops.Count - 1; i >= 0; i--)
            {
                var loop = Loops[i];
                var playing = now - loop.PlayedAt <= LoopStaleSeconds;
                if (!playing)
                {
                    Loops.RemoveAt(i);
                    loop.Listed = false;
                }
                // A loop on the speaker plays at the speaker's level and has no rumble to fall back on.
                if (loop.Texture.Side == HapticSide.Speaker)
                {
                    if (ControllerService.Coils) ControllerService.Haptic(loop.Texture.Native(playing && speaker ? loop.Strength : 0, 0, loop.Id));
                    continue;
                }
                if (ControllerService.Coils)
                    ControllerService.Haptic(loop.Texture.Native(playing && coils ? loop.Strength * scale : 0, 0, loop.Id));
                if (playing && !coils)
                {
                    low = Math.Max(low, loop.FallbackLow * loop.Strength);
                    high = Math.Max(high, loop.FallbackHigh * loop.Strength);
                }
            }
        }

        private static string TextureStatus()
        {
            var seen = ControllerService.Seen;
            if (ControllerService.Coils)
                return string.Format(CultureInfo.InvariantCulture, "HD haptics on the coils{0}, {1} loops, strength {2:0%}",
                    seen.Link == ControllerService.PadLink.Bluetooth ? " over Bluetooth" : "", Loops.Count, _textureStrength);
            if (seen.HapticsError != 0) return string.Format(CultureInfo.InvariantCulture, "HD haptics off (error 0x{0:x8})", seen.HapticsError);
            return "HD haptics off (no DualSense in use)";
        }
    }
}
