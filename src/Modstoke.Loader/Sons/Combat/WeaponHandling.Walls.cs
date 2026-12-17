// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Globalization;
using System.Runtime.InteropServices;
using Il2CppInterop.Runtime;
using Modstoke.Loader;
using UnityEngine;
using Quat = System.Numerics.Quaternion;
using Vec = System.Numerics.Vector3;

namespace Modstoke.Sons.Combat
{
    // The held gun giving way at walls: a line from abreast of the eye out along the barrel, read each frame against the
    // solid world, and the gun drawn back and turned about the shoulders by what it would push into. Like the rest of the pose
    // it is on only from the end of animation until the main camera has drawn.
    public static unsafe partial class WeaponHandling
    {
        // The muzzle stays this far off a surface; the gun draws back along itself before it turns, and turns at most this far.
        private const float WallMargin = .04f, MostBack = .07f, MostTuck = 70 * MathF.PI / 180;
        // Into a wall quickly, so the muzzle doesn't show in it; out again more slowly, as a hand would bring it up.
        private const float TuckIn = .05f, TuckOut = .12f, SwingSeconds = .08f;
        // The four lines: along the barrel, and that far above, below and right of it, for the sights, the magazine and the
        // side of the gun.
        private const float ProbeSpread = .025f;
        // Short of these the gun isn't pointing ahead (drawn, put away, turned in a reload) and nothing is read.
        private const float LeastDepth = .15f, LeastAhead = .5f;

        private static bool _pullBack, _wallsBound, _wallTrace, _wallCommand;
        private static string _wallsMissing;
        private static delegate* unmanaged<int*, WallRay*, float, WallHit*, int, int, byte> _raycast;
        private static delegate* unmanaged<int*, void> _defaultScene;
        private static delegate* unmanaged<float> _deltaTime;
        private static IntPtr _wallFor;
        private static int _wallFrame = int.MinValue, _wallCollider, _clipHash;
        // What the last probe read and what the gun does about it: metres past the margin, eased, back, turned (radians).
        private static float _wallRaw, _wallBlocked, _wallBack, _wallAngle, _wallReach, _wallMost, _wallDepth, _wallNextTrace;
        // The shoulder joints the turn goes about, set with the rig.
        private static Transform _leftUpperArm, _rightUpperArm;
        // How a gun leans away from a wall met head on: in across the body and down, as parts of the turn.
        private static float _leanIn = .25f, _leanDown = 1f;
        private static Vec _wallSwing, _wallNormal, _wallFrom, _wallAlong;
        private static float _wallLength;
        // The gun as measured once it is in hand, in the held object's own space: the tip of what it shows along the bore
        // and the bore's direction. A modded gun is often longer than the game's rig it rides, whose muzzle point sits
        // part way down its barrel.
        private static IntPtr _tipFor;
        private static int _tipCheck;
        // What the measure had to go on: the sights and the game's muzzle point both come a few frames after the gun.
        private static bool _tipSighted, _tipOrigin;
        private static WeaponAttachmentHandling _tipFitted;
        private static Vec _tipLocal, _boreLocal;
        private static float _tipBeyond;
        private static string _tipFrom = "";
        // Past this beyond the game's muzzle point a part isn't the gun's: a laser's beam, say.
        private const float FarthestPart = 1.5f;

        /// <summary>
        /// Lets the local player's gun give way where its muzzle would go into the world: a wall, a tree, a rock, a
        /// building's frame. Each frame a ranged weapon is in hand and pointing ahead, four lines from abreast of the eye out
        /// along the barrel to 4 cm past the muzzle (on it, and 2.5 cm above, below and right of it) are read against
        /// terrain, scenery, trees and built structures, never creatures or players, where every pose before it holds the
        /// gun. At the hip the gun draws back along itself first, up to 7 cm (aimed, it keeps its place at the eye), then
        /// the arms turn it from the shoulders away from the surface, as far as keeps the muzzle 4 cm off it and at most 70
        /// degrees: down and a little in to a low ready against a wall ahead, aside off a wall at a slant, and only a little
        /// up off something below, as a gun raised far from the low carry comes up into the face. It eases in over about
        /// 0.05 s and back out over 0.12 s, in game time.
        /// Only what the player sees moves: the shot still leaves on the game's own line, or the sights'. Off until a mod
        /// turns it on; photo mode leaves it out, and it is never on a dedicated server.
        /// </summary>
        public static bool PullBackAtWalls
        {
            get => _pullBack;
            set
            {
                if (_pullBack == value || GameBuild.IsDedicatedServer) return;
                _pullBack = value;
                if (value) StartPresentation();
                else if (_claim == null && Sights.Count == 0 && AddedPoses.Count == 0) StopPresentation();
            }
        }

