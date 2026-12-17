// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using Modstoke.Loader;
using UnityEngine;

namespace Modstoke.Sons.Combat
{
    /// <summary>Where a hand has the held gun's action, a pump's forend or a bolt, in the order a cycle runs.</summary>
    public enum ActionStroke : byte
    {
        /// <summary>At rest: the forend forward, the bolt home with its handle down.</summary>
        Closed,
        /// <summary>A bolt's handle turned up, the bolt not yet drawn.</summary>
        Lifted,
        /// <summary>Running back.</summary>
        Opening,
        /// <summary>At the back of its travel.</summary>
        Opened,
        /// <summary>On its way forward.</summary>
        Closing,
        /// <summary>A bolt home with its handle still up.</summary>
        Forward,
    }

    /// <summary>A stroke of the local player's hand working the held gun's action.</summary>
    /// <param name="Bolt">A bolt, worked by the trigger hand; otherwise a pump's forend, in the other hand.</param>
    /// <param name="Seconds">How long the way there took: back for <see cref="ActionStroke.Opened"/>, forward for
    /// <see cref="ActionStroke.Forward"/> and <see cref="ActionStroke.Closed"/>; 0 for the others.</param>
    public readonly record struct WeaponAction(int ItemId, ActionStroke Stroke, bool Bolt, float Seconds);

    public static partial class WeaponHandling
    {
        // The parts of the game's guns a hand works, the pump gun's forend and the rifle's bolt, and the receivers whose z
        // runs to the muzzle, best first. Replacement art keeps the game's parts and moves them with the game, so the
        // motion reads the same on every gun.
        private static readonly string[] ActionParts = { "ShotgunMagpulMesh", "RifleBolt" };
        private static readonly string[] ActionReceivers = { "ShotgunBodyMesh", "Rifle 1", "Rifle" };

        // In the part's parent's space, the rig's metres (the game draws its guns 1.56 times life; its forend runs 116 mm,
        // the 870's and 590's 64 as reworked, its bolt 62 after a shot and 74 on a reload, the MK22's 105), and degrees.
        // The game's hand eases the part off its rest and twitches it before a hip rack, lets it bounce back after, and
        // moves it in steps every other frame, so the strokes go by the way covered rather than by speed: running back
        // once past OpenShare of the last full stroke (Leave past where a reload held it), at the back where it stops
        // gaining (under Plateau metres a second) or turns, Reverse short of the furthest on its way forward, and home
        // inside HomeShare of the way it came or Home, the game easing it the rest. A bolt's handle is up past Lift.
        // A stroke short of Stroke is no rack.
        private const float Leave = .008f, Home = .006f, Lift = 10, Stroke = .03f, Settle = .0005f, Plateau = .03f, Reverse = .004f,
            OpenShare = .45f, HomeShare = .3f, FirstStroke = .064f;

        private static Action<WeaponAction> _actionWorked;
        private static Transform _actionPart;
        private static Vector3 _actionRest, _actionBack;
        private static Quaternion _actionRestTurn;
        private static bool _actionBolt;
        private static float _actionTravel, _actionPeak, _actionLow, _actionFull = FirstStroke, _strokeStart;

        /// <summary>
        /// Raised as the local player's hand works the held gun's action, a pump's forend or a bolt, as the game's animation
        /// moves it: after a shot and through a reload. Handlers must be quick.
        /// </summary>
        public static event Action<WeaponAction> ActionWorked
        {
            add => _actionWorked += value;
            remove => _actionWorked -= value;
        }

        /// <summary>Where the held gun's action is now; <see cref="ActionStroke.Closed"/> with none in hand.</summary>
        public static ActionStroke HeldAction { get; private set; }

