// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using Modstoke.Loader;
using UnityEngine;

namespace Modstoke.Sons
{
    /// <summary>One of the game's sound events, as its banks name it.</summary>
    public sealed class GameSoundEvent
    {
        internal GameSoundEvent(IntPtr handle, string path, bool is3D, bool oneShot, float maximumDistance)
        {
            Handle = handle;
            Path = path;
            Is3D = is3D;
            OneShot = oneShot;
            MaximumDistance = maximumDistance;
        }

        internal IntPtr Handle { get; }

        /// <summary>The event's path in the game's banks, such as event:/ambience/... Empty where the banks hold no name.</summary>
        public string Path { get; }

        /// <summary>Placed in the world, so it has a position and fades with distance.</summary>
        public bool Is3D { get; }

        /// <summary>Plays once and ends by itself.</summary>
        public bool OneShot { get; }

        /// <summary>Metres beyond which the event is not heard at all.</summary>
        public float MaximumDistance { get; }

        public override string ToString() => Path;
    }

    /// <summary>A sound playing now that reaches the player.</summary>
    /// <param name="Instance">The same for the whole life of one playing sound, and different for the next one.</param>
    /// <param name="Audibility">How loud it reaches the player after distance, occlusion and the game's mix: 0 silent, 1 full.</param>
    public readonly record struct HeardSound(GameSoundEvent Event, long Instance, Vector3 Position, float Audibility);

    /// <summary>
    /// The game's own sounds as its FMOD plays them: every event the loaded banks hold, and which of a chosen set are
    /// playing, where and how loud they reach the player. Read straight from the game's fmodstudio.dll, so a poll makes no
    /// garbage and costs a few native calls for each event that has a sound playing. Game thread only.
    /// </summary>
    public static unsafe class GameSounds
    {
        private const int PathSize = 512, InstanceCapacity = 64, StoppedState = 2, StoppingState = 4;
        private const float HeardFloor = 0.01f, RecordInterval = 0.1f;

        private static delegate* unmanaged<IntPtr, int*, int> _bankCount;
        private static delegate* unmanaged<IntPtr, IntPtr*, int, int*, int> _bankList;
        private static delegate* unmanaged<IntPtr, int*, int> _eventCount;
        private static delegate* unmanaged<IntPtr, IntPtr*, int, int*, int> _eventList;
        private static delegate* unmanaged<IntPtr, byte*, int, int*, int> _path;
        private static delegate* unmanaged<IntPtr, int*, int> _is3D, _isOneShot, _instanceCount, _playbackState, _isVirtual;
        private static delegate* unmanaged<IntPtr, float*, int> _maximumDistance, _audibility;
        private static delegate* unmanaged<IntPtr, IntPtr*, int, int*, int> _instanceList;
        private static delegate* unmanaged<IntPtr, Attributes*, int> _attributes;
        private static delegate* unmanaged<IntPtr, IntPtr*, int> _channelGroup;

        private static readonly Dictionary<IntPtr, GameSoundEvent> ByHandle = new();
        private static readonly List<GameSoundEvent> All = new();
        private static readonly IntPtr[] Instances = new IntPtr[InstanceCapacity];
        private static bool _bound, _failed;
        private static string _failure = "";
        private static int _banks = -1, _frame = -1;

        // The console's recording of every new sound heard.
        private static readonly HashSet<long> RecordSeen = new();
        private static readonly List<string> RecordLines = new();
        private static readonly List<HeardSound> RecordHeard = new();
        private static float _recordUntil = -1, _recordNext, _recordStart;
        private static readonly Stopwatch ListenClock = new();
        private static long _listenTicks;
        private static int _listenCalls;

        [StructLayout(LayoutKind.Sequential)]
        private struct Attributes
        {
            public Vector3 Position, Velocity, Forward, Up;
        }

        /// <summary>Goes up whenever the loaded banks change, so a list of events picked from <see cref="Events"/> is picked again.</summary>
        public static int Version { get; private set; }

