// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using Ballistics;
using UnityEngine;
using Vec = System.Numerics.Vector3;

namespace Modstoke.Sons.Combat
{
    public static partial class WeaponHandling
    {
        // A developer's check of where shots go: each shot's bullets followed through the game's own flight (its
        // BulletHandler's records) to where they cross the plane square to the view at the range, against where the sights'
        // line of sight met that plane as the shot left, and the view's centre. Nothing here runs in play.
        private sealed class ShotRecording
        {
            private readonly float _range, _until;
            private readonly int _item = _itemId;
            private readonly StringBuilder _rows = new("shot,t,aiming,weight,sent_along_sights,game_to_sent_deg,first_speed,max_speed,drop_mm,followed,bullets,"
                + "right_mm,up_mm,spread_mm,view_right_mm,view_up_mm,leaving_speed,reach_m\n");
            private readonly StringBuilder _summary = new();
            private readonly Action<WeaponShot> _fired;
            // Our bullets as last read and as read now: place, velocity, whether each has crossed the plane yet, and its speed
            // when first read.
            private List<(Vec Position, Vec Velocity, bool Crossed, float Speed)> _last = new(), _now = new();
            // Each crossing against the sights' point, and that bullet's speed when first read.
            private readonly List<(float Right, float Up, float Speed)> _crossings = new();
            // The shot so far, and how many bullets were first read since it fired, their speeds then summed, and how far
            // ahead of the eye along the view any got: a shot that never crosses the plane (an arrow in the ground short of
            // it) still shows the speed it left at and where it came down.
            private int _shot, _followed;
            private float _leaving, _reach;
            // The shot's bullet speed and fall by the range as the weapon had them when it fired.
            private float _firedAt, _turned, _weight, _bulletSpeed, _drop;
            private bool _aiming, _sent;
            private Vec _eye, _forward, _right, _up, _aimPoint;

            internal ShotRecording(float range, float seconds)
            {
                _range = range;
                _until = Time.unscaledTime + seconds;
                _fired = Fired;
                ShotFired += _fired;
            }

            // In the shot's own fire, once the game has launched it: whether the hook sent it this frame, and where to.
            private void Fired(WeaponShot shot)
            {
                Close();
                if (!Alive(_view) || !Alive(_constraintTransform)) return;
                var view = Rotation(_view);
                _eye = Position(_view);
                (_forward, _right, _up) = (Forward(view), Vec.Transform(Vec.UnitX, view), Vec.Transform(Vec.UnitY, view));
                _sent = _sentFrame == FrameCount();
                _aimPoint = _sent ? _sightFrom + _sightAlong * (_range - Vec.Dot(_sightFrom - _eye, _sightAlong)) : _eye + _forward * _range;
                var sent = Vec.Normalize(Forward(Rotation(_constraintTransform)));
                _turned = MathF.Acos(Math.Clamp(Vec.Dot(Vec.Normalize(_gameShot), sent), -1, 1)) * 180 / MathF.PI;
                (_aiming, _weight, _firedAt) = (shot.Aiming, _aimWeight, Time.time);
                _bulletSpeed = Alive(_weapon) && _weapon.bulletInfo != null ? _weapon.bulletInfo.maxSpeed : 0;
                _drop = _aim != null && Alive(_weapon) ? Drop(_aim, _range) : 0;
                _shot++;
            }