        /// <summary>
        /// How far the held gun's muzzle reached into the world on the last frame, in metres past the 4 cm it keeps off a
        /// surface, where it would be held without the pull-back; 0 when clear, off or with no gun pointing ahead.
        /// </summary>
        public static float MuzzleBlocked => WallsRead ? _wallRaw : 0;

        /// <summary>How far the gun has given way at a wall, from 0 to 1 of the most it can (drawn back 7 cm at the hip and turned 70 degrees).</summary>
        public static float PulledBack
        {
            get
            {
                if (!WallsRead || _wallBlocked <= 0 || _wallMost <= 0) return 0;
                return Math.Clamp(_wallBlocked / _wallMost, 0, 1);
            }
        }

        // Read on this frame or the last. The frame count is the engine's own call, bound with the first rig, which the first
        // read follows.
        private static bool WallsRead => _wallFrame != int.MinValue && FrameCount() - _wallFrame <= 1;

        // After every other pose: the gun drawn back and turned about the shoulders where they leave it, away from what
        // the muzzle would go into. False while it stands where they left it.
        private static bool TuckAtWalls(Quat view, Vec pivot, ref Quat turn, ref Vec shift)
        {
            if (!_pullBack || !BindWalls() || !Alive(_shotTransform) || !Alive(_view))
            {
                _wallBlocked = 0;
                return false;
            }
            var frame = FrameCount();
            if (_heldPointer != _wallFor || frame - _wallFrame > 2)
            {
                // A gun taken out, or one shown again after a while, starts clear.
                _wallFor = _heldPointer;
                _wallBlocked = 0;
                _wallSwing = default;
            }
            _wallFrame = frame;
            var dt = Math.Clamp(_deltaTime(), 0, .1f);
            // Measured again with another gun, and twice a second for sights, a muzzle point or attachments that came since.
            if (_tipFor != _heldPointer || frame >= _tipCheck)
            {
                _tipCheck = frame + 30;
                if (_tipFor != _heldPointer || Sights.ContainsKey(_heldPointer) != _tipSighted || Alive(_shotOrigin) != _tipOrigin
                    || WeaponAttachments.HeldHandling != _tipFitted)
                    MeasureGun();
            }
            Vec tip, bore;
            if (_tipFrom.Length > 0 && Alive(_heldTransform))
            {
                var held = LocalToWorld(_heldTransform);
                tip = Point(held, _tipLocal);
                bore = new Vec(held.m00 * _boreLocal.X + held.m01 * _boreLocal.Y + held.m02 * _boreLocal.Z,
                    held.m10 * _boreLocal.X + held.m11 * _boreLocal.Y + held.m12 * _boreLocal.Z,
                    held.m20 * _boreLocal.X + held.m21 * _boreLocal.Y + held.m22 * _boreLocal.Z);
            }
            else
            {
                tip = Position(Alive(_shotOrigin) ? _shotOrigin : _shotTransform);
                bore = Forward(Rotation(_shotTransform));
            }
            var muzzle = pivot + Vec.Transform(tip - pivot, turn) + shift;
            var along = Vec.Normalize(Vec.Transform(bore, turn));
            var up = Vec.Transform(Vec.UnitY, view);
            var right = Vec.Transform(Vec.UnitX, view);
            var eye = Position(_view);
            // The arms bring a gun in from the shoulders, as to a ready, so it turns about their middle where the poses
            // before hold them; without them, about the wrist.
            var shoulders = Alive(_leftUpperArm) && Alive(_rightUpperArm)
                ? pivot + Vec.Transform((Position(_leftUpperArm) + Position(_rightUpperArm)) * .5f - pivot, turn) + shift
                : pivot + shift;
            var reach = muzzle - shoulders;
            _wallDepth = Vec.Dot(muzzle - eye, along);
            _wallReach = Math.Max(.08f, Vec.Dot(reach, along));
            var blocked = 0f;
            var normal = Vec.Zero;
            if (_wallDepth > LeastDepth && Vec.Dot(along, Forward(view)) > LeastAhead)
            {
                var from = muzzle - along * _wallDepth;
                var length = _wallDepth + WallMargin;
                int scene;
                _defaultScene(&scene);
                Probe(scene, from, along, length, ref blocked, ref normal);
                Probe(scene, from + up * ProbeSpread, along, length, ref blocked, ref normal);
                Probe(scene, from - up * ProbeSpread, along, length, ref blocked, ref normal);
                Probe(scene, from + right * ProbeSpread, along, length, ref blocked, ref normal);
            }
            _wallRaw = blocked;
            if (blocked > 0)
            {
                _wallNormal = normal;
                // The way the surface leans across the view. Head on it leans no way, and the muzzle goes down and in to a
                // low ready: the game carries a gun low, right under the eye, and raised it would sweep through the view.
                // The squarer the surface, the more it goes that way. Taken square to the barrel, so the whole turn swings it.
                var forward = Forward(view);
                var across = normal - forward * Vec.Dot(normal, forward);
                var swing = across - (up * _leanDown + right * _leanIn) * Math.Max(0, .6f - across.Length());
                // Raised far, a gun carried low comes up into the face, so past a little it goes in instead.
                var rise = Vec.Dot(swing, up);
                if (rise > .3f) swing += (-up - right * .5f) * (rise - .3f);
                swing -= along * Vec.Dot(swing, along);
                if (swing.LengthSquared() < 1e-6f) swing = along * Vec.Dot(up, along) - up;
                swing = swing.LengthSquared() > 1e-6f ? Vec.Normalize(swing) : -up;
                var eased = _wallSwing == default ? swing : Vec.Lerp(_wallSwing, swing, 1 - MathF.Exp(-dt / SwingSeconds));
                _wallSwing = eased.LengthSquared() > 1e-6f ? Vec.Normalize(eased) : swing;
            }
            _wallBlocked += (blocked - _wallBlocked) * (1 - MathF.Exp(-dt / (blocked > _wallBlocked ? TuckIn : TuckOut)));
            if (_wallTrace) TraceWalls();
            if (_wallBlocked < 1e-4f || _wallSwing == default)
            {
                _wallBlocked = _wallBack = _wallAngle = 0;
                return false;
            }
            // Aimed, the gun keeps its place at the eye and only turns: drawn back, the sights would come into the eye.
            _wallBack = Math.Min(_wallBlocked, MostBack * (1 - _aimWeight));
            shift -= along * _wallBack;
            shoulders -= along * _wallBack;
            var rest = _wallBlocked - _wallBack;
            var sideways = _wallSwing - along * Vec.Dot(_wallSwing, along);
            if (sideways.LengthSquared() < 1e-6f)
            {
                _wallAngle = _wallMost = 0;
                return true;
            }
            sideways = Vec.Normalize(sideways);
            // Turned by a, the muzzle comes back along the barrel by ahead × (1 - cos a) + aside × sin a, where ahead and
            // aside are where it stands from the turn's middle along the barrel and the swing: R sin(a - lean) = rest - ahead.
            var ahead = _wallReach;
            var aside = Vec.Dot(reach, sideways);
            var size = MathF.Sqrt(ahead * ahead + aside * aside);
            var lean = MathF.Atan2(ahead, aside);
            _wallMost = MostBack * (1 - _aimWeight) + ahead * (1 - MathF.Cos(MostTuck)) + aside * MathF.Sin(MostTuck);
            _wallAngle = rest > 0 ? Math.Clamp(lean + MathF.Asin(Math.Clamp((rest - ahead) / size, -1, 1)), 0, MostTuck) : 0;
            if (_wallAngle > 0)
            {
                var swingTurn = Quat.CreateFromAxisAngle(Vec.Normalize(Vec.Cross(along, sideways)), _wallAngle);
                shift = shoulders + Vec.Transform(pivot + shift - shoulders, swingTurn) - pivot;
                turn = swingTurn * turn;
            }
            return true;
        }