        /// <summary>Every event in the banks loaded now, checked against the banks at most once a frame.</summary>
        public static IReadOnlyList<GameSoundEvent> Events
        {
            get
            {
                Refresh();
                return All;
            }
        }

        /// <summary>False when the game's FMOD can't be read; <see cref="Problem"/> says why.</summary>
        public static bool Available => !_failed && Bind() && StudioHandle() != IntPtr.Zero;

        public static string Problem => _failure;

        /// <summary>
        /// Adds to <paramref name="heard"/> each playing sound of the given events that reaches the player above
        /// <paramref name="floor"/> audibility. Silent, virtual and stopping sounds are left out.
        /// </summary>
        public static void Listen(IReadOnlyList<GameSoundEvent> events, List<HeardSound> heard, float floor = HeardFloor)
        {
            if (events == null || heard == null || !Bind()) return;
            ListenClock.Restart();
            for (var i = 0; i < events.Count; i++) Listen(events[i], heard, floor);
            _listenTicks += ListenClock.ElapsedTicks;
            _listenCalls++;
        }

        private static void Listen(GameSoundEvent sound, List<HeardSound> heard, float floor)
        {
            if (sound == null) return;
            int count;
            if (_instanceCount(sound.Handle, &count) != 0 || count == 0) return;
            fixed (IntPtr* list = Instances)
            {
                if (_instanceList(sound.Handle, list, InstanceCapacity, &count) != 0) return;
                for (var i = 0; i < count; i++)
                {
                    var instance = list[i];
                    int state, isVirtual;
                    if (_playbackState(instance, &state) != 0 || state == StoppedState || state == StoppingState) continue;
                    if (_isVirtual(instance, &isVirtual) == 0 && isVirtual != 0) continue;
                    IntPtr group;
                    float audibility;
                    if (_channelGroup(instance, &group) != 0 || _audibility(group, &audibility) != 0 || audibility < floor) continue;
                    Attributes at;
                    var position = sound.Is3D && _attributes(instance, &at) == 0 ? at.Position : Listener();
                    heard.Add(new HeardSound(sound, instance.ToInt64(), position, audibility));
                }
            }
        }

        /// <summary>Where the player hears from: the camera, which carries the game's listener.</summary>
        public static Vector3 Listener()
        {
            var camera = Camera.main;
            return camera != null && camera ? camera.transform.position : Vector3.zero;
        }

        internal static void Tick()
        {
            if (_recordUntil < 0) return;
            var now = Time.unscaledTime;
            if (now < _recordNext) return;
            _recordNext = now + RecordInterval;
            RecordHeard.Clear();
            Listen(Events, RecordHeard);
            var camera = Camera.main;
            foreach (var sound in RecordHeard)
            {
                if (!RecordSeen.Add(sound.Instance)) continue;
                var line = (now - _recordStart).ToString("0.0", CultureInfo.InvariantCulture) + "s  " + sound.Event.Path
                    + "  audibility " + sound.Audibility.ToString("0.00", CultureInfo.InvariantCulture);
                if (sound.Event.Is3D && camera != null && camera)
                {
                    var offset = sound.Position - camera.transform.position;
                    var flat = Vector3.ProjectOnPlane(offset, Vector3.up);
                    var bearing = Vector3.SignedAngle(Vector3.ProjectOnPlane(camera.transform.forward, Vector3.up), flat, Vector3.up);
                    line += "  " + offset.magnitude.ToString("0.0", CultureInfo.InvariantCulture) + " m at "
                        + Mathf.RoundToInt(bearing) + " deg";
                }
                RecordLines.Add(line);
            }
            if (now < _recordUntil) return;
            _recordUntil = -1;
            Write("game-sounds-heard.txt", RecordLines);
            RuntimeEntryPoint.LogSource?.LogInfo("Sound recording ended: " + RecordLines.Count + " sounds, in UserData\\Diagnostics\\game-sounds-heard.txt.");
        }

