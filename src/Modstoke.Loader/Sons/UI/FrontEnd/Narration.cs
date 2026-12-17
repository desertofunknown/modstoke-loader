// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Modstoke.Localization;
using TMPro;
using UnityEngine;

namespace Modstoke.Loader
{
    /// <summary>
    /// Reads Modstoke's screens aloud while narration is on: a screen's name as it comes up, then what holds focus as it
    /// reads on screen (a setting's name and value), and after that what the setting does. A value that changes is read
    /// alone. Whatever is newer cuts off what is still being read, so moving quickly through a list never queues up.
    /// In play it reads the game's messages and banners as they come up.
    /// </summary>
    internal static class Narration
    {
        private const float ChangeWindow = 0.35f, RepeatSeconds = 4f, FloodSeconds = 2f;
        private const int Kept = 8, FloodCount = 2;
        private static readonly Queue<float> MessageTimes = new();
        private static string _message;
        private static float _messageAt = float.NegativeInfinity;
        private static readonly Regex Markup = new("<[^>]*>", RegexOptions.Compiled);
        private static readonly Regex Spaces = new(@"\s+", RegexOptions.Compiled);
        private static readonly List<string> Recent = new();
        private static readonly Vector3[] Corners = new Vector3[4];
        private static FrontScreen _arrived;
        private static Focusable _focused, _read;
        private static string[] _readParts = Array.Empty<string>();
        // The speech thread's reports, written to the log from the game's thread.
        private static readonly ConcurrentQueue<string> Reports = new();
        private static float _changedUntil = -1;
        private static bool _speaking, _rebuilt, _looked;

        static Narration() => Speech.Log = Reports.Enqueue;

        internal static bool On => Access.Narration && !Speech.Failed;

        /// <summary>A screen came to the front; its name is read with what it focuses.</summary>
        internal static void Arrived(FrontScreen screen)
        {
            if (!On) return;
            _arrived = screen;
            _rebuilt = false;
        }

        /// <summary>
        /// The screens were made again at a new size, contrast or language, with focus where it was. Only what reads
        /// differently is read: nothing after a size step, everything after a language change.
        /// </summary>
        internal static void Rebuilt(FrontScreen screen)
        {
            if (!On) return;
            _arrived = screen;
            _rebuilt = true;
        }

        internal static void Focused(Focusable item)
        {
            if (On) _focused = item;
        }

        /// <summary>The focused item was used or stepped; its value is read again once it shows the change.</summary>
        internal static void Changed()
        {
            if (On) _changedUntil = Time.unscaledTime + ChangeWindow;
        }

        /// <summary>The menus went out of view; reading stops, and starts again from the screen when they are back.</summary>
        internal static void Silence()
        {
            _arrived = null;
            _focused = _read = null;
            _changedUntil = -1;
            if (_speaking) Speech.Stop();
            _speaking = _rebuilt = false;
        }

        /// <summary>Once a frame, after the top screen took its input: reads what this frame changed.</summary>
        internal static void Tick(FrontScreen top)
        {
            while (Reports.TryDequeue(out var report)) RuntimeEntryPoint.LogSource?.LogInfo(report);
            if (!On || top == null)
            {
                if (_speaking) Silence();
                return;
            }
            Speech.Configure(Languages.Current, Access.NarrationRate);
            // Narration that was just turned on starts with where the player is.
            if (!_speaking) _arrived = top;
            _speaking = true;
            var item = top.FocusedItem;
            var announce = ReferenceEquals(_arrived, top);
            var moved = item != null && !ReferenceEquals(item, _read) && (ReferenceEquals(item, _focused) || announce);
            if (announce || moved)
            {
                var parts = Parts(item);
                var rebuilt = announce && _rebuilt;
                _rebuilt = false;
                // After a rebuild a row that still shows some of what was read is the same row, restyled or stepped.
                var fresh = rebuilt ? parts.Where(part => !_readParts.Contains(part)).ToArray() : parts;
                var same = rebuilt && fresh.Length < parts.Length;
                _read = item;
                _readParts = parts;
                _changedUntil = -1;
                if (same)
                {
                    if (fresh.Length > 0) Say(Join(fresh), true);
                }
                else
                {
                    var line = Join(announce ? new[] { Clean(top.SpokenTitle) }.Concat(parts) : parts);
                    if (line.Length > 0) Say(line, true);
                    if (Access.NarrateDetails && item != null)
                    {
                        var detail = Clean(top.SpokenDetail(item));
                        if (detail.Length > 0) Say(detail, false);
                    }
                }
            }
            else if (_changedUntil >= 0 && item != null && ReferenceEquals(item, _read))
            {
                var now = Parts(item);
                var fresh = now.Where(part => !_readParts.Contains(part)).ToArray();
                if (fresh.Length > 0)
                {
                    _readParts = now;
                    _changedUntil = -1;
                    Say(Join(fresh), true);
                }
                else if (Time.unscaledTime > _changedUntil) _changedUntil = -1;
            }
            _arrived = null;
            _focused = null;
        }

