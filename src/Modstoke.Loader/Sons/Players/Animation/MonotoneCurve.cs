// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using Quat = System.Numerics.Quaternion;
using Vec = System.Numerics.Vector3;

namespace Modstoke.Sons
{
    /// <summary>
    /// The curve the baked poses of a parameter grid are played on between their points: Steffen's monotone cubic (1990)
    /// through the four samples about a value, on a number or on each axis of a turn's rotation vector about the nearer
    /// of the middle two. It meets every sample, runs smoothly through it where a straight blend bends at each one, and
    /// never overshoots where the samples turn or level off (the shotgun aim's hand holds still to level, then rolls; the
    /// game clamps its look pitch looking down), where a Catmull-Rom curve does.
    /// </summary>
    /// <remarks>
    /// Measured on the 590 (11-29), each grid point left out and found from the rest: the game's own hand over its aim's
    /// look pitch 1.7 degrees off on average against a straight blend's 4.7, the aim poses 9.0 mm against 10.3. Played
    /// on a sweep of the view, the baked hand slips on the stock 10.8 mm at worst against 16.1.
    /// </remarks>
    internal static class MonotoneCurve
    {
        /// <summary>
        /// A number t of the way between the second and third of four samples at x0..x3 (ascending; an end sample
        /// repeated where the grid ends, whose slope is then the step's own).
        /// </summary>
        internal static float Along(float x0, float x1, float x2, float x3, float y0, float y1, float y2, float y3, float t) =>
            Curve(x0, x1, x2, x3, y0, y1, y2, y3, t, false);

        /// <summary>
        /// As <see cref="Along(float, float, float, float, float, float, float, float, float)"/>, but keeping a bend at a
        /// sample: where one step beside it is more than <see cref="BendRatio"/> times as steep as the other, either way,
        /// each side leaves the sample along its own step, as a pose the game blends over a look parameter does at the
        /// blend's thresholds. Steffen's slope there is none, which rounds the bend off over the whole step beyond it.
        /// </summary>
        /// <remarks>
        /// The compound bow's aim (12-03) falls steeply into level and hardly rises past it: traced 5 degrees up, between
        /// its views at level and 15 up, Steffen's curve drew the peep 4.2 mm under the eye, this 0.6 mm over (a straight
        /// blend 0.75 under, but up to 1.0 mm off at other pitches). Each inner pose of every shipped aim left out and
        /// found from the rest: 3.47 mm and 0.143 degrees off on average with either, the same worst.
        /// </remarks>
        internal static float AlongBends(float x0, float x1, float x2, float x3, float y0, float y1, float y2, float y3, float t) =>
            Curve(x0, x1, x2, x3, y0, y1, y2, y3, t, true);

        /// <summary>
        /// A turn t of the way between the second and third of four, on each axis of their rotation vectors about the
        /// second. A neighbour more than about 170 degrees from it, whose vector would take the long way round, is left
        /// out, and that end's slope is the step's own.
        /// </summary>
        internal static Quat Along(float x0, float x1, float x2, float x3, Quat q0, Quat q1, Quat q2, Quat q3, float t) =>
            Turn(x0, x1, x2, x3, q0, q1, q2, q3, t, false);

        /// <summary>The same keeping bends, on each axis as <see cref="AlongBends"/> keeps them.</summary>
        internal static Quat AlongBends(float x0, float x1, float x2, float x3, Quat q0, Quat q1, Quat q2, Quat q3, float t) =>
            Turn(x0, x1, x2, x3, q0, q1, q2, q3, t, true);

        // How much steeper one step beside a sample is than the other where it is a bend: the bow's is 53 times, and up to
        // 24 the shipped aims came out as with Steffen's alone.
        internal const float BendRatio = 24;

        private static float Curve(float x0, float x1, float x2, float x3, float y0, float y1, float y2, float y3, float t, bool bends)
        {
            var h = x2 - x1;
            var step = (y2 - y1) / h;
            var m1 = x1 > x0 ? Slope((y1 - y0) / (x1 - x0), x1 - x0, step, h, bends, step) : step;
            var m2 = x3 > x2 ? Slope(step, h, (y3 - y2) / (x3 - x2), x3 - x2, bends, step) : step;
            var t2 = t * t;
            var t3 = t2 * t;
            return (2 * t3 - 3 * t2 + 1) * y1 + (t3 - 2 * t2 + t) * h * m1 + (3 * t2 - 2 * t3) * y2 + (t3 - t2) * h * m2;
        }

        private static Quat Turn(float x0, float x1, float x2, float x3, Quat q0, Quat q1, Quat q2, Quat q3, float t, bool bends)
        {
            var back = Quat.Conjugate(q1);
            Vec v0 = RotationVector(back * q0), v2 = RotationVector(back * q2), v3 = RotationVector(back * q3);
            if (v0.LengthSquared() > 9) x0 = x1;
            if (v3.LengthSquared() > 9) x3 = x2;
            var v = new Vec(Curve(x0, x1, x2, x3, v0.X, 0, v2.X, v3.X, t, bends), Curve(x0, x1, x2, x3, v0.Y, 0, v2.Y, v3.Y, t, bends),
                Curve(x0, x1, x2, x3, v0.Z, 0, v2.Z, v3.Z, t, bends));
            return Quat.Normalize(q1 * FromRotationVector(v));
        }

        // Steffen's slope at a sample between a step before and one after (their slopes and widths): the three-point
        // slope, held to no more than twice either step's own, and none where the samples turn or one step is level. With
        // bends kept, a sample one step beside is far steeper than the other at is left along the step being drawn (own).
        private static float Slope(float before, float width, float after, float next, bool bends, float own)
        {
            if (bends && Math.Max(MathF.Abs(before), MathF.Abs(after)) > BendRatio * Math.Min(MathF.Abs(before), MathF.Abs(after))) return own;
            var through = (before * next + after * width) / (width + next);
            return (MathF.Sign(before) + MathF.Sign(after)) * MathF.Min(MathF.Min(MathF.Abs(before), MathF.Abs(after)), MathF.Abs(through) / 2);
        }

        /// <summary>A turn as its rotation vector (axis by angle, radians), the short way round.</summary>
        internal static Vec RotationVector(Quat q)
        {
            if (q.W < 0) q = -q;
            var s = MathF.Sqrt(q.X * q.X + q.Y * q.Y + q.Z * q.Z);
            var k = s < 1e-7f ? 2 : 2 * MathF.Atan2(s, q.W) / s;
            return new Vec(q.X * k, q.Y * k, q.Z * k);
        }

        /// <summary>The turn a rotation vector stands for.</summary>
        internal static Quat FromRotationVector(Vec v)
        {
            var angle = v.Length();
            if (angle < 1e-7f) return Quat.Normalize(new Quat(v.X / 2, v.Y / 2, v.Z / 2, 1));
            var k = MathF.Sin(angle / 2) / angle;
            return new Quat(v.X * k, v.Y * k, v.Z * k, MathF.Cos(angle / 2));
        }
    }
}
