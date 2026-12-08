// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace Modstoke.Diagnostics;

/// <summary>Where a queued line goes: the log file, the native console or the console history.</summary>
internal interface ILogTarget
{
    /// <summary>Writes one line. Called only on the log writer's thread.</summary>
    void Write(in LogLine line);

    /// <summary>Pushes whatever the target buffers out to its file or console. Called from any thread.</summary>
    void Flush();
}

/// <summary>
/// One queued line, formatted by the thread that logged it and stamped with the time it was logged. <c>Detail</c> is
/// the target's own: the Unity repeat cap for the file, the colour for the native console.
/// </summary>
internal readonly record struct LogLine(ILogTarget Target, DateTimeOffset Time, string Text, string Source = "",
    string Level = "", int Detail = 0);

/// <summary>
/// Writes the log's file, console and console-history lines on a thread of its own. The thread that logs formats its
/// line, which can run mod code and so stays there, and queues it; a slow disk, the file's flush, an IPC read of the
/// history or a console window held by a text selection then never stalls it. Lines are written in the order they were
/// queued and none is dropped: a caller waits only when the writer is a whole backlog behind.
/// </summary>
internal static class LogWriter
{
    private const int Backlog = 65536;
    private static readonly object Gate = new();
    private static readonly List<ILogTarget> Targets = new();
    private static List<LogLine> _queued = new(512), _writing = new(512);
    private static Thread? _thread;
    private static long _queuedCount, _writtenCount, _slowWrites, _longestTicks, _callerWaits;
    private static int _deepest;
    private static bool _idle, _started;

    internal static void Enqueue(in LogLine line)
    {
        lock (Gate)
        {
            if (!_started) Start();
            if (!Targets.Contains(line.Target)) Targets.Add(line.Target);
            if (_thread == null)
            {
                // No thread could be started: write in place, as the log always did.
                Write(in line);
                _queuedCount++;
                _writtenCount++;
                return;
            }
            var writer = Thread.CurrentThread == _thread;
            while (_queued.Count >= Backlog && !writer)
            {
                _callerWaits++;
                Monitor.Wait(Gate);
            }
            _queued.Add(line);
            _queuedCount++;
            if (_queued.Count > _deepest) _deepest = _queued.Count;
            if (_idle) Monitor.PulseAll(Gate);
        }
    }

    /// <summary>
    /// Waits until every line queued before the call has been written, then flushes each target to its file or console.
    /// False when the timeout passed first. Used on quit, on unload and on the crash paths.
    /// </summary>
    internal static bool Drain(int timeoutMs)
    {
        ILogTarget[] targets;
        bool done;
        lock (Gate)
        {
            // The writer cannot wait on itself; what it queued is written on its next pass.
            done = _thread == null || Thread.CurrentThread == _thread;
            if (!done)
            {
                var wanted = _queuedCount;
                var deadline = Environment.TickCount64 + Math.Max(0, timeoutMs);
                while (_writtenCount < wanted)
                {
                    var left = deadline - Environment.TickCount64;
                    if (left <= 0) break;
                    Monitor.Wait(Gate, (int)Math.Min(left, int.MaxValue));
                }
                done = _writtenCount >= wanted;
            }
            targets = Targets.ToArray();
        }
        foreach (var target in targets)
        {
            try { target.Flush(); }
            catch (Exception) { }
        }
        return done;
    }

    /// <summary>Lines queued and written, writes over 1 ms, the longest write, the deepest queue and caller waits.</summary>
    internal static (long Queued, long Written, long Slow, double LongestMs, int Deepest, long CallerWaits) Counts
    {
        get
        {
            lock (Gate)
                return (_queuedCount, _writtenCount, _slowWrites, _longestTicks * 1000.0 / Stopwatch.Frequency, _deepest, _callerWaits);
        }
    }

    // Called under the gate.
    private static void Start()
    {
        _started = true;
        try
        {
            var thread = new Thread(Run) { IsBackground = true, Name = "Modstoke log writer" };
            thread.Start();
            _thread = thread;
            // Lines still queued when the process ends or a crash takes it down are written first.
            AppDomain.CurrentDomain.UnhandledException += (_, _) => Drain(1000);
            AppDomain.CurrentDomain.ProcessExit += (_, _) => Drain(2000);
        }
        catch (Exception)
        {
            _thread = null;
        }
    }

    private static void Run()
    {
        long slow = Stopwatch.Frequency / 1000;
        while (true)
        {
            List<LogLine> batch;
            lock (Gate)
            {
                while (_queued.Count == 0)
                {
                    _idle = true;
                    Monitor.Wait(Gate, 1000);
                    _idle = false;
                }
                batch = _queued;
                _queued = _writing;
                _writing = batch;
            }
            long slowWrites = 0, longest = 0;
            foreach (ref readonly var line in CollectionsMarshal.AsSpan(batch))
            {
                var started = Stopwatch.GetTimestamp();
                Write(in line);
                var took = Stopwatch.GetTimestamp() - started;
                if (took > slow) slowWrites++;
                if (took > longest) longest = took;
            }
            var count = batch.Count;
            batch.Clear();
            lock (Gate)
            {
                _writtenCount += count;
                _slowWrites += slowWrites;
                if (longest > _longestTicks) _longestTicks = longest;
                // Wakes callers waiting for room and anyone draining.
                Monitor.PulseAll(Gate);
            }
        }
    }

    private static void Write(in LogLine line)
    {
        try { line.Target.Write(in line); }
        catch (Exception) { }
    }
}
