// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Threading;
using HarmonyLib;
using Modstoke.Loader;
using TheForest.Utils;
using UnityEngine;
using FootstepManager = global::Sons.Gameplay.FootstepManager;
using SurfaceType = global::UnderfootSurfaceDetector.SurfaceType;

namespace Modstoke.Sons
{
    /// <summary>The ground underfoot as the game's footsteps read it; the values are the game's own.</summary>
    public enum GroundSurface
    {
        None,
        Wood,
        Rock,
        Carpet,
        Dirt,
        Metal,
        Plastic,
        PlasticBed,
        MetalGrate,
        BrokenGlass,
        Water,
        Snow,
        Ice,
        Grass,
        Leaves,
        Sand,
        Mud,
        /// <summary>A surface the game has no tag for.</summary>
        Default,
        Gravel,
        Epoxy,
        Spittle,
    }

    /// <param name="Surface">The ground under the step; on terrain, which the game tags None, the ground its sound was picked for.</param>
    /// <param name="Speed">The step's speed as the game passes it to its footstep sound: -1 barely moving, 0 at a walk, 1 at a full
    /// run; 0 for a landing.</param>
    public readonly record struct Footstep(GroundSurface Surface, float Speed, bool Landing, bool InWater, float WaterDepth, bool OnGore);

    // The game plays every player's steps and landings through FootstepManager, ours and the copies of other players
    // alike, each at its feet; this machine's player's are the ones at its own feet. On terrain the surface comes in as
    // None and the manager picks the sound from the ground's textures itself, playing it as a one-shot inside the call
    // (event:/player/foots/foot_sand and the like), so the surface is read back from that.
    public static class Footsteps
    {
        private const float OwnReach = 1.5f;
        private const string FootSounds = "event:/player/foots/";

        private static int _installed;
        private static bool _failed, _inStep;
        private static GroundSurface _heard;
        private static Action<Footstep> _stepped;

        /// <summary>Raised on the main thread for each step and landing of this machine's player, as the game plays its sound.</summary>
        public static event Action<Footstep> Stepped
        {
            add => _stepped += value;
            remove => _stepped -= value;
        }

        /// <summary>False when the game's footsteps couldn't be hooked, so <see cref="Stepped"/> never comes.</summary>
        public static bool Available { get; private set; }

        public static Footstep? Last { get; private set; }

        internal static void InstallHarmonyPatch(HarmonySupportSnapshot support, Action<string> warning)
        {
            if (Interlocked.Exchange(ref _installed, 1) != 0 || GameBuild.IsDedicatedServer) return;
            if (support == null || !support.SafeForHarmonyPatches)
            {
                warning?.Invoke("Footstep events are unavailable: Harmony support is not ready.");
                return;
            }
            try
            {
                var step = AccessTools.Method(typeof(FootstepManager), nameof(FootstepManager.PlayerFootstepForPosition))
                    ?? throw new MissingMethodException("FootstepManager.PlayerFootstepForPosition");
                var land = AccessTools.Method(typeof(FootstepManager), nameof(FootstepManager.PlayerLandForPosition))
                    ?? throw new MissingMethodException("FootstepManager.PlayerLandForPosition");
                var harmony = new HarmonyLib.Harmony(RuntimeEntryPoint.PluginGuid + ".sons-footsteps");
                var before = new HarmonyMethod(typeof(Footsteps), nameof(BeforeStep));
                harmony.Patch(step, prefix: before, postfix: new HarmonyMethod(typeof(Footsteps), nameof(AfterStep)));
                harmony.Patch(land, prefix: before, postfix: new HarmonyMethod(typeof(Footsteps), nameof(AfterLand)));
                GameSounds.OneShotPlayed += OnOneShot;
                Available = true;
            }
            catch (Exception error)
            {
                warning?.Invoke("Footstep events are unavailable (" + error.Message + ").");
            }
        }

        private static void BeforeStep() => (_inStep, _heard) = (true, GroundSurface.None);

        private static void OnOneShot(string path, Vector3 at)
        {
            if (!_inStep || !path.StartsWith(FootSounds, StringComparison.Ordinal)) return;
            var name = path.AsSpan(path.LastIndexOf('_') + 1);
            if (Enum.TryParse(name, true, out GroundSurface heard)) _heard = heard;
        }

        // position, surface, on gore, speed, in water, water depth
        private static void AfterStep(Vector3 __0, SurfaceType __1, bool __2, float __3, bool __4, float __5)
            => Raise(__0, new Footstep(Ground(__1), __3, false, __4, __5, __2));

        // position, surface, on gore, in water, water depth, networked
        private static void AfterLand(Vector3 __0, SurfaceType __1, bool __2, bool __3, float __4)
            => Raise(__0, new Footstep(Ground(__1), 0, true, __3, __4, __2));

        private static GroundSurface Ground(SurfaceType tagged)
        {
            _inStep = false;
            return tagged == SurfaceType.None ? _heard : (GroundSurface)tagged;
        }

        private static void Raise(Vector3 at, Footstep step)
        {
            if (_failed) return;
            try
            {
                var player = LocalPlayer._Transform_k__BackingField;
                if (player == null || player.WasCollected || (player.position - at).sqrMagnitude > OwnReach * OwnReach) return;
                Last = step;
                Modding.Dispatch("Footsteps.Stepped", _stepped, step);
            }
            catch (Exception error)
            {
                _failed = true;
                RuntimeEntryPoint.LogSource?.LogWarning("Footstep events stopped: " + error.Message);
            }
        }
    }
}