            // Each frame: our bullets matched to last frame's, and each crossing of the followed shot's plane found between
            // the two reads. A bullet is the one whose line of flight it lies on, where that one was or further along, however
            // far the game moved it since; one on no such line is new and not yet across. An older shot's bullet out ahead of
            // a new one never stands in for it, and is itself already past the plane or never reaches it.
            internal void Track()
            {
                if (Time.unscaledTime > _until)
                {
                    Finish();
                    return;
                }
                var handler = BulletHandler._instance;
                if (_shot == 0 || handler == null || handler.Bullets == null || !Alive(_weapon)) return;
                var list = handler.Bullets;
                var weapon = _weapon.Pointer;
                _now.Clear();
                for (var i = 0; i < list.Count; i++)
                {
                    var bullet = list[i];
                    if (bullet.weapon == null || bullet.weapon.Pointer != weapon) continue;
                    var position = Numerics(bullet.position);
                    var velocity = Numerics(bullet.velocity);
                    var best = -1;
                    var nearest = float.MaxValue;
                    for (var j = 0; j < _last.Count; j++)
                    {
                        var (before, along, _, _) = _last[j];
                        var moved = position - before;
                        var flown = along.LengthSquared() > 1 ? Vec.Dot(moved, Vec.Normalize(along)) : 0;
                        var aside = MathF.Sqrt(Math.Max(0, moved.LengthSquared() - flown * flown));
                        if (flown >= -.05f && aside <= .05f + flown * .01f && aside < nearest) (nearest, best) = (aside, j);
                    }
                    var past = Vec.Dot(position - _eye, _forward) - _range;
                    var crossed = past >= 0;
                    var speed = velocity.Length();
                    _reach = Math.Max(_reach, past + _range);
                    if (best < 0)
                    {
                        _followed++;
                        _leaving += speed;
                    }
                    else
                    {
                        var (before, _, done, first) = _last[best];
                        speed = first;
                        var gap = Vec.Dot(before - _eye, _forward) - _range;
                        if (!done && gap < 0 && past >= 0)
                        {
                            var crossing = Vec.Lerp(before, position, -gap / (past - gap)) - _aimPoint;
                            _crossings.Add((Vec.Dot(crossing, _right), Vec.Dot(crossing, _up), first));
                        }
                        crossed |= done;
                    }
                    _now.Add((position, velocity, crossed, speed));
                }
                (_last, _now) = (_now, _last);
            }

            // The shot followed so far as a row: its bullets' mean crossing against the sights' point, their spread about it,
            // and the mean against the view's centre.
            private void Close()
            {
                if (_shot == 0) return;
                var c = CultureInfo.InvariantCulture;
                float right = 0, up = 0, spread = 0, speed = 0;
                foreach (var crossing in _crossings)
                {
                    right += crossing.Right;
                    up += crossing.Up;
                    speed += crossing.Speed;
                }
                var n = Math.Max(1, _crossings.Count);
                (right, up, speed) = (right / n, up / n, speed / n);
                foreach (var (r, u, _) in _crossings) spread = Math.Max(spread, MathF.Sqrt((r - right) * (r - right) + (u - up) * (u - up)));
                var centre = _aimPoint - (_eye + _forward * _range);
                var leaving = _leaving / Math.Max(1, _followed);
                _rows.Append(string.Format(c, "{0},{1:0.000},{2},{3:0.00},{4},{5:0.000},{6:0.0},{7:0.0},{8:0.0},{9},{10},{11:0.0},{12:0.0},{13:0.0},{14:0.0},{15:0.0},{16:0.0},{17:0.00}\n",
                    _shot, _firedAt, _aiming ? 1 : 0, _weight, _sent ? 1 : 0, _turned, speed, _bulletSpeed, _drop * 1000, _followed,
                    _crossings.Count, right * 1000, up * 1000, spread * 1000, (right + Vec.Dot(centre, _right)) * 1000, (up + Vec.Dot(centre, _up)) * 1000,
                    leaving, _reach));
                _summary.Append(string.Format(c, "; shot {0} {1}{2}: {3} bullet(s) crossed {4:0.#} m {5:0.0} mm right, {6:0.0} mm up of the sights' point",
                    _shot, _aiming ? "aimed" : "from the hip", _sent ? ", sent along the sights" : ", the game's own line", _crossings.Count, _range, right * 1000, up * 1000))
                    .Append(_crossings.Count == 0 && _followed > 0 ? string.Format(c, " (left at {0:0.0} m/s, got {1:0.0} m ahead)", leaving, _reach) : "");
                _crossings.Clear();
                (_followed, _leaving, _reach) = (0, 0, 0);
            }

            internal void Finish()
            {
                Close();
                ShotFired -= _fired;
                _shots = null;
                var path = AimFile("shots-" + _item + "-" + DateTime.Now.ToString("HHmmss", CultureInfo.InvariantCulture) + ".csv");
                File.WriteAllText(path, _rows.ToString());
                EndRecording("followed item " + _item + "'s shots to " + _range.ToString("0.#", CultureInfo.InvariantCulture) + " m" + _summary + "; written to " + path);
            }
        }
    }
}
