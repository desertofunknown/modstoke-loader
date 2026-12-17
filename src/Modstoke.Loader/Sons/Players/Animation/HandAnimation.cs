// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using Modstoke.Loader;
using TheForest.Utils;
using UnityEngine;
using UnityEngine.Rendering;
using Quat = System.Numerics.Quaternion;
using Vec = System.Numerics.Vector3;
using Vec2 = System.Numerics.Vector2;

namespace Modstoke.Sons
{
    /// <summary>One of the local player's hands.</summary>
    public enum HandSide
    {
        Right,
        Left,
    }

    /// <summary>
    /// The local player's hands played from the baked <see cref="HandTrack"/> of what they hold: an additive layer once a
    /// frame after the game's animation and arm IK and before the weapon pose (<see cref="AfterAnimation.HandOrder"/>), so
    /// the weapon pose carries it with the arms. Each frame it reads, on each animator layer the track has keys for, the
    /// state and its normalized time, the state it is fading into and how far, the layer's weight and the animator
    /// parameters those states' keys run over; samples those states' keys, blends them as the animator blends the states,
    /// and turns each arm and finger bone by that on top of the game's pose. The hand that carries what is held moves on it:
    /// the held thing is put back where the game had it, so a weapon and its sights stay where the game drew them, unless
    /// a state's "held" keys move it from there, blended as its hand keys are (a revolver brought in to the other hand). Nothing
    /// is searched, eased or carried from one frame to the next, so the same animation frame always gives the same pose, the
    /// first frame something is held as much as any later one, and a state with no keys leaves the game's pose exactly. Arms
    /// and the held thing go back to the game's pose once the main camera has drawn, so nothing the game reads in its update
    /// sees them; a finger bone the animator did not write again is never turned twice. Only this player sees it.
    /// </summary>
    public static partial class HandAnimation
    {
        private static readonly string[] Digits = { "Thumb", "Index", "Middle", "Ring", "Pinky" };
        private const int Bones = HandTrack.Bones, ArmBones = 3;
        // A frame of the layer longer than this is kept with where its time went.
        private const double SlowMilliseconds = .2;

        /// <summary>One animator layer as the hand layer read it.</summary>
        public struct LayerReading
        {
            public int Layer, State, Next;
            public float Time, NextTime, Fade, Weight;
            // The animator parameters the state's keys run over, and the next state's (the first in X, the second in Y).
            public Vec2 Parameters, NextParameters;
        }

        private sealed class Hand
        {
            internal HandSide Side;
            internal string Prefix = "";
            // Upper arm, forearm, hand, then the finger bones (HandTrack.Bones); none where the rig lacks one. Each one's
            // object in the game's runtime, for the engine's calls.
            internal readonly Transform[] Bones = new Transform[HandAnimation.Bones];
            internal readonly IntPtr[] Native = new IntPtr[HandAnimation.Bones];
            // Each bone's game pose this frame, and what was written to it: a finger bone that still holds that was not
            // animated since, and keeps the game pose read before.
            internal readonly Quat[] Game = new Quat[HandAnimation.Bones], Written = new Quat[HandAnimation.Bones];
            internal readonly bool[] Wrote = new bool[HandAnimation.Bones];
            // The arm bones written this frame, to put back once the main camera has drawn.
            internal int ArmWritten;
            // The turns put on last frame, after any claim.
            internal readonly Quat[] Applied = new Quat[HandAnimation.Bones];
            internal float Claimed;
        }

        private sealed class Played : IDisposable
        {
            internal Played(string id, HandTrack track, Transform held)
            {
                Id = id;
                Track = track;
                Held = held;
            }

            internal string Id { get; }
            internal HandTrack Track { get; }
            internal Transform Held { get; }
            // Where it sits on the rig, found when it is played and again for a new rig (Attach).
            internal Hand Carrier;
            internal Transform Mount;
            internal int[] Layers = Array.Empty<int>();
            // Per layer, the state it read last and the one it played before that, for the entries kept for a state's
            // arrival from another.
            internal int[] Was = Array.Empty<int>(), Before = Array.Empty<int>();
            // Per layer, whether it plays or fades into a state with an entry kept for a condition ("when"), and as it came
            // into the first of them, whether the held weapon had no round loaded and whether its reload would seat a carried
            // magazine or speedloader; and the weapon, once found.
            internal bool[] InWhen = Array.Empty<bool>(), Empty = Array.Empty<bool>(), Loader = Array.Empty<bool>();
            internal global::Sons.Weapon.RangedWeapon Weapon;
            // Each prop's object under the held item (HandTrack.Props), found when played and looked for again now and
            // then while one is missing (LookAt, a frame).
            internal Transform[] Parts = Array.Empty<Transform>();
            // Each prop's object of the held item it is laid on, if it names one.
            internal Transform[] Ons = Array.Empty<Transform>();
            internal int[] Shown = Array.Empty<int>();
            internal int LookAt;
            internal bool Removed { get; private set; }

            public void Dispose()
            {
                if (Removed) return;
                Removed = true;
                Playing.Remove(this);
                if (Playing.Count > 0) return;
                ReleaseAll();
                StopPutBack();
                _layer?.Dispose();
                _layer = null;
            }
        }

