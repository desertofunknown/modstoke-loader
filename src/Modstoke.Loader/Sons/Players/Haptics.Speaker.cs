// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Globalization;
using HarmonyLib;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using Modstoke.Loader;
using UnityEngine;

namespace Modstoke.Sons
{
    // The DualSense's speaker, on by default: sounds from the hands (textures on HapticSide.Speaker) and the
    // walkie-talkie. Voice the game plays over the radio (not positional) comes out of the pad as well as the game's own
    // mix, with a squelch as each friend starts and stops; keying your own radio clicks, and the pad's mic button lights
    // while it's keyed. A headset in the pad's jack takes the sound instead of the speaker.
    public static partial class Haptics
    {
        private const string SpeakerKey = "padSpeaker";
        private const float DefaultSpeakerLevel = .7f;
        // Steam hands voice over a few times a second while someone talks; a longer gap ends the transmission.
        private const float RadioGap = .45f;

        // A walkie-talkie's band: its static and its voice sit between these.
        private const float RadioLow = 500, RadioHigh = 3500;
        private static readonly HapticTexture KeyClick = HapticTexture.Strike(3200, 1800, .0015f, .0004f, HapticSide.Speaker);
        private static readonly HapticTexture KeyHiss = HapticTexture.Static(RadioLow, RadioHigh, .025f, HapticSide.Speaker);
        private static readonly HapticTexture UnkeyClick = HapticTexture.Strike(2800, 1500, .0015f, .0004f, HapticSide.Speaker);
        private static readonly HapticTexture SquelchBreak = HapticTexture.Static(RadioLow, RadioHigh, .05f, HapticSide.Speaker);
        private static readonly HapticTexture SquelchTail = HapticTexture.Static(RadioLow, RadioHigh, .15f, HapticSide.Speaker);

        private static float _speakerLevel = DefaultSpeakerLevel, _radioHeardAt = float.NegativeInfinity;
        private static bool _radioIn, _keyed, _voiceHooked, _voiceFailed;
        private static int _voiceRate, _radioBlocks;

        /// <summary>The pad speaker's level, from 0 (off) to 1.</summary>
        public static float SpeakerLevel
        {
            get => _speakerLevel;
            set => _speakerLevel = float.IsFinite(value) ? Math.Clamp(value, 0, 1) : DefaultSpeakerLevel;
        }

        /// <summary>Whether a sound on the speaker would be heard now: a DualSense in use with its coils fed, the speaker on
        /// and the game in front.</summary>
        public static bool SpeakerHeard => ControllerService.Coils && _speakerLevel > 0 && Application.isFocused && (ForcePad || IsGamePad());

        /// <summary>Plays mono voice on the pad's speaker, <paramref name="rate"/> samples a second, through a radio's band.
        /// Hand it over as it arrives: it starts a moment after the first block and never runs half a second behind.</summary>
        public static bool PlayVoice(ReadOnlySpan<float> samples, int rate)
        {
            if (!SpeakerHeard) return false;
            ControllerService.Speech(samples, rate);
            return true;
        }

        // Play's way for a texture on the speaker: the speaker's level applies, not the rumble's.
        private static bool PlaySound(HapticTexture texture, float strength, float delay, string name)
        {
            if (!SpeakerHeard) return false;
            ControllerService.Haptic(texture.Native(strength, Math.Max(0, delay)));
            Remember(string.Format(CultureInfo.InvariantCulture, "{0} on the speaker ({1:0.##} s)", name, texture.Attack + texture.Hold + texture.Release));
            return true;
        }

