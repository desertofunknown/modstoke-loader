// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using UnityEngine;
using Vec = System.Numerics.Vector3;

namespace Modstoke.Sons.Combat;

// Where on a player a round struck. A player's damage nodes are one body capsule on another player's copy (and that capsule
// with two leg capsules on the player's own body), all named Body at the game's multiplier 1, so the node says nothing about
// the zone. The round's path does: it runs on from where it met the capsule, about 0.4 m out from the spine, and the first limb
// of the copy's own animated skeleton it enters is the zone, so a crouched, turned or aiming player is read as the shooter
// sees them. A round that enters no limb takes the zone of one it passed within a few centimetres of (clothes, gear, the
// copy's pose drifting a little from the victim's own); one that crosses the capsule clear of every limb keeps the game's
// damage.
//
// The game's player rig is generic, not humanoid: its third-person body (PlayerAnimator, avatar playerTactiRenderRigAvatar)
// names its bones Hips, Spine1, Neck, Head, LeftArm, LeftUpLeg and so on. A humanoid rig, should a mod give players one, is
// read through its avatar.
internal static class PlayerBodyZones
{
    private const int CacheLimit = 64;
    // How far back along the path the round is followed from where it met the capsule, and how far on; past the far side of
    // the capsule nothing of the body is left.
    private const float Before = .05f, Through = .9f;
    // How close a round that entered no limb must pass one to count as striking it.
    private const float Slack = .04f;
    private const float Tiny = 1e-8f;

    // A limb as a capsule round the line between two bones, its ends drawn in from the bones where the flesh stops short of
    // them (the torso's top at the base of the neck, the head between its bone and the crown).
    private readonly record struct Limb(DamageZone Zone, Transform From, Transform To, float Radius, float Reach = 0, float StartIn = 0, float EndIn = 0);

    private static readonly Dictionary<int, Limb[]> Bodies = new();

    // One impact asks two or three times (its multiplier, its confirm, a trace): the last answer is kept.
    private static int _lastBody;
    private static Vector3 _lastPoint, _lastPath;
    private static DamageZone _lastZone;

    /// <summary>
    /// The zone a round entered on the player under <paramref name="root"/>: <paramref name="point"/> is where it met the body,
    /// <paramref name="path"/> its velocity there (zero when unknown: the point's own nearest limb). Unknown without a skeleton
    /// or when the round entered no limb.
    /// </summary>
    internal static DamageZone At(Component root, Vector3 point, Vector3 path)
    {
        if (root is null || root.WasCollected || !root) return DamageZone.Unknown;
        var body = root.GetInstanceID();
        if (body == _lastBody && point == _lastPoint && path == _lastPath) return _lastZone;
        _lastZone = Classify(Of(root, body), V(point), V(path));
        (_lastBody, _lastPoint, _lastPath) = (body, point, path);
        return _lastZone;
    }

    internal static void Clear()
    {
        Bodies.Clear();
        _lastBody = 0;
    }

    private static DamageZone Classify(Limb[] limbs, Vec point, Vec velocity)
    {
        if (limbs == null) return DamageZone.Unknown;
        var known = velocity.LengthSquared() > Tiny;
        var path = known ? Vec.Normalize(velocity) : Vec.Zero;
        var from = point - path * Before;
        var to = point + path * Through;
        DamageZone best = DamageZone.Unknown, near = DamageZone.Unknown;
        var first = float.MaxValue;
        var nearest = Slack;
        foreach (var limb in limbs)
        {
            if (!TryEnds(limb, out var a, out var b)) continue;
            var distance = Closest(from, to, a, b, out var along);
            if (distance > limb.Radius)
            {
                if (distance - limb.Radius > nearest) continue;
                nearest = distance - limb.Radius;
                near = limb.Zone;
                continue;
            }
            // Where along its path the round goes in; with no path, how deep the point lies in the limb, in its radii, so a
            // thin limb (the neck, a forearm) isn't drowned by the torso beside it.
            var entry = known ? along * (Before + Through) - MathF.Sqrt(limb.Radius * limb.Radius - distance * distance) : distance / limb.Radius;
            if (entry >= first) continue;
            first = entry;
            best = limb.Zone;
        }
        return best != DamageZone.Unknown ? best : near;
    }

