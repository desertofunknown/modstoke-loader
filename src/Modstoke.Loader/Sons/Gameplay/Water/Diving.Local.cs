// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Linq;
using Modstoke.Loader;
using TheForest.Utils;
using UnityEngine;
using UnityEngine.InputSystem.LowLevel;

namespace Modstoke.Sons.Gameplay;

// This machine's player as a diver: the body stepped each frame from the game's water state (on a joined player's machine
// corrected by the server's clock), numb limbs and a blackout on the swimming, the equalize keybind and the badges. The
// equalize defaults to N and the left bumper: the game's swimming reads neither bumper (its world map binds them only for
// building), and the left one alone waits briefly for the LB+RB chord other mods use.
public static partial class Diving
{
    private const string EqualizeKeybind = "modstoke.water.equalize", EarsBadge = "modstoke.water.ears", ColdBadge = "modstoke.water.cold";
    private const float EqualizeWait = 0.4f, ComeToSeconds = 3f, HintSeconds = 6f, VertigoSeconds = 6f;
    // A blacked-out diver drifts up shallower than this, floated by the air in his lungs, and sinks deeper (m/s).
    private const float FloatsAbove = 10f, DriftUp = 0.35f, DriftDown = 0.25f;
    internal static readonly DiverBody Local = new();
    private static readonly List<int> LocalWorn = new(), LocalArmour = new();
    private static IDisposable _swim, _sprint, _jump;
    private static float _swimScale = 1f, _speed, _lastEqualize = float.NegativeInfinity, _comeTo, _nextSuit, _suit, _nextTrace,
        _clockWater = float.NaN, _traceFrom;
    private static System.Numerics.Vector3 _lastPosition;
    private static bool _stepped, _moved, _keybind, _keybindTried, _hinted, _trace, _blackedOut;
    private static int _appliedRuptures = -1, _earsShown, _coldShown;

    internal static void Tick(float now)
    {
        if (!On || GameRuntime.Environment.IsDedicatedServer || !PlayerWater.TryReadLocal(out var water) || !TryReadPosition(out var at))
        {
            if (_stepped) ResetLocal();
            return;
        }
        if (_profile.Ears && !_profile.AutoEqualize) RegisterEqualize();
        if (!_stepped) PrepareView();
        var dt = Time.deltaTime;
        // Faster than 20 m/s is a teleport, not swimming.
        var speed = _moved && dt > 0f ? System.Numerics.Vector3.Distance(at, _lastPosition) / dt : float.NaN;
        if (speed <= 20f) _speed += (speed - _speed) * (1f - MathF.Exp(-dt / 0.5f));
        _lastPosition = at;
        _moved = true;
        var following = Breathing.FollowsClock;
        if (!following && now >= _nextSuit && GameplayAuthority.TryGetLocalKey(out var key))
        {
            _nextSuit = now + 2f;
            _suit = ServerPlayerEnvironment.TryCopyWorn(key, LocalWorn, LocalArmour) ? Math.Max(SuitMillimetres(LocalWorn), SuitMillimetres(LocalArmour)) : 0f;
        }
        var phase = Breathing.LocalPhase;
        var under = water.HeadUnder;
        var inWater = water.InWater || under;
        var temperature = !inWater ? float.NaN : following ? _clockWater : WaterTemperature(water);
        var effort = FinItems.TryGetValue(_gear.Fins, out var fins) ? _speed / fins.Swim : _speed;
        var inputs = new DiverInputs(inWater, under, under && float.IsFinite(water.Depth) ? water.Depth : 0f, temperature, _suit, effort,
            !under || phase == BreathPhase.Tank, GameClock.GameHours);
        // On a server's clock the burst is the server's, and comes with its clock.
        if (Local.Step(dt, inputs, _profile) && !following) Burst();
        _stepped = true;
        Move(now, phase, under);
        using (Timings.MeasureCapture("Sons.Gameplay.Water.Diver.Feel")) Feel(now, phase, water);
        using (Timings.MeasureCapture("Sons.Gameplay.Water.Diver.Badges")) Badges(inWater);
        if (under && _keybind && !_profile.AutoEqualize && _profile.Ears)
        {
            // With the mask flooded the same keybind is held to clear it (TickMask).
            if (!MaskFlooded && InputBindings.IsPressed(EqualizeKeybind)) TryEqualizeLocal(now);
            if (!_hinted && Local.Pain(_profile) > 0.05f)
            {
                _hinted = true;
                Hud.Toast(new ToastSpec(LocalizationStartup.Text["water.diver.equalizeHint"], HintSeconds, "water.equalize") { Keybind = EqualizeKeybind });
            }
        }
        if (_trace && now >= _nextTrace)
        {
            if (_nextTrace == 0f) _traceFrom = now;
            _nextTrace = now + 1f;
            RuntimeEntryPoint.LogSource?.LogInfo("Diver t=" + N(now - _traceFrom) + " s: " + Describe(Local.State(_profile)) + ", depth "
                + N(water.Depth) + " m, " + N(_speed) + " m/s, " + phase.ToString().ToLowerInvariant() + (following ? ", following the clock" : ""));
        }
    }