        /// <summary>The console's "sounds": the banks and events, "sounds events [text]" to write every path, "sounds heard [seconds]" to record.</summary>
        internal static string RunCommand(string arguments)
        {
            var words = (arguments ?? "").Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
            if (!Available) return "The game's sounds can't be read: " + _failure;
            var verb = words.Length > 0 ? words[0].ToLowerInvariant() : "";
            if (verb == "events")
            {
                var filter = words.Length > 1 ? words[1] : "";
                var lines = Events.OrderBy(sound => sound.Path, StringComparer.Ordinal).Select(sound => sound.Path
                    + (sound.Is3D ? "  3d " + sound.MaximumDistance.ToString("0", CultureInfo.InvariantCulture) + " m" : "  2d")
                    + (sound.OneShot ? "  once" : "")).ToList();
                Write("game-sounds.txt", lines);
                var matches = lines.Where(line => line.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToList();
                return lines.Count + " events written to UserData\\Diagnostics\\game-sounds.txt; " + matches.Count + " match \"" + filter
                    + "\":\n" + string.Join("\n", matches.Take(60));
            }
            if (verb == "heard")
            {
                var seconds = words.Length > 1 && float.TryParse(words[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var given)
                    ? Mathf.Clamp(given, 1, 600) : 30;
                RecordSeen.Clear();
                RecordLines.Clear();
                _recordStart = Time.unscaledTime;
                _recordNext = 0;
                _recordUntil = _recordStart + seconds;
                return "Recording every new sound heard for " + seconds + " s into UserData\\Diagnostics\\game-sounds-heard.txt.";
            }
            var cost = _listenCalls == 0 ? "no listens yet"
                : (_listenTicks * 1000.0 / Stopwatch.Frequency / _listenCalls).ToString("0.000", CultureInfo.InvariantCulture) + " ms a listen over " + _listenCalls;
            return Events.Count + " events in " + _banks + " banks (" + Events.Count(sound => sound.Is3D) + " placed in the world); " + cost
                + (_recordUntil >= 0 ? "; recording" : "") + ".";
        }

        private static void Write(string name, List<string> lines)
        {
            try
            {
                var folder = Path.Combine(LoaderPaths.UserDataDirectory, "Diagnostics");
                Directory.CreateDirectory(folder);
                File.WriteAllLines(Path.Combine(folder, name), lines);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                RuntimeEntryPoint.LogSource?.LogWarning(name + " could not be written: " + error.Message);
            }
        }

        // Banks come and go with scenes; the list is read again when their number changes.
        private static void Refresh()
        {
            if (_frame == Time.frameCount) return;
            _frame = Time.frameCount;
            var system = Bind() ? StudioHandle() : IntPtr.Zero;
            int banks;
            if (system == IntPtr.Zero || _bankCount(system, &banks) != 0)
            {
                if (All.Count > 0) Clear();
                return;
            }
            if (banks == _banks) return;
            _banks = banks;
            var bankHandles = new IntPtr[banks];
            var found = new Dictionary<IntPtr, GameSoundEvent>();
            fixed (IntPtr* bankList = bankHandles)
            {
                if (_bankList(system, bankList, banks, &banks) != 0) return;
                var path = stackalloc byte[PathSize];
                for (var b = 0; b < banks; b++)
                {
                    int count;
                    if (_eventCount(bankList[b], &count) != 0 || count <= 0) continue;
                    var eventHandles = new IntPtr[count];
                    fixed (IntPtr* eventList = eventHandles)
                    {
                        if (_eventList(bankList[b], eventList, count, &count) != 0) continue;
                        for (var e = 0; e < count; e++)
                        {
                            var handle = eventList[e];
                            if (found.ContainsKey(handle)) continue;
                            if (ByHandle.TryGetValue(handle, out var known))
                            {
                                found[handle] = known;
                                continue;
                            }
                            int retrieved, is3D, oneShot;
                            float distance;
                            var name = _path(handle, path, PathSize, &retrieved) == 0 && retrieved > 1
                                ? Encoding.UTF8.GetString(path, retrieved - 1) : "";
                            found[handle] = new GameSoundEvent(handle, name, _is3D(handle, &is3D) == 0 && is3D != 0,
                                _isOneShot(handle, &oneShot) == 0 && oneShot != 0,
                                _maximumDistance(handle, &distance) == 0 ? distance : 0);
                        }
                    }
                }
            }
            ByHandle.Clear();
            All.Clear();
            foreach (var entry in found)
            {
                ByHandle[entry.Key] = entry.Value;
                All.Add(entry.Value);
            }
            Version++;
        }

        private static void Clear()
        {
            ByHandle.Clear();
            All.Clear();
            _banks = -1;
            Version++;
        }

        private static IntPtr StudioHandle()
        {
            try
            {
                if (!FMOD_StudioSystem.TryGetInstance(out var host, false) || host == null || !host.isInitialized) return IntPtr.Zero;
                var system = host.System;
                return system.isValid() ? system.handle : IntPtr.Zero;
            }
            catch (Exception error)
            {
                Fail("the game's FMOD system could not be read: " + error.Message);
                return IntPtr.Zero;
            }
        }

        private static bool Bind()
        {
            if (_bound || _failed) return _bound;
            try
            {
                var module = GetModuleHandleW("fmodstudio.dll");
                if (module == IntPtr.Zero) throw new DllNotFoundException("fmodstudio.dll is not loaded");
                IntPtr Export(string name) => NativeLibrary.GetExport(module, name);
                _bankCount = (delegate* unmanaged<IntPtr, int*, int>)Export("FMOD_Studio_System_GetBankCount");
                _bankList = (delegate* unmanaged<IntPtr, IntPtr*, int, int*, int>)Export("FMOD_Studio_System_GetBankList");
                _eventCount = (delegate* unmanaged<IntPtr, int*, int>)Export("FMOD_Studio_Bank_GetEventCount");
                _eventList = (delegate* unmanaged<IntPtr, IntPtr*, int, int*, int>)Export("FMOD_Studio_Bank_GetEventList");
                _path = (delegate* unmanaged<IntPtr, byte*, int, int*, int>)Export("FMOD_Studio_EventDescription_GetPath");
                _is3D = (delegate* unmanaged<IntPtr, int*, int>)Export("FMOD_Studio_EventDescription_Is3D");
                _isOneShot = (delegate* unmanaged<IntPtr, int*, int>)Export("FMOD_Studio_EventDescription_IsOneshot");
                _maximumDistance = (delegate* unmanaged<IntPtr, float*, int>)Export("FMOD_Studio_EventDescription_GetMaximumDistance");
                _instanceCount = (delegate* unmanaged<IntPtr, int*, int>)Export("FMOD_Studio_EventDescription_GetInstanceCount");
                _instanceList = (delegate* unmanaged<IntPtr, IntPtr*, int, int*, int>)Export("FMOD_Studio_EventDescription_GetInstanceList");
                _playbackState = (delegate* unmanaged<IntPtr, int*, int>)Export("FMOD_Studio_EventInstance_GetPlaybackState");
                _isVirtual = (delegate* unmanaged<IntPtr, int*, int>)Export("FMOD_Studio_EventInstance_IsVirtual");
                _attributes = (delegate* unmanaged<IntPtr, Attributes*, int>)Export("FMOD_Studio_EventInstance_Get3DAttributes");
                _channelGroup = (delegate* unmanaged<IntPtr, IntPtr*, int>)Export("FMOD_Studio_EventInstance_GetChannelGroup");
                _audibility = (delegate* unmanaged<IntPtr, float*, int>)Export("FMOD_ChannelGroup_GetAudibility");
                _bound = true;
            }
            catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or ArgumentException)
            {
                Fail(error.Message);
            }
            return _bound;
        }

        private static void Fail(string reason)
        {
            if (_failed) return;
            _failed = true;
            _failure = reason;
            RuntimeEntryPoint.LogSource?.LogWarning("Game sounds can't be read: " + reason + ".");
        }

        [DllImport("kernel32", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern IntPtr GetModuleHandleW(string name);
    }
}
