// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Globalization;
using Modstoke.Loader;
using Modstoke.Sons.Gameplay;
using TheForest.World;
using UnityEngine;

namespace Modstoke.Sons
{
    // The world through a DualSense's coils, on by default: each step by the ground underfoot, alternating feet, a landing
    // with weight behind it, wading, and rain on the player while it reaches them (not in a cave, under the game's
    // shelter, or with the head under water). Mods can tie a texture to one of the game's own sounds, so it lands on the
    // sound's frame: a rack, a latch, a door. Only the coils carry these; rumble pads feel nothing new.
    public static partial class Haptics
    {
        private const string WorldKey = "padWorld";
        // Steps further apart than this start again on the left foot; rain is read a couple of times a second.
        private const float StepPause = 1f, RainReadSeconds = .5f;
        // A game sound counts as the player's own within this of the listener (the camera), above the feet.
        private const float CueReach = 2.5f;

        private readonly record struct StepLayer(HapticTexture Texture, float Strength);

        private sealed class SoundCue(string path, HapticTexture texture, float strength, HapticPulse? fallback) : IDisposable
        {
            internal readonly string Path = path;
            internal readonly HapticTexture Texture = texture;
            internal readonly float Strength = strength;
            internal readonly HapticPulse? Fallback = fallback;

            public void Dispose() => SoundCues.Remove(this);
        }

        private static readonly Dictionary<GroundSurface, StepLayer[]> Steps = new()
        {
            [GroundSurface.Grass] = new StepLayer[] { new(HapticTexture.Noise(120, .09f), .35f), new(HapticTexture.Thump(70, 50, .05f), .25f) },
            [GroundSurface.Leaves] = new StepLayer[] { new(HapticTexture.Patter(500, 380, .08f), .35f), new(HapticTexture.Thump(70, 50, .05f), .25f) },
            [GroundSurface.Dirt] = new StepLayer[] { new(HapticTexture.Thump(85, 45, .06f), .45f), new(HapticTexture.Noise(90, .05f), .2f) },
            [GroundSurface.Mud] = new StepLayer[] { new(HapticTexture.Thump(70, 40, .07f), .4f), new(HapticTexture.Noise(60, .14f), .35f) },
            [GroundSurface.Sand] = new StepLayer[] { new(HapticTexture.Noise(90, .12f), .4f) },
            [GroundSurface.Snow] = new StepLayer[] { new(HapticTexture.Patter(300, 260, .1f), .35f), new(HapticTexture.Noise(80, .1f), .2f) },
            [GroundSurface.Gravel] = new StepLayer[] { new(HapticTexture.Patter(900, 420, .09f), .55f), new(HapticTexture.Thump(90, 50, .05f), .3f) },
            [GroundSurface.Rock] = new StepLayer[] { new(HapticTexture.Thump(140, 70, .04f), .5f), new(HapticTexture.Click(220, .004f), .2f) },
            [GroundSurface.Wood] = new StepLayer[] { new(HapticTexture.Thump(120, 70, .05f), .55f), new(HapticTexture.Click(180, .006f), .35f) },
            [GroundSurface.Carpet] = new StepLayer[] { new(HapticTexture.Thump(70, 50, .05f), .3f) },
            [GroundSurface.PlasticBed] = new StepLayer[] { new(HapticTexture.Thump(70, 50, .06f), .3f) },
            [GroundSurface.Plastic] = new StepLayer[] { new(HapticTexture.Thump(130, 80, .04f), .4f), new(HapticTexture.Click(300, .004f), .2f) },
            [GroundSurface.Metal] = new StepLayer[] { new(HapticTexture.Click(520, .012f), .5f), new(HapticTexture.Thump(150, 90, .04f), .4f) },
            [GroundSurface.MetalGrate] = new StepLayer[] { new(HapticTexture.Click(450, .015f), .5f), new(HapticTexture.Patter(120, 600, .05f), .3f) },
            [GroundSurface.BrokenGlass] = new StepLayer[] { new(HapticTexture.Patter(600, 900, .08f), .5f), new(HapticTexture.Thump(110, 60, .04f), .25f) },
            [GroundSurface.Ice] = new StepLayer[] { new(HapticTexture.Click(700, .006f), .3f), new(HapticTexture.Thump(130, 80, .04f), .4f) },
            [GroundSurface.Water] = new StepLayer[] { new(HapticTexture.Noise(70, .18f), .45f) },
            [GroundSurface.Spittle] = new StepLayer[] { new(HapticTexture.Noise(60, .15f), .4f) },
        };

        private static readonly StepLayer[] PlainStep = { new(HapticTexture.Thump(110, 55, .05f), .45f) };
        private static readonly HapticTexture Landing = HapticTexture.Thump(90, 30, .16f);
        private static readonly HapticLoop Rain = new(HapticTexture.Patter(0, 320, 0) with { Attack = .6f, Release = .8f });
        private static readonly List<SoundCue> SoundCues = new();

        private static bool _worldFeel = true, _worldHooked, _soundsHooked, _soundTrace, _leftFoot;
        private static float _lastStepAt = float.NegativeInfinity, _rain, _rainAt = float.NegativeInfinity;
        private static string _lastCue = "none";

