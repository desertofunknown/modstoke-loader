// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Threading;

namespace Modstoke.Loader
{
    /// <summary>
    /// Windows' own speech (SAPI 5) reading text aloud on a thread of its own, so a frame never waits on a voice. A line
    /// that interrupts cuts off whatever is being read; any other waits its turn. The voice is an installed one that
    /// speaks the menus' language, or Windows' default voice when none does.
    /// </summary>
    internal static class Speech
    {
        // SpeechVoiceSpeakFlags: return at once, drop what is still to be read, and never take the text for markup.
        private const int Async = 1, Purge = 2, NotXml = 16;
        private static readonly object Gate = new();
        private static readonly Queue<(string Text, bool Interrupt)> Lines = new();
        private static Thread _thread;
        private static string _language = "en", _reported;
        private static int _rate, _volume = 100;
        private static bool _changed = true;
        private static volatile bool _failed;

        /// <summary>Where the speech thread reports the voice it chose, or why it stopped.</summary>
        internal static Action<string> Log;

        /// <summary>The voice reading, once the thread has one.</summary>
        internal static string VoiceName { get; private set; }

        /// <summary>Lines handed to Windows so far.</summary>
        internal static int Spoken { get; private set; }

        /// <summary>Speech could not start or stopped working; nothing more is read this session.</summary>
        internal static bool Failed => _failed;

        internal static void Say(string text, bool interrupt)
        {
            if (_failed) return;
            lock (Gate)
            {
                if (interrupt) Lines.Clear();
                Lines.Enqueue((text ?? "", interrupt));
                if (_thread == null)
                {
                    _thread = new Thread(Run) { IsBackground = true, Name = "Modstoke speech" };
                    _thread.Start();
                }
                Monitor.Pulse(Gate);
            }
        }

        /// <summary>Stops reading at once.</summary>
        internal static void Stop()
        {
            if (_thread != null) Say("", true);
        }

        /// <summary>The language to pick a voice for, a rate from -10 (slowest) to 10, and a volume from 0 to 100.</summary>
        internal static void Configure(string language, int rate, int volume = 100)
        {
            lock (Gate)
            {
                if (language == _language && rate == _rate && volume == _volume) return;
                _language = language;
                _rate = rate;
                _volume = volume;
                _changed = true;
            }
        }

        private static void Run()
        {
            object voice;
            try
            {
                if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("speech needs Windows");
                var type = Type.GetTypeFromProgID("SAPI.SpVoice", false);
                voice = type == null ? null : Activator.CreateInstance(type);
                if (voice == null) throw new InvalidOperationException("Windows has no speech engine installed");
            }
            catch (Exception error)
            {
                Fail("Narration has no voice: " + Reason(error));
                return;
            }
            while (true)
            {
                (string Text, bool Interrupt) line;
                string language;
                int rate, volume;
                bool apply;
                lock (Gate)
                {
                    while (Lines.Count == 0) Monitor.Wait(Gate);
                    line = Lines.Dequeue();
                    language = _language;
                    rate = _rate;
                    volume = _volume;
                    apply = _changed;
                    _changed = false;
                }
                try
                {
                    if (apply) Apply(voice, language, rate, volume);
                    Call(voice, "Speak", line.Text, Async | NotXml | (line.Interrupt ? Purge : 0));
                    Spoken++;
                }
                catch (Exception error)
                {
                    Fail("Narration stopped: " + Reason(error));
                    return;
                }
            }
        }

        private static void Apply(object voice, string language, int rate, int volume)
        {
            var token = Pick(voice, language, out var exact);
            if (token != null) Set(voice, "Voice", token, byReference: true);
            Set(voice, "Rate", Math.Clamp(rate, -10, 10));
            Set(voice, "Volume", Math.Clamp(volume, 0, 100));
            VoiceName = Call(Get(voice, "Voice"), "GetDescription", 0) as string ?? "?";
            var report = exact ? "Narration reads " + language + " with " + VoiceName + "."
                : "Narration: no Windows voice speaks \"" + language + "\"; reading with " + VoiceName + ".";
            if (report == _reported) return;
            _reported = report;
            Log?.Invoke(report);
        }

        // An installed voice for the language: one whose own language is it or a region of it (en-US for "en", zh-CN for
        // "zh-Hans") first, then one that only shares its first two letters (a zh-TW voice for "zh-Hans").
        private static object Pick(object voice, string language, out bool exact)
        {
            exact = false;
            CultureInfo wanted;
            try { wanted = new CultureInfo(language); }
            catch (Exception) { return null; }
            var tokens = Call(voice, "GetVoices", "", "");
            var count = Convert.ToInt32(Get(tokens, "Count"), CultureInfo.InvariantCulture);
            object near = null;
            for (var i = 0; i < count; i++)
            {
                var token = Call(tokens, "Item", i);
                var codes = Call(token, "GetAttribute", "Language") as string ?? "";
                foreach (var code in codes.Split(';'))
                {
                    if (!int.TryParse(code.Trim(), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var id)) continue;
                    CultureInfo spoken;
                    try { spoken = new CultureInfo(id); }
                    catch (Exception) { continue; }
                    for (var culture = spoken; !string.IsNullOrEmpty(culture.Name); culture = culture.Parent)
                        if (string.Equals(culture.Name, wanted.Name, StringComparison.OrdinalIgnoreCase))
                        {
                            exact = true;
                            return token;
                        }
                    if (near == null && spoken.TwoLetterISOLanguageName == wanted.TwoLetterISOLanguageName) near = token;
                }
            }
            return near;
        }

        private static object Call(object target, string name, params object[] arguments)
            => target.GetType().InvokeMember(name, BindingFlags.InvokeMethod, null, target, arguments, CultureInfo.InvariantCulture);

        private static object Get(object target, string name)
            => target.GetType().InvokeMember(name, BindingFlags.GetProperty, null, target, null, CultureInfo.InvariantCulture);

        // A voice is an object the automation interface takes by reference; a number by value.
        private static void Set(object target, string name, object value, bool byReference = false)
            => target.GetType().InvokeMember(name, byReference ? BindingFlags.PutRefDispProperty : BindingFlags.SetProperty, null,
                target, new[] { value }, CultureInfo.InvariantCulture);

        private static string Reason(Exception error) => (error is TargetInvocationException { InnerException: { } inner } ? inner : error).Message;

        private static void Fail(string why)
        {
            _failed = true;
            Log?.Invoke(why);
        }
    }
}
