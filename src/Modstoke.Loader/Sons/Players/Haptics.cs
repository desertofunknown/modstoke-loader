// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading;
using HarmonyLib;
using Modstoke.Loader;
using Modstoke.Sons.Combat;
using RedLoader;
using UnityEngine;
using Gamepad = UnityEngine.InputSystem.Gamepad;
using GameInput = global::Sons.Input.InputSystem;
using InputManager = global::Sons.Input.InputManager;
using RumbleProfile = global::Sons.Input.RumbleProfile;

namespace Modstoke.Sons
{
    /// <summary>A pulse on the pad's two motors: each one's strength (0 to 1) held for <paramref name="Hold"/> seconds, then
    /// easing out to nothing by <paramref name="Seconds"/>. Low is the heavy motor, High the light quick one.</summary>
    public readonly record struct HapticPulse(float Low, float High, float Seconds, float Hold = 0);

    public enum GameRumbleKind
    {
        Other,
        /// <summary>The held gun's own fire rumble.</summary>
        Fire,
    }

    /// <summary>A rumble the game asked for by its profile name, before it plays. A handler that plays its own instead sets
    /// <see cref="Handled"/>.</summary>
    public sealed class GameRumble
    {
        internal GameRumble(string id, GameRumbleKind kind) => (Id, Kind) = (id, kind);

        public string Id { get; }

        public GameRumbleKind Kind { get; }

        public bool Handled { get; set; }
    }

    // The pad's motors, shared. The game plays one rumble at a time and a new one cuts the last short; here every pulse
    // asked for plays at once, each motor taking the strongest, and the game's own profiles join them, sampled from their
    // curves as the game samples them (seconds over the profile's length). The game's Rumble setting and the pad being
    // the device in use gate it all as they gated the game's; the player's strength scales everything.
    public static partial class Haptics
    {
        private const int HistoryLength = 8;
        private const float Unchanged = 0.004f;

        private struct Playing
        {
            internal string Name;
            internal float Start, Seconds, Hold, Low, High, Stretch;
            internal RumbleProfile Profile;
        }

        private static readonly List<Playing> Pulses = new();
        private static readonly Queue<string> History = new();
        private static readonly Dictionary<string, RumbleProfile> Profiles = new(StringComparer.Ordinal);
        private static int _installed;
        private static bool _hooked, _ticking, _trace, _failed;
        private static float _strength = 1, _low, _high, _peakLow, _peakHigh;
        private static IntPtr _profilesFrom;
        private static Action<GameRumble> _requested;

        /// <summary>The player's scale on every rumble, the game's included, from 0 (none) to 1.</summary>
        public static float Strength
        {
            get => _strength;
            set => _strength = float.IsFinite(value) ? Math.Clamp(value, 0, 1) : 1;
        }

        /// <summary>A developer's switch: treat the input as a pad's and keep mixing with the game in the background (Unity
        /// holds a pad's motors still there), for tests without one in hand.</summary>
        public static bool ForcePad { get; set; }

        /// <summary>Whether a pulse would be felt now: the game's Rumble setting on, a pad connected and in use.</summary>
        public static bool Felt => RumbleSetting() && Pad() != null && (ForcePad || IsGamePad());

        /// <summary>Raised on the main thread for each rumble the game asks for, before it plays through the mixer.</summary>
        public static event Action<GameRumble> GameRumbleRequested
        {
            add => _requested += value;
            remove => _requested -= value;
        }

        /// <summary>Plays a pulse after <paramref name="delay"/> seconds, scaled by <paramref name="scale"/> on both motors.</summary>
        public static void Play(HapticPulse pulse, float scale = 1, float delay = 0, string name = null)
        {
            if (!float.IsFinite(pulse.Seconds) || pulse.Seconds <= 0 || !float.IsFinite(scale) || scale <= 0) return;
            Add(new Playing
            {
                Name = name ?? "pulse",
                Start = Time.unscaledTime + Math.Max(0, delay),
                Seconds = pulse.Seconds,
                Hold = Math.Clamp(pulse.Hold, 0, pulse.Seconds),
                Low = Math.Clamp(pulse.Low * scale, 0, 1),
                High = Math.Clamp(pulse.High * scale, 0, 1),
            });
        }