        // The bore from the sights where the gun has them, else from the game's muzzle point turned as it is; the tip is the
        // farthest any part the gun shows reaches along it past that point. Once per gun, so its look-ups may make garbage.
        private static void MeasureGun()
        {
            _tipFor = _heldPointer;
            _tipFitted = WeaponAttachments.HeldHandling;
            _tipSighted = Sights.ContainsKey(_heldPointer);
            _tipOrigin = Alive(_shotOrigin);
            _tipFrom = "";
            var held = _heldTransform;
            var spawn = Alive(_shotOrigin) ? _shotOrigin : _shotTransform;
            if (!Alive(held) || !Alive(spawn)) return;
            try
            {
                var point = held.InverseTransformPoint(spawn.position);
                Vector3 axis;
                string from;
                if (TryActiveSights(_heldPointer, out var sights))
                {
                    var frame = sights.Frame is not null && Alive(sights.Frame) ? sights.Frame : held;
                    axis = held.InverseTransformPoint(frame.TransformPoint(sights.Front)) - held.InverseTransformPoint(frame.TransformPoint(sights.Rear));
                    from = "the sights";
                }
                else
                {
                    axis = held.InverseTransformDirection(spawn.forward);
                    from = Alive(_shotOrigin) ? "the muzzle point" : "the shot";
                }
                if (axis.sqrMagnitude < 1e-10f) return;
                axis.Normalize();
                var scale = Math.Max(1e-4f, held.lossyScale.x);
                var ahead = 0f;
                void Reach(Transform owner, Bounds local)
                {
                    var most = float.MinValue;
                    var min = local.min;
                    var max = local.max;
                    for (var corner = 0; corner < 8; corner++)
                    {
                        var p = held.InverseTransformPoint(owner.TransformPoint(new Vector3((corner & 1) == 0 ? min.x : max.x,
                            (corner & 2) == 0 ? min.y : max.y, (corner & 4) == 0 ? min.z : max.z)));
                        most = Math.Max(most, Vector3.Dot(p - point, axis));
                    }
                    if (most * scale <= FarthestPart) ahead = Math.Max(ahead, most);
                }
                foreach (var filter in held.GetComponentsInChildren<MeshFilter>(true))
                {
                    if (filter == null || !filter.gameObject.activeInHierarchy || filter.sharedMesh is not { } mesh || !mesh) continue;
                    var renderer = filter.GetComponent<MeshRenderer>();
                    if (renderer != null && renderer.enabled) Reach(filter.transform, mesh.bounds);
                }
                foreach (var skinned in held.GetComponentsInChildren<SkinnedMeshRenderer>(true))
                    if (skinned != null && skinned.enabled && skinned.gameObject.activeInHierarchy) Reach(skinned.transform, skinned.localBounds);
                _boreLocal = Numerics(axis);
                _tipLocal = Numerics(point + axis * ahead);
                _tipBeyond = ahead * scale;
                _tipFrom = from;
            }
            catch (Exception error)
            {
                RuntimeEntryPoint.LogSource?.LogWarning("The gun's length couldn't be measured; its muzzle point stands in: " + error.Message);
            }
        }

