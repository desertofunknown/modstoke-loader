// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Globalization;
using Modstoke.Loader;
using Modstoke.Localization;
using Modstoke.Sons.Combat;
using TheForest.Utils;
using UnityEngine;

namespace Modstoke.Sons
{
    public enum GyroAimMode
    {
        Off,
        Aiming,
        Always,
    }

    // Aim by turning a DualSense. The controller service measures the turn at the sensor's own rate, about the player's
    // own up and already filtered; here it goes onto the game's look rotators, target and follow angles both, so the view
    // takes it this frame without the game's smoothing of the stick. It runs before the look channel samples the player's
    // input, so a kick's recovery and aim assist take the gyro as the player's own hand.
    public static class GyroAim
    {
        private const string SectionId = "modstoke.gyro", ModeKey = "padGyro", SpeedKey = "padGyroSpeed", InvertKey = "padGyroInvert",
            TouchKey = "padGyroTouch";
        private const float DefaultSpeed = 1.5f, MinSpeed = .25f, MaxSpeed = 4f;

        private static float _speed = DefaultSpeed, _rateSince;
        private static uint _rateSamples, _rate;
        private static Vector2 _turned;
        private static string _held = "no reading yet";
        private static ControllerService.Motion _last;

        /// <summary>When the gyro turns the view: never, with a ranged weapon raised (the default), or whenever the player
        /// can look around.</summary>
        public static GyroAimMode Mode { get; set; } = GyroAimMode.Aiming;

        /// <summary>Degrees the view turns for each degree the pad turns, before a sight's own slowing.</summary>
        public static float Speed
        {
            get => _speed;
            set => _speed = float.IsFinite(value) ? Math.Clamp(value, MinSpeed, MaxSpeed) : DefaultSpeed;
        }

        public static bool InvertPitch { get; set; }

        /// <summary>A finger on the touchpad holds the gyro, so the pad can be brought back to the middle without moving the
        /// view.</summary>
        public static bool TouchHolds { get; set; } = true;

        /// <summary>True on a frame the gyro turned the view.</summary>
        public static bool Turning { get; private set; }

        internal static void AddOptions()
        {
            Mode = Enum.TryParse<GyroAimMode>(RuntimePreferences.ReadText(ModeKey, nameof(GyroAimMode.Aiming)), true, out var mode)
                ? mode : GyroAimMode.Aiming;
            Speed = float.TryParse(RuntimePreferences.ReadText(SpeedKey, ""), NumberStyles.Float, CultureInfo.InvariantCulture, out var speed)
                ? speed : DefaultSpeed;
            InvertPitch = RuntimePreferences.ReadBoolean(InvertKey, false);
            TouchHolds = RuntimePreferences.ReadBoolean(TouchKey, true);
            var text = LocalizationStartup.Text;
            ModOptions.TryAddSection(SectionId, OptionsPage.Controls, () => text["controller.gyro.section"], new OptionsSetting[]
            {
                new OptionsChoice("mode", () => text["controller.gyro.mode.name"], () => text["controller.gyro.mode.about"],
                    new (string, Func<string>)[]
                    {
                        (nameof(GyroAimMode.Off), () => text["controller.gyro.mode.off"]),
                        (nameof(GyroAimMode.Aiming), () => text["controller.gyro.mode.aiming"]),
                        (nameof(GyroAimMode.Always), () => text["controller.gyro.mode.always"]),
                    },
                    () => Mode.ToString(), value => Save(ModeKey, (Mode = Enum.Parse<GyroAimMode>(value)).ToString()), nameof(GyroAimMode.Aiming)),
                new OptionsSlider("speed", () => text["controller.gyro.speed.name"], () => text["controller.gyro.speed.about"], MinSpeed, MaxSpeed, .25f,
                    () => Speed, value => Save(SpeedKey, (Speed = value).ToString("0.##", CultureInfo.InvariantCulture)), DefaultSpeed,
                    value => value.ToString("0.##", Languages.CultureOf(Languages.Current)) + "×"),
                new OptionsSwitch("invert", () => text["controller.gyro.invert.name"], () => text["controller.gyro.invert.about"],
                    () => InvertPitch, value => Save(InvertKey, (InvertPitch = value) ? "true" : "false"), false),
                new OptionsSwitch("touch", () => text["controller.gyro.touch.name"], () => text["controller.gyro.touch.about"],
                    () => TouchHolds, value => Save(TouchKey, (TouchHolds = value) ? "true" : "false"), true),
            });
        }

        private static void Save(string key, string value)
        {
            if (!RuntimePreferences.WriteText(key, value, out var error))
                RuntimeEntryPoint.LogSource?.LogWarning("Gyro aim: the setting could not be saved: " + error);
        }