        /// <summary>Plays one of the game's rumble profiles, its time stretched and each motor scaled. False when the game
        /// has no profile of that name.</summary>
        public static bool PlayGame(string profile, float stretch = 1, float low = 1, float high = 1, float delay = 0)
        {
            if (!TryProfile(profile, out var found) || !float.IsFinite(stretch) || stretch <= 0) return false;
            var length = found._length;
            if (!float.IsFinite(length) || length <= 0) return false;
            Add(new Playing
            {
                Name = profile,
                Start = Time.unscaledTime + Math.Max(0, delay),
                Seconds = length * stretch,
                Stretch = stretch,
                Low = float.IsFinite(low) ? Math.Max(0, low) : 1,
                High = float.IsFinite(high) ? Math.Max(0, high) : 1,
                Profile = found,
            });
            return true;
        }

        /// <summary>A game profile's length in seconds and each motor's highest value over it.</summary>
        public static bool TryDescribe(string profile, out float seconds, out float lowPeak, out float highPeak)
        {
            seconds = lowPeak = highPeak = 0;
            if (!TryProfile(profile, out var found)) return false;
            seconds = found._length;
            for (var i = 0; i <= 40; i++)
            {
                var t = seconds * i / 40;
                lowPeak = Math.Max(lowPeak, Sample(found._lowFrequencyCurve, t));
                highPeak = Math.Max(highPeak, Sample(found._highFrequencyCurve, t));
            }
            return true;
        }

        /// <summary>Ends every pulse and stops the motors.</summary>
        public static void Stop()
        {
            Pulses.Clear();
            Set(0, 0);
        }

        internal static void InstallHarmonyPatch(HarmonySupportSnapshot support, Action<string> warning)
        {
            if (Interlocked.Exchange(ref _installed, 1) != 0 || GameBuild.IsDedicatedServer) return;
            RegisterCommand();
            StartController();
            if (support == null || !support.SafeForHarmonyPatches)
            {
                warning?.Invoke("Shared controller rumble is unavailable: Harmony support is not ready; the game's own rumble stays.");
                return;
            }
            try
            {
                var harmony = new HarmonyLib.Harmony(RuntimeEntryPoint.PluginGuid + ".sons-haptics");
                var named = AccessTools.Method(typeof(GameInput), nameof(GameInput.Rumble), new[] { typeof(string), typeof(bool) })
                    ?? throw new MissingMethodException("InputSystem.Rumble(string, bool)");
                var levels = AccessTools.Method(typeof(GameInput), nameof(GameInput.Rumble), new[] { typeof(float), typeof(float), typeof(float) })
                    ?? throw new MissingMethodException("InputSystem.Rumble(float, float, float)");
                harmony.Patch(named, prefix: new HarmonyMethod(typeof(Haptics), nameof(BeforeNamed)));
                harmony.Patch(levels, prefix: new HarmonyMethod(typeof(Haptics), nameof(BeforeLevels)));
                _hooked = true;
                HookVoice(harmony, warning);
            }
            catch (Exception error)
            {
                warning?.Invoke("Shared controller rumble is unavailable (" + error.Message + "); the game's own rumble stays.");
            }
        }

        // The game's gate first, as it was: a rumble not forced plays only while the pad is the device in use.
        private static bool BeforeNamed(string __0, bool __1, ref bool __result)
        {
            if (_failed) return true;
            try
            {
                __result = false;
                if (!__1 && !ForcePad && !IsGamePad()) return false;
                __result = true;
                var request = new GameRumble(__0 ?? "", FireRumble(__0) ? GameRumbleKind.Fire : GameRumbleKind.Other);
                if (_requested != null) Modding.Dispatch("Haptics.GameRumbleRequested", _requested, request);
                if (!request.Handled) PlayGame(request.Id);
                if (_trace) Log("the game asked for " + request.Id + (request.Kind == GameRumbleKind.Fire ? " (fire)" : "")
                    + (request.Handled ? ", played by a mod" : ""));
                return false;
            }
            catch (Exception error)
            {
                Fail(error);
                return true;
            }
        }

        private static bool BeforeLevels(float __0, float __1, float __2, ref bool __result)
        {
            if (_failed) return true;
            try
            {
                __result = false;
                if (!ForcePad && !IsGamePad()) return false;
                __result = true;
                Play(new HapticPulse(__0, __1, __2, __2), name: "game levels");
                return false;
            }
            catch (Exception error)
            {
                Fail(error);
                return true;
            }
        }