        /// <summary>Whether the world comes through the coils: steps by the ground underfoot, landings and rain on the player.</summary>
        public static bool WorldFeel
        {
            get => _worldFeel;
            set => _worldFeel = value;
        }

        /// <summary>Plays <paramref name="texture"/> each time the game plays a one-shot at the player whose event path
        /// contains <paramref name="path"/> (case ignored), on the sound's own frame. Dispose the result to stop.</summary>
        public static IDisposable AddSoundCue(string path, HapticTexture texture, float strength = 1, HapticPulse? fallback = null)
        {
            if (string.IsNullOrEmpty(path)) throw new ArgumentException("A sound cue needs part of an event path.", nameof(path));
            var cue = new SoundCue(path, texture, strength, fallback);
            SoundCues.Add(cue);
            HookSounds();
            return cue;
        }

        private static void StartWorld()
        {
            if (_worldHooked) return;
            _worldHooked = true;
            Footsteps.Stepped += OnStep;
        }

        private static void HookSounds()
        {
            if (_soundsHooked) return;
            _soundsHooked = true;
            GameSounds.OneShotPlayed += OnOneShot;
        }

        private static void OnStep(Footstep step)
        {
            if (!_worldFeel || !TexturesFelt) return;
            var now = Time.unscaledTime;
            _leftFoot = now - _lastStepAt > StepPause || !_leftFoot;
            _lastStepAt = now;
            var side = step.Landing ? HapticSide.Both : _leftFoot ? HapticSide.Left : HapticSide.Right;
            // A run lands harder than a walk: the game's speed is -1 creeping, 0 walking and 1 at a full run.
            var weight = step.Landing ? 1 : Math.Clamp(.85f + step.Speed * .25f, .6f, 1.1f);
            var ground = step.InWater && step.WaterDepth > .15f ? GroundSurface.Water : step.Surface;
            if (step.Landing) Play(Landing, 1, name: "landing");
            var layers = Steps.TryGetValue(ground, out var found) ? found : PlainStep;
            var wading = ground == GroundSurface.Water ? 1 + Math.Min(.6f, step.WaterDepth) : 1;
            foreach (var layer in layers)
                Play(layer.Texture with { Side = side }, layer.Strength * weight * wading, name: step.Landing ? null : "step on " + ground);
        }

        // Each frame from the mixer while the coils are fed, before the loops are mixed.
        private static void TickWorld(float now)
        {
            if (now - _rainAt >= RainReadSeconds)
            {
                _rainAt = now;
                _rain = _worldFeel ? ReadRain() : 0;
            }
            // Light rain is a scatter of drops; a downpour a dense hiss of them.
            if (_rain <= 0) return;
            Rain.Texture = Rain.Texture with { Hz = 6 + 70 * _rain };
            Rain.Play(.15f + .3f * _rain);
        }

        // The rain's strength where it reaches the player, 0 to 1, or 0.
        private static float ReadRain()
        {
            try
            {
                if (!GameRuntime.IsInWorld) return 0;
                var weather = WeatherSystem.Instance;
                if (weather == null || weather.WasCollected || !weather.IsRaining || weather._rainBlocked || weather.HasWetnessRainBlockedOverride())
                    return 0;
                if (PlayerWater.TryReadLocal(out var water) && water.HeadUnder) return 0;
                return Math.Clamp(PlayerSurvivalEnvironmentExposure.ReadRainIntensity(weather), 0, 1);
            }
            catch (Exception)
            {
                return 0;
            }
        }

        private static void OnOneShot(string path, Vector3 at)
        {
            if (SoundCues.Count == 0 && !_soundTrace) return;
            if ((at - GameSounds.Listener()).sqrMagnitude > CueReach * CueReach) return;
            if (_soundTrace) Log(string.Format(CultureInfo.InvariantCulture, "sound at the player: {0} ({1:0.00} m)", path, Vector3.Distance(at, GameSounds.Listener())));
            for (var i = SoundCues.Count - 1; i >= 0; i--)
            {
                var cue = SoundCues[i];
                if (!path.Contains(cue.Path, StringComparison.OrdinalIgnoreCase)) continue;
                Play(cue.Texture, cue.Strength, 0, cue.Fallback, cue.Path);
                _lastCue = path;
            }
        }

        private static string WorldStatus()
        {
            var step = Footsteps.Last is { } last
                ? string.Format(CultureInfo.InvariantCulture, "last step {0}{1}, speed {2:0.0}{3}", last.Landing ? "landing on " : "", last.Surface, last.Speed,
                    last.InWater ? string.Format(CultureInfo.InvariantCulture, ", in water {0:0.00} m", last.WaterDepth) : "")
                : Footsteps.Available ? "no step yet" : "footsteps unavailable";
            return string.Format(CultureInfo.InvariantCulture, "world feel {0}: {1}, rain {2:0.00}, {3} sound cues (last {4})",
                _worldFeel ? "on" : "off", step, _rain, SoundCues.Count, _lastCue);
        }
    }
}
