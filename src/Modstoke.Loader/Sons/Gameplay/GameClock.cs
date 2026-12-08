// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using global::Sons.Environment;

namespace Modstoke.Sons.Gameplay;

/// <summary>Ordinary game time that passed since the last step.</summary>
public readonly record struct GameTimeStep(double FromHours, double ToHours, float RealSeconds)
{
    public double Hours => ToHours - FromHours;
}

/// <summary>A jump in game time, such as sleep, delivered as one step for closed-form updates.</summary>
public readonly record struct TimeJump(double FromHours, double ToHours)
{
    public double Hours => ToHours - FromHours;
}

/// <summary>The world's game time in hours since day 0, stepped at 4 Hz.</summary>
/// <remarks>
/// Reads the game's time holder: on a client that is the clock the server replicates. Steps carry only ordinary
/// passage; anything over a quarter game hour at once (sleeping, a set clock) arrives as one <see cref="Jumped"/>.
/// Nothing is raised while the clock stands still, as in the pause menu.
/// </remarks>
public static class GameClock
{
    private const float PeriodSeconds = 0.25f;
    private const double JumpHours = 0.25;
    private static double _hours = double.NaN;
    private static float _next, _lastReal;

    public static bool IsRunning => !double.IsNaN(_hours);

    public static double GameHours => IsRunning ? _hours : 0;

    /// <summary>The day count the game shows, from 0.</summary>
    public static int Day => IsRunning ? (int)Math.Floor(_hours / 24) : 0;

    public static double HourOfDay => IsRunning ? _hours - Day * 24.0 : 0;

    public static event Action<GameTimeStep> Stepped;
    public static event Action<TimeJump> Jumped;
    /// <summary>A new day began; raised once per day crossed, with the new day number.</summary>
    public static event Action<int> DayStarted;

    internal static void Update(float now)
    {
        if (now < _next) return;
        _next = now + PeriodSeconds;
        if (!GameRuntime.IsWorldLoaded || !TryRead(out var hours))
        {
            _hours = double.NaN;
            return;
        }
        var before = _hours;
        var real = now - _lastReal;
        _hours = hours;
        _lastReal = now;
        if (double.IsNaN(before) || hours == before) return;
        if (hours < before)
        {
            // A clock set backwards (a debug command or a restored save) is a new start, not negative time.
            return;
        }
        if (hours - before > JumpHours)
            Raise(Jumped, new TimeJump(before, hours));
        else
            Raise(Stepped, new GameTimeStep(before, hours, real));
        var day = (int)Math.Floor(before / 24);
        var today = (int)Math.Floor(hours / 24);
        while (day < today) Raise(DayStarted, ++day);
    }

    internal static void Reset() => _hours = double.NaN;

    internal static bool TryRead(out double hours)
    {
        hours = 0;
        if (!TimeOfDayHolder.TryGetInstance(out var holder) || holder is null || holder.WasCollected || !holder)
            return false;
        // The stored span holds the days too; the override is a cutscene's look, not elapsed time.
        hours = new TimeSpan(holder._timeOfDay.Ticks).TotalHours;
        return double.IsFinite(hours) && hours >= 0;
    }

    private static void Raise<T>(Action<T> handlers, T value)
    {
        if (handlers == null) return;
        foreach (var handler in Delegate.EnumerateInvocationList(handlers))
        {
            try { handler(value); }
            catch (Exception error) { GameplayRuntime.ReportHandler("clock", error); }
        }
    }
}
