// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;

namespace Modstoke.Sons.Gameplay;

/// <summary>What a diver's body is in for a step.</summary>
/// <param name="Depth">Metres the head is under the surface; 0 with the head out.</param>
/// <param name="Water">The water's temperature in °C; NaN out of the water.</param>
/// <param name="Suit">Neoprene worn, in millimetres.</param>
/// <param name="Speed">Metres a second through the water.</param>
/// <param name="Breathing">The head is out, or the rebreather gives air.</param>
/// <param name="Hours">The world's game hours, for healing.</param>
internal readonly record struct DiverInputs(bool InWater, bool Under, float Depth, float Water, float Suit, float Speed, bool Breathing,
    double Hours);

/// <summary>How an equalize went.</summary>
public enum EqualizeResult : byte
{
    /// <summary>The ears cleared.</summary>
    Cleared,
    /// <summary>Nothing to clear: at the surface, or no squeeze yet.</summary>
    Nothing,
    /// <summary>Too far past the last clear: the tubes are locked shut until the diver rises.</summary>
    Locked,
    /// <summary>Going down too fast to clear this far past the last one.</summary>
    TooFast,
    /// <summary>A burst eardrum lets water in; there is nothing to clear.</summary>
    Burst,
    /// <summary>Tried again too soon.</summary>
    Wait
}

// One diver's body, the same arithmetic on this machine's player and on the server's clock for a joined one. Real seconds;
// healing on game hours.
//
// Breath. Oxygen is the share left of what a full breath holds above the blackout line at the surface: lung oxygen as a
// surface partial pressure runs from about 0.14 bar (105 mmHg) after a full breath to 0.04 (30 mmHg), where the brain
// blacks out. Depth squeezes the lungs, so the same oxygen reads 1 + depth/10 times higher down there and falls away on the
// way up: the ascent blackout. The brain follows the lungs a few seconds late, so the worst comes just after surfacing.
// The urge to breathe is the carbon dioxide, which rises on its own clock and is what the player feels; the oxygen stays
// hidden until hypoxia shows. Both run faster with effort; cold shock speeds the urge.
//
// Cold. Cold shock peaks on entry and passes over a minute or two (worst from 15 °C down); limbs cool towards swim
// failure over minutes, about ten in water near freezing and twenty at 12 °C. Neoprene slows both, less as depth
// squeezes it.
//
// Ears. A descent squeezes the middle ear by the metres since the last clear; rising vents it. Pain from 0.8 m (60 mmHg),
// the tubes lock past a few metres, damage builds past the profile's line and the drum bursts past its rupture depth.
internal sealed class DiverBody
{
    internal const float FullPressure = 0.14f, BlackoutPressure = 0.04f, LowestOxygen = -0.4f;
    // Pain from 60 mmHg, about 0.8 m of water.
    internal const float PainMetres = 0.8f;
    private const float BrainLagSeconds = 6f, EffortSeconds = 1.5f, SprintSpeed = 3.6f;
    private const float ShockFrom = 25f, ShockRange = 15f, ShockSeconds = 45f, ShockUrge = 4f, ShockRearm = 0.2f;
    // Limbs fail after 280 / (26 - °C) minutes: about 11 near freezing, 20 at 12 °C, never in warm water.
    private const float NumbFrom = 26f, NumbMinutes = 280f, RewarmSeconds = 120f;
    private const float HurtRate = 0.15f, HealHours = 12f, LungOxygen = 0.45f;

    internal float Urge, Oxygen = 1f, Brain = FullPressure, Effort = 1f, Shock, Chill, Immersed, Water = float.NaN, Depth;
    internal float Equalized, Squeeze, DescentRate, Hurt, Suit;
    internal bool Ruptured, Blackout, Under;
    internal double HealAt = double.NaN;
    internal int Ruptures;
    private double _lastHours = double.NaN;