        private static void Probe(int scene, Vec from, Vec along, float length, ref float blocked, ref Vec normal)
        {
            var ray = new WallRay { Origin = from, Direction = along };
            WallHit hit;
            if (_raycast(&scene, &ray, length, &hit, AimTargets.SightMask, (int)QueryTriggerInteraction.Ignore) == 0) return;
            var into = length - hit.Distance;
            if (into <= blocked) return;
            blocked = into;
            normal = hit.Normal;
            _wallCollider = hit.Collider;
            (_wallFrom, _wallAlong, _wallLength) = (from, along, length);
        }

        // The engine's own raycast and frame time, so a frame's probe makes no garbage on either heap.
        private static bool BindWalls()
        {
            if (_wallsBound) return _wallsMissing.Length == 0;
            _wallsBound = true;
            _wallsMissing = "";
            IntPtr Call(string name)
            {
                var found = IL2CPP.il2cpp_resolve_icall(name);
                if (found == IntPtr.Zero && _wallsMissing.Length == 0) _wallsMissing = "the engine has no " + name;
                return found;
            }
            _raycast = (delegate* unmanaged<int*, WallRay*, float, WallHit*, int, int, byte>)Call("UnityEngine.PhysicsScene::Internal_Raycast_Injected");
            _defaultScene = (delegate* unmanaged<int*, void>)Call("UnityEngine.Physics::get_defaultPhysicsScene_Injected");
            _deltaTime = (delegate* unmanaged<float>)Call("UnityEngine.Time::get_deltaTime");
            _clipHash = Animator.StringToHash("weaponClipBlend");
            if (_wallsMissing.Length > 0) RuntimeEntryPoint.LogSource?.LogWarning("The gun won't pull back at walls: " + _wallsMissing + ".");
            return _wallsMissing.Length == 0;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WallRay
        {
            internal Vec Origin, Direction;
        }

        // UnityEngine.RaycastHit as the engine writes it.
        [StructLayout(LayoutKind.Sequential)]
        private struct WallHit
        {
            internal Vec Point, Normal;
            internal uint Face;
            internal float Distance, U, V;
            internal int Collider;
        }

        private static void TraceWalls()
        {
            var now = Time.unscaledTime;
            if (now < _wallNextTrace || _wallRaw <= 0 && _wallBlocked < 1e-3f) return;
            _wallNextTrace = now + .5f;
            RuntimeEntryPoint.LogSource?.LogInfo("weapon.wall: " + DescribeWalls());
        }

        private static string DescribeWalls()
        {
            var c = CultureInfo.InvariantCulture;
            var text = "pull-back at walls " + (_pullBack ? "on" : "off") + (_wallsMissing is { Length: > 0 } ? " (" + _wallsMissing + ")" : "");
            if (!Held.IsHeld) return text + "; no ranged weapon in hand";
            text += "; sights " + (Sights.ContainsKey(_heldPointer) ? "known" : "unknown") + ", the game's muzzle point " + (Alive(_shotOrigin) ? "found" : "missing");
            if (!WallsRead) return text + "; not read this frame";
            text += _tipFrom.Length > 0
                ? string.Format(c, "; the bore from {0}, its tip {1:0.00} m past {2}", _tipFrom, _tipBeyond,
                    _tipOrigin ? "the game's muzzle point" : "where the shot starts")
                : "; measured by the game's muzzle point";
            text += string.Format(c, "; the muzzle {0:0.00} m ahead of the eye and {1:0.00} m past the shoulders, blocked {2:0.000} m (eased {3:0.000}), drawn back {4:0.000} m, turned {5:0.0} deg, {6:0}% of the most",
                _wallDepth, _wallReach, _wallRaw, _wallBlocked, _wallBack, _wallAngle * 180 / MathF.PI, PulledBack * 100);
            if (_wallRaw > 0 || _wallBlocked > 0)
                text += string.Format(c, ", away along ({0:0.00}, {1:0.00}, {2:0.00}) from a surface facing ({3:0.00}, {4:0.00}, {5:0.00})",
                    _wallSwing.X, _wallSwing.Y, _wallSwing.Z, _wallNormal.X, _wallNormal.Y, _wallNormal.Z);
            if (_wallRaw > 0) text += " " + Struck();
            if (Alive(_animator)) text += string.Format(c, "; the game's weaponClipBlend {0:0.00}", HandAnimation.Parameter(_animatorObject, _clipHash));
            return text;
        }

        // The collider the deepest line struck, read again the ordinary way for its name.
        private static string Struck()
        {
            try
            {
                if (!Physics.Raycast(Unity(_wallFrom), Unity(_wallAlong), out var hit, _wallLength, AimTargets.SightMask, QueryTriggerInteraction.Ignore) || hit.collider == null)
                    return "(nothing on a second read)";
                var collider = hit.collider;
                return "on " + collider.name + " in " + collider.transform.root.name + ", layer " + LayerMask.LayerToName(collider.gameObject.layer)
                    + string.Format(CultureInfo.InvariantCulture, " at {0:0.00} m", hit.distance);
            }
            catch (Exception error) { return "(" + error.Message + ")"; }
        }

        // With the first sights or claim, beside weapon.aim.
        private static void RegisterWallCommand()
        {
            if (_wallCommand) return;
            _wallCommand = true;
            ServerHosting.RegisterCommand("weapon.wall", "weapon.wall [on | off | trace on|off | lean <in> <down>]: the held gun giving way at "
                + "walls: how far its muzzle reaches into what is ahead, how far it is drawn back and turned, what it struck and the game's own "
                + "weaponClipBlend. on and off switch it until a setting sets it again; trace logs it twice a second while the gun is near "
                + "something; lean sets how a gun turns from a wall met head on, in across the body and down (0.25 1 by default), until the "
                + "game closes.", WallCommand);
        }

        private static ServerHostReply WallCommand(ServerHostRequest request)
        {
            var words = request.Arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var first = words.Length > 0 ? words[0].ToLowerInvariant() : "status";
            switch (first)
            {
                case "status" when words.Length <= 1:
                    return ServerHostReply.Ok(message: DescribeWalls());
                case "on" or "off" when words.Length == 1:
                    PullBackAtWalls = first == "on";
                    return ServerHostReply.Ok(message: "Until a setting sets it again: " + DescribeWalls());
                case "trace" when words.Length == 2 && words[1] is "on" or "off":
                    _wallTrace = words[1] == "on";
                    return ServerHostReply.Ok(message: "Wall trace " + words[1] + ".");
                case "lean" when words.Length == 3
                    && float.TryParse(words[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var inward)
                    && float.TryParse(words[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var down):
                    (_leanIn, _leanDown) = (Math.Clamp(inward, -2, 2), Math.Clamp(down, -2, 2));
                    return ServerHostReply.Ok(message: string.Format(CultureInfo.InvariantCulture, "Head on, a gun leans {0:0.##} in and {1:0.##} down.", _leanIn, _leanDown));
                default:
                    return ServerHostReply.Fail("usage", "Usage: weapon.wall [on | off | trace on|off | lean <in> <down>]");
            }
        }
    }
}
