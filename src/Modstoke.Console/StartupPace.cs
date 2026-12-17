// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace Modstoke.Diagnostics;

// How far along startup looks. Startup reports a handful of fixed points, some of them ten seconds apart, so the line
// would jump and then sit still. Instead it is drawn by time: each report stands where the last start had reached it,
// and between reports the line keeps moving at the pace that start kept, easing off short of the next point until it
// comes. The last start's times are kept in UserData. Without them the line creeps a little past each report.
internal sealed class StartupPace
{
    private const string FileName = "startup-pace.json";
    private const int Version = 2;
    private const double Creep = 0.04, CreepSeconds = 5, SlowCreep = 0.05, SlowCreepSeconds = 30;
    // Past this share of a stage's usual time the line eases toward the next point and never quite gets there.
    private const double Straight = 0.8;
    // A step is overdue at twice what it took last time and a few seconds more, never sooner than the shortest wait;
    // with no last start to go by, after a long wait.
    private const double Overrun = 2, OverrunSeconds = 4, ShortestWait = 10, LoneWait = 20;

    private readonly object _sync = new();
    private readonly List<(double Fraction, double Seconds)> _last = new(), _marks = new();
    private double _lastTotal, _fraction, _at;
    private bool _slow;
    private string? _path;

    internal void Load(string? userData)
    {
        if (userData == null) return;
        _path = Path.Combine(userData, FileName);
        try
        {
            if (!File.Exists(_path)) return;
            using var document = JsonDocument.Parse(File.ReadAllBytes(_path));
            var root = document.RootElement;
            // Version 1 counted startup's last report as the whole line.
            if (root.GetProperty("version").GetInt32() != Version) return;
            var total = root.GetProperty("total").GetDouble();
            var marks = new List<(double, double)>();
            foreach (var mark in root.GetProperty("marks").EnumerateArray())
                marks.Add((mark[0].GetDouble(), mark[1].GetDouble()));
            // A start that took under a second or over ten minutes is no pace to follow.
            if (total < 1 || total > 600 || marks.Count < 2) return;
            lock (_sync)
            {
                _last.AddRange(marks);
                _lastTotal = total;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException
            or KeyNotFoundException or FormatException or IndexOutOfRangeException)
        {
            // Then the line creeps.
        }
    }

    // A report: how far startup says it is, when, and whether this is the long first start after an update, which
    // neither follows nor sets the usual pace.
    internal void Note(double fraction, double seconds, bool slow)
    {
        lock (_sync)
        {
            _slow |= slow;
            if (fraction <= _fraction) return;
            _fraction = fraction;
            _at = seconds;
            _marks.Add((fraction, seconds));
        }
    }

    // Where the line stands now, from 0 to 1.
    internal double Position(double now)
    {
        lock (_sync)
        {
            var since = Math.Max(0, now - _at);
            if (_fraction >= 1) return 1;
            if (_slow || _lastTotal <= 0)
            {
                var creep = _slow ? SlowCreep : Creep;
                return Math.Min(0.99, _fraction + creep * (1 - Math.Exp(-since / (_slow ? SlowCreepSeconds : CreepSeconds))));
            }
            var (reached, until) = Step();
            var span = Math.Max(0.05, until - reached);
            var share = since / span;
            var eased = share < Straight ? share : Straight + (1 - Straight) * (1 - Math.Exp(-(share - Straight) / (1 - Straight)));
            return (reached + (until - reached) * 0.98 * eased) / _lastTotal;
        }
    }

    // Whether the step under way has run well past what the same step took last time.
    internal bool Overdue(double now)
    {
        lock (_sync)
        {
            if (_fraction >= 1) return false;
            var since = now - _at;
            if (_slow || _lastTotal <= 0) return since > LoneWait;
            var (reached, until) = Step();
            return since > Math.Max(ShortestWait, Overrun * (until - reached) + OverrunSeconds);
        }
    }

    // When the last start had reached this start's latest report, and its next one after it.
    private (double Reached, double Until) Step()
    {
        var next = 1.0;
        foreach (var (fraction, _) in _last)
            if (fraction > _fraction + 1e-6) { next = fraction; break; }
        return (When(_fraction), When(next));
    }

    // Keeps this start's times for the next, unless it was the long one.
    internal void Save(double total)
    {
        List<(double Fraction, double Seconds)> marks;
        lock (_sync)
        {
            if (_slow || _path == null || total < 1 || _marks.Count < 2) return;
            marks = new List<(double, double)>(_marks);
        }
        try
        {
            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream))
            {
                writer.WriteStartObject();
                writer.WriteNumber("version", Version);
                writer.WriteNumber("total", Math.Round(total, 3));
                writer.WriteStartArray("marks");
                foreach (var (fraction, seconds) in marks)
                {
                    writer.WriteStartArray();
                    writer.WriteNumberValue(Math.Round(fraction, 4));
                    writer.WriteNumberValue(Math.Round(seconds, 3));
                    writer.WriteEndArray();
                }
                writer.WriteEndArray();
                writer.WriteEndObject();
            }
            var staged = _path + ".tmp";
            File.WriteAllBytes(staged, stream.ToArray());
            File.Move(staged, _path, true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // The next start creeps instead.
        }
    }

    // When the last start had reached a fraction, in seconds, between the reports either side of it.
    private double When(double fraction)
    {
        double fromFraction = 0, fromSeconds = 0;
        foreach (var (markFraction, seconds) in _last)
        {
            if (markFraction >= fraction)
            {
                var gap = markFraction - fromFraction;
                return gap <= 1e-9 ? seconds : fromSeconds + (seconds - fromSeconds) * (fraction - fromFraction) / gap;
            }
            (fromFraction, fromSeconds) = (markFraction, seconds);
        }
        var rest = 1 - fromFraction;
        return rest <= 1e-9 ? _lastTotal : fromSeconds + (_lastTotal - fromSeconds) * (fraction - fromFraction) / rest;
    }
}