        private static bool FireRumble(string id)
        {
            var fire = WeaponHandling.HeldFireRumble;
            return !string.IsNullOrEmpty(id) && string.Equals(fire, id, StringComparison.Ordinal);
        }

        private static void Add(Playing pulse)
        {
            Pulses.Add(pulse);
            Remember(string.Format(CultureInfo.InvariantCulture, "{0} ({1:0.##} s)", pulse.Name, pulse.Seconds));
            if (_trace && pulse.Profile == null)
                Log(string.Format(CultureInfo.InvariantCulture, "{0}: low {1:0.00}, high {2:0.00}, {3:0.000} s, held {4:0.000} s",
                    pulse.Name, pulse.Low, pulse.High, pulse.Seconds, pulse.Hold));
            EnsureTicking();
        }

        private static void Remember(string line)
        {
            if (History.Count == HistoryLength) History.Dequeue();
            History.Enqueue(line);
        }

        private static void EnsureTicking()
        {
            if (_ticking) return;
            _ticking = true;
            GlobalEvents.OnLateUpdate.Subscribe(Mix);
        }

        // Once a frame: each pulse's level now, the strongest per motor, the player's scale, and the motors told only of a
        // change. The game's own worker never runs while the hook holds, so nothing else sets them. With the controller
        // service running it runs every frame, as the service wants.
        private static void Mix()
        {
            if (Pulses.Count == 0 && Loops.Count == 0 && _low == 0 && _high == 0 && !ControllerService.Running) return;
            try
            {
                var now = Time.unscaledTime;
                float low = 0, high = 0;
                for (var i = Pulses.Count - 1; i >= 0; i--)
                {
                    var pulse = Pulses[i];
                    var t = now - pulse.Start;
                    if (t < 0) continue;
                    if (t >= pulse.Seconds)
                    {
                        Pulses.RemoveAt(i);
                        continue;
                    }
                    float l, h;
                    if (pulse.Profile != null)
                    {
                        if (pulse.Profile.WasCollected)
                        {
                            Pulses.RemoveAt(i);
                            continue;
                        }
                        var at = t / pulse.Stretch;
                        l = Sample(pulse.Profile._lowFrequencyCurve, at) * pulse.Low;
                        h = Sample(pulse.Profile._highFrequencyCurve, at) * pulse.High;
                    }
                    else
                    {
                        var fade = t <= pulse.Hold ? 1 : 1 - (t - pulse.Hold) / Math.Max(0.001f, pulse.Seconds - pulse.Hold);
                        fade *= fade;
                        l = pulse.Low * fade;
                        h = pulse.High * fade;
                    }
                    low = Math.Max(low, l);
                    high = Math.Max(high, h);
                }
                if (ControllerService.Coils)
                {
                    TickWorld(now);
                    TickSpeaker(now);
                }
                MixLoops(now, ref low, ref high);
                if (!RumbleSetting())
                {
                    Pulses.Clear();
                    low = high = 0;
                }
                else if (!ForcePad && (!Application.isFocused || !IsGamePad()))
                {
                    low = high = 0;
                }
                low = Math.Clamp(low * _strength, 0, 1);
                high = Math.Clamp(high * _strength, 0, 1);
                if (ControllerService.Running) MixController(now, low, high);
                else Set(low, high);
            }
            catch (Exception error)
            {
                Pulses.Clear();
                TriggerPulses.Clear();
                Loops.Clear();
                Fail(error);
            }
        }

        private static void Set(float low, float high)
        {
            if (Math.Abs(low - _low) < Unchanged && Math.Abs(high - _high) < Unchanged && (low > 0 || _low == 0) && (high > 0 || _high == 0)) return;
            _low = low;
            _high = high;
            _peakLow = Math.Max(_peakLow, low);
            _peakHigh = Math.Max(_peakHigh, high);
            if (_trace) Log(string.Format(CultureInfo.InvariantCulture, "motors at {0:0.000} s: low {1:0.00}, high {2:0.00}", Time.unscaledTime, low, high));
            try
            {
                Pad()?.SetMotorSpeeds(low, high);
            }
            catch (Exception)
            {
                // A pad pulled out mid-pulse: nothing to set.
            }
        }

        private static float Sample(AnimationCurve curve, float t)
        {
            if (curve == null) return 0;
            var value = curve.Evaluate(t);
            return float.IsFinite(value) ? Math.Clamp(value, 0, 1) : 0;
        }