        // With the gun's components as it comes into the hand. Its rest is the pose it comes out in: no draw works it.
        private static void FindAction(GameObject held)
        {
            _actionPart = null;
            HeldAction = ActionStroke.Closed;
            if (!Alive(held)) return;
            Transform part = null, receiver = null;
            var rank = ActionReceivers.Length;
            foreach (var child in held.GetComponentsInChildren<Transform>(true))
            {
                var name = child.name;
                var at = Array.IndexOf(ActionReceivers, name);
                if (at >= 0 && at < rank) (receiver, rank) = (child, at);
                else if (part == null && Array.IndexOf(ActionParts, name) >= 0) part = child;
            }
            var parent = part != null ? part.parent : null;
            if (receiver == null || !Alive(parent)) return;
            _actionPart = part;
            _actionBolt = part.name == ActionParts[1];
            _actionRest = part.localPosition;
            _actionRestTurn = part.localRotation;
            _actionBack = -parent.InverseTransformDirection(receiver.forward).normalized;
            _actionTravel = 0;
            _actionFull = FirstStroke;
        }

        // Each frame with a worked part in hand, from the pose the last frame's animation left it in.
        private static void ReadAction()
        {
            var part = _actionPart;
            if (part is null) return;
            if (!Alive(part))
            {
                _actionPart = null;
                HeldAction = ActionStroke.Closed;
                return;
            }
            var dt = Time.deltaTime;
            if (!(dt > 0)) return;
            var travel = Vector3.Dot(part.localPosition - _actionRest, _actionBack);
            var turn = Angle(part.localRotation, _actionRestTurn);
            var speed = (travel - _actionTravel) / dt;
            _actionTravel = travel;
            var lifted = turn > Lift;
            var openAt = Math.Max(Leave, OpenShare * _actionFull);
            switch (HeldAction)
            {
                case ActionStroke.Closed when lifted:
                    Worked(ActionStroke.Lifted);
                    break;
                case ActionStroke.Closed or ActionStroke.Lifted when travel > openAt:
                    Open(travel);
                    break;
                case ActionStroke.Lifted when !lifted:
                    Worked(ActionStroke.Closed);
                    break;
                case ActionStroke.Opening:
                    _actionPeak = Math.Max(_actionPeak, travel);
                    if (_actionPeak >= Stroke && (travel < _actionPeak - Settle || speed < Plateau)) Worked(ActionStroke.Opened);
                    // A twitch, or the game putting it back at once: no stroke.
                    else if (travel < Home) HeldAction = lifted ? ActionStroke.Lifted : ActionStroke.Closed;
                    break;
                case ActionStroke.Opened:
                    _actionPeak = Math.Max(_actionPeak, travel);
                    if (travel < _actionPeak - Reverse)
                    {
                        (_actionFull, _actionLow) = (_actionPeak, travel);
                        Worked(ActionStroke.Closing);
                    }
                    break;
                case ActionStroke.Closing or ActionStroke.Forward:
                    _actionLow = Math.Min(_actionLow, travel);
                    if (HeldAction == ActionStroke.Closing && travel < Math.Max(Home, HomeShare * _actionPeak))
                        Worked(lifted ? ActionStroke.Forward : ActionStroke.Closed);
                    else if (HeldAction == ActionStroke.Forward && !lifted) Worked(ActionStroke.Closed);
                    // Back again before it got home: a reload holds the forend part way and racks it from there.
                    else if (travel > _actionLow + Leave) Open(travel);
                    break;
            }
        }

        private static void Open(float travel)
        {
            _actionPeak = travel;
            Worked(ActionStroke.Opening);
        }

        private static void Worked(ActionStroke stroke)
        {
            var now = Time.time;
            var seconds = stroke is ActionStroke.Opened or ActionStroke.Forward || stroke == ActionStroke.Closed && HeldAction != ActionStroke.Lifted
                ? now - _strokeStart : 0;
            if (stroke is ActionStroke.Opening or ActionStroke.Closing) _strokeStart = now;
            HeldAction = stroke;
            Modding.Dispatch("WeaponHandling.ActionWorked", _actionWorked, new WeaponAction(_itemId, stroke, _actionBolt, seconds));
        }

        // Degrees between two rotations, whichever way round.
        private static float Angle(Quaternion a, Quaternion b)
        {
            var dot = Math.Min(Math.Abs(a.x * b.x + a.y * b.y + a.z * b.z + a.w * b.w), 1);
            return 2 * MathF.Acos(dot) * Mathf.Rad2Deg;
        }
    }
}
