// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using Il2CppInterop.Runtime;
using Modstoke.Loader;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.HighDefinition;
using Object = UnityEngine.Object;

namespace Modstoke.Sons.Gameplay;

// What the body tells the player without a bar. The game's own air ring and low-air warning show the urge; on top of them
// the view narrows as the urge peaks and greys and darkens as the oxygen runs low, a heartbeat and the diaphragm's
// contractions come through the pad and the view, the game's gasp and breaths follow surfacing, cold water shocks and
// then shakes, a squeeze stings and a burst drum spins. The view is one volume over the game's own, only the overrides
// it needs, eased and switched off when nothing shows. Reduce motion leaves out the shakes and the spin.
public static partial class Diving
{
    private static readonly HapticPulse Lub = new(.2f, 0, .11f, .025f), Dub = new(.13f, 0, .09f, .015f);
    private static readonly HapticPulse Contraction = new(.45f, .05f, .3f, .06f), Squeezed = new(0, .22f, .12f, .03f), Pop = new(0, .3f, .05f),
        ShiverPulse = new(.06f, .1f, .12f, .02f), BurstPulse = new(.8f, .6f, .6f, .15f), ShockPulse = new(.5f, .2f, .5f, .1f);
    private const float DubAfter = .2f, FadeSeconds = .25f, VignetteBase = .41f;
    // The game's own breaths: one-shots only, as a looping event released here would never stop.
    private static readonly string[] SoundNames = { "player_gasp_air", "player_breath_block", "player_idle_cold" };
    private static readonly string[] Sounds = new string[SoundNames.Length];
    private static GameObject _feelRoot;
    private static Volume _volume;
    private static Vignette _vignette;
    private static ColorAdjustments _grade;
    private static ChromaticAberration _fringe;
    private static LensDistortion _lens;
    private static bool _feelFailed, _wasIn, _wasHeadUnder;
    private static float _weight, _nextBeat, _nextContraction, _nextBreath, _nextShiver, _nextSqueeze, _vertigoUntil, _beat, _contraction,
        _surfacedAt = float.NegativeInfinity;
    private static int _soundsVersion = -1;

