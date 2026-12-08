// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using TheForest.Utils;
using UnityEngine;

namespace Modstoke.Sons.Combat
{
    // The look channel. LocalPlayer.CamRotator carries pitch and MainRotator yaw (read in game: the camera's range is
    // (135, 0) and the body's (0, 999)). On each, x is pitch with down positive and y is yaw with right positive. An
    // offset goes on both the target and the follow angles, so the view takes it at once and the game's own smoothing
    // of the player's input is left as it was.
    public static partial class WeaponHandling
    {
        // A frame's change in the look past this is the game moving the view itself (a seat, a respawn, a cutscene), or a
        // flick; it is dropped like a close instead of being read as the player's pull.
        private const float JumpDegrees = 30f;

        private static SimpleMouseRotator _pitch, _yaw;
        private static bool _sampled;
        // The rotators' target angles at this frame's sample, and what the channel has added since.
        private static float _samplePitch, _sampleYaw, _appliedPitch, _appliedYaw;
        private static Vector2 _residual, _sway;
        // After a close or a jump, the owner's next sway offset is taken as already in the view.
        private static bool _swayRebase;

        /// <summary>
        /// True while look offsets reach the view: a ranged weapon in hand, the world view with the game's own controls,
        /// no photo mode, and look rotators that are not locked. When it goes false the residual is dropped, and the sway
        /// is left in the view as it is; the next sway offset carries on from there without a step.
        /// </summary>
        public static bool LookOpen { get; private set; }

        /// <summary>Degrees up and right of kick still to give back; the player's own pull the other way uses it up.</summary>
        public static Vector2 Residual => _residual;

        /// <summary>The sway offset in the view now, degrees up and right.</summary>
        public static Vector2 Sway => _sway;

        /// <summary>The player's own turning this frame, degrees per second up and right, without the channel's offsets.</summary>
        public static Vector2 LookRate { get; private set; }

        private static void ResolveLook()
        {
            var pitch = LocalPlayer._CamRotator_k__BackingField;
            var yaw = LocalPlayer._MainRotator_k__BackingField;
            if (Same(pitch, _pitch) && Same(yaw, _yaw)) return;
            _pitch = Alive(pitch) ? pitch : null;
            _yaw = Alive(yaw) ? yaw : null;
            CloseLook();
        }

        // Once a frame before mods update: whatever moved the target angles besides the channel is the player's input.
        private static void SampleLook()
        {
            var open = Held.IsHeld && Alive(_pitch) && Alive(_yaw) && !_pitch.lockRotation && !_yaw.lockRotation
                && Time.deltaTime > 0 && !PhotoMode.Active && !GameControlsOff();
            if (!open)
            {
                CloseLook();
                return;
            }
            var pitch = _pitch._targetAngles.x;
            var yaw = _yaw._targetAngles.y;
            LookRate = default;
            if (_sampled)
            {
                var up = _samplePitch + _appliedPitch - pitch;
                var right = Mathf.DeltaAngle(_sampleYaw + _appliedYaw, yaw);
                if (Math.Abs(up) > JumpDegrees || Math.Abs(right) > JumpDegrees) ForgetLook();
                else
                {
                    _residual = new Vector2(Consume(_residual.x, up), Consume(_residual.y, right));
                    LookRate = new Vector2(up, right) / Time.deltaTime;
                }
            }
            _samplePitch = pitch;
            _sampleYaw = yaw;
            _appliedPitch = _appliedYaw = 0;
            _sampled = true;
            LookOpen = true;
        }

        // A pull against the residual uses it up; a pull the same way leaves it.
        private static float Consume(float residual, float input)
        {
            if (residual > 0 && input < 0) return Math.Max(0, residual + input);
            if (residual < 0 && input > 0) return Math.Min(0, residual + input);
            return residual;
        }

        private static void CloseLook()
        {
            LookOpen = false;
            _sampled = false;
            LookRate = default;
            ForgetLook();
        }

        // Leaves the view where it is: nothing is given back. The game may have set the angles outright meanwhile, so
        // taking the sway back out could step the view as much as putting it in again; the next offset is the new base.
        private static void ForgetLook()
        {
            _residual = default;
            _swayRebase = true;
        }

        internal static Vector2 Kick(Vector2 degrees, float recoverable)
        {
            var applied = Turn(degrees);
            _residual += applied * Mathf.Clamp01(recoverable);
            return applied;
        }

        internal static Vector2 Recover(Vector2 degrees)
        {
            var applied = Turn(new Vector2(Toward(_residual.x, degrees.x), Toward(_residual.y, degrees.y)));
            _residual += applied;
            return applied;
        }

        private static float Toward(float residual, float amount)
            => float.IsFinite(amount) ? -Math.Sign(residual) * Math.Min(Math.Abs(residual), Math.Abs(amount)) : 0;

        internal static void SetSway(Vector2 offset)
        {
            if (!LookOpen || !float.IsFinite(offset.x) || !float.IsFinite(offset.y)) return;
            if (_swayRebase)
            {
                _swayRebase = false;
                _sway = offset;
                return;
            }
            _sway += Turn(offset - _sway);
        }

        // Degrees up and right onto the rotators. Pitch stops at the camera's limit, which the rotator would otherwise
        // clamp on its next update: a kick past it would be lost there and its recovery would land below the aim.
        private static Vector2 Turn(Vector2 degrees)
        {
            if (!LookOpen || !float.IsFinite(degrees.x) || !float.IsFinite(degrees.y)) return default;
            var down = 0f;
            if (degrees.x != 0)
            {
                var x = _pitch._targetAngles.x;
                var limit = _pitch._rotationRange.x * .5f;
                down = Mathf.Clamp(x - degrees.x, -limit, limit) - x;
                // Already past the limit: never pull it further out, and never push it back on the channel's account.
                if (Math.Sign(down) != -Math.Sign(degrees.x)) down = 0;
                if (down != 0)
                {
                    _pitch.OffsetTargetAngles(down, 0);
                    _pitch.OffsetFollowAngles(down, 0);
                    _appliedPitch += down;
                }
            }
            if (degrees.y != 0)
            {
                _yaw.OffsetTargetAngles(0, degrees.y);
                _yaw.OffsetFollowAngles(0, degrees.y);
                _appliedYaw += degrees.y;
            }
            return new Vector2(-down, degrees.y);
        }

        // Seats and full-screen devices hold the game's input in its Console state.
        private static bool GameControlsOff()
        {
            try { return global::Sons.Input.InputSystem.GetState(InputState.Console); }
            catch (Exception) { return false; }
        }
    }
}
