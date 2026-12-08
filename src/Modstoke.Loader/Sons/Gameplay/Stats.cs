// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Globalization;
using TheForest.Utils;

namespace Modstoke.Sons.Gameplay;

/// <summary>One place to read this machine's player: the game's own numbers, and numbers mods keep for the same player.</summary>
/// <remarks>
/// Game thread only. The game answers <see cref="Native"/>; a mod's <see cref="Provide"/> adds an id or takes over one
/// of the game's (Survival answers <c>body.temperature</c> from its own model). Readers such as the watch go through here
/// and never need the providing mod. A value is a plain number in the unit the id names; ids a mod adds are its own
/// contract, documented by that mod.
/// </remarks>
public static class Stats
{
    /// <summary>The ids the game answers: health and maximum health, the 0..1 bars, body temperature and wetness (0..1),
    /// the cold and freeze thresholds, the four clothing ratings, and <c>body.core</c>.</summary>
    /// <remarks>
    /// Body temperature and the thresholds are in the game's own scale, which reads like a feels-like temperature (its
    /// players start at 21, feel cold at 0 and freeze at -10). Players are shown <c>body.core</c>: the same body as a
    /// believable core temperature in °C, from <see cref="CoreOf"/>.
    /// </remarks>
    public static readonly IReadOnlyList<string> Native = new[]
    {
        "health", "health.max", "stamina", "fullness", "hydration", "rest", "body.temperature", "body.wetness",
        "body.coldAt", "body.freezeAt", "rating.thermal", "rating.waterResist", "rating.comfort", "rating.stealth", "body.core"
    };

    // The game's own start, and where its scale's cold and freeze lines fall as a core temperature.
    private const float StartBody = 21f, StartCore = 37f, ColdCore = 35f, FreezeCore = 32f, HottestCore = 39f, ColdestCore = 28f;

    private static readonly Dictionary<string, Source> Provided = new(StringComparer.Ordinal);

    private sealed class Source(string id, Func<float> read) : IDisposable
    {
        internal readonly string Id = id;
        internal readonly Func<float> Read = read;

        public void Dispose()
        {
            if (Provided.TryGetValue(Id, out var current) && ReferenceEquals(current, this)) Provided.Remove(Id);
        }
    }

    /// <summary>Answers an id for this machine's player until the handle is disposed. The newest provider of an id wins.</summary>
    /// <remarks>Return NaN for "nothing to say now"; the game's own number, if it has one, answers instead.</remarks>
    public static IDisposable Provide(string id, Func<float> read)
    {
        if (string.IsNullOrWhiteSpace(id)) throw new ArgumentException("A stat needs an id.", nameof(id));
        ArgumentNullException.ThrowIfNull(read);
        var source = new Source(id, read);
        Provided[id] = source;
        return source;
    }

    public static bool TryRead(string id, out float value)
    {
        value = float.NaN;
        if (id == null) return false;
        if (Provided.TryGetValue(id, out var source))
        {
            try { value = source.Read(); }
            catch (Exception error)
            {
                GameplayRuntime.ReportHandler("stat " + id, error);
                source.Dispose();
                value = float.NaN;
            }
            if (float.IsFinite(value)) return true;
        }
        // The core follows whatever answers for the body, so a mod's body model shows through it too.
        if (id == "body.core")
        {
            value = TryRead("body.temperature", out var body) && TryRead("body.coldAt", out var cold) && TryRead("body.freezeAt", out var freeze)
                ? CoreOf(body, cold, freeze) : float.NaN;
            return float.IsFinite(value);
        }
        return TryReadGame(id, out value);
    }

    /// <summary>The game's body temperature as a core temperature a player would believe, in °C: 37 at the game's start,
    /// 35 at its cold line and 32 at its freeze line, in straight lines between and a little beyond.</summary>
    public static float CoreOf(float body, float coldAt, float freezeAt)
    {
        if (!(coldAt > freezeAt) || !(StartBody > coldAt)) (coldAt, freezeAt) = (0f, -10f);
        return body >= coldAt
            ? Math.Min(HottestCore, ColdCore + (StartCore - ColdCore) * (body - coldAt) / (StartBody - coldAt))
            : Math.Max(ColdestCore, ColdCore - (ColdCore - FreezeCore) * (coldAt - body) / (coldAt - freezeAt));
    }

    /// <summary>The game's own number for one of the <see cref="Native"/> ids, whatever a mod provides for it.</summary>
    /// <remarks>For comparing a mod's view with the game's, as in a check that a rule set to Off changes nothing.</remarks>
    public static bool TryReadGame(string id, out float value)
    {
        value = float.NaN;
        var stats = LocalPlayer._Stats_k__BackingField;
        var vitals = LocalPlayer._Vitals_k__BackingField;
        if (id == null || !Live(stats) || !Live(vitals)) return false;
        value = id switch
        {
            "health" => vitals._health?._currentValue ?? float.NaN,
            "health.max" => vitals._health?._max ?? float.NaN,
            "stamina" => Factor(vitals._stamina),
            "fullness" => Factor(vitals._fullness),
            "hydration" => Factor(vitals._hydration),
            "rest" => Factor(vitals._rested),
            "body.temperature" => stats._bodyTemperature,
            "body.wetness" => stats._currentWetness,
            "body.coldAt" => stats._coldAtTemperature,
            "body.freezeAt" => stats._freezeAtTemperature,
            "rating.thermal" => stats._thermalRating,
            "rating.waterResist" => stats._waterResistRating,
            "rating.comfort" => stats._comfortRating,
            "rating.stealth" => stats._stealthRating,
            "body.core" => CoreOf(stats._bodyTemperature, stats._coldAtTemperature, stats._freezeAtTemperature),
            _ => float.NaN
        };
        return float.IsFinite(value);
    }

    internal static IEnumerable<string> Lines()
    {
        foreach (var id in Native)
            yield return id + " " + (TryRead(id, out var value) ? value.ToString("0.###", CultureInfo.InvariantCulture) : "-")
                + (Provided.ContainsKey(id) ? " (provided)" : "");
        foreach (var id in Provided.Keys)
            if (!((IList<string>)Native).Contains(id))
                yield return id + " " + (TryRead(id, out var value) ? value.ToString("0.###", CultureInfo.InvariantCulture) : "-") + " (provided)";
    }

    private static float Factor(global::Sons.StatSystem.Stat stat)
        => stat == null || stat.WasCollected || !(stat._max > stat._min) ? float.NaN : (stat._currentValue - stat._min) / (stat._max - stat._min);

    private static bool Live(UnityEngine.Object value) => value is not null && !value.WasCollected && value;
}