        // One frame of the layer over SlowMilliseconds: the frame, its time, how much of it this thread ran (the rest it
        // waited, or another thread had its core), the runtime's collection pauses in it, and each part's time: putting
        // back, reading the animator, sampling the keys and writing the rig, of which its first touch of the rig.
        private struct Slow
        {
            internal int Frame;
            internal double Milliseconds, Ran, Paused, PutBack, Read, Sample, Write, Touch;
        }

        private static readonly List<Played> Playing = new();
        private static IDisposable _layer;
        private static bool _enabled = true, _faulted, _compiled, _rehearsed;
        private static Hand _right, _left;
        private static Animator _animator;
        private static IntPtr _animatorObject;
        private static LayerReading[] _readings = Array.Empty<LayerReading>();
        private static int _read;
        // Per hand this frame: the turns and the bones they turn.
        private static readonly Quat[][] Turns = { new Quat[Bones], new Quat[Bones] };
        private static readonly Quat[] Current = new Quat[Bones], Next = new Quat[Bones], Across = new Quat[Bones];
        // What the carrying hand's held thing hangs from, as the game placed it this frame.
        private static Transform _mount;
        private static IntPtr _mountObject;
        private static Vec _mountPosition;
        private static Quat _mountRotation;
        private static bool _mountWritten;
        // Where this frame's states move the held thing from the game's place, if any moves it ("held" keys): a shift and a
        // turn about the carrying wrist, along that hand's axes as the game posed it.
        private static bool _heldMoved;
        private static Vec _heldShift;
        private static Quat _heldTurn = Quat.Identity;
        private static Camera _camera;
        private static Il2CppSystem.Action<ScriptableRenderContext, Camera> _endCamera;
        private static bool _puttingBack, _putBackFailed;
        // Since the status line last asked: frames played, their time in all and the longest (ticks), what they allocated
        // (bytes), and the slow ones, the latest kept.
        private static long _spent, _longest, _allocated, _readAt, _sampling, _touch;
        private static int _frames, _slowFrames;
        private static readonly Slow[] Slows = new Slow[6];
        // This thread's cycles to a stopwatch tick, measured once.
        private static double _cyclesPerTick;

        /// <summary>Whether the layer is on. Off, every bone it has turned goes back to the game's pose.</summary>
        public static bool Enabled
        {
            get => _enabled;
            set
            {
                if (value == _enabled) return;
                _enabled = value;
                if (!value) ReleaseAll();
                else _faulted = false;
            }
        }

        /// <summary>How long the last frame's layer took, in milliseconds.</summary>
        public static double LastMilliseconds { get; private set; }

        /// <summary>The frame the layer last ran in, so a reader counts each frame once.</summary>
        public static int LastFrame { get; private set; } = -1;

        /// <summary>
        /// Plays a track on the hands for what they hold (<paramref name="held"/>, the object the hand carries); the latest
        /// played is the one applied. Dispose the handle when it is put away.
        /// </summary>
        public static bool TryPlay(string id, HandTrack track, Transform held, out IDisposable handle, out string status)
        {
            handle = null;
            if (string.IsNullOrWhiteSpace(id) || track == null)
            {
                status = "A track needs an id and its keys.";
                return false;
            }
            if (GameBuild.IsDedicatedServer)
            {
                status = "A dedicated server draws no hands.";
                return false;
            }
            foreach (var existing in Playing)
                if (string.Equals(existing.Id, id, StringComparison.Ordinal))
                {
                    status = "A track named '" + id + "' is already playing.";
                    return false;
                }
            if (!Engine(out status)) return false;
            if (_layer == null && !AfterAnimation.TryAddLayer("modstoke.hands", AfterAnimation.HandOrder, Apply, out _layer, out status)) return false;
            StartPutBack();
            var played = new Played(id, track, held);
            if (_readings.Length < track.Layers.Length) _readings = new LayerReading[track.Layers.Length];
            // The track blended once now, at the equip, so its first frame played compiles nothing.
            var first = new LayerReading { State = track.States[0].Hash, Next = track.States[0].Hash, Fade = .5f, Weight = .5f };
            Evaluate(track, new ReadOnlySpan<LayerReading>(ref first), 0, Turns[0]);
            if (Bound()) Attach(played);
            Playing.Add(played);
            handle = played;
            status = "";
            // A fault stops the layer until something new is played or it is switched on again.
            _faulted = false;
            return true;
        }

        private static void Apply()
        {
            var allocated = GC.GetAllocatedBytesForCurrentThread();
            var paused = GC.GetTotalPauseDuration();
            var cycles = ThreadCycles();
            var started = Stopwatch.GetTimestamp();
            var putBack = started;
            _readAt = _sampling = 0;
            _touch = -1;
            try
            {
                // The arms and the held thing as the game posed them, should the main camera not have drawn the last frame.
                PutBackAll();
                putBack = Stopwatch.GetTimestamp();
                _heldMoved = false;
                if (_faulted || !_enabled || Playing.Count == 0 || !Bound()) return;
                Play(Playing[^1]);
            }
            catch (Exception error)
            {
                _faulted = true;
                RuntimeEntryPoint.LogSource?.LogWarning("The hand layer stopped; the hands keep the game's pose: " + error);
                try { ReleaseAll(); }
                catch (Exception) { }
            }
            finally
            {
                var ended = Stopwatch.GetTimestamp();
                var spent = ended - started;
                LastMilliseconds = Milliseconds(spent);
                LastFrame = FrameCount();
                _spent += spent;
                _longest = Math.Max(_longest, spent);
                _allocated += GC.GetAllocatedBytesForCurrentThread() - allocated;
                _frames++;
                if (LastMilliseconds > SlowMilliseconds)
                {
                    var read = _readAt > 0 ? _readAt : putBack;
                    Slows[_slowFrames++ % Slows.Length] = new Slow
                    {
                        Frame = LastFrame,
                        Milliseconds = LastMilliseconds,
                        Ran = Milliseconds((long)((ThreadCycles() - cycles) / _cyclesPerTick)),
                        Paused = (GC.GetTotalPauseDuration() - paused).TotalMilliseconds,
                        PutBack = Milliseconds(putBack - started),
                        Read = Milliseconds(read - putBack),
                        Sample = Milliseconds(_sampling),
                        Write = Milliseconds(ended - read - _sampling),
                        Touch = Milliseconds(Math.Max(0, _touch)),
                    };
                }
            }
        }