    // The closest approach of the round's path p1-q1 to a limb's line p2-q2 (Ericson, Real-Time Collision Detection 5.1.9);
    // s is how far along the path it comes, 0 to 1.
    private static float Closest(Vec p1, Vec q1, Vec p2, Vec q2, out float s)
    {
        var d1 = q1 - p1;
        var d2 = q2 - p2;
        var r = p1 - p2;
        var a = Vec.Dot(d1, d1);
        var e = Vec.Dot(d2, d2);
        var f = Vec.Dot(d2, r);
        float t;
        if (a <= Tiny)
        {
            s = 0;
            t = e <= Tiny ? 0 : Math.Clamp(f / e, 0, 1);
        }
        else
        {
            var c = Vec.Dot(d1, r);
            if (e <= Tiny)
            {
                t = 0;
                s = Math.Clamp(-c / a, 0, 1);
            }
            else
            {
                var b = Vec.Dot(d1, d2);
                var denominator = a * e - b * b;
                s = denominator > Tiny ? Math.Clamp((b * f - c * e) / denominator, 0, 1) : 0;
                t = (b * s + f) / e;
                if (t < 0)
                {
                    t = 0;
                    s = Math.Clamp(-c / a, 0, 1);
                }
                else if (t > 1)
                {
                    t = 1;
                    s = Math.Clamp((b - c) / a, 0, 1);
                }
            }
        }
        return Vec.Distance(p1 + d1 * s, p2 + d2 * t);
    }

    private static Limb[] Of(Component root, int key)
    {
        if (Bodies.TryGetValue(key, out var limbs) && Alive(limbs)) return limbs;
        if (Bodies.Count >= CacheLimit) Bodies.Clear();
        limbs = Build(Body(root, out var human));
        limbs ??= human is null ? null : Build(bone => human.GetBoneTransform(bone));
        Bodies[key] = limbs;
        return limbs;
    }

    // A player carries other rigs too (menu buttons, the inventory's dolls, the first-person arms): only the third-person
    // body's counts.
    private static Animator Body(Component root, out Animator human)
    {
        human = null;
        Animator body = null;
        var animators = root.GetComponentsInChildren<Animator>(true);
        if (animators == null) return null;
        foreach (var animator in animators)
        {
            if (animator is null || animator.WasCollected || !animator) continue;
            if (animator.isHuman) human ??= animator;
            var avatar = animator.avatar;
            if (avatar is not null && !avatar.WasCollected && avatar && avatar.name.Contains("TactiRenderRig", StringComparison.Ordinal))
                body ??= animator;
        }
        return body;
    }

    private static Limb[] Build(Animator body)
    {
        if (body is null) return null;
        var named = new Dictionary<string, Transform>(StringComparer.Ordinal);
        var transforms = body.GetComponentsInChildren<Transform>(true);
        if (transforms != null)
            foreach (var transform in transforms)
                if (transform is not null && !transform.WasCollected && transform) named.TryAdd(transform.name, transform);
        return Build(bone => named.TryGetValue(Generic(bone), out var found) ? found : null);
    }

    private static string Generic(HumanBodyBones bone) => bone switch
    {
        HumanBodyBones.Head => "Head",
        HumanBodyBones.Neck => "Neck",
        HumanBodyBones.Chest => "Spine1",
        HumanBodyBones.Spine => "Spine",
        HumanBodyBones.Hips => "Hips",
        HumanBodyBones.LeftUpperArm => "LeftArm",
        HumanBodyBones.LeftLowerArm => "LeftForeArm",
        HumanBodyBones.LeftHand => "LeftHand",
        HumanBodyBones.RightUpperArm => "RightArm",
        HumanBodyBones.RightLowerArm => "RightForeArm",
        HumanBodyBones.RightHand => "RightHand",
        HumanBodyBones.LeftUpperLeg => "LeftUpLeg",
        HumanBodyBones.LeftLowerLeg => "LeftLeg",
        HumanBodyBones.LeftFoot => "LeftFoot",
        HumanBodyBones.RightUpperLeg => "RightUpLeg",
        HumanBodyBones.RightLowerLeg => "RightLeg",
        HumanBodyBones.RightFoot => "RightFoot",
        _ => ""
    };

    // The head runs on past its bone, the skull's base, to the crown; the torso splits at the chest bone, the bottom of the rib
    // cage, and stops at the base of the neck.
    private static Limb[] Build(Func<HumanBodyBones, Transform> find)
    {
        var head = find(HumanBodyBones.Head);
        var neck = find(HumanBodyBones.Neck);
        var chest = find(HumanBodyBones.Chest) ?? find(HumanBodyBones.Spine);
        var hips = find(HumanBodyBones.Hips);
        if (head is null || chest is null || hips is null) return null;
        var limbs = new List<Limb>
        {
            new(DamageZone.Head, head, null, .11f, Reach: .22f, StartIn: .11f, EndIn: .11f),
            new(DamageZone.UpperTorso, chest, neck ?? head, .16f, EndIn: .16f),
            new(DamageZone.LowerTorso, hips, chest, .16f)
        };
        if (neck is not null) limbs.Add(new(DamageZone.Neck, neck, head, .06f));
        void Pair(DamageZone zone, HumanBodyBones from, HumanBodyBones to, float radius)
        {
            var a = find(from);
            var b = find(to);
            if (a is not null && b is not null) limbs.Add(new(zone, a, b, radius));
        }
        Pair(DamageZone.Arm, HumanBodyBones.LeftUpperArm, HumanBodyBones.LeftLowerArm, .065f);
        Pair(DamageZone.Arm, HumanBodyBones.LeftLowerArm, HumanBodyBones.LeftHand, .05f);
        Pair(DamageZone.Arm, HumanBodyBones.RightUpperArm, HumanBodyBones.RightLowerArm, .065f);
        Pair(DamageZone.Arm, HumanBodyBones.RightLowerArm, HumanBodyBones.RightHand, .05f);
        Pair(DamageZone.Leg, HumanBodyBones.LeftUpperLeg, HumanBodyBones.LeftLowerLeg, .085f);
        Pair(DamageZone.Leg, HumanBodyBones.LeftLowerLeg, HumanBodyBones.LeftFoot, .06f);
        Pair(DamageZone.Leg, HumanBodyBones.RightUpperLeg, HumanBodyBones.RightLowerLeg, .085f);
        Pair(DamageZone.Leg, HumanBodyBones.RightLowerLeg, HumanBodyBones.RightFoot, .06f);
        return limbs.ToArray();
    }

