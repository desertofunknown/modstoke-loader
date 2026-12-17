// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Globalization;
using HarmonyLib;
using Modstoke.Loader;
using global::Sons.Ai.Vail;
using global::Sons.Ai.Vail.StimuliTypes;
using global::Sons.Weapon;
using UnityEngine;

namespace Modstoke.Sons
{
    // How far the AI hears a shot of the local player's gun where its attachments or its round make it louder or quieter
    // than the game has it. The game's gunshot noise is one category with one radius for every gun and every player, and
    // its suppressed pistol makes none at all. A shot louder than the game's keeps the game's noise and a second goes out
    // with the radius scaled; a suppressed shot whose round still cracks (AmmunitionRound.SuppressedLoudness) gets one of
    // its own, scaled down. Each is the game's own gunshot prefab spawned through the game, so whatever hears it hears a
    // gunshot. Only where the game spawns noise itself, in single player and on the host: a client's shot reaches the
    // host as a place and a category, and is heard as any other.
    internal static class WeaponNoise
    {
        private static readonly HashSet<int> Logged = new();
        private static bool _watching, _hooked, _warned;

        internal static void Watch()
        {
            _watching = true;
            if (_hooked) return;
            _hooked = true;
            try
            {
                var harmony = new HarmonyLib.Harmony(RuntimeEntryPoint.PluginGuid + ".sons-weapon-noise");
                harmony.Patch(AccessTools.Method(typeof(RangedWeaponController), nameof(RangedWeaponController.TriggerVailAudioEvent),
                        new[] { typeof(Vector3) }),
                    postfix: new HarmonyMethod(typeof(WeaponNoise), nameof(AfterShotNoise)));
                // The pistol's own override skips the noise when its suppressor is on, and is the only gun that takes one.
                harmony.Patch(AccessTools.Method(typeof(CompactPistolWeaponController), nameof(CompactPistolWeaponController.TriggerShotFiredAudio),
                        Type.EmptyTypes),
                    postfix: new HarmonyMethod(typeof(WeaponNoise), nameof(AfterPistolShotAudio)));
            }
            catch (Exception error)
            {
                RuntimeEntryPoint.LogSource?.LogWarning("Louder attachments and suppressed rounds will not change how far the AI hears a shot: "
                    + error.Message);
            }
        }

        // The game has just made the shot's own noise.
        private static void AfterShotNoise(RangedWeaponController __instance, Vector3 __0)
        {
            try
            {
                if (!Local(__instance, out var round, out _) || __instance._fireNoiseStimuli != VailAudioManager.Noise.GunFire) return;
                var loudness = WeaponAttachments.HeldHandling.Loudness * round.Loudness;
                if (loudness > 1.01f) Spawn(__0, loudness, "with the held gun's attachments and round", 0);
            }
            catch (Exception error)
            {
                Warn(error);
            }
        }

        private static void AfterPistolShotAudio(CompactPistolWeaponController __instance)
        {
            try
            {
                if (!Local(__instance, out var round, out var ammo) || !__instance.HasSuppressor()) return;
                var loudness = WeaponAttachments.HeldHandling.Loudness * round.SuppressedLoudness;
                if (loudness > .01f) Spawn(__instance._rangedWeapon.transform.position, loudness, "suppressed, with item " + ammo, ammo);
            }
            catch (Exception error)
            {
                Warn(error);
            }
        }

        // The local player's gun, and the round it fired.
        private static bool Local(RangedWeaponController controller, out AmmunitionRound round, out int ammo)
        {
            round = AmmunitionRound.Game;
            ammo = 0;
            if (!_watching || controller == null || BoltNetwork.isRunning && !BoltNetwork.isServer) return false;
            var weapon = controller._rangedWeapon;
            if (weapon == null || !weapon || !weapon._isLocalPlayer || weapon._controlledByAI) return false;
            ammo = weapon._ammo != null ? weapon._ammo._type : 0;
            round = WeaponRounds.RoundOf(ammo);
            return true;
        }

        private static void Spawn(Vector3 position, float loudness, string what, int logKey)
        {
            var manager = VailAudioManager._instance;
            var prefab = manager != null && manager ? manager._gunFireNoise : null;
            var stimuli = prefab != null && prefab ? prefab.GetComponent<EventStimuli>() : null;
            var description = stimuli != null && stimuli ? stimuli.GetDescription() : null;
            if (description == null) return;
            // The copy is made from the prefab as it stands when spawned; the prefab is put back at once.
            var range = description._range;
            description._range = range * loudness;
            try
            {
                VailAudioManager.SpawnEventPrefab(position, stimuli, null);
            }
            finally
            {
                description._range = range;
            }
            if (!Logged.Add(logKey)) return;
            RuntimeEntryPoint.LogSource?.LogInfo(string.Format(CultureInfo.InvariantCulture,
                "A gunshot is heard {0:0} m off ({1} falloff, {2:0.0} s); {3}, {4:0} m.",
                range, description._falloffType, stimuli._lifeTime, what, range * loudness));
        }

        private static void Warn(Exception error)
        {
            if (_warned) return;
            _warned = true;
            RuntimeEntryPoint.LogSource?.LogWarning("A shot's noise for the AI failed: " + error.Message);
        }
    }
}