        private static float ReadSpeakerLevel()
            => float.TryParse(RuntimePreferences.ReadText(SpeakerKey, "0.7"), NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
                ? value : DefaultSpeakerLevel;

        // With the rest of the haptics hooks. The voice is presentation only, so a failure loses just the radio.
        private static void HookVoice(HarmonyLib.Harmony harmony, Action<string> warning)
        {
            try
            {
                var apply = AccessTools.Method(typeof(CoopSteamVoicePlayer), nameof(CoopSteamVoicePlayer.ApplySamples),
                    new[] { typeof(Il2CppStructArray<float>), typeof(int), typeof(ulong), typeof(bool), typeof(Transform), typeof(IPlayerState) })
                    ?? throw new MissingMethodException("CoopSteamVoicePlayer.ApplySamples");
                harmony.Patch(apply, postfix: new HarmonyMethod(typeof(Haptics), nameof(AfterVoice)));
                _voiceHooked = true;
            }
            catch (Exception error)
            {
                warning?.Invoke("Radio voice on the controller speaker is unavailable: " + error.Message);
            }
        }

        // Each voice block the game plays, muted players included (it checks inside). Radio voice from a player not muted
        // here goes to the speaker too; the squelch plays at once, the voice after its cushion.
        private static unsafe void AfterVoice(Il2CppStructArray<float> __0, int __1, ulong __2, bool __3)
        {
            if (__3 || _voiceFailed || __0 == null || !SpeakerHeard) return;
            try
            {
                if (CoopSteamVoicePlayer.IsPlayerSourceMuted(__2)) return;
                if (_voiceRate == 0)
                {
                    _voiceRate = CoopSteamVoicePlayer.CHANNEL_COUNT == 1 ? CoopSteamVoicePlayer.FREQUENCY : -1;
                    if (_voiceRate < 0) Log("radio voice has " + CoopSteamVoicePlayer.CHANNEL_COUNT + " channels; the speaker takes mono only");
                }
                var count = Math.Min(__1, __0.Length);
                if (_voiceRate <= 0 || count <= 0) return;
                if (!_radioIn) Play(SquelchBreak, .45f, name: "radio squelch");
                (_radioIn, _radioHeardAt) = (true, Time.unscaledTime);
                _radioBlocks++;
                // An IL2CPP array's elements start four pointers into the object.
                ControllerService.Speech(new ReadOnlySpan<float>((void*)(__0.Pointer + 4 * IntPtr.Size), count), _voiceRate);
            }
            catch (Exception error)
            {
                _voiceFailed = true;
                RuntimeEntryPoint.LogSource?.LogWarning("[Haptics] Radio voice stopped reaching the controller speaker: " + error.Message);
            }
        }

        // Each frame from the mixer while the pad's audio is fed: the end of a friend's transmission, and keying your own.
        private static void TickSpeaker(float now)
        {
            if (_radioIn && now - _radioHeardAt > RadioGap)
            {
                _radioIn = false;
                Play(SquelchTail, .5f, name: "radio squelch tail");
            }
            var keyed = RadioKeyed();
            if (keyed == _keyed) return;
            _keyed = keyed;
            if (keyed)
            {
                Play(KeyClick, .6f, name: "radio keyed");
                Play(KeyHiss, .3f, .015f, name: "radio keyed");
            }
            else
            {
                Play(UnkeyClick, .5f, name: "radio let go");
                Play(SquelchTail, .35f, .01f, name: "radio let go");
            }
        }

        // The local microphone open and going out over the radio rather than into the air.
        private static bool RadioKeyed() => PlayerVoice.MicOpen && PlayerVoice.Radio && GameRuntime.IsInWorld;

        // A made-up voice for the console's radio test: two syllables of a buzz at a speaking pitch, as Steam would hand
        // it over in one block.
        private static void PlayTestVoice()
        {
            const int rate = 24000;
            var samples = new float[rate * 45 / 100];
            for (var n = 0; n < samples.Length; n++)
            {
                var t = (float)n / rate;
                var pitch = 135 + 15 * MathF.Sin(t * 9);
                var syllables = MathF.Pow(Math.Max(0, MathF.Sin(t / .45f * 2 * MathF.PI)), .6f);
                float value = 0;
                for (var harmonic = 1; harmonic <= 16; harmonic++)
                    value += MathF.Sin(2 * MathF.PI * pitch * harmonic * t) / harmonic * (harmonic is >= 4 and <= 8 ? 2 : 1);
                samples[n] = value * syllables * .2f;
            }
            Play(SquelchBreak, .45f, name: "radio squelch");
            PlayVoice(samples, rate);
            Play(SquelchTail, .5f, .65f, name: "radio squelch tail");
        }

        private static string SpeakerStatus()
        {
            if (!ControllerService.Coils) return "speaker off (no DualSense in use)";
            if (_speakerLevel <= 0) return "speaker off";
            var seen = ControllerService.Seen;
            return string.Format(CultureInfo.InvariantCulture, "speaker {0:0%} {1}, radio {2} ({3} blocks heard, {4} taken)",
                _speakerLevel, seen.Headphones != 0 ? "to the headset" : "on the pad",
                !_voiceHooked ? "not hooked" : _voiceFailed ? "failed" : _radioIn ? "talking" : "quiet", _radioBlocks, seen.SpeechBlocks);
        }
    }
}
