// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text;
using BepInEx.Logging;
using Modstoke.Diagnostics;
using Modstoke.Sons;
using Logger = BepInEx.Logging.Logger;

namespace Modstoke.Loader
{
    /// <summary>
    /// The <c>log.bench</c> command: writes test lines through the log on the game thread, a few each frame, and reports
    /// what the calls cost the thread that made them. With <c>split</c> each listener is called and timed on its own.
    /// </summary>
    internal static class LogBench
    {
        private const int MaximumLines = 20000;
        private static ManualLogSource _source;
        private static string[] _lines = Array.Empty<string>();
        private static ILogListener[] _listeners = Array.Empty<ILogListener>();
        // One row for the whole call, or one per listener.
        private static long[][] _ticks = Array.Empty<long[]>();
        private static int _next, _perFrame;
        private static long _allocated;
        private static string _last = "log.bench: no bench has run in this session.";

        internal static void Register() => ServerHosting.RegisterCommand("log.bench", "log.bench [lines] [per frame] [split]: writes "
            + "test lines through the log on the game thread (one a frame by default) and reports what each call cost the caller; "
            + "split times each log listener on its own. With no lines given, the last result.", request => Start(request.Arguments));

        private static ServerHostReply Start(string arguments)
        {
            if (_next < _lines.Length)
                return ServerHostReply.Ok(null, "log.bench: running, " + _next + " of " + _lines.Length + " line(s) written.");
            var words = arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (words.Length == 0)
                return ServerHostReply.Ok(null, _last);
            if (!int.TryParse(words[0], NumberStyles.None, CultureInfo.InvariantCulture, out var count) || count < 1)
                return ServerHostReply.Fail("invalid-arguments", "log.bench [lines] [per frame] [split]");
            count = Math.Min(count, MaximumLines);
            _perFrame = words.Length > 1 && int.TryParse(words[1], NumberStyles.None, CultureInfo.InvariantCulture, out var perFrame)
                ? Math.Clamp(perFrame, 1, 500) : 1;
            var split = words.Contains("split", StringComparer.OrdinalIgnoreCase);
            _source ??= Logger.CreateLogSource("Log bench");
            // The legacy console listener is skipped by the Loader's dispatcher while the desktop console runs.
            _listeners = split ? Logger.Listeners.Where(listener => listener is not ConsoleLogListener).ToArray()
                : Array.Empty<ILogListener>();
            _ticks = new long[split ? _listeners.Length : 1][];
            for (int i = 0; i < _ticks.Length; i++)
                _ticks[i] = new long[count];
            // Made before the bench so their own making is not counted.
            var lines = new string[count];
            for (int i = 0; i < count; i++)
                lines[i] = "log.bench line " + (i + 1) + " of " + count + ": about as long as one of the game's own lines, to time the write.";
            _allocated = 0;
            _next = 0;
            _lines = lines;
            return ServerHostReply.Ok(null, "log.bench: started, " + count + " line(s), " + _perFrame + " a frame"
                + (split ? ", each of " + _listeners.Length + " listener(s) on its own" : "") + "; log.bench again for the result.");
        }

        internal static void Step()
        {
            if (_next >= _lines.Length)
                return;
            var before = GC.GetAllocatedBytesForCurrentThread();
            var end = Math.Min(_lines.Length, _next + _perFrame);
            for (; _next < end; _next++)
            {
                if (_listeners.Length == 0)
                {
                    var started = Stopwatch.GetTimestamp();
                    _source.LogInfo(_lines[_next]);
                    _ticks[0][_next] = Stopwatch.GetTimestamp() - started;
                    continue;
                }
                var line = new LogEventArgs(_lines[_next], LogLevel.Info, _source);
                for (int i = 0; i < _listeners.Length; i++)
                {
                    var started = Stopwatch.GetTimestamp();
                    try
                    {
                        if ((_listeners[i].LogLevelFilter & LogLevel.Info) != LogLevel.None)
                            _listeners[i].LogEvent(_source, line);
                    }
                    catch (Exception) { }
                    _ticks[i][_next] = Stopwatch.GetTimestamp() - started;
                }
            }
            _allocated += GC.GetAllocatedBytesForCurrentThread() - before;
            if (_next < _lines.Length)
                return;
            _last = Report();
            RuntimeEntryPoint.LogSource?.LogInfo(_last);
        }

        private static string Report()
        {
            var text = new StringBuilder("log.bench: ").Append(_lines.Length).Append(" line(s), ").Append(_perFrame)
                .Append(" a frame, ").Append(_allocated / _lines.Length).Append(" B allocated a line");
            if (_listeners.Length == 0)
                text.Append("; the whole call ").Append(Spread(_ticks[0]));
            for (int i = 0; i < _listeners.Length; i++)
                text.Append("; ").Append(_listeners[i].GetType().Name).Append(' ').Append(Spread(_ticks[i]));
            var writer = LogWriter.Counts;
            text.Append("; the log writer since start: ").Append(writer.Written).Append(" of ").Append(writer.Queued)
                .Append(" line(s) written, ").Append(writer.Slow).Append(" write(s) over 1 ms, longest ").Append(writer.LongestMs.ToString("0.000", CultureInfo.InvariantCulture))
                .Append(" ms, deepest queue ").Append(writer.Deepest).Append(", callers waited ").Append(writer.CallerWaits).Append(" time(s)");
            return text.ToString();
        }

        // Average, middle, 99th and longest call, and how many passed 1 and 5 ms.
        private static string Spread(long[] ticks)
        {
            var sorted = (long[])ticks.Clone();
            Array.Sort(sorted);
            long sum = 0, over1 = 0, over5 = 0, ms = Stopwatch.Frequency / 1000;
            foreach (var t in sorted)
            {
                sum += t;
                if (t > ms) over1++;
                if (t > 5 * ms) over5++;
            }
            return "average " + Ms((double)sum / sorted.Length) + " ms, middle " + Ms(sorted[sorted.Length / 2]) + ", 99th "
                + Ms(sorted[Math.Min(sorted.Length - 1, (int)(sorted.Length * 0.99))]) + ", longest " + Ms(sorted[^1])
                + ", " + over1 + " over 1 ms, " + over5 + " over 5 ms";
        }

        private static string Ms(double ticks) => (ticks * 1000.0 / Stopwatch.Frequency).ToString("0.000", CultureInfo.InvariantCulture);
    }
}