        private static bool TryProfile(string id, out RumbleProfile profile)
        {
            profile = null;
            return !string.IsNullOrEmpty(id) && LoadProfiles() && Profiles.TryGetValue(id, out profile) && profile != null && !profile.WasCollected;
        }

        // The game's profiles by name, read again only when its table object changes.
        private static bool LoadProfiles()
        {
            if (!InputManager.TryGetInstance(out var manager) || manager == null) return false;
            var source = manager._rumbleProfiles;
            if (source == null) return false;
            if (source.Pointer == _profilesFrom) return true;
            Profiles.Clear();
            _profilesFrom = source.Pointer;
            var list = source._profiles;
            if (list == null) return true;
            for (var i = 0; i < list.Count; i++)
            {
                var each = list[i];
                var name = each?._name;
                if (!string.IsNullOrEmpty(name)) Profiles[name] = each;
            }
            return true;
        }

        private static bool RumbleSetting()
        {
            try { return InputManager.RumbleEnabled; }
            catch (Exception) { return false; }
        }

        internal static bool IsGamePad()
        {
            try { return GameInput.IsGamePad; }
            catch (Exception) { return false; }
        }

        private static Gamepad Pad()
        {
            try { return Gamepad.current; }
            catch (Exception) { return null; }
        }

        private static void Fail(Exception error)
        {
            if (_failed) return;
            _failed = true;
            Set(0, 0);
            RuntimeEntryPoint.LogSource?.LogWarning("Shared controller rumble stopped; the game's own rumble is back: " + error.Message);
        }

        private static void Log(string line) => RuntimeEntryPoint.LogSource?.LogInfo("[Haptics] " + line);

        private static void RegisterCommand()
        {
            if (!ServerHosting.RegisterCommand("input.rumble", "input.rumble [status | profiles | curve <profile> | trace on|off | pad on|off | play <profile> [stretch] | "
                + "pulse <low> <high> <seconds> [hold] | stop]: the controller's rumble. status: the gates, the strength, what plays and "
                + "what played; profiles: the game's rumble profiles with their length and each motor's peak; curve: one sampled; trace logs each rumble "
                + "and each level set on the motors; "
                + "pad on reads the input as a pad's and keeps mixing with the game in the background, where Unity holds a pad's motors "
                + "still (a test switch, gone at the next start); "
                + "play and pulse play one through the mixer.",
                Command))
                RuntimeEntryPoint.LogSource?.LogWarning("The input.rumble console command is taken.");
            if (!ServerHosting.RegisterCommand("input.pad", "input.pad [status | trigger left|right <feel> | buzz left|right <strength> <seconds> | light auto|off|<r> <g> <b> | "
                + "texture <kind> <hz> [<hz end>] [<seconds>] [<strength>] [left|right|speaker] | sounds on|off | speaker <level> | radio test | "
                + "gyro [off|aiming|always] [<speed>] [invert|upright]]: "
                + "the controller service. status: the pads it sees, the one in use with its battery and trigger state, and what it was sent; "
                + "trigger sets a trigger's feel (off, resistance <start> <force>, slope <start> <end> <from> <to>, wall <start> <end> <force>, "
                + "bow <start> <end> <force> <snap>, vibration <start> <amplitude> <hz>, machine <start> <end> <amplitude> <amplitude> <hz> <tenths>; zones 0 to 9, forces 1 to 8) until a mod sets it again; "
                + "buzz plays a trigger rumble; light sets the light's colour, leaves it alone, or gives it back to the game; texture plays one on a DualSense's coils "
                + "(click, thump, buzz, noise or patter; on a DualSense), or on its speaker (strike and static are for the speaker); sounds on logs the game's one-shots at the player, to find a path for a sound cue; "
                + "speaker sets the pad speaker's level (0 to 1) until the next start; radio test plays a squelch and a made-up voice through the radio path; "
                + "gyro shows gyro aim and changes its mode, "
                + "speed and pitch until the next start; touch shows the touchpad gestures, turns them on or off until the next start, "
                + "or plays one as if made on the pad.",
                PadCommand))
                RuntimeEntryPoint.LogSource?.LogWarning("The input.pad console command is taken.");
        }

