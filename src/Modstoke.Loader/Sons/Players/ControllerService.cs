// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.IO;
using System.Runtime.InteropServices;
using Modstoke.Loader;

namespace Modstoke.Sons
{
    // The native controller service beside Core (modstoke_controllers.dll): it writes the DualSense's own reports and the
    // Xbox pads' trigger motors, which Unity's input can't reach, to the pad in the player's hands. Haptics feeds it once a
    // frame from the main thread.
    internal static unsafe class ControllerService
    {
        private const string LibraryName = "modstoke_controllers.dll";
        private const uint Version = 2, ObserveOnly = 1;

        internal enum PadKind : uint
        {
            None,
            DualSense,
            DualSenseEdge,
            Xbox,
        }

        internal enum PadLink : uint
        {
            Unknown,
            Usb,
            Bluetooth,
            Wired,
            Wireless,
        }

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        internal struct Feel
        {
            internal byte Kind, Start, End, Strength, EndStrength, Frequency, Period;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        internal struct Request
        {
            internal byte Low, High, LeftRumble, RightRumble;
            internal Feel Left, Right;
            internal byte Red, Green, Blue, LightOn, PlayerLeds;
            /// <summary>The speaker's level, 0 for off; the microphone button's light, 0 off, 1 on, 2 pulsing.</summary>
            internal byte Speaker, MicLed;
        }

        /// <summary>How far the pad in use turned since the last read, in degrees about the player's own up.</summary>
        [StructLayout(LayoutKind.Sequential)]
        internal struct Motion
        {
            internal float Up, Right;
            internal uint Samples, Touching, Calibration;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct Status
        {
            internal uint Running, ObserveOnly, DualSensePads, XboxPads, XboxReady, Busy;
            internal PadKind Kind;
            internal PadLink Link;
            internal int Battery;
            internal uint Charging, IdleMs, Firmware, FullReports, LeftEffect, RightEffect, Writes, FailedWrites, LastError;
            internal uint Haptics;
            internal int HapticsError;
            internal uint Headphones, SpeechBlocks;
        }

        /// <summary>A texture for the DualSense's coils; with an id, a loop to start, change or (at strength 0) let go.</summary>
        [StructLayout(LayoutKind.Sequential)]
        internal struct Texture
        {
            internal byte Kind, Side;
            internal ushort Id;
            internal float Strength, Hz, HzEnd, AttackMs, HoldMs, ReleaseMs, DelayMs;
        }

        private static delegate* unmanaged<uint, uint> _start;
        private static delegate* unmanaged<void> _stop;
        private static delegate* unmanaged<Request*, void> _update;
        private static delegate* unmanaged<Status*, void> _status;
        private static delegate* unmanaged<Motion*, void> _motion;
        private static delegate* unmanaged<Texture*, void> _haptic;
        private static delegate* unmanaged<float*, uint, uint, void> _speech;
        private static delegate* unmanaged<uint> _gestures;
        private static Request _sent;
        private static Status _seen;

        internal static bool Running { get; private set; }

        internal static string Problem { get; private set; } = "not started";

        /// <summary>What the service saw at the last update.</summary>
        internal static Status Seen => _seen;

        /// <summary>Whether the pad in use is one the service drives, so the motors go through it and not Unity. Never while
        /// it only watches.</summary>
        internal static bool Drives => Running && _seen.ObserveOnly == 0 && _seen.Kind != PadKind.None;

        /// <summary>Whether the pad in use plays textures on its coils: a DualSense, its audio fed on USB or its coils streamed
        /// in its reports over Bluetooth.</summary>
        internal static bool Coils => Drives && _seen.Haptics != 0;

        /// <summary>Starts the service. Observing, it finds and reads the pads but writes nothing to them.</summary>
        internal static bool Start(bool observeOnly)
        {
            if (Running) return true;
            try
            {
                var path = Path.Combine(LoaderPaths.RuntimeDirectory, LibraryName);
                if (!File.Exists(path))
                    path = Path.Combine(Path.GetDirectoryName(typeof(ControllerService).Assembly.Location) ?? "", LibraryName);
                if (!NativeLibrary.TryLoad(path, out var library))
                {
                    Problem = LibraryName + " is missing";
                    return false;
                }
                if (!NativeLibrary.TryGetExport(library, "mc_version", out var version)
                    || ((delegate* unmanaged<uint>)version)() != Version)
                {
                    Problem = LibraryName + " is another version";
                    return false;
                }
                _start = (delegate* unmanaged<uint, uint>)NativeLibrary.GetExport(library, "mc_start");
                _stop = (delegate* unmanaged<void>)NativeLibrary.GetExport(library, "mc_stop");
                _update = (delegate* unmanaged<Request*, void>)NativeLibrary.GetExport(library, "mc_update");
                _status = (delegate* unmanaged<Status*, void>)NativeLibrary.GetExport(library, "mc_status");
                _motion = (delegate* unmanaged<Motion*, void>)NativeLibrary.GetExport(library, "mc_motion");
                _haptic = (delegate* unmanaged<Texture*, void>)NativeLibrary.GetExport(library, "mc_haptic");
                _speech = (delegate* unmanaged<float*, uint, uint, void>)NativeLibrary.GetExport(library, "mc_speech");
                _gestures = (delegate* unmanaged<uint>)NativeLibrary.GetExport(library, "mc_gestures");
                if (_start(observeOnly ? ObserveOnly : 0) == 0)
                {
                    Problem = "the service's thread didn't start";
                    return false;
                }
                Running = true;
                Problem = null;
                return true;
            }
            catch (Exception error)
            {
                Problem = error.Message;
                return false;
            }
        }

        /// <summary>Passes this frame's state on and reads what the service sees. Every frame: the service stops the motors
        /// when the frames stop coming.</summary>
        internal static void Update(in Request request)
        {
            if (!Running) return;
            var copy = request;
            _update(&copy);
            _sent = request;
            Status status;
            _status(&status);
            _seen = status;
            if (status.Running == 0)
            {
                Running = false;
                Problem = "the service stopped after a fault";
            }
        }

        internal static Request Sent => _sent;

        /// <summary>The pad's turn since the last read. The service drops a turn nobody read for a quarter of a second.</summary>
        internal static Motion ReadMotion()
        {
            if (!Running) return default;
            Motion motion;
            _motion(&motion);
            return motion;
        }

        /// <summary>The touchpad gestures made since the last read, bit 1 &lt;&lt; n for each <see cref="TouchGesture"/> n.
        /// The service drops gestures nobody read for a quarter of a second.</summary>
        internal static uint ReadGestures() => Running ? _gestures() : 0;

        internal static void Haptic(in Texture texture)
        {
            if (!Running) return;
            var copy = texture;
            _haptic(&copy);
        }

        /// <summary>Voice for the pad's speaker, mono at <paramref name="rate"/> Hz.</summary>
        internal static void Speech(ReadOnlySpan<float> samples, int rate)
        {
            if (!Running || samples.IsEmpty || rate <= 0) return;
            fixed (float* first = samples) _speech(first, (uint)samples.Length, (uint)rate);
        }

        /// <summary>Hands every pad back still, with its triggers free, and ends the service.</summary>
        internal static void Stop()
        {
            if (!Running) return;
            Running = false;
            Problem = "stopped";
            _stop();
        }
    }
}
