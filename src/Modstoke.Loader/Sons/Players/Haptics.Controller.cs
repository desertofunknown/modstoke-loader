// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Modstoke.Loader;
using TheForest.Utils;
using UnityEngine;

namespace Modstoke.Sons
{
    public enum PadTrigger
    {
        Left,
        Right,
    }

    public enum TriggerFeelKind : byte
    {
        Off,
        Resistance,
        Slope,
        Wall,
        Bow,
        Vibration,
        Machine,
    }

    /// <summary>How a DualSense trigger pushes back on the finger. Its travel is ten zones, 0 at rest and 9 pulled all the
    /// way, and forces run from 1 (light) to 8 (firm). Xbox triggers have no resistance and ignore it.</summary>
    public readonly record struct TriggerFeel
    {
        private TriggerFeel(TriggerFeelKind kind, int start, int end, int strength, int endStrength, int frequency, int period = 0)
        {
            Kind = kind;
            Start = (byte)Math.Clamp(start, 0, 9);
            End = (byte)Math.Clamp(end, 0, 9);
            Strength = (byte)Math.Clamp(strength, 0, 8);
            EndStrength = (byte)Math.Clamp(endStrength, 0, 8);
            Frequency = (byte)Math.Clamp(frequency, 0, 255);
            Period = (byte)Math.Clamp(period, 0, 255);
        }

        public TriggerFeelKind Kind { get; }
        public byte Start { get; }
        public byte End { get; }
        public byte Strength { get; }
        public byte EndStrength { get; }
        public byte Frequency { get; }

        /// <summary>A machine's beat, in tenths of a second.</summary>
        public byte Period { get; }

        public static TriggerFeel Off => default;

        /// <summary>Even resistance from a zone to the end of the pull.</summary>
        public static TriggerFeel Resistance(int start, int strength) => new(TriggerFeelKind.Resistance, start, 9, strength, 0, 0);

        /// <summary>Resistance that grows (or falls) from one zone to another, then holds.</summary>
        public static TriggerFeel Slope(int start, int end, int from, int to) => new(TriggerFeelKind.Slope, start, end, from, to, 0);

        /// <summary>A wall between two zones that gives way when pushed through, as a trigger breaks. Start 2 to 7, end after
        /// start up to 8.</summary>
        public static TriggerFeel Wall(int start, int end, int strength) => new(TriggerFeelKind.Wall, start, end, strength, 0, 0);

        /// <summary>A bowstring: tension building between two zones that snaps back when let go.</summary>
        public static TriggerFeel Bow(int start, int end, int strength, int snap) => new(TriggerFeelKind.Bow, start, end, strength, snap, 0);

        /// <summary>The trigger buzzing from a zone on, at a frequency in hertz.</summary>
        public static TriggerFeel Vibration(int start, int amplitude, int frequency) => new(TriggerFeelKind.Vibration, start, 9, amplitude, 0, frequency);

        /// <summary>An engine under the finger between two zones: the trigger buzzes at <paramref name="frequency"/> hertz,
        /// beating between two amplitudes (1 to 8) every <paramref name="period"/> tenths of a second. On an Xbox pad it runs
        /// the trigger's motor once the trigger is pulled into those zones.</summary>
        public static TriggerFeel Machine(int start, int end, int first, int second, int frequency, int period)
            => new(TriggerFeelKind.Machine, start, end, first, second, frequency, period);

        // Forces scaled by the player's setting; a force that was there stays at least 1 until the setting reaches 0.
        internal ControllerService.Feel Scaled(float scale)
        {
            static byte Scale(byte force, float scale) => force == 0 || scale <= 0 ? (byte)0 : (byte)Math.Clamp(MathF.Round(force * scale), 1, 8);
            if (Kind == TriggerFeelKind.Off || scale <= 0) return default;
            return new ControllerService.Feel
            {
                Kind = (byte)Kind,
                Start = Start,
                End = End,
                Strength = Scale(Strength, scale),
                EndStrength = Kind == TriggerFeelKind.Bow ? EndStrength : Scale(EndStrength, scale),
                Frequency = Frequency,
                Period = Period,
            };
        }

        public override string ToString() => Kind switch
        {
            TriggerFeelKind.Off => "off",
            TriggerFeelKind.Resistance => $"resistance from {Start}, force {Strength}",
            TriggerFeelKind.Slope => $"slope {Start}-{End}, force {Strength} to {EndStrength}",
            TriggerFeelKind.Wall => $"wall {Start}-{End}, force {Strength}",
            TriggerFeelKind.Bow => $"bow {Start}-{End}, force {Strength}, snap {EndStrength}",
            TriggerFeelKind.Machine => $"machine {Start}-{End}, amplitude {Strength}/{EndStrength}, {Frequency} Hz, beat {Period / 10f:0.0} s",
            _ => $"vibration from {Start}, amplitude {Strength}, {Frequency} Hz",
        };
    }

