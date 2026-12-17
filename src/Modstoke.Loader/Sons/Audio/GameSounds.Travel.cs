// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using FMOD.Studio;
using HarmonyLib;
using Modstoke.Loader;
using UnityEngine;

namespace Modstoke.Sons
{
    public static unsafe partial class GameSounds
    {
        // Sound in air at about 20 °C, in metres a second.
        private const float SpeedOfSound = 343f;
        // Nearer than this a sound arrives under a tenth of a second after its picture, too little to tell.
        private const float TravelFloor = 30f;
        // Thunder from further than 5 km is let go when this is up.
        private const float TravelLimit = 15f;
        private const int HeldCapacity = 64, AboutLimit = 12;

        private static delegate* unmanaged<IntPtr, int, int> _setPaused;
        private static delegate* unmanaged<IntPtr, IntPtr*, int> _description;
        private static delegate* unmanaged<IntPtr, int*, int> _parameterCount, _length, _propertyCount;
        private static delegate* unmanaged<IntPtr, int, byte*, int> _parameterAt, _propertyAt;
        private static readonly List<HeldSound> Held = new();
        private static int _travelInstalled;
        private static bool _travelHooked, _travelBound, _travelFailed, _travelTrace;
        private static long _travelChecked, _travelHeld, _travelLetGo;
        private static float _travelLongest;
        private static HeldSound _travelLast;
        private static Action<string, Vector3> _oneShotPlayed;

        private struct HeldSound
        {
            internal IntPtr Instance, Description;
            internal float At, Delay, Distance;
        }

        /// <summary>
        /// Lets distant sounds reach the player as late as sound in air would: a shot 170 m away is heard half a second after
        /// its flash, and thunder rolls in seconds after the lightning. Off until a mod turns it on. It takes the game's placed
        /// one-shots more than 30 m from the listener (shots, impacts, explosions, thunder), starts each paused and lets it go
        /// when the sound would arrive, so the game keeps its handle and can still stop it. Only this machine hears it late:
        /// what goes to other players is sent as before, and each of them hears it by their own distance.
        /// </summary>
        public static bool Travel { get; set; }

        /// <summary>False when the game's one-shot player couldn't be hooked, so <see cref="Travel"/> does nothing.</summary>
        public static bool TravelAvailable => _travelHooked && !_travelFailed;

        /// <summary>Raised on the main thread for each placed one-shot the game plays on this machine, with its event path and
        /// position: the player's own sounds, the world's, and the ones other players send.</summary>
        public static event Action<string, Vector3> OneShotPlayed
        {
            add => _oneShotPlayed += value;
            remove => _oneShotPlayed -= value;
        }

        // Every placed one-shot the game plays on this machine goes through this one method, after the copy for other players
        // has been sent: FMODCommon's one-shots, thunder, the player's own sounds and the ones other players send.
        internal static void InstallTravelPatch(HarmonySupportSnapshot support, Action<string> warning)
        {
            if (Interlocked.Exchange(ref _travelInstalled, 1) != 0 || GameBuild.IsDedicatedServer) return;
            if (support == null || !support.SafeForHarmonyPatches)
            {
                warning?.Invoke("Sound travel is unavailable: Harmony support is not ready.");
                return;
            }
            try
            {
                var play = AccessTools.Method(typeof(FMOD_StudioSystem), nameof(FMOD_StudioSystem.PlayOneShot),
                    new[] { typeof(string), typeof(Vector3), typeof(float), typeof(FMOD_StudioSystem.ProcessEventInstanceDelegate) })
                    ?? throw new MissingMethodException("FMOD_StudioSystem.PlayOneShot(string, Vector3, float, ProcessEventInstanceDelegate)");
                new HarmonyLib.Harmony(RuntimeEntryPoint.PluginGuid + ".sons-sound-travel")
                    .Patch(play, postfix: new HarmonyMethod(typeof(GameSounds), nameof(AfterPlayOneShot)));
                _travelHooked = true;
            }
            catch (Exception error)
            {
                warning?.Invoke("Sound travel is unavailable (" + error.Message + "); distant sounds play when the game plays them.");
            }
        }