    // A server's clock: the hidden body is the server's; the urge moves only past the slack the lungs allow, and a squeeze
    // the server sees deeper than ours stands (it refused an equalize). A newly burst drum's health is taken here, once.
    internal static void Adopt(in Breathing.DiverView v, float shown, bool aligned, bool blackout)
    {
        var b = Local;
        b.Oxygen = v.Oxygen;
        b.Brain = v.Brain;
        var urge = 1f - shown;
        if (aligned && Math.Abs(b.Urge - urge) > 0.075f) b.Urge = urge;
        if (v.Squeeze > b.Squeeze + 1f) b.Equalized = b.Depth - v.Squeeze;
        b.Hurt = v.Hurt;
        b.Ruptured = v.Hurt >= 1f;
        b.Shock = v.Shock;
        b.Chill = v.Chill;
        b.Blackout = blackout;
        _clockWater = v.Water;
        if (_appliedRuptures < 0) _appliedRuptures = v.Ruptures;
        else if (v.Ruptures > _appliedRuptures)
        {
            _appliedRuptures = v.Ruptures;
            Burst();
        }
    }

    // A rescuer's breath: some oxygen and an end to the blackout.
    internal static void Rescue(DiverBody body, float share)
    {
        share = Math.Clamp(share, 0f, 1f);
        body.Urge = Math.Min(body.Urge, 1f - share);
        body.Oxygen = Math.Max(body.Oxygen, share);
        body.Brain = Math.Max(body.Brain, body.LungPressure);
        body.Blackout = false;
    }

    private static void Burst()
    {
        _vertigoUntil = Time.unscaledTime + VertigoSeconds;
        Haptics.Play(BurstPulse, 1, 0, "diver eardrum");
        if (!Hud.ReduceMotion) Combat.CameraShakes.Play(Combat.CameraShakeSize.Large);
        if (_profile.RuptureDamage > 0f) PlayerHealth.Take(_profile.RuptureDamage);
        RuntimeEntryPoint.LogSource?.LogInfo("Diving: an eardrum burst at " + N(Local.Depth) + " m.");
    }

    // Numb limbs slow the swimming; a blacked-out diver can't swim at all and drifts with his buoyancy, and coming to at the
    // surface takes a few seconds.
    private static void Move(float now, BreathPhase phase, bool under)
    {
        var blackout = Local.Blackout && phase == BreathPhase.Struggling;
        if (_blackedOut && !blackout) _comeTo = now + ComeToSeconds;
        _blackedOut = blackout;
        var still = blackout || now < _comeTo;
        var scale = still ? 0f : Local.SwimScale(_profile);
        if (Math.Abs(scale - _swimScale) > 0.02f || scale != _swimScale && (scale == 0f || scale >= 0.999f))
        {
            _swim?.Dispose();
            _swim = scale < 0.999f ? PlayerModifiers.Add(ModChannel.SwimSpeed, ModOp.Mul, scale, "modstoke.water:diver") : null;
            _swimScale = scale;
        }
        Hold(ref _sprint, still || Local.Chill >= 0.9f && _profile.SwimLoss >= 0.5f, PlayerAct.Sprint);
        Hold(ref _jump, still, PlayerAct.Jump);
        PlayerSwim.Drift = blackout && under ? Local.Depth < FloatsAbove ? DriftUp : -DriftDown : float.NaN;
    }

    private static void Hold(ref IDisposable hold, bool want, PlayerAct act)
    {
        if (want == (hold != null)) return;
        if (want) hold = PlayerModifiers.Refuse(act, "modstoke.water:diver");
        else
        {
            hold.Dispose();
            hold = null;
        }
    }