    /// <summary>The controller in the player's hands, as the Loader's controller service sees it.</summary>
    /// <param name="Kind">"DualSense", "DualSense Edge", "Xbox", or null when the service has no pad in use.</param>
    /// <param name="Connection">"USB", "Bluetooth", "wired" or "wireless".</param>
    /// <param name="Battery">0 to 100, or -1 when the pad doesn't say.</param>
    /// <param name="Coils">Whether it plays <see cref="HapticTexture"/>s on its voice coils (a DualSense, on USB or Bluetooth).</param>
    public readonly record struct PadInfo(string Kind, string Connection, int Battery, bool Charging, bool AdaptiveTriggers, bool TriggerRumble, bool Coils);

    // The parts of a pad Unity's input can't reach, through the native controller service: DualSense adaptive triggers and
    // light bar, and the trigger motors of Xbox pads, all on by default. A mod sets a trigger's feel and it holds until
    // set again; the Loader frees both triggers whenever the player's hands can't be on the game (another window, the
    // keyboard in use, a menu, the pause menu, death). The light shows health unless a mod sets a colour.
    public static partial class Haptics
    {
        // The beat steps 30 times a second: smooth to the eye, and a third of the reports a Bluetooth link would get.
        private const float HealthReadSeconds = .1f, CriticalHealth = .25f, PulseHertz = 1.2f, PulseSteps = 30f;
        private const string SectionId = "modstoke.controller", TriggersKey = "padTriggers", TriggerRumbleKey = "padTriggerRumble", LightKey = "padLight";

        private static readonly Color32 Healthy = new(24, 170, 60, 255), Hurt = new(230, 130, 0, 255), Critical = new(235, 20, 10, 255);
        private static readonly Color32 Dead = new(50, 0, 0, 255), Idle = new(160, 64, 36, 255);

        private struct TriggerPulse
        {
            internal PadTrigger Trigger;
            internal float Start, Seconds, Strength;
        }

        private static readonly List<TriggerPulse> TriggerPulses = new();
        private static readonly TriggerFeel[] Feels = new TriggerFeel[2];
        private static float _triggerStrength = 1, _triggerRumble = 1, _health = 1, _healthAt = float.NegativeInfinity;
        private static bool _dead;
        private static Color32? _lightColour;

        /// <summary>The player's scale on trigger resistance, from 0 (triggers always free) to 1.</summary>
        public static float TriggerStrength
        {
            get => _triggerStrength;
            set => _triggerStrength = float.IsFinite(value) ? Math.Clamp(value, 0, 1) : 1;
        }

        /// <summary>The player's scale on trigger rumble, from 0 (none) to 1.</summary>
        public static float TriggerRumbleStrength
        {
            get => _triggerRumble;
            set => _triggerRumble = float.IsFinite(value) ? Math.Clamp(value, 0, 1) : 1;
        }

        /// <summary>Whether the pad's light follows the game. Off, the Loader leaves it as the pad or Steam has it.</summary>
        public static bool Light { get; set; } = true;