    // Held as it is while the game's time stands still, as under the pause menu.
    private static void Feel(float now, BreathPhase phase, in WaterReading water)
    {
        if (Time.deltaTime <= 0f) return;
        var p = _profile;
        var b = Local;
        var dt = Time.unscaledDeltaTime;
        var under = water.HeadUnder;
        var inWater = water.InWater || under;
        var calm = Hud.ReduceMotion;
        var blackout = b.Blackout && phase == BreathPhase.Struggling;
        var hypoxia = b.Hypoxia(p);
        var pain = b.Pain(p);
        if (_wasHeadUnder && !under) _surfacedAt = now;
        if (under && !_wasHeadUnder && b.Ruptured) _vertigoUntil = Math.Max(_vertigoUntil, now + VertigoSeconds * 0.6f);
        if (inWater && !_wasIn && b.Shock > 0.3f)
        {
            Haptics.Play(ShockPulse, b.Shock, 0, "diver cold shock");
            Play(0, b.Shock);
            if (!calm) Combat.CameraShakes.Play(Combat.CameraShakeSize.Small);
        }
        _wasIn = inWater;
        _wasHeadUnder = under;

        if (!blackout && (hypoxia > 0.15f || under && b.Urge > 0.85f))
        {
            if (now >= _nextBeat)
            {
                Haptics.Play(Lub, 1, 0, "diver heartbeat");
                Haptics.Play(Dub, 1, DubAfter, "diver heartbeat");
                _beat = 1f;
                _nextBeat = now + Mathf.Lerp(0.95f, 0.6f, Math.Max(hypoxia, (b.Urge - 0.85f) / 0.15f));
            }
        }
        else _nextBeat = now;
        if (under && phase == BreathPhase.Holding && b.Urge > 0.6f)
        {
            if (now >= _nextContraction)
            {
                if (_nextContraction > 0f)
                {
                    Haptics.Play(Contraction, 1, 0, "diver contraction");
                    Play(1, 0.35f + 0.4f * b.Urge);
                    _contraction = 1f;
                    if (!calm) Combat.CameraShakes.Play(Combat.CameraShakeSize.Small);
                }
                _nextContraction = now + Mathf.Lerp(6f, 1.5f, (b.Urge - 0.6f) / 0.4f);
            }
        }
        else _nextContraction = 0f;
        // Recovery breaths: the game gasps once on surfacing, then the diver keeps hauling air in while the urge fades.
        if (!under && now - _surfacedAt < 30f && b.Urge > 0.2f && now >= _nextBreath)
        {
            if (now - _surfacedAt > 1.5f) Play(0, 0.25f + 0.6f * b.Urge);
            _nextBreath = now + Mathf.Lerp(3f, 1.6f, b.Urge);
        }
        if (b.Chill > 0.35f && now >= _nextShiver)
        {
            Haptics.Play(ShiverPulse, b.Chill, 0, "diver shiver");
            _nextShiver = now + 0.3f;
            if (!under && UnityEngine.Random.value < 0.05f) Play(2, 0.6f * b.Chill);
        }
        if (pain > 0.05f && now >= _nextSqueeze)
        {
            Haptics.Play(Squeezed, pain, 0, "diver squeeze");
            _nextSqueeze = now + Mathf.Lerp(0.8f, 0.3f, pain);
        }

        _beat = Math.Max(0f, _beat - dt * 3f);
        _contraction = Math.Max(0f, _contraction - dt * 2.5f);
        var vertigo = now < _vertigoUntil ? Math.Min(1f, (_vertigoUntil - now) / 2f) : 0f;
        var comingTo = now < _comeTo ? (_comeTo - now) / ComeToSeconds : 0f;
        var narrow = Math.Max(Math.Max(under ? 0.35f * Smoothstep(0.75f, 1f, b.Urge) : 0f, 0.9f * hypoxia),
            Math.Max(blackout ? 1f : comingTo, 0.35f * pain)) + 0.08f * _beat + 0.12f * _contraction;
        var grey = Math.Max(hypoxia, blackout ? 1f : comingTo);
        var dark = blackout ? 1f : Math.Max(comingTo, 0.45f * hypoxia);
        var cold = 0.6f * Smoothstep(0.5f, 1f, b.Chill);
        var sting = 0.6f * pain + 0.8f * vertigo;
        var spin = calm ? 0f : 0.3f * vertigo * MathF.Sin(now * 1.9f);
        View(dt, Math.Max(Math.Max(narrow, grey), Math.Max(Math.Max(dark, cold), sting)) > 0.005f, narrow, grey, dark, cold, sting, spin);
    }

    // Made as the diver comes on, with the breaths picked from the game's banks and the camera's shake looked up, so none of
    // it lands on the first dive or the first cold shock.
    private static void PrepareView()
    {
        if (_feelFailed || _volume != null && _volume) return;
        try
        {
            CreateView();
            if (GameSounds.Available) PickSounds();
            var follow = TheForest.Utils.LocalPlayer.CamFollowHead;
            if (follow is not null && !follow.WasCollected) _ = follow._cameraShakeController;
        }
        catch (Exception error)
        {
            _feelFailed = true;
            RuntimeEntryPoint.LogSource?.LogWarning("Diving: the view won't show the body: " + error.Message);
        }
    }

    private static void View(float dt, bool on, float narrow, float grey, float dark, float cold, float sting, float spin)
    {
        if (_feelFailed || !on && _weight <= 0f) return;
        try
        {
            if (_volume == null || !_volume) CreateView();
            _weight = Mathf.MoveTowards(_weight, on ? 1f : 0f, dt / FadeSeconds);
            _volume.weight = _weight;
            var live = _weight > 0.001f;
            if (_volume.enabled != live) _volume.enabled = live;
            _vignette.intensity.value = Math.Clamp(VignetteBase + 0.5f * narrow, 0f, 1f);
            _grade.saturation.value = -85f * grey - 25f * cold;
            _grade.postExposure.value = -7f * dark;
            _fringe.intensity.value = Math.Clamp(sting, 0f, 1f);
            _lens.intensity.value = spin;
        }
        catch (Exception error)
        {
            _feelFailed = true;
            RuntimeEntryPoint.LogSource?.LogWarning("Diving: the view won't show the body: " + error.Message);
        }
    }