        private static double Milliseconds(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

        // Whether the held item's ranged weapon has no round loaded, as the game counts them (none for an item without one).
        private static bool Unloaded(Played played)
        {
            try
            {
                var weapon = Weapon(played);
                var ammo = weapon != null && Live(weapon) ? weapon._ammo : null;
                return ammo != null && ammo._currentCount <= 0;
            }
            catch (Exception)
            {
                return false;
            }
        }

        // Whether a reload of the held weapon would seat one of its carried magazines or speedloaders (WeaponMagazines).
        private static bool Loading(Played played)
        {
            try
            {
                var weapon = Weapon(played);
                return weapon != null && Live(weapon) && WeaponMagazines.WillSwap(weapon);
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static global::Sons.Weapon.RangedWeapon Weapon(Played played)
        {
            var weapon = played.Weapon;
            if (weapon is null || !Live(weapon))
            {
                var held = played.Held;
                weapon = played.Weapon = held != null && Live(held) ? held.GetComponentInChildren<global::Sons.Weapon.RangedWeapon>(true) : null;
            }
            return weapon;
        }

        private static void Play(Played played)
        {
            var track = played.Track;
            var animator = _animatorObject;
            _read = 0;
            if (played.Was.Length != played.Layers.Length)
            {
                played.Was = new int[played.Layers.Length];
                played.Before = new int[played.Layers.Length];
                played.InWhen = new bool[played.Layers.Length];
                played.Empty = new bool[played.Layers.Length];
                played.Loader = new bool[played.Layers.Length];
            }
            for (var l = 0; l < played.Layers.Length; l++)
            {
                var layer = played.Layers[l];
                // The base layer reads 0 and always counts whole.
                var reading = new LayerReading { Layer = layer, Weight = layer == 0 ? 1 : LayerWeight(animator, layer) };
                var info = StateInfo(animator, layer, CurrentState);
                var now = info.m_FullPath;
                if (now != played.Was[l])
                {
                    played.Before[l] = played.Was[l];
                    played.Was[l] = now;
                }
                var fading = InTransition(animator, layer);
                var next = fading ? StateInfo(animator, layer, NextState) : default;
                // The rounds loaded, and whether the reload will seat a magazine or speedloader, are read as the layer comes
                // into (or starts to fade into) a state with an entry kept for a condition, and hold while it stays in such
                // states: a reload fills the gun partway through, and the loader it took is empty after.
                var inWhen = track.HasWhen(now) || fading && track.HasWhen(next.m_FullPath);
                if (inWhen && !played.InWhen[l])
                {
                    played.Empty[l] = Unloaded(played);
                    played.Loader[l] = track.HasLoader && Loading(played);
                }
                played.InWhen[l] = inWhen;
                var empty = inWhen && played.Empty[l];
                var loader = inWhen && played.Loader[l];
                // A state's entry for the way the layer came into it (the reload after the empty gun's), if it has one.
                reading.State = track.Arrived(now, played.Before[l], empty, loader);
                reading.Time = info.m_NormalizedTime;
                reading.Parameters = Parameters(animator, track.Find(reading.State));
                if (fading)
                {
                    reading.Next = track.Arrived(next.m_FullPath, now, empty, loader);
                    reading.NextTime = next.m_NormalizedTime;
                    reading.Fade = TransitionTime(animator, layer);
                    reading.NextParameters = Parameters(animator, track.Find(reading.Next));
                }
                _readings[_read++] = reading;
            }
            _readAt = Stopwatch.GetTimestamp();
            var readings = new ReadOnlySpan<LayerReading>(_readings, 0, _read);
            var carried = played.Carrier != null && Live(played.Mount);
            _mount = carried ? played.Mount : null;
            _mountObject = carried ? played.Mount.Pointer : IntPtr.Zero;
            _heldMoved = carried && track.MovesHeld && EvaluateHeld(track, readings, out _heldShift, out _heldTurn);
            for (var side = 0; side < 2; side++)
            {
                var hand = side == 0 ? _right : _left;
                if (hand == null) continue;
                var turns = Turns[side];
                var sampling = Stopwatch.GetTimestamp();
                var turned = Evaluate(track, readings, side, turns);
                hand.Claimed = Claimed(hand.Side);
                if (hand.Claimed >= 1) turned = 0;
                else if (hand.Claimed > 0)
                    for (var b = 0; b < Bones; b++) turns[b] = HandTrack.Blend(turns[b], Quat.Identity, hand.Claimed);
                _sampling += Stopwatch.GetTimestamp() - sampling;
                var carries = carried && played.Carrier == hand;
                // A claimed carrying hand gives the held thing back to the game's place as far as it gives back its turns.
                if (carries && _heldMoved && hand.Claimed >= 1) _heldMoved = false;
                else if (carries && _heldMoved && hand.Claimed > 0)
                {
                    _heldShift *= 1 - hand.Claimed;
                    _heldTurn = HandTrack.Blend(_heldTurn, Quat.Identity, hand.Claimed);
                }
                Write(hand, turns, turned, carries);
            }
            if (track.Props.Length > 0) PlaceProps(played, readings);
        }

        // The values of the animator parameters a state's keys run over.
        private static Vec2 Parameters(IntPtr animator, HandTrack.State state)
        {
            if (state == null || state.Hashes.Length == 0) return default;
            return new Vec2(Parameter(animator, state.Hashes[0]), state.Hashes.Length > 1 ? Parameter(animator, state.Hashes[1]) : 0);
        }

        /// <summary>
        /// The layer's own blend of a track for one hand (0 right, 1 left) from what it read of the animator, into
        /// <paramref name="turns"/> (<see cref="HandTrack.Bones"/> of them), before any claim; returns which bones it turns.
        /// For checking a recording of the layer against the track: it keeps nothing between calls.
        /// </summary>
        public static uint Evaluate(HandTrack track, ReadOnlySpan<LayerReading> readings, int side, Span<Quat> turns)
        {
            turns.Fill(Quat.Identity);
            uint turned = 0;
            foreach (var reading in readings)
            {
                if (reading.Weight <= 0) continue;
                var current = track.Find(reading.State);
                var next = reading.Fade > 0 ? track.Find(reading.Next) : null;
                var hasCurrent = current != null && HandTrack.Sample(current, side, reading.Time, reading.Parameters, Current);
                var hasNext = next != null && HandTrack.Sample(next, side, reading.NextTime, reading.NextParameters, Next);
                // A crossfade's own keys, by how far it has gone, on top of the two states' blend (found by the states' own
                // hashes: an entry kept for an arrival has a key of its own).
                var fade = reading.Fade > 0 ? track.FindFade(current?.Hash ?? reading.State, next?.Hash ?? reading.Next) : null;
                var hasFade = fade != null && HandTrack.Sample(fade, side, reading.Fade, default, Across);
                // A layer whose states have no keys for this hand takes what the layers under it gave out by its weight, as
                // the animator lets its pose override theirs.
                if (!hasCurrent && !hasNext && !hasFade)
                {
                    if (turned != 0)
                        for (var b = 0; b < Bones; b++) turns[b] = HandTrack.Blend(turns[b], Quat.Identity, reading.Weight);
                    continue;
                }
                if (hasCurrent) turned |= current.Turned[side];
                if (hasNext) turned |= next.Turned[side];
                if (hasFade) turned |= fade.Turned[side];
                for (var b = 0; b < Bones; b++)
                {
                    var layerTurn = hasCurrent ? Current[b] : Quat.Identity;
                    if (reading.Fade > 0) layerTurn = HandTrack.Blend(layerTurn, hasNext ? Next[b] : Quat.Identity, reading.Fade);
                    if (hasFade) layerTurn = Quat.Normalize(layerTurn * Across[b]);
                    turns[b] = reading.Weight >= 1 ? layerTurn : HandTrack.Blend(turns[b], layerTurn, reading.Weight);
                }
            }
            return turned;
        }

        // Where the layer's states move the held thing from the game's place: each layer's state's "held" keys blended into
        // the one it fades into by the fade, then over what the layers under it gave by its weight, as Evaluate blends a
        // hand's turns (a state without them counts as no move). False where none of them moves it.
        private static bool EvaluateHeld(HandTrack track, ReadOnlySpan<LayerReading> readings, out Vec shift, out Quat turn)
        {
            shift = Vec.Zero;
            turn = Quat.Identity;
            var moved = false;
            foreach (var reading in readings)
            {
                if (reading.Weight <= 0) continue;
                var current = track.Find(reading.State);
                var next = reading.Fade > 0 ? track.Find(reading.Next) : null;
                Vec layerShift = Vec.Zero, nextShift = Vec.Zero;
                Quat layerTurn = Quat.Identity, nextTurn = Quat.Identity;
                var hasCurrent = current != null && HandTrack.SampleHeld(current, reading.Time, out layerShift, out layerTurn);
                var hasNext = next != null && HandTrack.SampleHeld(next, reading.NextTime, out nextShift, out nextTurn);
                if (!hasCurrent && !hasNext)
                {
                    if (!moved) continue;
                    shift *= 1 - reading.Weight;
                    turn = HandTrack.Blend(turn, Quat.Identity, reading.Weight);
                    continue;
                }
                if (reading.Fade > 0)
                {
                    layerShift = Vec.Lerp(layerShift, nextShift, reading.Fade);
                    layerTurn = HandTrack.Blend(layerTurn, nextTurn, reading.Fade);
                }
                shift = reading.Weight >= 1 ? layerShift : Vec.Lerp(shift, layerShift, reading.Weight);
                turn = reading.Weight >= 1 ? layerTurn : HandTrack.Blend(turn, layerTurn, reading.Weight);
                moved = true;
            }
            return moved;
        }

        // The held thing moved from where the game had it by the states' "held" keys: turned about the carrying wrist and
        // shifted, both along that hand's axes as the game posed it (read before its arm is turned).
        private static void MoveHeld(Hand hand, ref Vec at, ref Quat turn)
        {
            var m = LocalToWorld(hand.Native[2]);
            var wrist = new Vec(m.m03, m.m13, m.m23);
            var axes = Rotation(m);
            var spin = Quat.Normalize(axes * _heldTurn * Quat.Conjugate(axes));
            at = wrist + Vec.Transform(at - wrist, spin) + Vec.Transform(_heldShift, axes);
            turn = Quat.Normalize(spin * turn);
        }

        // The turns on top of the game's pose. Finger bones are read and written where turned, and given back the game's
        // pose where no longer turned if nothing wrote them since; the arm's bones are read as the game posed them (put back
        // after the last frame's draw) and, on the hand that carries the held thing, it is put back where the game had it,
        // or where the states' "held" keys move it from there.
        private static void Write(Hand hand, Quat[] turns, uint turned, bool carries)
        {
            // The rig's first touch in the frame, timed apart: it waits for any of the game's own jobs still working the
            // player's hierarchy.
            if (_touch < 0)
            {
                var touching = Stopwatch.GetTimestamp();
                LocalRotation(hand.Native[2]);
                _touch = Stopwatch.GetTimestamp() - touching;
            }
            for (var b = ArmBones; b < Bones; b++)
            {
                var bone = hand.Native[b];
                if (bone == IntPtr.Zero) continue;
                if ((turned >> b & 1) == 0)
                {
                    hand.Applied[b] = Quat.Identity;
                    if (!hand.Wrote[b]) continue;
                    hand.Wrote[b] = false;
                    if (Same(LocalRotation(bone), hand.Written[b])) SetLocalRotation(bone, hand.Game[b]);
                    continue;
                }
                var now = LocalRotation(bone);
                if (!hand.Wrote[b] || !Same(now, hand.Written[b])) hand.Game[b] = now;
                var q = Quat.Normalize(hand.Game[b] * turns[b]);
                SetLocalRotation(bone, q);
                hand.Written[b] = q;
                hand.Wrote[b] = true;
                hand.Applied[b] = turns[b];
            }
            for (var b = 0; b < ArmBones; b++) hand.Applied[b] = (turned >> b & 1) != 0 ? turns[b] : Quat.Identity;
            var moves = carries && _heldMoved;
            if ((turned & 7) == 0 && !moves) return;
            if (carries)
            {
                var m = LocalToWorld(_mountObject);
                var heldAt = new Vec(m.m03, m.m13, m.m23);
                var heldTurn = Rotation(m);
                if (!_mountWritten)
                {
                    _mountPosition = LocalPosition(_mountObject);
                    _mountRotation = LocalRotation(_mountObject);
                }
                if (moves) MoveHeld(hand, ref heldAt, ref heldTurn);
                Arm(hand, turns, turned);
                SetPositionAndRotation(_mountObject, heldAt, heldTurn);
                _mountWritten = true;
            }
            else Arm(hand, turns, turned);
            StartPutBack();
        }

        private static void Arm(Hand hand, Quat[] turns, uint turned)
        {
            for (var b = 0; b < ArmBones; b++)
            {
                var bone = hand.Native[b];
                if ((turned >> b & 1) == 0 || bone == IntPtr.Zero) continue;
                hand.Game[b] = LocalRotation(bone);
                var q = Quat.Normalize(hand.Game[b] * turns[b]);
                SetLocalRotation(bone, q);
                hand.Written[b] = q;
                hand.ArmWritten |= 1 << b;
            }
        }

        // Back to the game's pose once the main camera has drawn. Before a frame's layer, for a frame the camera did not
        // draw, only a bone still holding what was written: one the animator has posed since keeps its new pose.
        private static void PutBack(Hand hand, bool drawn)
        {
            if (hand == null || hand.ArmWritten == 0) return;
            for (var b = 0; b < ArmBones; b++)
            {
                var bone = hand.Native[b];
                if ((hand.ArmWritten >> b & 1) == 0 || bone == IntPtr.Zero || !Live(hand.Bones[b])) continue;
                if (drawn || Same(LocalRotation(bone), hand.Written[b])) SetLocalRotation(bone, hand.Game[b]);
            }
            hand.ArmWritten = 0;
        }

        private static void PutBackAll(bool drawn = false)
        {
            PutBack(_right, drawn);
            PutBack(_left, drawn);
            PutBackProps();
            if (!_mountWritten) return;
            _mountWritten = false;
            if (!Live(_mount)) return;
            SetLocalPosition(_mountObject, _mountPosition);
            SetLocalRotation(_mountObject, _mountRotation);
        }

        // Every bone written goes back to the game's pose where it still holds what was written.
        private static void Release(Hand hand)
        {
            if (hand == null) return;
            PutBack(hand, false);
            for (var b = ArmBones; b < Bones; b++)
            {
                hand.Applied[b] = Quat.Identity;
                if (!hand.Wrote[b]) continue;
                hand.Wrote[b] = false;
                if (Live(hand.Bones[b]) && Same(LocalRotation(hand.Native[b]), hand.Written[b])) SetLocalRotation(hand.Native[b], hand.Game[b]);
            }
        }

        private static void ReleaseAll()
        {
            try
            {
                PutBackAll();
                Release(_right);
                Release(_left);
            }
            catch (Exception)
            {
                // A rig destroyed with the world.
            }
        }

        // When a track starts, not in the frame's layer, as adding the callback combines delegates in the game's runtime,
        // which allocates on its heap; from the layer only if the main camera was not there yet. The callback is converted
        // for the game's runtime once, not each time a track starts: a conversion makes a native delegate and its
        // trampoline.
        private static void StartPutBack()
        {
            if (_puttingBack) return;
            var camera = LocalPlayer.MainCam;
            if (!Live(camera)) return;
            _camera = camera;
            _endCamera ??= (Action<ScriptableRenderContext, Camera>)EndCamera;
            RenderPipelineManager.add_endCameraRendering(_endCamera);
            _puttingBack = true;
        }

        private static void StopPutBack()
        {
            if (!_puttingBack) return;
            RenderPipelineManager.remove_endCameraRendering(_endCamera);
            _puttingBack = false;
        }

        private static void EndCamera(ScriptableRenderContext context, Camera camera)
        {
            // A photo's renders keep the arms until the frame's own draw.
            if (camera is null || _camera is null || camera.Pointer != _camera.Pointer || PhotoMode.Capturing) return;
            try { PutBackAll(true); }
            catch (Exception error)
            {
                if (!_putBackFailed) RuntimeEntryPoint.LogSource?.LogWarning("The hand layer's arm stays on until the next frame: " + error);
                _putBackFailed = true;
            }
        }

        /// <summary>
        /// Under a loading screen: the player's hands looked up, the layer's code compiled and each of its engine calls
        /// run once, so the first frame something is held costs what any other does. False until the hands are there;
        /// true once they are, or once looking failed (the first frame looks again).
        /// </summary>
        public static bool Warm()
        {
            if (!_compiled)
            {
                _compiled = true;
                Compile(typeof(HandAnimation));
                Compile(typeof(HandTrack));
                Engine(out _);
            }
            try
            {
                if (!Bound()) return false;
                if (_engine) Rehearse();
                return true;
            }
            catch (Exception)
            {
                return true;
            }
        }

        // Every engine call the layer makes, once a process on the player's own rig, writing back what it read, and the
        // put-back callback converted for the game's runtime: left to play, their first runs took up to half a
        // millisecond and some hundreds of kilobytes in the layer's first frame after a load and its first parameter read.
        private static void Rehearse()
        {
            if (_rehearsed) return;
            _rehearsed = true;
            var animator = _animatorObject;
            StateInfo(animator, 0, CurrentState);
            StateInfo(animator, 0, NextState);
            InTransition(animator, 0);
            TransitionTime(animator, 0);
            LayerWeight(animator, 0);
            foreach (var parameter in _animator.parameters)
                if (parameter.type == AnimatorControllerParameterType.Float)
                {
                    Parameter(animator, parameter.nameHash);
                    break;
                }
            var wrist = (_right ?? _left).Native[2];
            SetLocalRotation(wrist, LocalRotation(wrist));
            SetLocalPosition(wrist, LocalPosition(wrist));
            var m = LocalToWorld(wrist);
            SetPositionAndRotation(wrist, new Vec(m.m03, m.m13, m.m23), Rotation(m));
            if (PropEngine()) SetLocalScale(wrist, LocalScale(wrist));
            FrameCount();
            _endCamera ??= (Action<ScriptableRenderContext, Camera>)EndCamera;
        }

        private static void Compile(Type type)
        {
            const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;
            foreach (var method in type.GetMethods(All))
            {
                if (method.IsAbstract || method.ContainsGenericParameters) continue;
                try { RuntimeHelpers.PrepareMethod(method.MethodHandle); }
                catch (Exception) { }
            }
            foreach (var nested in type.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
                if (!nested.ContainsGenericParameters) Compile(nested);
        }

        // The game's arm limbs give each arm's bones; each wrist's fingers are found by name. Looked up again once the rig
        // is gone with its world (its animator and wrists destroyed), and only then: the player's own statics are not read
        // every frame.
        private static bool Bound()
        {
            if (Live(_animator) && Alive(_right) && Alive(_left) && (_right != null || _left != null)) return true;
            var controller = LocalPlayer.IkTargetsController;
            if (controller == null || !controller) return false;
            ReleaseAll();
            var animator = LocalPlayer.Animator;
            _animator = Live(animator) ? animator : null;
            _animatorObject = _animator != null ? _animator.Pointer : IntPtr.Zero;
            var right = controller._rightHandLimb?.solver;
            var left = controller._leftHandLimb?.solver;
            _right = Find(right?.bone1?.transform, right?.bone2?.transform, right?.bone3?.transform, HandSide.Right, "RightHand");
            _left = Find(left?.bone1?.transform, left?.bone2?.transform, left?.bone3?.transform, HandSide.Left, "LeftHand");
            foreach (var played in Playing) Attach(played);
            return _animator != null && (_right != null || _left != null);
        }

        // This thread's cycles to a stopwatch tick, from a few short spins (the most any spin ran, as one the thread was
        // taken off its core in reads low): a slow frame's cycles say how much of it the thread really ran.
        private static double CyclesPerTick()
        {
            var most = 0.0;
            for (var i = 0; i < 3; i++)
            {
                var cycles = ThreadCycles();
                var started = Stopwatch.GetTimestamp();
                var until = started + Stopwatch.Frequency / 4000;
                long now;
                while ((now = Stopwatch.GetTimestamp()) < until) { }
                most = Math.Max(most, (ThreadCycles() - cycles) / (double)(now - started));
            }
            return most;
        }

        // A played track on this rig: the hand its held thing hangs under and what it hangs from just under that wrist, and
        // the animator layers its states are on, found by the names the track gives them, lowest first.
        private static void Attach(Played played)
        {
            var held = played.Held;
            played.Carrier = !Live(held) ? null : _right != null && held.IsChildOf(_right.Bones[2]) ? _right : _left != null && held.IsChildOf(_left.Bones[2]) ? _left : null;
            played.Mount = played.Carrier != null ? MountOf(held, played.Carrier.Bones[2]) : null;
            var layers = new List<int>(played.Track.Layers.Length);
            for (var i = 0; _animator != null && i < _animator.layerCount; i++)
                if (Array.IndexOf(played.Track.Layers, _animator.GetLayerName(i)) >= 0) layers.Add(i);
            played.Layers = layers.ToArray();
            FindParts(played);
        }

        private static bool Alive(Hand hand) => hand == null || Live(hand.Bones[2]);

        private static Hand Find(Transform upper, Transform fore, Transform wrist, HandSide side, string prefix)
        {
            if (!Live(wrist)) return null;
            var hand = new Hand { Side = side, Prefix = prefix };
            hand.Bones[0] = Live(upper) ? upper : null;
            hand.Bones[1] = Live(fore) ? fore : null;
            hand.Bones[2] = wrist;
            for (var f = 0; f < Digits.Length; f++)
            {
                var parent = wrist;
                for (var i = 0; i < 3 && parent != null; i++)
                {
                    var bone = parent.Find(prefix + Digits[f] + (i + 1));
                    hand.Bones[ArmBones + f * 3 + i] = bone;
                    parent = bone;
                }
            }
            for (var b = 0; b < Bones; b++)
            {
                hand.Native[b] = hand.Bones[b] != null ? hand.Bones[b].Pointer : IntPtr.Zero;
                hand.Applied[b] = Quat.Identity;
            }
            return hand;
        }

        // The transform a held thing hangs from just under the wrist that carries it.
        private static Transform MountOf(Transform held, Transform wrist)
        {
            var at = held;
            for (var parent = at.parent; parent != null; parent = at.parent)
            {
                if (parent.Pointer == wrist.Pointer) return at;
                at = parent;
            }
            return null;
        }

        private static bool Same(Quat a, Quat b)
            => Math.Abs(a.X - b.X) < 2e-5f && Math.Abs(a.Y - b.Y) < 2e-5f && Math.Abs(a.Z - b.Z) < 2e-5f && Math.Abs(a.W - b.W) < 2e-5f;

        // A matrix's turn, its columns taken unscaled.
        private static Quat Rotation(Matrix4x4 m)
        {
            Vec x = Vec.Normalize(new Vec(m.m00, m.m10, m.m20)), y = Vec.Normalize(new Vec(m.m01, m.m11, m.m21)), z = Vec.Normalize(new Vec(m.m02, m.m12, m.m22));
            float m00 = x.X, m10 = x.Y, m20 = x.Z, m01 = y.X, m11 = y.Y, m21 = y.Z, m02 = z.X, m12 = z.Y, m22 = z.Z;
            var trace = m00 + m11 + m22;
            if (trace > 0)
            {
                var s = MathF.Sqrt(trace + 1) * 2;
                return new Quat((m21 - m12) / s, (m02 - m20) / s, (m10 - m01) / s, s / 4);
            }
            if (m00 > m11 && m00 > m22)
            {
                var s = MathF.Sqrt(1 + m00 - m11 - m22) * 2;
                return new Quat(s / 4, (m01 + m10) / s, (m02 + m20) / s, (m21 - m12) / s);
            }
            if (m11 > m22)
            {
                var s = MathF.Sqrt(1 + m11 - m00 - m22) * 2;
                return new Quat((m01 + m10) / s, s / 4, (m12 + m21) / s, (m02 - m20) / s);
            }
            var t = MathF.Sqrt(1 + m22 - m00 - m11) * 2;
            return new Quat((m02 + m20) / t, (m12 + m21) / t, t / 4, (m10 - m01) / t);
        }

        /// <summary>
        /// For a trace: what the layer read of each animator layer this frame, into <paramref name="into"/>; how many it
        /// read. Nothing while it is not playing or has not run yet this frame.
        /// </summary>
        public static int ReadLayers(Span<LayerReading> into)
        {
            if (Playing.Count == 0 || LastFrame != Time.frameCount) return 0;
            var count = Math.Min(_read, into.Length);
            _readings.AsSpan(0, count).CopyTo(into);
            return count;
        }

        /// <summary>For a trace: the turns the layer put on one hand's bones last frame, claims taken off (<see cref="HandTrack.Bones"/>).</summary>
        public static bool TryRead(HandSide side, Span<Quat> into)
        {
            var hand = side == HandSide.Right ? _right : _left;
            if (hand == null || into.Length < Bones) return false;
            hand.Applied.AsSpan().CopyTo(into);
            return true;
        }

        /// <summary>The name a track gives a state, or none.</summary>
        public static string StateName(HandTrack track, int state) => track?.Find(state)?.Name ?? "";

        /// <summary>What is playing and what each hand did last frame, for a status line.</summary>
        public static string Describe()
        {
            var text = new StringBuilder();
            text.Append("hand layer ").Append(_faulted ? "stopped after a fault" : _enabled ? "on" : "off")
                .Append(string.Format(CultureInfo.InvariantCulture, ", last frame {0:0.000} ms", LastMilliseconds))
                .Append(_rehearsed ? "" : ", its engine calls not yet run under a loading screen");
            if (_frames > 0)
                text.Append(string.Format(CultureInfo.InvariantCulture, "; {0} frame(s) since last asked, {1:0.0000} ms a frame, the longest {2:0.000} ms, {3} B allocated, {4} over {5} ms", _frames,
                    Milliseconds(_spent) / _frames, Milliseconds(_longest), _allocated, _slowFrames, SlowMilliseconds));
            for (var i = Math.Max(0, _slowFrames - Slows.Length); i < _slowFrames; i++)
            {
                var slow = Slows[i % Slows.Length];
                text.Append(string.Format(CultureInfo.InvariantCulture,
                    "\n  slow frame {0}: {1:0.000} ms, the thread ran {2:0.000} of it, the runtime's collections paused {3:0.000}; putting back {4:0.000}, reading {5:0.000}, sampling {6:0.000}, writing {7:0.000} (its first touch of the rig {8:0.000})",
                    slow.Frame, slow.Milliseconds, slow.Ran, slow.Paused, slow.PutBack, slow.Read, slow.Sample, slow.Write, slow.Touch));
            }
            _spent = _longest = _allocated = 0;
            _frames = _slowFrames = 0;
            if (Playing.Count == 0) return text.Append(", nothing held").ToString();
            var played = Playing[^1];
            text.Append(", playing ").Append(played.Id).Append(" (").Append(played.Track.StateCount).Append(" state(s) and ").Append(played.Track.FadeCount).Append(" crossfade(s) on layer(s) ")
                .Append(string.Join(", ", played.Track.Layers)).Append(')');
            if (played.Carrier != null) text.Append(", carried by ").Append(played.Carrier.Prefix);
            if (Live(played.Mount)) text.Append(" from ").Append(played.Mount.name);
            if (_heldMoved)
                text.Append(string.Format(CultureInfo.InvariantCulture, ", moved {0:0} mm and {1:0.0} deg from the game's place", _heldShift.Length() * 1000,
                    2 * MathF.Acos(Math.Min(Math.Abs(_heldTurn.W), 1)) * 180 / MathF.PI));
            DescribeProps(text, played);
            for (var i = 0; i < _read; i++)
            {
                var r = _readings[i];
                text.Append(string.Format(CultureInfo.InvariantCulture, "\n  layer {0} weight {1:0.00}: {2} at {3:0.000}", r.Layer, r.Weight, Named(played.Track, r.State), r.Time));
                Describe(text, played.Track.Find(r.State), r.Parameters);
                if (r.Fade > 0)
                {
                    text.Append(string.Format(CultureInfo.InvariantCulture, ", fading {0:0.00} into {1} at {2:0.000}", r.Fade, Named(played.Track, r.Next), r.NextTime));
                    Describe(text, played.Track.Find(r.Next), r.NextParameters);
                }
            }
            foreach (var hand in new[] { _right, _left })
            {
                if (hand == null) continue;
                float most = 0;
                var mostAt = -1;
                var count = 0;
                for (var b = 0; b < Bones; b++)
                {
                    var angle = 2 * MathF.Acos(Math.Min(Math.Abs(hand.Applied[b].W), 1)) * 180 / MathF.PI;
                    if (angle > .005f) count++;
                    if (angle <= most) continue;
                    most = angle;
                    mostAt = b;
                }
                text.Append("\n  ").Append(hand.Prefix).Append(string.Format(CultureInfo.InvariantCulture, ": {0} bone(s) turned, most {1:0.00} deg", count, most));
                if (mostAt >= 0) text.Append(" (").Append(BoneName(mostAt)).Append(')');
                // Where to frame a view of the grip: the palm's middle, as drawn.
                var knuckle = hand.Bones[ArmBones + 2 * 3];
                if (Live(knuckle))
                {
                    var palm = Vector3.Lerp(hand.Bones[2].position, knuckle.position, .6f);
                    text.Append(string.Format(CultureInfo.InvariantCulture, ", palm at {0:0.000} {1:0.000} {2:0.000}", palm.x, palm.y, palm.z));
                }
                if (hand.Claimed > 0) text.Append(string.Format(CultureInfo.InvariantCulture, ", claimed {0:0.00}", hand.Claimed));
                var missing = 0;
                foreach (var bone in hand.Bones)
                    if (bone is null) missing++;
                if (missing > 0) text.Append(", ").Append(missing).Append(" bone(s) not found");
            }
            return text.ToString();
        }

        // The parameters a state's keys run over, as read.
        private static void Describe(StringBuilder text, HandTrack.State state, Vec2 at)
        {
            for (var i = 0; state != null && i < state.Parameters.Length; i++)
                text.Append(string.Format(CultureInfo.InvariantCulture, " {0} {1:0.###}", state.Parameters[i], i == 0 ? at.X : at.Y));
        }

        private static string Named(HandTrack track, int state)
        {
            var name = StateName(track, state);
            return name.Length > 0 ? name : "state " + state.ToString(CultureInfo.InvariantCulture) + " (no keys)";
        }

        private static string BoneName(int b) => b switch
        {
            0 => "upper arm",
            1 => "forearm",
            2 => "hand",
            _ => Digits[(b - ArmBones) / 3] + ((b - ArmBones) % 3 + 1),
        };
    }
}
