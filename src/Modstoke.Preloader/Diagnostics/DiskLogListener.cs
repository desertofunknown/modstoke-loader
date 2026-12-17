// SPDX-License-Identifier: GPL-3.0-or-later
// Disk logging contract and formatting adapted from BepInEx's DiskLogListener.cs.
// Copyright (c) BepInEx contributors. Copyright (C) 2026 Alex Cooper.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using BepInEx.Logging;
using Modstoke.Diagnostics;

namespace Modstoke.Preloader
{
    internal sealed class DiskLogListener : ILogListener, ILogTarget
    {
        private const string TimestampFormat = "yyyy-MM-dd'T'HH:mm:ss.fffzzz";
        private const int UnityDiagnosticRepeats = 3, ProblemRepeats = 10;
        private const int MaxTrackedUnityDiagnostics = 4096;
        private const int UnityDiagnostic = 1, Problem = 2, FatalWaitMs = 500, DisposeWaitMs = 2000;
        private readonly object _sync = new object();
        private readonly Dictionary<(int Hash, int Length), int> _unityDiagnosticCounts = new();
        private readonly Dictionary<(int Hash, int Length), int> _problemCounts = new();
        private readonly long _maxBytes;
        private long _bytes;
        private readonly bool _instantFlushing;
        private readonly bool _writeUnityLog;
        private readonly bool _writeUnityDiagnostics;
        private FileStream _stream;
        private StreamWriter _writer;
        private Timer _flushTimer;
        private string _lastError;
        private string _payloadError;
        private bool _failed;
        private bool _disposed;
        // Disposed or failed, for callers that never take the file's lock.
        private volatile bool _closed;

        private DiskLogListener(string filePath, LogLevel levels, bool instantFlushing,
            bool writeUnityLog, bool writeUnityDiagnostics, int maxSizeMegabytes)
        {
            FilePath = filePath;
            LogLevelFilter = levels;
            _maxBytes = Math.Max(0, maxSizeMegabytes) * 1024L * 1024L;
            _instantFlushing = instantFlushing;
            _writeUnityLog = writeUnityLog;
            _writeUnityDiagnostics = writeUnityDiagnostics;
        }

        internal string FilePath { get; }

        internal string LastError
        {
            get
            {
                lock (_sync)
                    return _lastError ?? Volatile.Read(ref _payloadError);
            }
        }

        public LogLevel LogLevelFilter { get; }

        internal static DiskLogListener TryCreate(string directory, LogLevel levels,
            bool append, bool instantFlushing, int fileLimit, bool writeUnityLog,
            bool writeUnityDiagnostics, int maxSizeMegabytes, out string error)
        {
            error = null;
            DiskLogListener listener = null;
            try
            {
                int limit = Math.Max(1, fileLimit);
                for (int index = 0; index < limit; index++)
                {
                    string name = index == 0 ? "LogOutput.log" : $"LogOutput.{index}.log";
                    bool retainPrevious = !append && index == 0;
                    listener = new DiskLogListener(Path.Combine(directory, name), levels,
                        instantFlushing, writeUnityLog, writeUnityDiagnostics, maxSizeMegabytes);
                    lock (listener._sync)
                    {
                        try
                        {
                            listener._stream = new FileStream(listener.FilePath,
                                append ? FileMode.Append : retainPrevious ? FileMode.OpenOrCreate : FileMode.Create,
                                retainPrevious ? FileAccess.ReadWrite : FileAccess.Write, FileShare.Read);

                            if (retainPrevious)
                            {
                                // Keep this handle across retention and truncation: no writer or rename can race us.
                                // Only the primary slot rotates history; numbered slots belong to concurrent runs.
                                if (listener._stream.Length != 0)
                                    listener.RetainPreviousLog();
                                listener.RetainPreviousEarlierPart();
                                listener._stream.SetLength(0);
                                listener._stream.Position = 0;
                            }
                            listener._bytes = listener._stream.Length;
                        }
                        catch (IOException exception) when (OperatingSystem.IsWindows()
                            && ((exception.HResult & 0xffff) == 32 || (exception.HResult & 0xffff) == 33)
                            && index < limit - 1)
                        {
                            // A locked primary log or history file must not prevent a concurrent log slot.
                            listener.Dispose();
                            continue;
                        }

                        listener._writer = new StreamWriter(listener._stream, new UTF8Encoding(false));
                        listener._writer.WriteLine($"[{FormatTimestamp(DateTimeOffset.Now)}] [Session] " +
                            $"Process {Environment.ProcessId} started disk logging ({(append ? "append" : "fresh")}).");
                        // An appended log can already be past the cap.
                        if (listener._maxBytes > 0 && listener._bytes >= listener._maxBytes)
                            listener.Roll(DateTimeOffset.Now);
                        if (instantFlushing)
                            listener._writer.Flush();
                        else
                            listener._flushTimer = new Timer(listener.Flush, null, 2000, 2000);
                    }
                    return listener;
                }
            }
            catch (Exception exception)
            {
                if (listener == null)
                    error = exception.ToString();
                else
                {
                    lock (listener._sync)
                        listener.Fail(exception);
                    error = listener.LastError;
                }
            }
            return null;
        }