        /// <summary>The pad in use, or one with a null kind while the service has none (or isn't running).</summary>
        public static PadInfo Controller => ControllerService.Drives ? Describe(ControllerService.Seen) : default;

        private static PadInfo Describe(ControllerService.Status seen)
        {
            var kind = seen.Kind switch
            {
                ControllerService.PadKind.DualSense => "DualSense",
                ControllerService.PadKind.DualSenseEdge => "DualSense Edge",
                _ => "Xbox",
            };
            var connection = seen.Link switch
            {
                ControllerService.PadLink.Usb => "USB",
                ControllerService.PadLink.Bluetooth => "Bluetooth",
                ControllerService.PadLink.Wired => "wired",
                _ => "wireless",
            };
            var dualSense = seen.Kind != ControllerService.PadKind.Xbox;
            return new PadInfo(kind, connection, seen.Battery, seen.Charging != 0, dualSense, true, seen.Haptics != 0);
        }

        /// <summary>Sets how a trigger feels until it's set again.</summary>
        public static void SetTrigger(PadTrigger trigger, TriggerFeel feel) => Feels[trigger == PadTrigger.Left ? 0 : 1] = feel;

        public static TriggerFeel GetTrigger(PadTrigger trigger) => Feels[trigger == PadTrigger.Left ? 0 : 1];

        /// <summary>A rumble in a trigger after <paramref name="delay"/> seconds, from <paramref name="strength"/> (0 to 1)
        /// easing out to nothing: an Xbox trigger's own motor, or a DualSense trigger buzzing in place of its feel.</summary>
        public static void PlayTrigger(PadTrigger trigger, float strength, float seconds, float delay = 0, string name = null)
        {
            if (!float.IsFinite(strength) || strength <= 0 || !float.IsFinite(seconds) || seconds <= 0) return;
            TriggerPulses.Add(new TriggerPulse
            {
                Trigger = trigger,
                Start = Time.unscaledTime + Math.Max(0, delay),
                Seconds = seconds,
                Strength = Math.Min(strength, 1),
            });
            Remember(string.Format(CultureInfo.InvariantCulture, "{0} trigger ({1:0.##} s)", name ?? trigger.ToString().ToLowerInvariant(), seconds));
        }

        /// <summary>Shows a colour on the pad's light in place of the health colour, until <see cref="ClearLight"/>.</summary>
        public static void SetLight(Color color) => _lightColour = color;

        public static void ClearLight() => _lightColour = null;

        internal static void Shutdown() => ControllerService.Stop();

        // Under the test rig's pad guard the service only watches: a pad left on beside the test PC is never driven.
        private static void StartController()
        {
            AddOptions();
            GyroAim.AddOptions();
            Touchpad.AddOptions();
            StartWorld();
            if (ControllerService.Start(RigPadGuard.Requested))
            {
                EnsureTicking();
                RuntimeEntryPoint.LogSource?.LogInfo("Controller service started" + (RigPadGuard.Requested ? ", watching only under the rig's pad guard." : "."));
            }
            else
            {
                RuntimeEntryPoint.LogSource?.LogWarning("Controller service unavailable (" + ControllerService.Problem + "); rumble goes through Unity and the triggers and light stay as they are.");
            }
        }

