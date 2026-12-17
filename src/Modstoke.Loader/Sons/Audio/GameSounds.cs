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
    public static unsafe partial class GameSounds
    {
        private const int PathSize = 512, InstanceCapacity = 64, StoppedState = 2, StoppingState = 4;
        private const float HeardFloor = 0.01f, RecordInterval = 0.1f;

        private static delegate* unmanaged<IntPtr, int*, int> _bankCount;
        private static delegate* unmanaged<IntPtr, IntPtr*, int, int*, int> _bankList;
        private static delegate* unmanaged<IntPtr, int*, int> _eventCount;
        private static delegate* unmanaged<IntPtr, IntPtr*, int, int*, int> _eventList;
        private static delegate* unmanaged<IntPtr, byte*, int, int*, int> _path;
        private static delegate* unmanaged<IntPtr, int*, int> _is3D, _isOneShot, _instanceCount, _playbackState, _isVirtual, _getPaused;
        private static delegate* unmanaged<IntPtr, float*, int> _maximumDistance, _audibility;
        private static delegate* unmanaged<IntPtr, IntPtr*, int, int*, int> _instanceList;
        private static delegate* unmanaged<IntPtr, Attributes*, int> _attributes;
        private static delegate* unmanaged<IntPtr, IntPtr*, int> _channelGroup;

        // The output mix: FMOD's core under the game's studio system, its master channel group and that group's meter.
        private const int SpeakerLimit = 12, HeadDsp = -1, LeftSide = -1, RightSide = 1, LfeSide = 2;
        private const float OutputCheckSeconds = 1f;
        private static delegate* unmanaged<IntPtr, IntPtr*, int> _coreSystem, _masterGroup;
        private static delegate* unmanaged<IntPtr, int*, int*, int*, int> _softwareFormat;
        private static delegate* unmanaged<IntPtr, float*, int, int, int, int> _setMixMatrix;
        private static delegate* unmanaged<IntPtr, float*, int*, int*, int, int> _getMixMatrix;
        private static delegate* unmanaged<IntPtr, int, IntPtr*, int> _groupDsp;
        private static delegate* unmanaged<IntPtr, int, int, int> _setMetering;
        private static delegate* unmanaged<IntPtr, Metering*, Metering*, int> _metering;
        private static bool _outputBound, _outputFailed, _outputTouched, _mono, _reporting;
        private static float _balance, _outputCheck;
        private static float[] _native = Array.Empty<float>();
        private static int _nativeCount, _outputSets, _layoutLogged;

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

        [StructLayout(LayoutKind.Sequential)]
        private struct Metering
        {
            public int Samples;
            public fixed float Peak[32];
            public fixed float Rms[32];
            public short Channels;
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
        /// <paramref name="floor"/> audibility. Silent, virtual, paused and stopping sounds are left out, so a distant sound
        /// <see cref="Travel"/> holds back is heard once it arrives.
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
                    int paused;
                    if (_getPaused(instance, &paused) == 0 && paused != 0) continue;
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

        /// <summary>Plays one of the game's own sound events once at a place, heard on this machine only.</summary>
        /// <param name="path">The event's path as <see cref="GameSoundEvent.Path"/> gives it.</param>
        /// <returns>False when the path is empty or the game's FMOD refused it; the reason goes to the log once.</returns>
        public static bool TryPlay(string path, Vector3 position)
        {
            if (string.IsNullOrEmpty(path)) return false;
            try
            {
                FMODCommon.PlayOneshot(path, position, FMODCommon.NetworkRole.None, Array.Empty<Il2CppSystem.Object>());
                return true;
            }
            catch (Exception error)
            {
                if (!_playFailed)
                {
                    _playFailed = true;
                    RuntimeEntryPoint.LogSource?.LogWarning("A game sound could not be played (" + path + "): " + error.Message);
                }
                return false;
            }
        }

        /// <summary>
        /// Plays one of the game's own sound events once at a place and at a level from 0 to 1 of its own loudness, heard on
        /// this machine only.
        /// </summary>
        /// <returns>False when the path is empty, the level is not above 0, or the game's FMOD isn't ready or refused it.</returns>
        public static bool TryPlay(string path, Vector3 position, float volume)
        {
            if (string.IsNullOrEmpty(path) || !(volume > 0f)) return false;
            try
            {
                // The game's own one-shot takes a volume and never sets it, so the instance is started here.
                if (!FMOD_StudioSystem.TryGetInstance(out var host, false) || host == null || !host.isInitialized) return false;
                var description = host.GetEventDescription(path, false);
                if (!description.isValid() || description.createInstance(out var instance) != FMOD.RESULT.OK) return false;
                instance.setVolume(Mathf.Min(volume, 1f));
                if (description.is3D(out var placed) == FMOD.RESULT.OK && placed)
                    instance.set3DAttributes(new FMOD.ATTRIBUTES_3D
                    {
                        position = new FMOD.VECTOR { x = position.x, y = position.y, z = position.z },
                        forward = new FMOD.VECTOR { z = 1f },
                        up = new FMOD.VECTOR { y = 1f },
                    });
                var started = instance.start() == FMOD.RESULT.OK;
                instance.release();
                return started;
            }
            catch (Exception error)
            {
                if (!_playFailed)
                {
                    _playFailed = true;
                    RuntimeEntryPoint.LogSource?.LogWarning("A game sound could not be played (" + path + "): " + error.Message);
                }
                return false;
            }
        }

        private static bool _playFailed;

        /// <summary>
        /// Sets how everything the game plays reaches the speakers. <paramref name="mono"/> plays one mix in every speaker,
        /// for a player who hears on one side only, and <paramref name="balance"/> turns one side down: -1 leaves only the
        /// left, 1 only the right. Mono off with balance 0 leaves the game's output as it was. Kept until changed, through
        /// scene loads and a change of output device. Game thread only.
        /// </summary>
        public static void SetOutput(bool mono, float balance)
        {
            balance = float.IsFinite(balance) ? Mathf.Clamp(balance, -1, 1) : 0;
            if (mono == _mono && balance == _balance) return;
            (_mono, _balance) = (mono, balance);
            _outputTouched |= mono || balance != 0;
            _outputCheck = 0;
            if (_outputTouched) ApplyOutput();
        }

        /// <summary>Whether <see cref="SetOutput"/> can reach the game's output; <see cref="Problem"/> says why not.</summary>
        public static bool OutputAvailable => BindOutput() && MasterGroup(out _) != IntPtr.Zero;

        internal static void Tick()
        {
            ReleaseHeld();
            if (_levelsUntil >= 0) SampleLevels();
            // FMOD keeps the matrix, but a new output device or a reset master group starts from its own again.
            if (_outputTouched && Time.unscaledTime >= _outputCheck)
            {
                _outputCheck = Time.unscaledTime + OutputCheckSeconds;
                ApplyOutput();
            }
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

        /// <summary>
        /// The console's "sounds": the banks and events, "sounds events [text]" to write every path, "sounds about <text>" for
        /// the matching events' distances, length and parameters, "sounds heard [seconds]" to record, "sounds output" for the
        /// output mix and each speaker's level ("record [seconds]" for a timeline of them), "sounds travel" for distant sounds
        /// arriving late.
        /// </summary>
        internal static string RunCommand(string arguments)
        {
            var words = (arguments ?? "").Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
            if (!Available) return "The game's sounds can't be read: " + _failure;
            var verb = words.Length > 0 ? words[0].ToLowerInvariant() : "";
            if (verb == "travel") return TravelCommand(words.Length > 1 ? words[1] : "");
            if (verb == "about") return About(words.Length > 1 ? words[1] : "");
            if (verb == "output")
            {
                // "sounds output mono|stereo [balance]" sets the mix until a setting sets it again.
                var set = words.Length > 1 ? words[1].Split(' ', StringSplitOptions.RemoveEmptyEntries) : Array.Empty<string>();
                if (set.Length > 0 && set[0] == "record") return RecordLevels(set);
                if (set.Length > 0 && set[0] is "mono" or "stereo")
                    SetOutput(set[0] == "mono", set.Length > 1 && float.TryParse(set[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var lean) ? lean : 0);
                return OutputReport();
            }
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

        // The game mixes in its master group's own layout (7.1.4 here, whatever the speakers are) and FMOD folds that down
        // to the speakers afterwards, so the matrix keeps that layout, row by channel out and column by channel in. The game
        // sets no matrix of its own there, so the layout's width is read off the group's meter. Mono gives
        // each left and right pair their average, so whatever FMOD folds it into plays alike on both sides.
        // The balance first folds the centre into the front pair, as the fold to stereo would, then turns down the channels
        // on one side; the LFE drops to the two sides' mean. FMOD's own matrix is kept and put back when both are off.
        private static void ApplyOutput()
        {
            if (!BindOutput()) return;
            var master = MasterGroup(out _);
            int rows, columns;
            if (master == IntPtr.Zero || _getMixMatrix(master, null, &rows, &columns, 0) != 0) return;
            var unset = rows == 0 && columns == 0;
            if (unset)
            {
                // No matrix: the group passes its channels straight through, as many as its meter counts. A meter
                // just turned on has nothing yet, and the next check reads it.
                rows = columns = MeteredWidth(master);
                if (rows == 0) return;
            }
            // A layout other than the one set here is FMOD's own: read at the first change, or after FMOD started over.
            if (_native.Length == 0 || rows != _nativeCount || columns != _nativeCount)
            {
                if (rows != columns || Sides(rows).Length == 0)
                {
                    if (_outputSets == 0 && _layoutLogged != rows * 100 + columns)
                    {
                        _layoutLogged = rows * 100 + columns;
                        RuntimeEntryPoint.LogSource?.LogWarning("The game's output mix has " + columns + " channels in and " + rows
                            + " out; mono audio and the balance need a speaker layout they know.");
                    }
                    return;
                }
                var native = new float[rows * columns];
                if (unset)
                    for (var i = 0; i < rows; i++) native[i * rows + i] = 1;
                else
                    fixed (float* read = native)
                        if (_getMixMatrix(master, read, &rows, &columns, columns) != 0) return;
                (_native, _nativeCount) = (native, rows);
            }
            var count = _nativeCount;
            var sides = Sides(count);
            var wanted = stackalloc float[SpeakerLimit * SpeakerLimit];
            if (!_mono && _balance == 0)
                for (var i = 0; i < count * count; i++) wanted[i] = _native[i];
            else
                Build(sides, wanted);
            var current = stackalloc float[SpeakerLimit * SpeakerLimit];
            if (_getMixMatrix(master, current, &rows, &columns, count) == 0 && rows == count && columns == count)
            {
                var same = true;
                for (var i = 0; i < count * count && same; i++) same = Math.Abs(current[i] - wanted[i]) < 1e-4f;
                if (same) return;
            }
            var result = _setMixMatrix(master, wanted, count, count, count);
            if (result != 0)
            {
                OutputFail("FMOD refused the output mix (" + result + ")");
                return;
            }
            // The first few are logged, so a mix FMOD keeps resetting shows.
            if (++_outputSets <= 4)
                RuntimeEntryPoint.LogSource?.LogInfo("Output mix set: mono " + (_mono ? "on" : "off") + ", balance "
                    + _balance.ToString("0.00", CultureInfo.InvariantCulture) + ", " + count + " channels.");
        }

        private static void Build(sbyte[] sides, float* matrix)
        {
            var count = sides.Length;
            var centre = Array.IndexOf(sides, (sbyte)0);
            var fold = _balance != 0 && centre >= 0 && count > 2;
            var left = Math.Min(1, 1 - _balance);
            var right = Math.Min(1, 1 + _balance);
            for (var row = 0; row < count; row++)
            for (var column = 0; column < count; column++)
            {
                float level;
                if (sides[row] == LfeSide || sides[column] == LfeSide)
                    level = row == column ? (left + right) / 2 : 0;
                else
                {
                    level = Mixed(sides, row, column);
                    // The front pair (channels 0 and 1) take the centre at -3 dB each, and the centre plays nothing.
                    if (fold && row == centre) level = 0;
                    else if (fold && row <= 1) level += 0.70710677f * Mixed(sides, centre, column);
                    level *= sides[row] == LeftSide ? left : sides[row] == RightSide ? right : 1;
                }
                matrix[row * count + column] = level;
            }
        }

        // How many channels the master group passes on, from its last DSP's output meter; 0 until the meter has a block.
        private static int MeteredWidth(IntPtr master)
        {
            IntPtr head;
            if (_groupDsp(master, HeadDsp, &head) != 0 || _setMetering(head, 0, 1) != 0) return 0;
            Metering levels;
            if (_metering(head, null, &levels) != 0 || levels.Samples == 0) return 0;
            if (!_reporting) _setMetering(head, 0, 0);
            return levels.Channels;
        }

        // Mono plays each left and right pair as one, half of each in both, so a sound on one side reaches both ears; the
        // centre stays as it is, and so does where each pair sits, front to back and above.
        private static float Mixed(sbyte[] sides, int row, int column)
        {
            if (!_mono || Partner(sides, row) < 0) return row == column ? 1f : 0f;
            return row == column || Partner(sides, row) == column ? 0.5f : 0f;
        }

        private static int Partner(sbyte[] sides, int channel) =>
            sides[channel] == LeftSide && channel + 1 < sides.Length && sides[channel + 1] == RightSide ? channel + 1
            : sides[channel] == RightSide && channel > 0 && sides[channel - 1] == LeftSide ? channel - 1
            : -1;

        // The side each channel plays on, by the layout's channel count, in FMOD's order: front left and right, centre, LFE,
        // surround left and right, back left and right, then the four above (top front and back, left and right).
        private static sbyte[] Sides(int channels) => channels switch
        {
            1 => new sbyte[] { 0 },
            2 => new sbyte[] { LeftSide, RightSide },
            4 => new sbyte[] { LeftSide, RightSide, LeftSide, RightSide },
            5 => new sbyte[] { LeftSide, RightSide, 0, LeftSide, RightSide },
            6 => new sbyte[] { LeftSide, RightSide, 0, LfeSide, LeftSide, RightSide },
            8 => new sbyte[] { LeftSide, RightSide, 0, LfeSide, LeftSide, RightSide, LeftSide, RightSide },
            12 => new sbyte[] { LeftSide, RightSide, 0, LfeSide, LeftSide, RightSide, LeftSide, RightSide, LeftSide, RightSide, LeftSide, RightSide },
            _ => Array.Empty<sbyte>()
        };

        private static IntPtr MasterGroup(out IntPtr core)
        {
            core = IntPtr.Zero;
            var studio = StudioHandle();
            IntPtr system, group;
            if (studio == IntPtr.Zero || _coreSystem(studio, &system) != 0 || system == IntPtr.Zero || _masterGroup(system, &group) != 0) return IntPtr.Zero;
            core = system;
            return group;
        }

        // The console's "sounds output": the speaker mode, the mix asked for and how loud each speaker is now.
        private static string OutputReport()
        {
            if (!BindOutput()) return "The game's output can't be reached: " + _failure;
            var master = MasterGroup(out var core);
            int rate, mode, raw;
            if (master == IntPtr.Zero || _softwareFormat(core, &rate, &mode, &raw) != 0) return "The game's output isn't running.";
            IntPtr head;
            if (_groupDsp(master, HeadDsp, &head) != 0) return "The game's output has no meter.";
            _setMetering(head, 0, 1);
            Metering levels;
            if (_metering(head, null, &levels) != 0) return "The game's output meter can't be read.";
            _reporting = true;
            int rows, columns;
            var layout = _getMixMatrix(master, null, &rows, &columns, 0) != 0 ? "layout unknown"
                : rows == 0 && columns == 0 ? "no matrix" : "matrix " + columns + " in, " + rows + " out";
            var line = new StringBuilder("Speaker mode " + mode + " at " + rate + " Hz, " + layout + "; mono " + (_mono ? "on" : "off") + ", balance "
                + _balance.ToString("0.00", CultureInfo.InvariantCulture) + (_outputTouched ? "" : " (untouched)") + ". Levels over "
                + levels.Samples + " samples:");
            for (var channel = 0; channel < Math.Min((int)levels.Channels, 32); channel++)
            {
                var rms = levels.Rms[channel];
                line.Append(' ').Append(channel).Append(' ')
                    .Append(rms > 0 ? (20 * Math.Log10(rms)).ToString("0.0", CultureInfo.InvariantCulture) + " dB" : "silent");
            }
            return line.Append(levels.Samples == 0 ? " (the meter starts now; ask again)." : ".").ToString();
        }

        // "sounds output record [seconds]": each speaker's level 20 times a second into game-sounds-levels.txt, with a line
        // wherever a test sound starts, so when a sound reaches the speakers can be read off the mix itself.
        private const float LevelInterval = 0.05f;
        private static readonly List<string> LevelLines = new();
        private static float _levelsUntil = -1, _levelsNext, _levelsStart;

        private static string RecordLevels(string[] set)
        {
            if (!BindOutput()) return "The game's output can't be reached: " + _failure;
            var seconds = set.Length > 1 && float.TryParse(set[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var given) ? Mathf.Clamp(given, 1, 120) : 10;
            LevelLines.Clear();
            LevelLines.Add("seconds, then each channel's RMS in dB (" + string.Join(" ", Enumerable.Range(0, SpeakerLimit)) + ")");
            _levelsStart = Time.unscaledTime;
            _levelsNext = 0;
            _levelsUntil = _levelsStart + seconds;
            _reporting = true;
            return "Recording the output's level in each speaker for " + seconds + " s into UserData\\Diagnostics\\game-sounds-levels.txt.";
        }

        private static void MarkLevels(string text)
        {
            if (_levelsUntil >= 0)
                LevelLines.Add((Time.unscaledTime - _levelsStart).ToString("0.00", CultureInfo.InvariantCulture) + "s  mark: " + text);
        }

        private static void SampleLevels()
        {
            var now = Time.unscaledTime;
            if (now < _levelsNext) return;
            _levelsNext = now + LevelInterval;
            var master = MasterGroup(out _);
            IntPtr head;
            Metering levels;
            if (master != IntPtr.Zero && _groupDsp(master, HeadDsp, &head) == 0 && _setMetering(head, 0, 1) == 0
                && _metering(head, null, &levels) == 0 && levels.Samples > 0)
            {
                var line = new StringBuilder((now - _levelsStart).ToString("0.00", CultureInfo.InvariantCulture)).Append('s');
                for (var channel = 0; channel < Math.Min((int)levels.Channels, 32); channel++)
                {
                    var rms = levels.Rms[channel];
                    line.Append(' ').Append(rms > 0 ? (20 * Math.Log10(rms)).ToString("0.0", CultureInfo.InvariantCulture) : "-inf");
                }
                LevelLines.Add(line.ToString());
            }
            if (now < _levelsUntil) return;
            _levelsUntil = -1;
            Write("game-sounds-levels.txt", LevelLines);
            RuntimeEntryPoint.LogSource?.LogInfo("Level recording ended: " + (LevelLines.Count - 1) + " lines, in UserData\\Diagnostics\\game-sounds-levels.txt.");
        }

        // Bound apart from the sounds, so an FMOD without these leaves the captions working.
        private static bool BindOutput()
        {
            if (_outputBound || _outputFailed) return _outputBound;
            if (!Bind()) return false;
            var module = GetModuleHandleW("fmodstudio.dll");
            IntPtr Export(string name) => NativeLibrary.TryGetExport(module, name, out var address) ? address
                : throw new EntryPointNotFoundException(name + " is missing from fmodstudio.dll");
            try
            {
                _coreSystem = (delegate* unmanaged<IntPtr, IntPtr*, int>)Export("FMOD_Studio_System_GetCoreSystem");
                _masterGroup = (delegate* unmanaged<IntPtr, IntPtr*, int>)Export("FMOD_System_GetMasterChannelGroup");
                _softwareFormat = (delegate* unmanaged<IntPtr, int*, int*, int*, int>)Export("FMOD_System_GetSoftwareFormat");
                _setMixMatrix = (delegate* unmanaged<IntPtr, float*, int, int, int, int>)Export("FMOD_ChannelGroup_SetMixMatrix");
                _getMixMatrix = (delegate* unmanaged<IntPtr, float*, int*, int*, int, int>)Export("FMOD_ChannelGroup_GetMixMatrix");
                _groupDsp = (delegate* unmanaged<IntPtr, int, IntPtr*, int>)Export("FMOD_ChannelGroup_GetDSP");
                _setMetering = (delegate* unmanaged<IntPtr, int, int, int>)Export("FMOD_DSP_SetMeteringEnabled");
                _metering = (delegate* unmanaged<IntPtr, Metering*, Metering*, int>)Export("FMOD_DSP_GetMeteringInfo");
                _outputBound = true;
            }
            catch (EntryPointNotFoundException error)
            {
                OutputFail(error.Message);
            }
            return _outputBound;
        }

        private static void OutputFail(string reason)
        {
            if (_outputFailed) return;
            _outputFailed = true;
            _outputBound = false;
            _failure = reason;
            RuntimeEntryPoint.LogSource?.LogWarning("The game's output mix can't be set: " + reason + ".");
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
                _getPaused = (delegate* unmanaged<IntPtr, int*, int>)Export("FMOD_Studio_EventInstance_GetPaused");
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