    // On the first volume layer the main camera reads, as the Accessibility filters and the sea's fog are. Looking through
    // the world's volumes for one of the game's cost a rule change mid-game an 80 ms frame on the rig.
    private static void CreateView()
    {
        _feelRoot = new GameObject("Modstoke Diver");
        Object.DontDestroyOnLoad(_feelRoot);
        var camera = Camera.main;
        var data = camera != null && camera ? camera.GetComponent<HDAdditionalCameraData>() : null;
        var mask = data != null ? data.volumeLayerMask.value : 1;
        for (var layer = 0; layer < 32; layer++)
        {
            if ((mask & 1 << layer) == 0) continue;
            _feelRoot.layer = layer;
            break;
        }
        _volume = _feelRoot.AddComponent<Volume>();
        _volume.isGlobal = true;
        _volume.priority = 900f;
        _volume.weight = 0f;
        var profile = ScriptableObject.CreateInstance(Il2CppType.Of<VolumeProfile>()).Cast<VolumeProfile>();
        profile.hideFlags = HideFlags.HideAndDontSave;
        _vignette = profile.Add(Il2CppType.Of<Vignette>(), false).Cast<Vignette>();
        _vignette.intensity.overrideState = true;
        _grade = profile.Add(Il2CppType.Of<ColorAdjustments>(), false).Cast<ColorAdjustments>();
        _grade.saturation.overrideState = true;
        _grade.postExposure.overrideState = true;
        _fringe = profile.Add(Il2CppType.Of<ChromaticAberration>(), false).Cast<ChromaticAberration>();
        _fringe.intensity.overrideState = true;
        _lens = profile.Add(Il2CppType.Of<LensDistortion>(), false).Cast<LensDistortion>();
        _lens.intensity.overrideState = true;
        // Set once here as well: the first write binds the game's parameter types, which a first dive felt.
        _vignette.intensity.value = VignetteBase;
        _grade.saturation.value = 0f;
        _grade.postExposure.value = 0f;
        _fringe.intensity.value = 0f;
        _lens.intensity.value = 0f;
        _volume.sharedProfile = profile;
    }

    private static void FeelOff()
    {
        _weight = 0f;
        _vertigoUntil = 0f;
        _wasIn = _wasHeadUnder = false;
        if (_volume == null || !_volume) return;
        _volume.weight = 0f;
        _volume.enabled = false;
    }

    // One of the game's breaths at the listener; found once per set of banks, by name.
    private static void Play(int sound, float volume)
    {
        if (!GameSounds.Available) return;
        if (_soundsVersion != GameSounds.Version) PickSounds();
        if (Sounds[sound] != null) GameSounds.TryPlay(Sounds[sound], GameSounds.Listener(), Math.Clamp(volume, 0.05f, 1f));
    }

    private static void PickSounds()
    {
        var events = GameSounds.Events;
        _soundsVersion = GameSounds.Version;
        Array.Clear(Sounds);
        foreach (var e in events)
            for (var i = 0; i < SoundNames.Length; i++)
                if (Sounds[i] == null && e.OneShot && e.Path.EndsWith("/" + SoundNames[i], StringComparison.Ordinal)) Sounds[i] = e.Path;
        // The game's FMOD pays a few milliseconds for the first instance of an event; made and let go here, not on a dive.
        if (!FMOD_StudioSystem.TryGetInstance(out var host, false) || host == null || !host.isInitialized) return;
        foreach (var path in Sounds)
        {
            if (path == null) continue;
            var description = host.GetEventDescription(path, false);
            if (description.isValid() && description.is3D(out _) == FMOD.RESULT.OK && description.createInstance(out var instance) == FMOD.RESULT.OK)
                instance.release();
        }
    }

    private static float Smoothstep(float from, float to, float x)
    {
        var t = DiverBody.Unit((x - from) / (to - from));
        return t * t * (3f - 2f * t);
    }
}