        private static void AfterPlayOneShot(string __0, Vector3 __1, EventInstance __result)
        {
            if (_oneShotPlayed != null)
            {
                foreach (var handler in Delegate.EnumerateInvocationList(_oneShotPlayed))
                {
                    try { handler(__0 ?? "", __1); }
                    catch (Exception error) { RuntimeEntryPoint.LogSource?.LogWarning("A GameSounds.OneShotPlayed handler failed: " + error.Message); }
                }
            }
            if (!Travel || _travelFailed) return;
            try
            {
                Hold(__result.handle, __1);
            }
            catch (Exception error)
            {
                TravelFail(error.Message);
            }
        }

        private static void Hold(IntPtr instance, Vector3 position)
        {
            if (instance == IntPtr.Zero || !BindTravel()) return;
            _travelChecked++;
            var distance = Vector3.Distance(position, Listener());
            if (!(distance >= TravelFloor)) return;
            IntPtr description;
            int is3D;
            float reach;
            if (_description(instance, &description) != 0 || _is3D(description, &is3D) != 0 || is3D == 0) return;
            // Past its reach the game's mix has it silent anyway.
            if (_maximumDistance(description, &reach) == 0 && reach > 0 && distance > reach) return;
            if (Held.Count >= HeldCapacity) Release(0);
            if (_setPaused(instance, 1) != 0) return;
            var delay = Math.Min(distance / SpeedOfSound, TravelLimit);
            var held = new HeldSound { Instance = instance, Description = description, At = Time.time + delay, Delay = delay, Distance = distance };
            Held.Add(held);
            _travelLast = held;
            _travelHeld++;
            if (delay > _travelLongest) _travelLongest = delay;
            if (_travelTrace)
                RuntimeEntryPoint.LogSource?.LogInfo(string.Format(CultureInfo.InvariantCulture, "Sound travel: {0} at {1:0} m held {2:0.000} s (at {3:0.000} s).",
                    PathOf(description), distance, delay, Time.time));
        }

        // Game time, so a paused or slowed world holds its sounds with it.
        private static void ReleaseHeld()
        {
            if (Held.Count == 0) return;
            var now = Time.time;
            for (var i = Held.Count - 1; i >= 0; i--)
                if (!Travel || Held[i].At <= now) Release(i);
        }

        private static void Release(int index)
        {
            var held = Held[index];
            Held.RemoveAt(index);
            // One the game stopped meanwhile, or FMOD stole for a newer one, has no handle left and the call just fails.
            if (_setPaused(held.Instance, 0) != 0) return;
            _travelLetGo++;
            if (_travelTrace)
                RuntimeEntryPoint.LogSource?.LogInfo(string.Format(CultureInfo.InvariantCulture, "Sound travel: {0} let go at {1:0.000} s.",
                    PathOf(held.Description), Time.time));
        }

        // "sounds travel [on | off | trace on|off | test <text> [metres]]".
        private static string TravelCommand(string arguments)
        {
            var words = arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var verb = words.Length > 0 ? words[0].ToLowerInvariant() : "";
            if (verb is "on" or "off")
            {
                Travel = verb == "on";
                return "Sound travel is " + verb + " until a setting sets it again. " + TravelStatus();
            }
            if (verb == "trace")
            {
                _travelTrace = words.Length < 2 || words[1].Equals("on", StringComparison.OrdinalIgnoreCase);
                return "Sound travel trace is " + (_travelTrace ? "on" : "off") + ".";
            }
            if (verb == "test") return TravelTest(words.Skip(1).ToArray());
            if (verb.Length > 0) return "Usage: sounds travel [on | off | trace on|off | test <event text> [metres]]";
            return TravelStatus();
        }

        private static string TravelStatus() => string.Format(CultureInfo.InvariantCulture,
            "Sound travel {0}{1}: {2} placed one-shots seen, {3} held back and {4} let go, {5} waiting, the longest {6:0.00} s.",
            Travel ? "on" : "off", !_travelHooked ? " (not hooked)" : _travelFailed ? " (stopped after an error)" : "",
            _travelChecked, _travelHeld, _travelLetGo, Held.Count, _travelLongest);