        // Once a frame, before the look channel. The turn is read every frame the gyro could be wanted, applied or not, so
        // a turn made while the view couldn't take it is never carried into a later frame.
        internal static void Tick()
        {
            Turning = false;
            if (Mode == GyroAimMode.Off || !ControllerService.Running
                || ControllerService.Seen.Kind is not (ControllerService.PadKind.DualSense or ControllerService.PadKind.DualSenseEdge))
                return;
            var motion = ControllerService.ReadMotion();
            Count(motion);
            var pitch = LocalPlayer._CamRotator_k__BackingField;
            var yaw = LocalPlayer._MainRotator_k__BackingField;
            _held = Held(motion, pitch, yaw);
            if (_held != null || (motion.Up == 0 && motion.Right == 0)) return;
            var scale = Speed * WeaponHandling.LookScale;
            var turned = Turn(pitch, yaw, (InvertPitch ? -motion.Up : motion.Up) * scale, motion.Right * scale);
            _turned += new Vector2(Math.Abs(turned.x), Math.Abs(turned.y));
            Turning = true;
        }

        // Why the gyro leaves the view alone this frame, or null when it may turn it.
        private static string Held(in ControllerService.Motion motion, SimpleMouseRotator pitch, SimpleMouseRotator yaw)
        {
            if (ControllerService.Seen.ObserveOnly != 0) return "watching only (rig pad guard)";
            if (motion.Samples == 0) return "no motion reports";
            if (TouchHolds && motion.Touching != 0) return "finger on the touchpad";
            if (!Application.isFocused) return "game in the background";
            if (!Haptics.ForcePad && !Haptics.IsGamePad()) return "keyboard and mouse in use";
            if (!GameRuntime.IsInWorld || PhotoMode.Active || Time.deltaTime <= 0) return "not in the world's view";
            if (Mode == GyroAimMode.Aiming && !(WeaponHandling.Held.IsHeld && WeaponHandling.Held.Aiming)) return "not aiming";
            if (!WeaponHandling.Alive(pitch) || !WeaponHandling.Alive(yaw) || pitch.lockRotation || yaw.lockRotation) return "look locked";
            return ConsoleState() ? "seat or device in use" : null;
        }

        // Seats and full-screen devices hold the game's input in its Console state.
        private static bool ConsoleState()
        {
            try { return global::Sons.Input.InputSystem.GetState(InputState.Console); }
            catch (Exception) { return false; }
        }

        // Pitch stops at the camera's limit, which the rotator would clamp on its next update anyway; past it the gyro
        // never pulls it further out or pushes it back. Returns the degrees up and right the view took.
        private static Vector2 Turn(SimpleMouseRotator pitch, SimpleMouseRotator yaw, float up, float right)
        {
            var x = pitch._targetAngles.x;
            var limit = pitch._rotationRange.x * .5f;
            var down = Mathf.Clamp(x - up, -limit, limit) - x;
            if (Math.Sign(down) != -Math.Sign(up)) down = 0;
            if (down != 0)
            {
                pitch.OffsetTargetAngles(down, 0);
                pitch.OffsetFollowAngles(down, 0);
            }
            if (right != 0)
            {
                yaw.OffsetTargetAngles(0, right);
                yaw.OffsetFollowAngles(0, right);
            }
            return new Vector2(-down, right);
        }

        private static void Count(in ControllerService.Motion motion)
        {
            _last = motion;
            _rateSamples += motion.Samples;
            var now = Time.unscaledTime;
            if (now - _rateSince < 1) return;
            _rate = (uint)Math.Round(_rateSamples / (now - _rateSince));
            (_rateSamples, _rateSince) = (0, now);
        }

        internal static string Status()
        {
            var c = CultureInfo.InvariantCulture;
            if (Mode == GyroAimMode.Off) return "gyro off";
            var calibration = (_last.Calibration & 1) != 0 ? "the pad's calibration" : "nominal scale";
            var drift = (_last.Calibration & 2) != 0 ? "drift learnt" : "drift not learnt yet (lay the pad still a moment)";
            return string.Format(c, "gyro {0}, {1:0.##}x{2}{3} | {4} motion reports/s, {5}, {6} | {7} | turned {8:0.#} up/down, {9:0.#} sideways",
                Mode == GyroAimMode.Aiming ? "while aiming" : "always", Speed, InvertPitch ? ", inverted" : "", TouchHolds ? ", touchpad holds" : "",
                _rate, calibration, drift, _held ?? "turning the view", _turned.x, _turned.y);
        }
    }
}