    private static EqualizeResult TryEqualizeLocal(float now)
    {
        if (!On) return EqualizeResult.Nothing;
        if (now - _lastEqualize < EqualizeWait) return EqualizeResult.Wait;
        _lastEqualize = now;
        var result = Local.Equalize(_profile, 0f);
        switch (result)
        {
            case EqualizeResult.Cleared:
                Haptics.Play(Pop, 1, 0, "diver equalize");
                if (Breathing.FollowsClock) Breathing.SendEqualize();
                break;
            case EqualizeResult.Locked:
            case EqualizeResult.TooFast:
                Hud.Toast(new ToastSpec(LocalizationStartup.Text[result == EqualizeResult.Locked ? "water.diver.locked" : "water.diver.tooFast"],
                    HintSeconds / 2f, "water.equalize"));
                break;
        }
        return result;
    }

    // Registered with the first dive under a level with ears, or the first flooded mask, so it is in the Mods menu to
    // rebind from then on. Both are a blow through the nose: a press equalizes, a hold clears a flooded mask.
    private static void RegisterEqualize()
    {
        if (_keybindTried) return;
        _keybindTried = true;
        var text = LocalizationStartup.Text;
        _keybind = InputBindings.TryRegisterKeybind(EqualizeKeybind, text["water.diver.noseKey"], "Modstoke water", KeyCode.N,
                new PadBinding(GamepadButton.LeftShoulder), InputContexts.GameControlsOn, false, text["water.diver.noseAbout"])
            || InputBindings.TryGetKeybind(EqualizeKeybind, out _);
        if (!_keybind) return;
        var clashes = InputBindings.GetConflicts(EqualizeKeybind);
        if (clashes.Count > 0)
            RuntimeEntryPoint.LogSource?.LogInfo("Diving: the equalize keybind shares its keys with "
                + string.Join(", ", clashes.Select(clash => clash.Device + " " + clash)) + ".");
    }

    private static string KeyHint() => InputBindings.TryGetKeybind(EqualizeKeybind, out var keybind) ? keybind.Key + " / " + keybind.Pad : "unbound";

    // A badge only where the player has to act: ears that hurt or burst, and cold water working on the limbs.
    private static void Badges(bool inWater)
    {
        var pain = Local.Pain(_profile);
        var ears = Local.Ruptured ? 3 : pain > 0.6f ? 2 : pain > 0.05f ? 1 : 0;
        if (ears != _earsShown)
        {
            _earsShown = ears;
            if (ears == 0) HudStatus.Clear(EarsBadge);
            else HudStatus.Set(EarsBadge, new StatusPlate(LocalizationStartup.Text[ears == 3 ? "water.diver.burst" : "water.diver.ears"],
                ears == 1 ? StatusTone.Warning : StatusTone.Urgent, 40) { Glyph = StatusGlyph.Alert });
        }
        // The cold badge's ring runs down with the limbs' warmth, so it is set while it shows.
        var cold = !inWater || !float.IsFinite(Local.Water) || Local.Shock < 0.1f && Local.Chill < 0.15f ? 0 : Local.Chill >= 0.6f ? 2 : 1;
        if (cold == 0 && _coldShown != 0) HudStatus.Clear(ColdBadge);
        else if (cold != 0)
            HudStatus.Set(ColdBadge, new StatusPlate(LocalizationStartup.Text[cold == 2 ? "water.diver.numb" : "water.diver.cold"],
                cold == 1 ? StatusTone.Warning : StatusTone.Urgent, 41) { Glyph = StatusGlyph.Snowflake, Meter = 1f - Local.Chill });
        _coldShown = cold;
    }

    private static bool TryReadPosition(out System.Numerics.Vector3 at)
    {
        at = default;
        var transform = LocalPlayer._Transform_k__BackingField;
        if (transform is null || transform.WasCollected || !transform) return false;
        var p = transform.position;
        at = new System.Numerics.Vector3(p.x, p.y, p.z);
        return true;
    }

    private static void ResetLocal()
    {
        _swim?.Dispose();
        _swim = null;
        _swimScale = 1f;
        Hold(ref _sprint, false, PlayerAct.Sprint);
        Hold(ref _jump, false, PlayerAct.Jump);
        PlayerSwim.Drift = float.NaN;
        HudStatus.Clear(EarsBadge);
        HudStatus.Clear(ColdBadge);
        _earsShown = _coldShown = 0;
        FeelOff();
        Local.Clear();
        _stepped = _moved = _blackedOut = false;
        _speed = _comeTo = _nextSuit = _suit = 0f;
        _clockWater = float.NaN;
        _appliedRuptures = -1;
    }
}