        private void RetainPreviousLog()
        {
            string previousPath = Path.ChangeExtension(FilePath, "previous.log");
            string temporaryPath = previousPath + ".tmp";
            bool temporaryCreated = false;
            try
            {
                using (var previous = new FileStream(temporaryPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    temporaryCreated = true;
                    _stream.CopyTo(previous);
                }
                // Publish only the complete copy; on failure the current log has not been truncated.
                File.Move(temporaryPath, previousPath, true);
            }
            finally
            {
                if (temporaryCreated)
                {
                    try { File.Delete(temporaryPath); }
                    catch (Exception exception) { RecordError(exception); }
                }
            }
        }

        // The part of the last run before its log started again goes with it, so the two previous files are one run.
        private void RetainPreviousEarlierPart()
        {
            string earlierPath = Path.ChangeExtension(FilePath, "earlier.log");
            string previousPath = Path.ChangeExtension(FilePath, "previous.earlier.log");
            try
            {
                if (File.Exists(earlierPath))
                    File.Move(earlierPath, previousPath, true);
                else if (File.Exists(previousPath))
                    File.Delete(previousPath);
            }
            catch (Exception exception) { RecordError(exception); }
        }

        // A long run, or a mod that logs without pause, must not fill the disk. Past the cap the file's content moves to
        // the earlier file, replacing the one before, and the log starts again. Called under _sync.
        private void Roll(DateTimeOffset time)
        {
            _writer.Flush();
            string earlierPath = Path.ChangeExtension(FilePath, "earlier.log");
            string temporaryPath = earlierPath + ".tmp";
            string kept;
            try
            {
                // This file's own handle shares reading, so a second handle can copy it while the first stays open.
                using (var current = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var earlier = new FileStream(temporaryPath, FileMode.Create, FileAccess.Write, FileShare.None))
                    current.CopyTo(earlier);
                File.Move(temporaryPath, earlierPath, true);
                kept = "what came before is in " + Path.GetFileName(earlierPath) + ".";
            }
            catch (Exception exception)
            {
                // A full disk is the case the cap is for: the log still starts again, without the earlier part.
                RecordError(exception);
                try { File.Delete(temporaryPath); }
                catch { /* The next roll replaces it. */ }
                kept = "what came before could not be kept: " + exception.Message;
            }
            _stream.SetLength(0);
            _stream.Position = 0;
            _bytes = 0;
            _writer.WriteLine($"[{FormatTimestamp(time)}] [Session] The log reached {_maxBytes / (1024 * 1024)} MB and " +
                "starts again; " + kept);
        }

        public void LogEvent(object sender, LogEventArgs eventArgs) =>
            LogEvent(sender, eventArgs, DateTimeOffset.Now);

        // The caller formats and queues; the log writer's thread writes the file. A slow disk, or the timed flush that
        // holds the file, never stalls the thread that logged.
        internal void LogEvent(object sender, LogEventArgs eventArgs, DateTimeOffset timestamp)
        {
            if (_closed)
                return;

            string text;
            bool unityDiagnostic, problem;
            try
            {
                if ((eventArgs.Level & LogLevelFilter) == LogLevel.None
                    || global::BepInEx.Logging.DiskLogListener.BlacklistedSources.Contains(eventArgs.Source.SourceName))
                    return;

                unityDiagnostic = eventArgs.Source.SourceName == "Unity" && !_writeUnityLog;
                if (unityDiagnostic && (!_writeUnityDiagnostics
                        || (eventArgs.Level & (LogLevel.Warning | LogLevel.Error | LogLevel.Fatal)) == LogLevel.None))
                    return;

                problem = !unityDiagnostic && (eventArgs.Level & (LogLevel.Warning | LogLevel.Error)) != LogLevel.None;
                // Formatting can execute plugin code, so keep it outside the writer lock.
                text = $"{eventArgs}";
            }
            catch (Exception exception)
            {
                // A bad source or payload is not a failed file. Keep accepting subsequent entries.
                Volatile.Write(ref _payloadError, DescribeError(exception));
                return;
            }

            LogWriter.Enqueue(new LogLine(this, timestamp, text,
                Detail: unityDiagnostic ? UnityDiagnostic : problem ? Problem : 0));
            // A fatal line is often the last before the process goes down: it is in the file when the call returns.
            if ((eventArgs.Level & LogLevel.Fatal) != LogLevel.None)
                LogWriter.Drain(FatalWaitMs);
        }

        void ILogTarget.Write(in LogLine line)
        {
            lock (_sync)
            {
                var text = line.Text;
                if (_disposed || _failed || line.Detail == UnityDiagnostic && !AdmitUnityDiagnostic(ref text)
                    || line.Detail == Problem && !AdmitProblem(ref text))
                    return;
                try
                {
                    Span<char> timestampBuffer = stackalloc char[29];
                    line.Time.TryFormat(timestampBuffer, out var timestampLength,
                        TimestampFormat, CultureInfo.InvariantCulture);
                    _writer.Write('[');
                    _writer.Write(timestampBuffer.Slice(0, timestampLength));
                    _writer.Write("] ");
                    _writer.WriteLine(text);
                    if (_maxBytes > 0)
                    {
                        _bytes += timestampLength + 4 + Encoding.UTF8.GetByteCount(text);
                        if (_bytes >= _maxBytes)
                            Roll(line.Time);
                    }
                    if (_instantFlushing)
                        _writer.Flush();
                }
                catch (Exception exception)
                {
                    Fail(exception);
                }
            }
        }

        // Unity repeats some diagnostics for every instance or frame. Keep the first few of each message.
        // Keys are a hash and length, not the text, and a full table starts over rather than stop capping.
        private bool AdmitUnityDiagnostic(ref string text)
        {
            var key = (StringComparer.Ordinal.GetHashCode(text), text.Length);
            _unityDiagnosticCounts.TryGetValue(key, out var count);
            if (count >= UnityDiagnosticRepeats)
                return false;
            if (count == 0 && _unityDiagnosticCounts.Count >= MaxTrackedUnityDiagnostics)
                _unityDiagnosticCounts.Clear();
            _unityDiagnosticCounts[key] = ++count;
            if (count == UnityDiagnosticRepeats)
                text += " (Repeated; further identical Unity diagnostics are not written.)";
            return true;
        }

        // A warning or error that comes back on every frame or call (a patch that keeps throwing, a mod that logs the
        // same failure) is written ten times, then at each power of ten with its count.
        private bool AdmitProblem(ref string text)
        {
            var key = (StringComparer.Ordinal.GetHashCode(text), text.Length);
            _problemCounts.TryGetValue(key, out var count);
            if (count == 0 && _problemCounts.Count >= MaxTrackedUnityDiagnostics)
                _problemCounts.Clear();
            _problemCounts[key] = ++count;
            if (count < ProblemRepeats)
                return true;
            if (count == ProblemRepeats)
            {
                text += " (Written 10 times; from here only at 100, 1000 and so on.)";
                return true;
            }
            var rest = count;
            while (rest % 10 == 0)
                rest /= 10;
            if (rest != 1)
                return false;
            text += $" (Written {count:N0} times.)";
            return true;
        }

        private static string FormatTimestamp(DateTimeOffset timestamp) =>
            timestamp.ToString(TimestampFormat, CultureInfo.InvariantCulture);

        void ILogTarget.Flush() => Flush(null);

        private void Flush(object state)
        {
            lock (_sync)
            {
                if (_disposed || _failed)
                    return;

                try
                {
                    _writer.Flush();
                }
                catch (Exception exception)
                {
                    Fail(exception);
                }
            }
        }

        // Called under _sync; close the stream first so cleanup cannot retry buffered writes.
        private void Fail(Exception exception)
        {
            RecordError(exception);
            _failed = true;
            Dispose();
        }

        private void RecordError(Exception exception)
        {
            string message = DescribeError(exception);
            _lastError = _lastError == null ? message : _lastError + Environment.NewLine + message;
        }

        private static string DescribeError(Exception exception)
        {
            try { return exception.ToString(); }
            catch { return exception.GetType().FullName ?? "Log error"; }
        }

        public void Dispose()
        {
            // What is still queued for the file is written before it closes, unless the file itself has failed.
            if (!_closed && !_failed)
                LogWriter.Drain(DisposeWaitMs);
            lock (_sync)
            {
                if (_disposed)
                    return;
                _disposed = true;
                _closed = true;

                // Dispose does not wait for queued callbacks; they observe _disposed under this lock.
                try { _flushTimer?.Dispose(); }
                catch (Exception exception) { RecordError(exception); }
                _flushTimer = null;

                if (_failed)
                {
                    try { _stream?.Dispose(); }
                    catch (Exception exception) { RecordError(exception); }
                }

                try { _writer?.Dispose(); }
                catch (Exception exception) { RecordError(exception); }
                _writer = null;

                if (!_failed)
                {
                    try { _stream?.Dispose(); }
                    catch (Exception exception) { RecordError(exception); }
                }
                _stream = null;
            }
        }
    }
}