        // Plays the first matching placed one-shot straight ahead, through the same path as the game's own.
        private static string TravelTest(string[] words)
        {
            if (words.Length == 0) return "Usage: sounds travel test <event text> [metres]";
            var given = 200f;
            var measured = words.Length > 1 && float.TryParse(words[^1], NumberStyles.Float, CultureInfo.InvariantCulture, out given);
            var metres = measured ? Mathf.Clamp(given, 0, 5000) : 200;
            var text = string.Join(" ", measured ? words[..^1] : words);
            var sound = Events.Where(candidate => candidate.Is3D && candidate.OneShot && candidate.Path.Contains(text, StringComparison.OrdinalIgnoreCase))
                .OrderBy(candidate => candidate.Path.Length).FirstOrDefault();
            if (sound == null) return "No placed one-shot matches \"" + text + "\".";
            var camera = Camera.main;
            if (camera == null || !camera) return "There is no camera to listen from.";
            var ahead = Vector3.ProjectOnPlane(camera.transform.forward, Vector3.up);
            if (ahead.sqrMagnitude < 1e-4f) ahead = Vector3.forward;
            var held = _travelHeld;
            if (!TryPlay(sound.Path, camera.transform.position + ahead.normalized * metres))
                return "The game refused to play " + sound.Path + ".";
            MarkLevels(string.Format(CultureInfo.InvariantCulture, "{0} played {1:0} m ahead, {2}", sound.Path, metres,
                _travelHeld > held ? "held " + _travelLast.Delay.ToString("0.000", CultureInfo.InvariantCulture) + " s" : "at once"));
            return _travelHeld > held
                ? string.Format(CultureInfo.InvariantCulture, "Played {0} {1:0} m ahead: held {2:0.000} s, let go at {3:0.000} s game time.",
                    sound.Path, _travelLast.Distance, _travelLast.Delay, _travelLast.At)
                : string.Format(CultureInfo.InvariantCulture, "Played {0} {1:0} m ahead at once ({2}).", sound.Path, metres,
                    !Travel ? "sound travel is off" : metres < TravelFloor ? "nearer than " + TravelFloor + " m"
                        : sound.MaximumDistance > 0 && metres > sound.MaximumDistance ? "past its reach of " + sound.MaximumDistance.ToString("0", CultureInfo.InvariantCulture) + " m"
                        : "not held");
        }

        // "sounds about <text>": what decides how each matching event sounds at a distance.
        private static string About(string text)
        {
            if (text.Length == 0) return "Usage: sounds about <event text>";
            if (!BindTravel()) return "The game's event details can't be read: " + _failure;
            var matches = Events.Where(sound => sound.Path.Contains(text, StringComparison.OrdinalIgnoreCase))
                .OrderBy(sound => sound.Path, StringComparer.Ordinal).ToList();
            if (matches.Count == 0) return "No event matches \"" + text + "\".";
            var report = new StringBuilder();
            var buffer = stackalloc byte[64];
            foreach (var sound in matches.Take(AboutLimit))
            {
                int length;
                report.Append(sound.Path).Append(sound.Is3D ? ": placed, heard to " + sound.MaximumDistance.ToString("0", CultureInfo.InvariantCulture) + " m" : ": 2d")
                    .Append(sound.OneShot ? ", once" : ", runs until stopped");
                if (_length(sound.Handle, &length) == 0) report.Append(length > 0 ? ", " + length + " ms long" : ", no fixed length");
                int count;
                if (_parameterCount(sound.Handle, &count) == 0)
                {
                    for (var i = 0; i < count; i++)
                    {
                        new Span<byte>(buffer, 64).Clear();
                        if (_parameterAt(sound.Handle, i, buffer) != 0) continue;
                        // FMOD 2.0: name, id (two ints), minimum, maximum, default, type, flags.
                        var name = Marshal.PtrToStringUTF8(*(IntPtr*)buffer) ?? "";
                        report.Append(string.Format(CultureInfo.InvariantCulture, "; parameter {0} ({1}) {2:0.##} to {3:0.##}, default {4:0.##}",
                            name, ParameterKind(*(int*)(buffer + 28)), *(float*)(buffer + 16), *(float*)(buffer + 20), *(float*)(buffer + 24)));
                    }
                }
                if (_propertyCount(sound.Handle, &count) == 0)
                {
                    for (var i = 0; i < count; i++)
                    {
                        new Span<byte>(buffer, 64).Clear();
                        if (_propertyAt(sound.Handle, i, buffer) != 0) continue;
                        var name = Marshal.PtrToStringUTF8(*(IntPtr*)buffer) ?? "";
                        var value = *(int*)(buffer + 8) switch
                        {
                            0 => (*(int*)(buffer + 16)).ToString(CultureInfo.InvariantCulture),
                            1 => *(int*)(buffer + 16) != 0 ? "true" : "false",
                            2 => (*(float*)(buffer + 16)).ToString("0.###", CultureInfo.InvariantCulture),
                            _ => Marshal.PtrToStringUTF8(*(IntPtr*)(buffer + 16)) ?? ""
                        };
                        report.Append("; property ").Append(name).Append(" = ").Append(value);
                    }
                }
                report.Append('\n');
            }
            if (matches.Count > AboutLimit) report.Append("... and ").Append(matches.Count - AboutLimit).Append(" more.");
            return report.ToString().TrimEnd();
        }