        private static ServerHostReply Command(ServerHostRequest request)
        {
            var words = (request.Arguments ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var c = CultureInfo.InvariantCulture;
            const string Usage = "Usage: input.rumble [status | profiles | curve <profile> | trace on|off | pad on|off | play <profile> [stretch] | pulse <low> <high> <seconds> [hold] | stop]";
            var verb = words.Length == 0 ? "status" : words[0].ToLowerInvariant();
            switch (verb)
            {
                case "status":
                    return ServerHostReply.Ok(null, Status());
                case "profiles":
                {
                    if (!LoadProfiles() || Profiles.Count == 0) return ServerHostReply.Ok(null, "the game has no rumble profiles loaded");
                    var text = new StringBuilder(Profiles.Count + " rumble profiles:");
                    foreach (var name in Profiles.Keys)
                    {
                        TryDescribe(name, out var seconds, out var lowPeak, out var highPeak);
                        text.Append(c, $"\n  {name}: {seconds:0.000} s, low peak {lowPeak:0.00}, high peak {highPeak:0.00}");
                    }
                    var fire = WeaponHandling.HeldFireRumble;
                    if (!string.IsNullOrEmpty(fire)) text.Append("\nthe held gun fires with ").Append(fire);
                    return ServerHostReply.Ok(null, text.ToString());
                }
                case "curve" when words.Length == 2:
                {
                    if (!TryProfile(words[1], out var found)) return ServerHostReply.Fail("profile", "No rumble profile " + words[1] + ".");
                    var length = found._length;
                    var text = new StringBuilder(words[1]).Append(c, $", {length:0.000} s (time: low high):");
                    for (var i = 0; i <= 16; i++)
                    {
                        var t = length * i / 16;
                        text.Append(c, $"\n  {t:0.000}: {Sample(found._lowFrequencyCurve, t):0.00} {Sample(found._highFrequencyCurve, t):0.00}");
                    }
                    return ServerHostReply.Ok(null, text.ToString());
                }
                case "trace" when words.Length == 2 && (words[1] == "on" || words[1] == "off"):
                    _trace = words[1] == "on";
                    return ServerHostReply.Ok(null, "rumble trace " + words[1]);
                case "pad" when words.Length == 2 && (words[1] == "on" || words[1] == "off"):
                    ForcePad = words[1] == "on";
                    return ServerHostReply.Ok(null, ForcePad ? "rumble reads the input as a pad's (a test switch)" : "rumble follows the device in use");
                case "play" when words.Length is 2 or 3:
                {
                    var stretch = words.Length == 3 && float.TryParse(words[2], NumberStyles.Float, c, out var s) ? s : 1;
                    return PlayGame(words[1], stretch) ? ServerHostReply.Ok(null, "playing " + words[1]) : ServerHostReply.Fail("profile", "No rumble profile " + words[1] + ".");
                }
                case "pulse" when words.Length is 4 or 5
                    && float.TryParse(words[1], NumberStyles.Float, c, out var low) && float.TryParse(words[2], NumberStyles.Float, c, out var high)
                    && float.TryParse(words[3], NumberStyles.Float, c, out var seconds):
                {
                    var hold = words.Length == 5 && float.TryParse(words[4], NumberStyles.Float, c, out var h) ? h : 0;
                    Play(new HapticPulse(low, high, seconds, hold), name: "console");
                    return ServerHostReply.Ok(null, "playing a pulse");
                }
                case "stop":
                    Stop();
                    return ServerHostReply.Ok(null, "stopped");
                default:
                    return ServerHostReply.Fail("usage", Usage);
            }
        }

        private static string Status()
        {
            var c = CultureInfo.InvariantCulture;
            var pad = Pad();
            var text = new StringBuilder();
            text.Append(_hooked ? (_failed ? "stopped after an error (the game's own rumble plays)" : "shared") : "not hooked (the game's own rumble plays)");
            text.Append(c, $" | strength {_strength:0%} | game setting {(RumbleSetting() ? "on" : "off")} | pad {(pad == null ? "none" : pad.displayName)}");
            text.Append(" | in use ").Append(ForcePad ? "forced" : IsGamePad() ? "pad" : "keyboard and mouse");
            text.Append(c, $" | now low {_low:0.00} high {_high:0.00}, highest set low {_peakLow:0.00} high {_peakHigh:0.00}");
            text.Append(" | playing ").Append(Pulses.Count);
            text.Append(" | last: ").Append(History.Count == 0 ? "none" : string.Join(", ", History));
            text.Append('\n').Append(ControllerStatus());
            _peakLow = _peakHigh = 0;
            return text.ToString();
        }
    }
}