        // The player's choices on the Controls tab, kept in the Loader's settings file; everything starts on.
        private static void AddOptions()
        {
            TriggerStrength = ReadUnit(TriggersKey);
            TriggerRumbleStrength = ReadUnit(TriggerRumbleKey);
            TextureStrength = ReadUnit(TexturesKey);
            WorldFeel = RuntimePreferences.ReadBoolean(WorldKey, true);
            SpeakerLevel = ReadSpeakerLevel();
            Light = RuntimePreferences.ReadBoolean(LightKey, true);
            var text = LocalizationStartup.Text;
            ModOptions.TryAddSection(SectionId, OptionsPage.Controls, () => text["controller.section"], new OptionsSetting[]
            {
                new OptionsSlider("triggers", () => text["controller.triggers.name"], () => text["controller.triggers.about"], 0f, 1f, .1f,
                    () => _triggerStrength, value => Save(TriggersKey, TriggerStrength = value), 1f),
                new OptionsSlider("triggerRumble", () => text["controller.triggerRumble.name"], () => text["controller.triggerRumble.about"], 0f, 1f, .1f,
                    () => _triggerRumble, value => Save(TriggerRumbleKey, TriggerRumbleStrength = value), 1f),
                new OptionsSlider("textures", () => text["controller.textures.name"], () => text["controller.textures.about"], 0f, 1f, .1f,
                    () => _textureStrength, value => Save(TexturesKey, TextureStrength = value), 1f),
                new OptionsSwitch("world", () => text["controller.world.name"], () => text["controller.world.about"],
                    () => _worldFeel, value => Save(WorldKey, WorldFeel = value), true),
                new OptionsSlider("speaker", () => text["controller.speaker.name"], () => text["controller.speaker.about"], 0f, 1f, .1f,
                    () => _speakerLevel, value => Save(SpeakerKey, SpeakerLevel = value), DefaultSpeakerLevel),
                new OptionsSwitch("light", () => text["controller.light.name"], () => text["controller.light.about"],
                    () => Light, value => Save(LightKey, Light = value), true),
            });
        }