        private static string ParameterKind(int type) => type switch
        {
            0 => "set by the game",
            1 => "distance",
            2 => "event cone angle",
            3 => "event orientation",
            4 => "direction",
            5 => "elevation",
            6 => "listener orientation",
            7 => "speed",
            8 => "absolute speed",
            _ => "type " + type
        };

        private static string PathOf(IntPtr description)
        {
            var path = stackalloc byte[PathSize];
            int retrieved;
            return _path(description, path, PathSize, &retrieved) == 0 && retrieved > 1 ? Encoding.UTF8.GetString(path, retrieved - 1) : "an unnamed event";
        }

        private static bool BindTravel()
        {
            if (_travelBound || _travelFailed) return _travelBound;
            if (!Bind()) return false;
            var module = GetModuleHandleW("fmodstudio.dll");
            IntPtr Export(string name) => NativeLibrary.TryGetExport(module, name, out var address) ? address
                : throw new EntryPointNotFoundException(name + " is missing from fmodstudio.dll");
            try
            {
                _setPaused = (delegate* unmanaged<IntPtr, int, int>)Export("FMOD_Studio_EventInstance_SetPaused");
                _description = (delegate* unmanaged<IntPtr, IntPtr*, int>)Export("FMOD_Studio_EventInstance_GetDescription");
                _length = (delegate* unmanaged<IntPtr, int*, int>)Export("FMOD_Studio_EventDescription_GetLength");
                _parameterCount = (delegate* unmanaged<IntPtr, int*, int>)Export("FMOD_Studio_EventDescription_GetParameterDescriptionCount");
                _parameterAt = (delegate* unmanaged<IntPtr, int, byte*, int>)Export("FMOD_Studio_EventDescription_GetParameterDescriptionByIndex");
                _propertyCount = (delegate* unmanaged<IntPtr, int*, int>)Export("FMOD_Studio_EventDescription_GetUserPropertyCount");
                _propertyAt = (delegate* unmanaged<IntPtr, int, byte*, int>)Export("FMOD_Studio_EventDescription_GetUserPropertyByIndex");
                _travelBound = true;
            }
            catch (EntryPointNotFoundException error)
            {
                TravelFail(error.Message);
            }
            return _travelBound;
        }

        private static void TravelFail(string reason)
        {
            if (_travelFailed) return;
            _travelFailed = true;
            RuntimeEntryPoint.LogSource?.LogWarning("Sound travel stopped: " + reason + "; distant sounds play when the game plays them.");
            // Nothing stays held: what waits plays now.
            if (_setPaused != null)
                for (var i = Held.Count - 1; i >= 0; i--) _setPaused(Held[i].Instance, 0);
            Held.Clear();
        }
    }
}
