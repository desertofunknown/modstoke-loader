// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Text;
using Il2CppInterop.Runtime;
using Modstoke.Loader;
using UnityEngine;
using Quat = System.Numerics.Quaternion;
using Vec = System.Numerics.Vector3;

namespace Modstoke.Sons
{
    // What the hands carry that a track places (HandTrack.Props): a round taken from the pouch and pushed into the gun's
    // port rides the hand that holds it, as the track's keys put it against the hand bone the layer has just posed, or lies
    // on the held item (a bolt laid on the crossbow's rail, against the object the prop is "on"), or is hidden, by the
    // state and its time like the hands themselves. It goes back to its own pose once the main camera has
    // drawn, so a part of the game's (a round the weapon's animation carries) is where its animation left it in the
    // game's update, and a part of a mod's that rests at no size stays unseen whenever the track does not show it.
    public static unsafe partial class HandAnimation
    {
        // How often a missing part is looked for again, in frames.
        private const int LookEvery = 30;

        private struct PropRest
        {
            internal Transform Part;
            internal IntPtr Object;
            internal Vec Position, Scale;
            internal Quat Rotation;
        }

        private static delegate* unmanaged<IntPtr, Vec*, void> _getLocalScale, _setLocalScale;
        // 0 not looked for, 1 the engine has the scale calls, -1 it lacks one (props stay as the game has them).
        private static int _propEngine;
        // The parts placed or hidden this frame and the local pose each had, to put back: a revolver's speedloader, its
        // rounds and the six the gun's animation carries among them.
        private static readonly PropRest[] Rests = new PropRest[16];
        private static int _rests;

        private static bool PropEngine()
        {
            if (_propEngine == 0)
            {
                var get = IL2CPP.il2cpp_resolve_icall("UnityEngine.Transform::get_localScale_Injected");
                var set = IL2CPP.il2cpp_resolve_icall("UnityEngine.Transform::set_localScale_Injected");
                _getLocalScale = (delegate* unmanaged<IntPtr, Vec*, void>)get;
                _setLocalScale = (delegate* unmanaged<IntPtr, Vec*, void>)set;
                _propEngine = get != IntPtr.Zero && set != IntPtr.Zero ? 1 : -1;
                if (_propEngine < 0) RuntimeEntryPoint.LogSource?.LogWarning("The engine has no Transform scale calls: what a hand track carries stays as the game has it.");
            }
            return _propEngine > 0;
        }

        private static Vec LocalScale(IntPtr transform)
        {
            Vec s;
            _getLocalScale(transform, &s);
            return s;
        }

        private static void SetLocalScale(IntPtr transform, Vec s) => _setLocalScale(transform, &s);

        // After both hands and the held thing are written: each prop where the state that carries most of its layer's
        // blend keys it, the later layer over the earlier.
        private static void PlaceProps(Played played, ReadOnlySpan<LayerReading> readings)
        {
            if (!PropEngine()) return;
            var track = played.Track;
            var props = track.Props;
            if (played.Parts.Length != props.Length) FindParts(played);
            for (var i = 0; i < props.Length; i++)
            {
                played.Shown[i] = -1;
                var part = played.Parts[i];
                if (!Live(part))
                {
                    var frame = FrameCount();
                    if (frame < played.LookAt) continue;
                    played.LookAt = frame + LookEvery;
                    FindParts(played);
                    part = played.Parts[i];
                    if (!Live(part)) continue;
                }
                var kind = -1;
                HandTrack.PropSample sample = default;
                foreach (var reading in readings)
                {
                    if (reading.Weight < .5f) continue;
                    // In a crossfade the state it goes into keys the prop once the fade is past half, or from its start where
                    // the state it leaves has no keys for it (a reload's slide held shut from the idle's last frame).
                    var sampled = -1;
                    HandTrack.PropSample s = default;
                    if (reading.Fade < .5f && track.Find(reading.State) is { } state) sampled = HandTrack.SampleProp(state, i, reading.Time, out s);
                    if (sampled < 0 && reading.Fade > 0 && track.Find(reading.Next) is { } into) sampled = HandTrack.SampleProp(into, i, reading.NextTime, out s);
                    if (sampled < 0) continue;
                    kind = sampled;
                    sample = s;
                }
                played.Shown[i] = kind;
                if (kind is < 0 or HandTrack.PropAsGame) continue;
                Vec at = default;
                var turn = Quat.Identity;
                if (kind != HandTrack.PropHidden)
                {
                    if (!Where(played, i, sample.Kind, sample.At, sample.Turn, out at, out turn)) continue;
                    if (sample.Toward > 0 && Where(played, i, sample.NextKind, sample.NextAt, sample.NextTurn, out var nextAt, out var nextTurn))
                    {
                        at = Vec.Lerp(at, nextAt, sample.Toward);
                        turn = HandTrack.Blend(turn, nextTurn, sample.Toward);
                    }
                }
                var rest = Keep(part);
                if (rest < 0) continue;
                var target = Rests[rest].Object;
                if (kind == HandTrack.PropHidden)
                {
                    SetLocalScale(target, Vec.Zero);
                    continue;
                }
                SetPositionAndRotation(target, at, Quat.Normalize(turn));
                var scale = Rests[rest].Scale;
                if (scale.X == 0 && scale.Y == 0 && scale.Z == 0) SetLocalScale(target, new Vec(props[i].Scale));
            }
            if (_rests > 0) StartPutBack();
        }