    internal float SurfacePressure => BlackoutPressure + (FullPressure - BlackoutPressure) * Oxygen;
    internal float LungPressure => Under ? SurfacePressure * (1f + Math.Max(0f, Depth) / 10f) : SurfacePressure;

    internal float UrgeRate(DiverProfile p) => Effort * (1f + ShockUrge * Shock) / p.UrgeSeconds;

    internal bool OutOfOxygen(DiverProfile p) => p.Blackout ? Brain < BlackoutPressure : Oxygen <= 0f;

    /// <summary>How far hypoxia shows, 0 to 1: from 50 mmHg in the brain under Real, else from the last third of the oxygen.</summary>
    internal float Hypoxia(DiverProfile p) => p.Blackout ? Unit((0.07f - Brain) / 0.03f) : Unit((0.3f - Oxygen) / 0.3f);

    internal float Pain(DiverProfile p) => !p.Ears || Ruptured || Squeeze <= PainMetres ? 0f : Unit((Squeeze - PainMetres) / Math.Max(0.2f, p.EarDamage - PainMetres));

    internal float SwimScale(DiverProfile p) => 1f - p.SwimLoss * Smooth(0.4f, 1f, Chill);

    /// <summary>A share of a full breath blown out under water (a mask cleared through the nose): it comes off the urge's
    /// room and off the oxygen the lungs hold, about two fifths of a breath-hold's store (0.9 of some 2 L; the blood and
    /// the muscles hold the rest).</summary>
    internal void Spend(float share)
    {
        share = Unit(share);
        Urge = Unit(Urge + share);
        Oxygen = Math.Max(LowestOxygen, Oxygen - share * LungOxygen);
    }

    /// <summary>The deepest squeeze that still clears at the current descent: the lock, less as the descent quickens.</summary>
    internal float ClearsUpTo(DiverProfile p) => p.EarLock * Math.Clamp(1.4f - 0.4f * DescentRate, 0.4f, 1f);

    /// <summary>Steps the body; true when the eardrum burst in this step.</summary>
    internal bool Step(float dt, in DiverInputs inputs, DiverProfile p)
    {
        if (dt <= 0f) return false;
        var target = 1f + (p.Effort - 1f) * Unit(inputs.Speed / SprintSpeed);
        Effort += (target - Effort) * (1f - MathF.Exp(-dt / EffortSeconds));
        Suit = inputs.Suit;
        var depth = inputs.Under ? Math.Max(0f, inputs.Depth) : 0f;
        // A depth change faster than 20 m/s is a teleport, not a descent.
        var rate = (depth - Depth) / dt;
        if (!inputs.Under) DescentRate = 0f;
        else if (Math.Abs(rate) <= 20f) DescentRate += (rate - DescentRate) * (1f - MathF.Exp(-dt / 0.5f));
        Depth = depth;
        Under = inputs.Under;
        Cold(dt, inputs, p);
        Breathe(dt, inputs.Breathing, p);
        var burst = Ears(dt, p);
        Heal(inputs.Hours, p);
        return burst;
    }

    private void Cold(float dt, in DiverInputs inputs, DiverProfile p)
    {
        Water = inputs.InWater ? inputs.Water : float.NaN;
        if (!inputs.InWater || !float.IsFinite(inputs.Water) || p.Cold <= 0f)
        {
            Immersed = Math.Max(0f, Immersed - dt * ShockRearm);
            Shock = 0f;
            Chill *= MathF.Pow(2f, -dt / RewarmSeconds);
            return;
        }
        // Squeezed neoprene keeps half its thickness by about 15 m and holds there.
        var suit = inputs.Suit * Math.Max(0.5f, 1f - Depth / 30f);
        Shock = p.Cold * Unit((ShockFrom - inputs.Water) / ShockRange) / (1f + 0.5f * inputs.Suit) * MathF.Exp(-Immersed / ShockSeconds);
        Immersed += dt;
        Chill = Unit(Chill + p.Cold * Math.Max(0f, NumbFrom - inputs.Water) / (NumbMinutes * 60f) / (1f + suit) * dt);
    }