        /// <summary>
        /// A message or banner came up in play and is read after whatever is being read. The same words again within a
        /// few seconds are not read twice, and when messages come faster than the voice can keep up, the newest cuts off
        /// the backlog: a run of pickups reads its last count, not every one.
        /// </summary>
        internal static void Message(string text)
        {
            if (!On || !Access.NarrateMessages || _speaking) return;
            var line = Clean(text);
            if (!line.Any(char.IsLetterOrDigit)) return;
            var now = Time.unscaledTime;
            if (line == _message && now - _messageAt < RepeatSeconds) return;
            _message = line;
            _messageAt = now;
            MessageTimes.Enqueue(now);
            while (MessageTimes.Count > 0 && now - MessageTimes.Peek() > FloodSeconds) MessageTimes.Dequeue();
            Speech.Configure(Languages.Current, Access.NarrationRate);
            Say(line, MessageTimes.Count > FloodCount);
        }

        /// <summary>
        /// What the player looks at in play changed. It is read at once: it cuts off an earlier look, which is out of date,
        /// but waits for a message still being read.
        /// </summary>
        internal static void Look(string text)
        {
            if (!On || !Access.NarrateLook || _speaking) return;
            var line = Clean(text);
            if (!line.Any(char.IsLetterOrDigit)) return;
            Speech.Configure(Languages.Current, Access.NarrationRate);
            var interrupt = _looked;
            Say(line, interrupt);
            _looked = true;
        }

        /// <summary>The console's "narration" command: what is set, the voice, and the last lines read; "say" reads a line.</summary>
        internal static string RunCommand(string arguments)
        {
            var text = (arguments ?? "").Trim();
            if (text.Equals("look", StringComparison.OrdinalIgnoreCase)) return LookNarration.Dump();
            if (text.Equals("marks", StringComparison.OrdinalIgnoreCase)) return LookNarration.Kinds(false);
            if (text.Equals("marks all", StringComparison.OrdinalIgnoreCase)) return LookNarration.Kinds(true);
            if (text.StartsWith("marks all ", StringComparison.OrdinalIgnoreCase)) return LookNarration.Kinds(true, text.Substring(10).Trim());
            if (text.StartsWith("say ", StringComparison.OrdinalIgnoreCase))
            {
                Speech.Configure(Languages.Current, Access.NarrationRate);
                Say(text.Substring(4).Trim(), true);
                return "Reading: " + text.Substring(4).Trim();
            }
            return "Narration " + (Access.Narration ? "on" : "off") + (Speech.Failed ? " (stopped: no voice)" : "")
                + ", rate " + Access.NarrationRate + ", descriptions " + (Access.NarrateDetails ? "on" : "off")
                + ", game messages " + (Access.NarrateMessages ? "on" : "off") + ", looking " + (Access.NarrateLook ? "on" : "off")
                + ", voice " + (Speech.VoiceName ?? "not chosen yet") + ", " + Speech.Spoken + " lines handed to Windows."
                + (Recent.Count == 0 ? "" : "\nLast read:\n" + string.Join("\n", Recent));
        }

        private static void Say(string line, bool interrupt)
        {
            Speech.Say(line, interrupt);
            _looked = false;
            Recent.Add((interrupt ? "| " : "+ ") + line);
            if (Recent.Count > Kept) Recent.RemoveAt(0);
        }

        // The words an item shows, top to bottom and left to right: its name, its value, a line under it. The copies a
        // glitch draws while focus lands are left out, and so are marks with no letters or digits.
        private static string[] Parts(Focusable item)
        {
            if (item?.Rect == null || !item.Rect) return Array.Empty<string>();
            var found = new List<Piece>();
            foreach (var text in item.Rect.GetComponentsInChildren<TextMeshProUGUI>(false))
            {
                if (text == null || !text || !text.enabled || InGlitch(text.transform, item.Rect)) continue;
                var words = Clean(text.text);
                if (!words.Any(char.IsLetterOrDigit)) continue;
                text.rectTransform.GetWorldCorners(Corners);
                found.Add(new Piece(Corners[1].y, Corners[0].y, Corners[0].x, words));
            }
            // Top to bottom by their middles. Two texts share a line when the middle of one lies within the other's
            // height, and a line reads left to right: a name and its value sit a few pixels apart in height.
            found.Sort((a, b) => b.Middle.CompareTo(a.Middle));
            var parts = new List<string>();
            var line = new List<Piece>();
            for (var i = 0; i <= found.Count; i++)
            {
                if (i < found.Count && (line.Count == 0 || line[0].SharesLine(found[i])))
                {
                    line.Add(found[i]);
                    continue;
                }
                line.Sort((a, b) => a.Left != b.Left ? a.Left.CompareTo(b.Left) : b.Top.CompareTo(a.Top));
                foreach (var entry in line)
                    if (parts.Count == 0 || parts[parts.Count - 1] != entry.Words) parts.Add(entry.Words);
                line.Clear();
                if (i < found.Count) line.Add(found[i]);
            }
            return parts.ToArray();
        }

        private readonly record struct Piece(float Top, float Bottom, float Left, string Words)
        {
            internal float Middle => (Top + Bottom) / 2;

            internal bool SharesLine(Piece other)
                => other.Middle <= Top && other.Middle >= Bottom || Middle <= other.Top && Middle >= other.Bottom;
        }

        private static bool InGlitch(Transform from, Transform top)
        {
            for (var at = from; at != null && at != top; at = at.parent)
                if (at.name.EndsWith(" Glitch", StringComparison.Ordinal)) return true;
            return false;
        }

        private static string Clean(string text)
            => string.IsNullOrEmpty(text) ? "" : Spaces.Replace(Markup.Replace(text, " "), " ").Trim();

        private static string Join(IEnumerable<string> parts) => string.Join(", ", parts.Where(part => part.Length > 0));
    }
}