        private static float ReadUnit(string key)
            => float.TryParse(RuntimePreferences.ReadText(key, "1"), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : 1;

        private static void Save(string key, float value) => Save(key, value.ToString("0.##", CultureInfo.InvariantCulture));

        private static void Save(string key, bool value) => Save(key, value ? "true" : "false");

        private static void Save(string key, string value)
        {
            if (!RuntimePreferences.WriteText(key, value, out var error))
                RuntimeEntryPoint.LogSource?.LogWarning("Controller: the setting could not be saved: " + error);
        }

        // The body motors arrive mixed and gated; Unity keeps them only while the service has no pad of its own in use. The
        // triggers are felt only in the world with the game's own view up (no inventory, book, menu or pause page) and alive.
        private static void MixController(float now, float low, float high)
        {
            var drives = ControllerService.Drives;
            Set(drives ? 0 : low, drives ? 0 : high);

            var world = GameRuntime.IsWorldLoaded;
            if (!world) (_health, _dead) = (1, false);
            else if (now - _healthAt >= HealthReadSeconds)
            {
                _healthAt = now;
                ReadHealth();
            }
            var playing = Application.isFocused && (ForcePad || IsGamePad());
            var hands = playing && world && GameRuntime.IsInWorld && !_dead;
            float left = 0, right = 0;
            for (var i = TriggerPulses.Count - 1; i >= 0; i--)
            {
                var pulse = TriggerPulses[i];
                var t = now - pulse.Start;
                if (t < 0) continue;
                if (t >= pulse.Seconds)
                {
                    TriggerPulses.RemoveAt(i);
                    continue;
                }
                var fade = 1 - t / pulse.Seconds;
                var level = pulse.Strength * fade * fade;
                if (pulse.Trigger == PadTrigger.Left) left = Math.Max(left, level);
                else right = Math.Max(right, level);
            }
            var rumble = playing && RumbleSetting() ? _triggerRumble * _strength : 0;
            var request = new ControllerService.Request
            {
                Low = Byte(drives ? low : 0),
                High = Byte(drives ? high : 0),
                LeftRumble = Byte(left * rumble),
                RightRumble = Byte(right * rumble),
                Left = hands ? Feels[0].Scaled(_triggerStrength) : default,
                Right = hands ? Feels[1].Scaled(_triggerStrength) : default,
            };
            if (Light)
            {
                var colour = LightColour(now, world);
                (request.Red, request.Green, request.Blue, request.LightOn) = (colour.r, colour.g, colour.b, 1);
                // The mic button lights while the player's radio is keyed.
                request.MicLed = (byte)(playing && RadioKeyed() ? 1 : 0);
            }
            if (playing) request.Speaker = Byte(_speakerLevel);
            ControllerService.Update(request);
        }

        private static byte Byte(float unit) => (byte)Math.Clamp(MathF.Round(unit * 255), 0, 255);

        // Health from green through amber to red, beating when it's low; the Modstoke orange off the island.
        private static Color32 LightColour(float now, bool world)
        {
            if (_lightColour is { } set) return set;
            if (!world) return Idle;
            if (_dead) return Dead;
            Color colour = _health >= .6f ? Healthy
                : _health >= .3f ? Color.Lerp(Hurt, Healthy, (_health - .3f) / .3f)
                : Color.Lerp(Critical, Hurt, Math.Max(0, _health - .1f) / .2f);
            if (_health < CriticalHealth)
            {
                var beat = .5f + .5f * MathF.Cos(2 * MathF.PI * PulseHertz * MathF.Floor(now * PulseSteps) / PulseSteps);
                colour *= .35f + .65f * beat;
            }
            return colour;
        }

        private static void ReadHealth()
        {
            try
            {
                var vitals = LocalPlayer._Vitals_k__BackingField;
                var health = vitals != null && !vitals.WasCollected ? vitals._health : null;
                if (health == null || health.WasCollected || !(health._max > 0))
                {
                    (_health, _dead) = (1, false);
                    return;
                }
                _dead = vitals._hasDied;
                _health = Math.Clamp(health._currentValue / health._max, 0, 1);
            }
            catch (Exception)
            {
                (_health, _dead) = (1, false);
            }
        }

        private static string ControllerStatus()
        {
            var c = CultureInfo.InvariantCulture;
            var text = new StringBuilder();
            if (!ControllerService.Running)
                return text.Append("controller service off: ").Append(ControllerService.Problem).ToString();
            var seen = ControllerService.Seen;
            var sent = ControllerService.Sent;
            var pad = seen.Kind == ControllerService.PadKind.None ? default : Describe(seen);
            text.Append(seen.ObserveOnly != 0 ? "controller service watching only (rig pad guard)" : "controller service on");
            text.Append(c, $" | DualSense {seen.DualSensePads}, Xbox {(seen.XboxReady != 0 ? seen.XboxPads.ToString(c) : "unavailable")}");
            if (seen.Busy > 0) text.Append(c, $", {seen.Busy} held by another program (error {seen.LastError})");
            text.Append(" | in use ");
            if (pad.Kind == null) text.Append("none yet (moves on a pad pick it)");
            else
            {
                text.Append(pad.Kind).Append(" over ").Append(pad.Connection);
                if (pad.Battery >= 0) text.Append(c, $", battery {pad.Battery}%{(pad.Charging ? " charging" : "")}");
                text.Append(c, $", idle {seen.IdleMs / 1000f:0.0} s");
                if (seen.Firmware != 0) text.Append(c, $", firmware {seen.Firmware:x4}");
                if (seen.Kind != ControllerService.PadKind.Xbox)
                    text.Append(c, $", {(seen.FullReports != 0 ? "full" : "short")} reports, trigger effects L{seen.LeftEffect} R{seen.RightEffect}");
            }
            text.Append(c, $" | sent low {sent.Low} high {sent.High}, trigger rumble L{sent.LeftRumble} R{sent.RightRumble}");
            text.Append(" | feel L ").Append(Feels[0]).Append(", R ").Append(Feels[1]);
            text.Append(c, $" | resistance {_triggerStrength:0%}, trigger rumble {_triggerRumble:0%}, light {(Light ? (_lightColour.HasValue ? "set by a mod" : "health") : "off")}");
            text.Append(c, $" | writes {seen.Writes}, failed {seen.FailedWrites}");
            text.Append(" | ").Append(TextureStatus()).Append(", ").Append(WorldStatus()).Append(" | ").Append(SpeakerStatus());
            text.Append(" | ").Append(GyroAim.Status()).Append(" | ").Append(Touchpad.Status());
            return text.ToString();
        }

        private static ServerHostReply PadCommand(ServerHostRequest command)
        {
            var words = (command.Arguments ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var c = CultureInfo.InvariantCulture;
            int Number(int i) => i < words.Length && int.TryParse(words[i], NumberStyles.Integer, c, out var n) ? n : -1;
            const string Usage = "Usage: input.pad [status | trigger left|right off|resistance <start> <force>|slope <start> <end> <from> <to>|"
                + "wall <start> <end> <force>|bow <start> <end> <force> <snap>|vibration <start> <amplitude> <hz>|"
                + "machine <start> <end> <amplitude> <amplitude> <hz> <tenths> | buzz left|right <strength> <seconds> | "
                + "light auto|off|<r> <g> <b> | texture click|thump|buzz|noise|patter|strike|static <hz> [<hz end>] [<seconds>] [<strength>] [left|right|speaker] | sounds on|off | "
                + "speaker <level> | radio test | "
                + "gyro [off|aiming|always] [<speed>] [invert|upright] | touch [on|off|test up|down|left|right|tap]]";
            var verb = words.Length == 0 ? "status" : words[0].ToLowerInvariant();
            var side = words.Length > 1 && (words[1] == "left" || words[1] == "right") ? words[1] : null;
            switch (verb)
            {
                case "status":
                    return ServerHostReply.Ok(null, ControllerStatus());
                case "trigger" when side != null && words.Length >= 3:
                {
                    var feel = words[2].ToLowerInvariant() switch
                    {
                        "off" => TriggerFeel.Off,
                        "resistance" when words.Length == 5 => TriggerFeel.Resistance(Number(3), Number(4)),
                        "slope" when words.Length == 7 => TriggerFeel.Slope(Number(3), Number(4), Number(5), Number(6)),
                        "wall" when words.Length == 6 => TriggerFeel.Wall(Number(3), Number(4), Number(5)),
                        "bow" when words.Length == 7 => TriggerFeel.Bow(Number(3), Number(4), Number(5), Number(6)),
                        "vibration" when words.Length == 6 => TriggerFeel.Vibration(Number(3), Number(4), Number(5)),
                        "machine" when words.Length == 9 => TriggerFeel.Machine(Number(3), Number(4), Number(5), Number(6), Number(7), Number(8)),
                        _ => (TriggerFeel?)null,
                    };
                    if (feel == null) return ServerHostReply.Fail("usage", Usage);
                    SetTrigger(side == "left" ? PadTrigger.Left : PadTrigger.Right, feel.Value);
                    return ServerHostReply.Ok(null, side + " trigger: " + feel.Value);
                }
                case "buzz" when side != null && words.Length == 4
                    && float.TryParse(words[2], NumberStyles.Float, c, out var strength) && float.TryParse(words[3], NumberStyles.Float, c, out var seconds):
                    PlayTrigger(side == "left" ? PadTrigger.Left : PadTrigger.Right, strength, seconds, name: "console");
                    return ServerHostReply.Ok(null, "buzzing the " + side + " trigger");
                case "light" when words.Length == 2 && words[1] == "auto":
                    (Light, _lightColour) = (true, null);
                    return ServerHostReply.Ok(null, "the light follows the game");
                case "light" when words.Length == 2 && words[1] == "off":
                    Light = false;
                    return ServerHostReply.Ok(null, "the light is left alone");
                case "light" when words.Length == 4 && Number(1) >= 0 && Number(2) >= 0 && Number(3) >= 0:
                    (Light, _lightColour) = (true, new Color32((byte)Math.Min(Number(1), 255), (byte)Math.Min(Number(2), 255), (byte)Math.Min(Number(3), 255), 255));
                    return ServerHostReply.Ok(null, "light set (light auto gives it back)");
                case "texture" when words.Length >= 3 && Enum.TryParse<HapticTextureKind>(words[1], true, out var kind) && !int.TryParse(words[1], out _):
                {
                    var on = HapticSide.Both;
                    var numbers = new List<float>();
                    foreach (var word in words[2..])
                    {
                        if (word is "left" or "right" or "speaker") on = word == "left" ? HapticSide.Left : word == "right" ? HapticSide.Right : HapticSide.Speaker;
                        else if (float.TryParse(word, NumberStyles.Float, c, out var number)) numbers.Add(number);
                        else return ServerHostReply.Fail("usage", Usage);
                    }
                    if (numbers.Count == 0) return ServerHostReply.Fail("usage", Usage);
                    float At(int i, float otherwise) => i < numbers.Count ? numbers[i] : otherwise;
                    var hz = numbers[0];
                    var texture = kind switch
                    {
                        HapticTextureKind.Click => HapticTexture.Click(hz, At(2, .004f), on),
                        HapticTextureKind.Thump => HapticTexture.Thump(hz, At(1, hz * .4f), At(2, .12f), on),
                        HapticTextureKind.Buzz => HapticTexture.Buzz(hz, At(1, hz), At(2, .5f), on),
                        HapticTextureKind.Noise => HapticTexture.Noise(hz, At(2, .3f), on),
                        HapticTextureKind.Strike => HapticTexture.Strike(hz, At(1, 0), At(2, .003f), side: on),
                        HapticTextureKind.Static => HapticTexture.Static(hz, At(1, hz * 7), At(2, .15f), on),
                        _ => HapticTexture.Patter(hz, At(1, 250), At(2, 1), on),
                    };
                    var felt = Play(texture, At(3, 1));
                    return ServerHostReply.Ok(null, (felt ? "playing " : "not felt now: ") + texture + " | "
                        + (on == HapticSide.Speaker ? SpeakerStatus() : TextureStatus()));
                }
                case "speaker" when words.Length == 2 && float.TryParse(words[1], NumberStyles.Float, c, out var level):
                    // Until the game restarts: the Options screen keeps the player's own choice.
                    SpeakerLevel = level;
                    return ServerHostReply.Ok(null, SpeakerStatus());
                case "radio" when words.Length == 2 && words[1] == "test":
                    if (!SpeakerHeard) return ServerHostReply.Fail("unavailable", "The speaker isn't heard now: " + SpeakerStatus());
                    PlayTestVoice();
                    return ServerHostReply.Ok(null, "a squelch, a made-up voice and the squelch tail on the speaker | " + SpeakerStatus());
                case "sounds" when words.Length == 2 && (words[1] == "on" || words[1] == "off"):
                    _soundTrace = words[1] == "on";
                    if (_soundTrace) HookSounds();
                    return ServerHostReply.Ok(null, _soundTrace ? "logging the game's one-shots at the player" : "sound log off");
                case "gyro":
                {
                    // Until the game restarts: the Options screen keeps the player's own choice.
                    foreach (var word in words[1..])
                    {
                        if (Enum.TryParse<GyroAimMode>(word, true, out var mode) && !int.TryParse(word, out _)) GyroAim.Mode = mode;
                        else if (word == "invert" || word == "upright") GyroAim.InvertPitch = word == "invert";
                        else if (float.TryParse(word, NumberStyles.Float, c, out var speed)) GyroAim.Speed = speed;
                        else return ServerHostReply.Fail("usage", Usage);
                    }
                    return ServerHostReply.Ok(null, GyroAim.Status());
                }
                case "touch" when words.Length == 1:
                    return ServerHostReply.Ok(null, Touchpad.Status());
                case "touch" when words.Length == 2 && words[1] is "on" or "off":
                    // Until the game restarts: the Options screen keeps the player's own choice.
                    Touchpad.Enabled = words[1] == "on";
                    return ServerHostReply.Ok(null, Touchpad.Status());
                case "touch" when words.Length == 3 && words[1] == "test" && Touchpad.TryParse(words[2], out var gesture):
                    return ServerHostReply.Ok(null, Touchpad.Test(gesture));
                default:
                    return ServerHostReply.Fail("usage", Usage);
            }
        }
    }
}