    private void Breathe(float dt, bool breathing, DiverProfile p)
    {
        if (breathing)
        {
            Urge *= MathF.Pow(2f, -dt / p.RecoveryHalfLife);
            Oxygen = 1f - (1f - Oxygen) * MathF.Pow(2f, -dt / (0.5f * p.RecoveryHalfLife));
        }
        else
        {
            Urge = Unit(Urge + dt * UrgeRate(p));
            Oxygen = Math.Max(LowestOxygen, Oxygen - dt * Effort * (1f + 0.3f * Chill) / p.HoldSeconds);
        }
        Brain += (LungPressure - Brain) * (1f - MathF.Exp(-dt / BrainLagSeconds));
    }

    private bool Ears(float dt, DiverProfile p)
    {
        if (!Under || p.AutoEqualize || Ruptured || !p.Ears)
        {
            Equalized = Depth;
            Squeeze = 0f;
            return false;
        }
        Equalized = Math.Min(Equalized, Depth);
        Squeeze = Depth - Equalized;
        if (Squeeze <= p.EarDamage) return false;
        Hurt = Unit(Hurt + (Squeeze - p.EarDamage) * HurtRate * dt);
        if (Squeeze < p.EarRupture && Hurt < 1f) return false;
        Ruptured = true;
        Ruptures++;
        Hurt = 1f;
        HealAt = double.NaN;
        Equalized = Depth;
        Squeeze = 0f;
        return true;
    }

    // A burst drum heals over the profile's game days; a bruised one over half a game day for each full hurt.
    private void Heal(double hours, DiverProfile p)
    {
        var since = double.IsNaN(_lastHours) || hours < _lastHours ? 0.0 : hours - _lastHours;
        _lastHours = hours;
        if (Ruptured)
        {
            if (double.IsNaN(HealAt)) HealAt = hours + p.HealDays * 24.0;
            if (hours < HealAt) return;
            Ruptured = false;
            HealAt = double.NaN;
            Hurt = 0.3f;
        }
        if (Hurt > 0f) Hurt = Unit(Hurt - (float)(since / HealHours));
    }

    /// <param name="slack">Metres a request may come past the lock: the server's view of the depth runs a moment behind.</param>
    internal EqualizeResult Equalize(DiverProfile p, float slack)
    {
        if (Ruptured) return EqualizeResult.Burst;
        if (!Under || !p.Ears || p.AutoEqualize || Squeeze < 0.2f) return EqualizeResult.Nothing;
        if (Squeeze > p.EarLock + slack) return EqualizeResult.Locked;
        if (Squeeze > ClearsUpTo(p) + slack) return EqualizeResult.TooFast;
        Equalized = Depth;
        Squeeze = 0f;
        return EqualizeResult.Cleared;
    }

    internal void Clear()
    {
        Urge = Shock = Chill = Immersed = Depth = Equalized = Squeeze = DescentRate = Hurt = Suit = 0f;
        Oxygen = Effort = 1f;
        Brain = FullPressure;
        Water = float.NaN;
        Ruptured = Blackout = Under = false;
        HealAt = _lastHours = double.NaN;
        Ruptures = 0;
    }

    internal void Revive()
    {
        Urge = 0f;
        Oxygen = 1f;
        Brain = FullPressure;
        Blackout = false;
        Equalized = Depth;
        Squeeze = 0f;
    }

    internal DiverState State(DiverProfile p) => new(Urge, Math.Max(0f, Oxygen), Brain * 750f, Hypoxia(p), Squeeze, Pain(p), Hurt, Ruptured,
        Water, Shock, Chill, SwimScale(p), Effort, Blackout);

    private static float Smooth(float from, float to, float x)
    {
        var t = Unit((x - from) / (to - from));
        return t * t * (3f - 2f * t);
    }

    internal static float Unit(float value) => value < 0f ? 0f : value > 1f ? 1f : value;
}
