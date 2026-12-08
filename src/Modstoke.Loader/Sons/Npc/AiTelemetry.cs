// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Diagnostics;
using global::Sons.Ai.Vail;

namespace Modstoke.Sons.Npc;

/// <summary>Where the SDK's NPC time goes, for <see cref="AiTelemetry"/>.</summary>
public enum AiScope : byte
{
    /// <summary>The directory and awareness pass over the full actors, and the views sent to players.</summary>
    Awareness,
    /// <summary>Checking and clamping what remote players report about their own visibility.</summary>
    Concealment,
    /// <summary>The SDK's hooks inside the game's own calls (deaths, visibility changes).</summary>
    Hooks,
    /// <summary>Thought policy handlers, for the thoughts of watched groups only.</summary>
    Policy,
    /// <summary>NPC actions a mod asked for, and their upkeep.</summary>
    Actions
}

/// <summary>One scope's cost over the last window.</summary>
/// <param name="AverageMs">Milliseconds per frame, averaged over every frame of the window, idle ones included.</param>
/// <param name="PeakMs">The most one frame spent.</param>
public readonly record struct AiCost(AiScope Scope, double AverageMs, double PeakMs);

/// <summary>What the game's AI and the SDK's NPC work cost, measured on this machine.</summary>
/// <remarks>
/// Game thread. The SDK's own scopes are timed with a stopwatch and summed per frame; a window closes every ten
/// seconds, and the figures are that last full window. The game's own simulation reports its world and offscreen tick
/// times.
/// </remarks>
public static class AiTelemetry
{
    private const double WindowSeconds = 10;
    private static readonly int Scopes = Enum.GetValues<AiScope>().Length;
    private static readonly long[] Frame = new long[Scopes], Total = new long[Scopes], Peak = new long[Scopes];
    private static readonly AiCost[] Last = Array.ConvertAll(Enum.GetValues<AiScope>(), scope => new AiCost(scope, 0, 0));
    private static long _frameAll, _peakAll, _windowStart = Stopwatch.GetTimestamp();
    private static int _frames;
    private static double _averageAll, _peakAllMs;

    /// <summary>All the SDK's NPC scopes together, per frame over the last window.</summary>
    public static double AverageMs => _averageAll;

    /// <summary>The most the SDK's NPC scopes together spent in one frame of the last window.</summary>
    public static double PeakMs => _peakAllMs;

    public static IReadOnlyList<AiCost> Costs => Last;

    /// <summary>The game's full-actor tick, in milliseconds, as it measures it; 0 without a world.</summary>
    public static float WorldTickMs => Sim() is { } sim ? sim.GetWorldTickMs() : 0;

    /// <summary>The game's offscreen (simple) tick, in milliseconds; 0 without a world.</summary>
    public static float SimpleTickMs => Sim() is { } sim ? sim.GetSimpleTickMs() : 0;

    /// <summary>NPCs in the world simulation, offscreen ones included; 0 without a world or on a client.</summary>
    public static int WorldCount => Sim() is { } sim && sim._actors is { WasCollected: false } actors ? actors.Count : 0;

    /// <summary>Full actors of one kind the directory follows now.</summary>
    public static int ActiveCount(NpcKind kind)
    {
        var count = 0;
        foreach (var npc in NpcDirectory.Followed)
            if (npc.Kind == kind) count++;
        return count;
    }

    internal static Measurement Measure(AiScope scope) => new(scope, Stopwatch.GetTimestamp());

    // Once per frame, before any of the frame's work: the last frame's sums go into the window.
    internal static void NextFrame()
    {
        _frames++;
        for (var i = 0; i < Scopes; i++)
        {
            Total[i] += Frame[i];
            if (Frame[i] > Peak[i]) Peak[i] = Frame[i];
            Frame[i] = 0;
        }
        if (_frameAll > _peakAll) _peakAll = _frameAll;
        _frameAll = 0;
        var now = Stopwatch.GetTimestamp();
        if (now - _windowStart < WindowSeconds * Stopwatch.Frequency) return;
        var all = 0L;
        for (var i = 0; i < Scopes; i++)
        {
            all += Total[i];
            Last[i] = new AiCost((AiScope)i, Ms(Total[i]) / _frames, Ms(Peak[i]));
            Total[i] = Peak[i] = 0;
        }
        _averageAll = Ms(all) / _frames;
        _peakAllMs = Ms(_peakAll);
        _peakAll = 0;
        _frames = 0;
        _windowStart = now;
    }

    private static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

    private static VailWorldSimulation Sim()
    {
        var sim = VailWorldSimulation._instance;
        return sim is null || sim.WasCollected || !sim ? null : sim;
    }

    internal readonly struct Measurement(AiScope scope, long start) : IDisposable
    {
        public void Dispose()
        {
            var elapsed = Stopwatch.GetTimestamp() - start;
            Frame[(int)scope] += elapsed;
            _frameAll += elapsed;
        }
    }
}