    // The head has no bone above it: it runs from its bone away from the neck, as far as its reach.
    private static bool TryEnds(in Limb limb, out Vec a, out Vec b)
    {
        a = b = default;
        if (limb.From is null || limb.From.WasCollected || !limb.From) return false;
        a = V(limb.From.position);
        if (limb.To is not null)
        {
            if (limb.To.WasCollected || !limb.To) return false;
            b = V(limb.To.position);
        }
        else
        {
            var parent = limb.From.parent;
            var up = parent is not null && !parent.WasCollected && parent ? a - V(parent.position) : Vec.UnitY;
            b = a + (up.LengthSquared() > Tiny ? Vec.Normalize(up) : Vec.UnitY) * limb.Reach;
        }
        if (limb.StartIn <= 0 && limb.EndIn <= 0) return true;
        var length = Vec.Distance(a, b);
        if (length <= Tiny) return true;
        var along = (b - a) / length;
        var start = MathF.Min(limb.StartIn, length / 2);
        var end = MathF.Min(limb.EndIn, length - start);
        (a, b) = (a + along * start, b - along * end);
        return true;
    }

    private static bool Alive(Limb[] limbs)
    {
        if (limbs == null) return false;
        var head = limbs[0].From;
        return head is not null && !head.WasCollected && head;
    }

    private static Vec V(Vector3 value) => new(value.x, value.y, value.z);

    // For the console: each limb this machine finds on a player body and its height above the feet, then where level rounds
    // fired at the body from in front and from the side, at each height, would be read as entering.
    internal static void Describe(StringBuilder text, string name, Component root)
    {
        text.Append(name).Append(": ");
        if (root is null || root.WasCollected || !root)
        {
            text.Append("gone\n");
            return;
        }
        var limbs = Of(root, root.GetInstanceID());
        if (limbs == null)
        {
            text.Append("no body skeleton found, so its hits keep the game's damage\n");
            var animators = root.GetComponentsInChildren<Animator>(true);
            if (animators != null)
                foreach (var animator in animators)
                    if (animator is not null && !animator.WasCollected && animator)
                        text.Append("  animator ").Append(animator.name).Append(animator.isHuman ? " humanoid" : " generic")
                            .Append(animator.avatar is { WasCollected: false } avatar && avatar ? " avatar " + avatar.name : " no avatar").Append('\n');
            return;
        }
        var body = root.transform;
        var feet = body.position.y;
        text.Append(limbs.Length).Append(" limbs\n");
        foreach (var limb in limbs)
        {
            if (!TryEnds(limb, out var a, out var b)) continue;
            text.Append("  ").Append(limb.Zone).Append(' ').Append(limb.From.name).Append(" > ").Append(limb.To is null ? "crown" : limb.To.name)
                .Append(", ").Append(F(MathF.Min(a.Y, b.Y) - limb.Radius - feet)).Append(" to ").Append(F(MathF.Max(a.Y, b.Y) + limb.Radius - feet))
                .Append(" m up, ").Append(F(limb.Radius)).Append(" m round\n");
        }
        var forward = V(body.forward);
        var right = V(body.right);
        var foot = V(body.position);
        foreach (var height in new[] { .3f, .6f, .85f, 1f, 1.15f, 1.3f, 1.45f, 1.55f, 1.62f, 1.7f, 1.8f, 1.9f })
        {
            var middle = foot + Vec.UnitY * height;
            text.Append("  ").Append(F(height)).Append(" m: front ")
                .Append(Classify(limbs, middle + forward * .41f, -forward))
                .Append(", 0.2 m off centre ").Append(Classify(limbs, middle + forward * .41f + right * .2f, -forward))
                .Append(", side ").Append(Classify(limbs, middle + right * .41f, -right))
                .Append(", from above ").Append(Classify(limbs, middle + forward * .41f, Vec.Normalize(Vec.UnitY * -.5f - forward)))
                .Append('\n');
        }
    }

    private static string F(float value) => value.ToString("0.00", CultureInfo.InvariantCulture);
}