        // Where a placed key puts a prop in the world: against its hand's bone, or on the held item's object it is laid on.
        private static bool Where(Played played, int prop, byte kind, Vec at, Quat turn, out Vec position, out Quat rotation)
        {
            position = default;
            rotation = Quat.Identity;
            IntPtr frame;
            if (kind == HandTrack.PropLaid)
            {
                var on = prop < played.Ons.Length ? played.Ons[prop] : null;
                if (!Live(on)) return false;
                frame = on.Pointer;
            }
            else
            {
                var hand = played.Track.Props[prop].Side == 0 ? _right : _left;
                if (hand == null || hand.Native[2] == IntPtr.Zero) return false;
                frame = hand.Native[2];
            }
            var m = LocalToWorld(frame);
            var frameTurn = Rotation(m);
            position = new Vec(m.m03, m.m13, m.m23) + Vec.Transform(at, frameTurn);
            rotation = frameTurn * turn;
            return true;
        }

        // A part's pose before the layer first moves it this frame; -1 when too many are moved already.
        private static int Keep(Transform part)
        {
            var target = part.Pointer;
            for (var r = 0; r < _rests; r++)
                if (Rests[r].Object == target) return r;
            if (_rests == Rests.Length) return -1;
            Rests[_rests] = new PropRest { Part = part, Object = target, Position = LocalPosition(target), Rotation = LocalRotation(target), Scale = LocalScale(target) };
            return _rests++;
        }

        private static void PutBackProps()
        {
            for (var r = 0; r < _rests; r++)
            {
                ref var rest = ref Rests[r];
                if (Live(rest.Part))
                {
                    SetLocalPosition(rest.Object, rest.Position);
                    SetLocalRotation(rest.Object, rest.Rotation);
                    SetLocalScale(rest.Object, rest.Scale);
                }
                rest = default;
            }
            _rests = 0;
        }

        // Each prop's part under the held item, by name, where it is not found yet.
        private static void FindParts(Played played)
        {
            var props = played.Track.Props;
            if (played.Parts.Length != props.Length)
            {
                played.Parts = new Transform[props.Length];
                played.Ons = new Transform[props.Length];
                played.Shown = new int[props.Length];
            }
            if (props.Length == 0 || !Live(played.Held)) return;
            for (var i = 0; i < props.Length; i++)
            {
                if (!Live(played.Parts[i])) played.Parts[i] = Descendant(played.Held, props[i].Part);
                if (props[i].On.Length > 0 && !Live(played.Ons[i])) played.Ons[i] = Descendant(played.Held, props[i].On);
            }
        }

        private static Transform Descendant(Transform under, string name)
        {
            for (var i = 0; i < under.childCount; i++)
            {
                var child = under.GetChild(i);
                if (child.name == name) return child;
                if (Descendant(child, name) is { } found) return found;
            }
            return null;
        }

        // The props of the track playing, as the last frame left them, for the status line.
        private static void DescribeProps(StringBuilder text, Played played)
        {
            var props = played.Track.Props;
            for (var i = 0; i < props.Length; i++)
            {
                var found = i < played.Parts.Length && Live(played.Parts[i]);
                var shown = i < played.Shown.Length ? played.Shown[i] : -1;
                var on = props[i].On;
                text.Append("\n  prop ").Append(props[i].Name).Append(" (").Append(props[i].Part).Append(", ").Append(props[i].Side == 0 ? "right" : "left").Append(" hand")
                    .Append(on.Length > 0 ? ", laid on " + on : "").Append("): ")
                    .Append(_propEngine < 0 ? "the engine has no scale calls" : !found ? "not found under the held item"
                        : on.Length > 0 && !(i < played.Ons.Length && Live(played.Ons[i])) ? on + " not found under the held item" : shown switch
                    {
                        HandTrack.PropHidden => "hidden",
                        HandTrack.PropPlaced => "in the hand",
                        HandTrack.PropLaid => "laid on " + on,
                        HandTrack.PropAsGame => "as the game has it",
                        _ => "not keyed now",
                    });
            }
        }
    }
}
