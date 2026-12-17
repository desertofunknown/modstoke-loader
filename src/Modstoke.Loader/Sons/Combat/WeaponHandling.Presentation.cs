// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using Ballistics;
using HarmonyLib;
using Modstoke.Loader;
using Modstoke.Sons.Gameplay;
using global::Sons.Weapon;
using TheForest.Utils;
using UnityEngine;
using UnityEngine.Rendering;
using NativeCameras = Il2CppSystem.Collections.Generic.List<UnityEngine.Camera>;
using Quat = System.Numerics.Quaternion;
using Vec = System.Numerics.Vector3;
using Vec2 = System.Numerics.Vector2;

namespace Modstoke.Sons.Combat
{
    // What only the local player sees: the weapon pose and the FOV punch, both on only from the end of animation until
    // the main camera has rendered, so gameplay, aim and the networked look never see either. The pose moves both arms'
    // roots by one rigid offset about the right wrist, so the support hand stays on the weapon whatever posed it. The
    // punch goes on the main camera in beginContextRendering, before HDRP reads the camera for the frame.
    public static partial class WeaponHandling
    {
        private static IDisposable _poseLayer;
        private static Transform _wrist, _shotTransform, _shotOrigin, _view;
        private static PosedPart _leftArm, _rightArm, _looseWeapon;
        private static Camera _camera;
        private static Animator _animator;
        // The animator's object in the game's runtime, for the engine's own calls that read the aim.
        private static IntPtr _animatorObject;
        private static Il2CppSystem.Action<ScriptableRenderContext, NativeCameras> _beginContext, _endContext;
        private static Il2CppSystem.Action<ScriptableRenderContext, Camera> _endCamera;
        private static bool _punched, _punchFailed, _putBackFailed, _presenting;
        private static float _savedFov;
        private static int _sightFrame = int.MinValue, _lineFrame = int.MinValue;
        private static float _sightMagnification, _sightLookScale = 1;
        private static int _glassFrame = int.MinValue;
        private static Vector2 _glassCentre;
        private static float _glassRadius;
        private static bool _lookHooked;
        private static readonly System.Collections.Generic.Dictionary<IntPtr, (Vector3 Rear, Vector3 Front, Transform Frame, Vector2 Eye)> Sights = new();
        // An optic's line over a weapon's own sights, by held object: the part it is given in and its points there.
        private static readonly System.Collections.Generic.Dictionary<IntPtr, (Transform Space, Vector3 Rear, Vector3 Front, Vector2 Eye)> OpticSights = new();
        private static Transform _heldTransform;
        private static IntPtr _heldPointer;
        private static Vec _lineOrigin, _lineDirection;

        /// <summary>The owner's weapon pose for this frame, before <see cref="CameraMotion"/>.</summary>
        public static WeaponPose Pose { get; internal set; }

        /// <summary>The owner's FOV punch for this frame in degrees, before <see cref="CameraMotion"/>.</summary>
        public static float FovPunch { get; internal set; }

        /// <summary>The magnification of the sight the player is looking through, or 0 while there is none.</summary>
        public static float SightMagnification => Time.frameCount - _sightFrame <= 1 ? _sightMagnification : 0;

        /// <summary>
        /// Call each frame a sight is in use, from the raise on; it holds the FOV punch off, lets handling scale sway and, for a
        /// weapon with sights, holds them on the view.
        /// </summary>
        public static void ReportSight(float magnification) => ReportSight(magnification, 1);

        /// <summary>
        /// As <see cref="ReportSight(float)"/>, with the share of the player's look speed to keep while the sight is in use:
        /// one over the power turns the magnified picture under the mouse or stick as fast as the open view turns.
        /// </summary>
        public static void ReportSight(float magnification, float lookScale)
        {
            _sightFrame = Time.frameCount;
            _sightMagnification = float.IsFinite(magnification) ? Math.Max(1, magnification) : 1;
            _sightLookScale = float.IsFinite(lookScale) ? Math.Clamp(lookScale, .05f, 1) : 1;
            if (_sightLookScale < 1) HookLook();
        }

        /// <summary>
        /// Call each frame a magnified picture is drawn into a sight's glass: its centre on screen in viewport units (0 to 1
        /// from the lower left) and its radius as a share of the screen's height, so the HUD can keep clear of it.
        /// </summary>
        public static void ReportSightGlass(Vector2 centre, float radius)
        {
            if (!float.IsFinite(centre.x) || !float.IsFinite(centre.y) || !float.IsFinite(radius) || radius <= 0) return;
            _glassFrame = Time.frameCount;
            _glassCentre = centre;
            _glassRadius = radius;
        }

        /// <summary>Where a sight's glass is on screen, as <see cref="ReportSightGlass"/> gave it this frame or the last.</summary>
        /// <remarks>A sight drawn while the camera renders reports after the frame's updates, so a HUD reads the last frame's.</remarks>
        public static bool TryGetSightGlass(out Vector2 centre, out float radius)
        {
            (centre, radius) = (_glassCentre, _glassRadius);
            return Time.frameCount - _glassFrame <= 1;
        }

        private static void HookLook()
        {
            if (_lookHooked) return;
            _lookHooked = true;
            try
            {
                // The look rotators read the player's speed from these every frame, the aiming speed while a ranged weapon is up.
                var harmony = new HarmonyLib.Harmony(RuntimeEntryPoint.PluginGuid + ".sons-sight-look");
                var scale = new HarmonyMethod(typeof(WeaponHandling), nameof(ScaleLook));
                harmony.Patch(AccessTools.Method(typeof(global::Sons.Input.InputManager), nameof(global::Sons.Input.InputManager.GetLookSensitivityX)),
                    postfix: scale);
                harmony.Patch(AccessTools.Method(typeof(global::Sons.Input.InputManager), nameof(global::Sons.Input.InputManager.GetLookSensitivityY)),
                    postfix: scale);
            }
            catch (Exception error)
            {
                RuntimeEntryPoint.LogSource?.LogWarning("A sight leaves the look at the player's own speed: " + error.Message);
            }
        }

        // Brought down as the aim comes up with the sight; back at once when the sight is left.
        private static void ScaleLook(ref float __result) => __result *= LookScale;

        /// <summary>The share of the player's own look speed a sight in use leaves them, 1 without one: for any other way of
        /// turning the view (a gyro) to slow with the stick and the mouse.</summary>
        internal static float LookScale
        {
            get
            {
                if (_sightLookScale >= 1 || SightMagnification <= 0) return 1;
                var share = _aimWeight > 0 ? Math.Min(_sightHold, _aimWeight) : _sightHold;
                return 1 + (_sightLookScale - 1) * share;
            }
        }

        /// <summary>
        /// Gives a held weapon iron sights: the rear and front sight as points in the held object's own space (the right-hand
        /// item's ItemObject). While the player aims, the arms and weapon are carried by one fixed offset that lays both
        /// sights on the eye's line at the game's own aim pose, baked once for the weapon (a <c>weapon.aim</c> definition) and
        /// blended by the game's own aim alone. The game's sway and the owner's pose still move the weapon on top, so a kick
        /// throws the gun off the line. While a sight is in use (<see cref="ReportSight"/>) the sights are laid on the view
        /// as the weapon is drawn each frame instead and the owner's pose gives way, so a magnified view holds still against
        /// the view around it. <see cref="CameraMotion"/> doesn't scale it: it lines the sights up
        /// rather than moving the view. The game's own aim pose leaves its sights some way below the eye.
        /// </summary>
        public static void SetSights(GameObject held, Vector3 rear, Vector3 front) => SetSights(held, null, rear, front);

        /// <summary>
        /// Iron sights as points in <paramref name="frame"/>'s own space, a transform that moves with the weapon's body (its
        /// muzzle locator, say). For a weapon whose animations turn its body inside the held object (the revolver's draw
        /// turns its whole rig), points fixed in the held object's space go wrong as it moves. A null frame is the held
        /// object itself. A weapon's <c>weapon.aim</c> is baked against the frame its sights are given in.
        /// </summary>
        public static void SetSights(GameObject held, Transform frame, Vector3 rear, Vector3 front) => SetSights(held, frame, rear, front, default);

        /// <summary>
        /// Sights with the eye's place against them while aiming: <paramref name="eye"/> is how far the eye is above the
        /// sight line (x) and behind the rear sight (y), in metres. Iron sights are read from 70 to 90 mm behind the rear
        /// sight on the line itself. A weapon with nothing to sight through (a bare rail, a bead over a long receiver)
        /// names the line along its top and an eye well above and behind it, which holds it low in the view and
        /// parallel to it, as from the shoulder. Zero behind keeps the distance the game's own aim pose holds the
        /// weapon at.
        /// </summary>
        public static void SetSights(GameObject held, Transform frame, Vector3 rear, Vector3 front, Vector2 eye)
        {
            if (held == null || (front - rear).sqrMagnitude < 1e-8f || GameBuild.IsDedicatedServer) return;
            Sights[held.Pointer] = (rear, front, frame, eye);
            _aimFor = IntPtr.Zero;
            // Sights work without an owner's claim too.
            StartPresentation();
        }

        /// <summary>
        /// Adds a pose of a mod's own on top of the owner's: an inspect, a lowered weapon. It is read every frame a ranged
        /// weapon is in hand and turns both arms and the weapon about the right wrist after the owner's pose, in the
        /// camera's frame like <see cref="WeaponPose"/>. <see cref="CameraMotion"/> doesn't scale it, since the player asked
        /// for it. In photo mode (<see cref="PhotoMode.Active"/>) it is read too, on the game's own pose: the owner's pose
        /// and the lined-up sights are off there. A reader that throws is left out from then on and logged once. Dispose the
        /// handle to take it off.
        /// </summary>
        public static bool TryAddPose(string id, Func<WeaponPose> pose, out IDisposable handle, out string status)
        {
            handle = null;
            if (string.IsNullOrWhiteSpace(id) || pose == null)
            {
                status = "A pose needs an id and a reader.";
                return false;
            }
            if (GameBuild.IsDedicatedServer)
            {
                status = "A dedicated server draws no weapons.";
                return false;
            }
            foreach (var existing in AddedPoses)
                if (string.Equals(existing.Id, id, StringComparison.Ordinal))
                {
                    status = "A pose named '" + id + "' is already added.";
                    return false;
                }
            var added = new AddedPose(id, pose);
            AddedPoses.Add(added);
            StartPresentation();
            handle = added;
            status = "";
            return true;
        }

        private static readonly System.Collections.Generic.List<AddedPose> AddedPoses = new();

        private sealed class AddedPose : IDisposable
        {
            internal AddedPose(string id, Func<WeaponPose> read)
            {
                Id = id;
                Read = read;
            }

            internal string Id { get; }
            internal Func<WeaponPose> Read { get; }
            internal bool Faulted { get; set; }

            public void Dispose()
            {
                AddedPoses.Remove(this);
                if (AddedPoses.Count == 0 && _claim == null && Sights.Count == 0 && !_pullBack) StopPresentation();
            }
        }

        // The added poses on top of the turn and shift so far, each about the wrist in the camera's frame.
        private static bool ApplyAddedPoses(Quat view, ref Quat turn, ref Vec shift)
        {
            var moved = false;
            for (var i = 0; i < AddedPoses.Count; i++)
            {
                var added = AddedPoses[i];
                if (added.Faulted) continue;
                WeaponPose pose;
                try { pose = added.Read(); }
                catch (Exception error)
                {
                    added.Faulted = true;
                    RuntimeEntryPoint.LogSource?.LogWarning("Weapon pose '" + added.Id + "' failed and is left out: " + error.Message);
                    continue;
                }
                if (pose.IsNone) continue;
                var poseTurn = view * Euler(pose.Rotation, 1) * Quat.Inverse(view);
                shift = Vec.Transform(shift, poseTurn) + Vec.Transform(Numerics(pose.Offset), view);
                turn = poseTurn * turn;
                moved = true;
            }
            return moved;
        }

        /// <summary>The sights in use, for a status line: what is held, whether its sights and aim are known and how far the aim moves it.</summary>
        public static string DescribeSights()
            => "sights: " + Sights.Count + " weapon(s), held " + (Alive(_heldTransform) ? _heldTransform.name + (_heldTransform.gameObject.activeInHierarchy ? "" : " (put away)") : "none")
               + (Alive(_heldTransform) && Sights.ContainsKey(_heldPointer) ? OpticSights.ContainsKey(_heldPointer) ? " with an optic's line" : " with sights" : " without sights")
               + ", rig " + (_leftArm != null && Alive(_wrist) && Alive(_view) ? "ready" : "missing")
               + ", shot line " + (Alive(_shotTransform) ? "yes" : "no") + ", layer " + (_poseLayer != null ? "on" : "off") + DescribeAimGate() + "; " + DescribeAim();

        // The game aims a ranged weapon only while its controller allows it and it isn't being put away (CanAim);
        // a bow's controller never allows it, and the bow aims by drawing instead.
        private static string DescribeAimGate()
        {
            if (_controller == null || !Alive(_controller)) return "";
            if (!_controller._canAim) return ", aims by drawing";
            return _controller._isUnequipping ? ", aim held off: the weapon is being put away" : "";
        }

        /// <summary>Takes a held weapon's sights away again; aiming it is the game's own pose.</summary>
        public static void ClearSights(GameObject held)
        {
            if (held == null) return;
            Sights.Remove(held.Pointer);
            _aimFor = IntPtr.Zero;
        }

        /// <summary>
        /// Lays an optic's line on the eye in place of a held weapon's own sights: a red dot's window centre as
        /// <paramref name="rear"/> and a point ahead of it along the dot's axis as <paramref name="front"/>, both in
        /// <paramref name="space"/>'s own space (the optic, which may ride a moving part such as a pistol's slide). They are read
        /// into the frame the weapon's own sights are given in each time the aim is worked out, once per weapon taken out, so
        /// the weapon's <c>weapon.aim</c> definition serves the optic too: it holds the game's aim pose, which any sight line
        /// is laid from. <paramref name="eye"/> is the eye's place against the optic's line, as for iron sights. Needs the
        /// weapon's own sights (<see cref="SetSights(GameObject, Transform, Vector3, Vector3, Vector2)"/>);
        /// <see cref="ClearOpticSights"/> gives them back.
        /// </summary>
        public static void SetOpticSights(GameObject held, Transform space, Vector3 rear, Vector3 front, Vector2 eye)
        {
            if (held == null || space == null || (front - rear).sqrMagnitude < 1e-8f || GameBuild.IsDedicatedServer) return;
            OpticSights[held.Pointer] = (space, rear, front, eye);
            _aimFor = IntPtr.Zero;
        }

        /// <summary>Takes an optic's line off a held weapon; aiming lays the weapon's own sights on the eye again.</summary>
        public static void ClearOpticSights(GameObject held)
        {
            if (held == null || !OpticSights.Remove(held.Pointer)) return;
            _aimFor = IntPtr.Zero;
        }

        // The sights aiming lays on the eye: an optic's line where one is on, in the weapon's own sights frame, else the
        // weapon's own sights.
        private static bool TryActiveSights(IntPtr held, out (Vector3 Rear, Vector3 Front, Transform Frame, Vector2 Eye) sights)
        {
            if (!Sights.TryGetValue(held, out sights)) return false;
            if (!OpticSights.TryGetValue(held, out var optic) || !Alive(optic.Space)) return true;
            var frame = sights.Frame is not null && Alive(sights.Frame) ? sights.Frame : held == _heldPointer && Alive(_heldTransform) ? _heldTransform : null;
            if (frame is null) return true;
            sights = (frame.InverseTransformPoint(optic.Space.TransformPoint(optic.Rear)), frame.InverseTransformPoint(optic.Space.TransformPoint(optic.Front)),
                sights.Frame, optic.Eye);
            return true;
        }

        /// <summary>
        /// Where the held weapon's next shot leaves from and goes, as the game aimed it before this frame's weapon pose
        /// (while a sight is in use, along the view as it is drawn). A sight's reticle drawn on this line stays on the shot
        /// while the weapon kicks and sways in the hands.
        /// </summary>
        /// <remarks>False when no pose step ran this frame or the last; the weapon's own projectile transform is honest then.</remarks>
        public static bool TryGetShotLine(out Vector3 origin, out Vector3 direction)
        {
            origin = Unity(_lineOrigin);
            direction = Unity(_lineDirection);
            return Time.frameCount - _lineFrame <= 1 && Held.IsHeld;
        }

        /// <summary>
        /// How far the held weapon's shot has fallen below the line it left on by a range in metres, as the game flies it:
        /// as the round loaded now flies (with any <see cref="BallisticTuning"/>), else at the speed its aim gives.
        /// </summary>
        /// <remarks>False while the held weapon has no aim of its own; a sight then has to assume a speed.</remarks>
        public static bool TryGetShotDrop(float range, out float drop)
        {
            drop = 0;
            if (_aim is not { } aim || _aimFor != _heldPointer || _heldPointer == IntPtr.Zero || aim.Speed <= 0 && !Alive(_weapon))
                return false;
            drop = Drop(aim, range);
            return true;
        }

        /// <summary>Seconds the held weapon's round takes to fly a range in metres, slowed by drag as the game flies it.</summary>
        /// <remarks>False when neither the loaded round nor the weapon's aim gives a speed.</remarks>
        public static bool TryGetShotTime(float range, out float seconds)
        {
            seconds = 0;
            if (!BallisticTuning.TryGetFlight(Held.AmmoItemId, out var speed, out var k))
            {
                if (_aim is not { Speed: > 0 } aim || _aimFor != _heldPointer) return false;
                (speed, k) = (aim.Speed, 0);
            }
            seconds = k > 0 ? (MathF.Exp(k * range) - 1) / (k * speed) : range / speed;
            return true;
        }

        private static void StartPresentation()
        {
            if (_presenting) return;
            _presenting = true;
            RegisterAimCommand();
            RegisterWallCommand();
            if (!AfterAnimation.TryAddLayer("modstoke.weapon-pose", AfterAnimation.WeaponPoseOrder, ApplyPose, out _poseLayer, out var status))
                RuntimeEntryPoint.LogSource?.LogWarning("The weapon pose is off; aim kick and sway still work: " + status);
            _punchFailed = false;
            // Converted for the game's runtime once, not on every start: a conversion makes a native delegate and its
            // trampoline, which held a hand fit's first frame up by 3 ms.
            _beginContext ??= (Action<ScriptableRenderContext, NativeCameras>)BeginContext;
            _endContext ??= (Action<ScriptableRenderContext, NativeCameras>)EndContext;
            _endCamera ??= (Action<ScriptableRenderContext, Camera>)EndCamera;
            RenderPipelineManager.add_beginContextRendering(_beginContext);
            RenderPipelineManager.add_endContextRendering(_endContext);
            RenderPipelineManager.add_endCameraRendering(_endCamera);
        }

        private static void StopPresentation()
        {
            _poseLayer?.Dispose();
            _poseLayer = null;
            PutBack();
            Unpunch();
            if (_presenting)
            {
                RenderPipelineManager.remove_beginContextRendering(_beginContext);
                RenderPipelineManager.remove_endContextRendering(_endContext);
                RenderPipelineManager.remove_endCameraRendering(_endCamera);
                _presenting = false;
            }
            Pose = default;
            FovPunch = 0;
            _wallBlocked = 0;
        }

        // The arms are the native limbs the game's own arm IK solves. Their roots are the shoulders when each arm has
        // its own; the weapon moves with them unless it hangs somewhere else, when it is moved alongside.
        private static void ResolveRig(GameObject held)
        {
            PutBack();
            _wrist = _shotTransform = _shotOrigin = _heldTransform = _view = _constraintTransform = _leftUpperArm = _rightUpperArm = null;
            _constraint = null;
            _heldPointer = _aimFor = IntPtr.Zero;
            _aim = null;
            _leftArm = _rightArm = _looseWeapon = null;
            var camera = LocalPlayer.MainCam;
            _camera = Alive(camera) ? camera : null;
            // Looked up here, not each frame: every read of a component's transform makes a new wrapper.
            _view = _camera != null ? _camera.transform : null;
            var animator = LocalPlayer.Animator;
            _animator = Alive(animator) ? animator : null;
            _animatorObject = _animator != null ? _animator.Pointer : IntPtr.Zero;
            // Without the engine's calls nothing is read: no shot line and no pose.
            if (held == null || !Alive(_weapon) || _view == null || !Engine(_view)) return;
            // The held pistol leaves the weapon's own reference empty; its controller's constraint sits on the shot transform.
            // The bow has neither: its constraint is only on the shot bone in its rig.
            var constraint = Alive(_controller) ? _controller._projectileTransformConstraint : null;
            if (!Alive(constraint) && !Alive(_weapon._projectileTransform)) constraint = held.GetComponentInChildren<ProjectileTransformConstraint>(true);
            _shotTransform = Alive(_weapon._projectileTransform) ? _weapon._projectileTransform
                : Alive(constraint) ? constraint.transform : null;
            _shotOrigin = Alive(_weapon._projectilePhysicalSpawnPoint) ? _weapon._projectilePhysicalSpawnPoint : null;
            if (Alive(constraint))
            {
                _constraint = constraint;
                _constraintTransform = constraint.transform;
            }
            var ik = LocalPlayer.IkTargetsController;
            var left = Alive(ik) ? ik._leftHandLimb?.solver?.bone1?.transform : null;
            var right = Alive(ik) ? ik._rightHandLimb?.solver : null;
            var wrist = right?.bone3?.transform;
            var upper = right?.bone1?.transform;
            if (!Alive(left) || !Alive(upper) || !Alive(wrist)) return;
            var leftShoulder = left.parent;
            var rightShoulder = upper.parent;
            var ownShoulders = Alive(leftShoulder) && Alive(rightShoulder) && !Same(leftShoulder, rightShoulder)
                && !leftShoulder.IsChildOf(rightShoulder) && !rightShoulder.IsChildOf(leftShoulder);
            _leftArm = new PosedPart(ownShoulders ? leftShoulder : left);
            _rightArm = new PosedPart(ownShoulders ? rightShoulder : upper);
            _wrist = wrist;
            _leftUpperArm = left;
            _rightUpperArm = upper;
            var weapon = held.transform;
            _heldTransform = weapon;
            _heldPointer = held.Pointer;
            // The pose moves the weapon after the game's animation and puts it back once the frame is drawn, so the
            // weapon's own motion vectors would read the whole pose (lined-up sights, a kick) as motion every frame and
            // smear it. Camera motion vectors are no better: they treat a weapon fixed to the view as standing in the
            // world, so every turn smears it. A first-person weapon writes no motion.
            foreach (var renderer in held.GetComponentsInChildren<Renderer>(true))
                if (Alive(renderer)) renderer.motionVectorGenerationMode = MotionVectorGenerationMode.ForceNoMotion;
            if (!weapon.IsChildOf(_rightArm.Part) && !weapon.IsChildOf(_leftArm.Part)) _looseWeapon = new PosedPart(weapon);
        }

        private static void ApplyPose()
        {
            PutBack();
            if (!Held.IsHeld || !Alive(_shotTransform))
            {
                // A bake or trace ends with its weapon, the view turned back at once rather than when one is next drawn.
                _recording?.End("stopped: the weapon was put away");
                _shots?.Finish();
                return;
            }
            _lineDirection = Forward(Rotation(_shotTransform));
            _lineOrigin = Position(Alive(_shotOrigin) ? _shotOrigin : _shotTransform);
            _lineFrame = FrameCount();
            _shots?.Track();
            BallisticTuning.Track(_weapon);
            var pose = Pose;
            var holding = SightMagnification > 0 ? 1f : 0f;
            _sightHold += (holding - _sightHold) * (1 - MathF.Exp(-Math.Clamp(Time.deltaTime, 0, .1f) / SightHoldSeconds));
            if (Math.Abs(holding - _sightHold) < 1e-3f) _sightHold = holding;
            // An optic at the eye holds the weapon to the face: the owner's kick and inertia go to the view alone.
            var scale = _cameraMotion * (1 - _sightHold);
            if (!GameRuntime.IsInWorld || _leftArm == null || !Alive(_wrist) || !Alive(_view)) return;
            var view = Rotation(_view);
            var pivot = Position(_wrist);
            if (_sightHold > 0 && _aim is { ShotAlongSights: true } && _aimWeight > 0)
            {
                var onView = Vec.Normalize(SightShot(Position(_view), Forward(view), _lineOrigin));
                _lineDirection = Vec.Normalize(Vec.Lerp(_lineDirection, onView, Math.Min(_sightHold, _aimWeight)));
            }
            // Photo mode shows the game's own pose with only what mods add to it (a weapon kept off the face).
            var photo = PhotoMode.Active;
            var (turn, shift, aligned) = photo ? (Quat.Identity, Vec.Zero, false) : AimOffset(view, pivot);
            var posed = !photo && scale > 0 && !pose.IsNone;
            if (posed)
            {
                // The owner's pose on top of the lined-up sights: both turn about the wrist, so they compose.
                var poseTurn = view * Euler(pose.Rotation, scale) * Quat.Inverse(view);
                shift = Vec.Transform(shift, poseTurn) + Vec.Transform(Numerics(pose.Offset) * scale, view);
                turn = poseTurn * turn;
            }
            var added = AddedPoses.Count > 0 && ApplyAddedPoses(view, ref turn, ref shift);
            // Last, so it reads the gun where every other pose holds it.
            var tucked = !photo && TuckAtWalls(view, pivot, ref turn, ref shift);
            _recording?.Before(Unity(view));
            if (aligned || posed || added || tucked)
            {
                _leftArm.Move(turn, pivot, shift);
                _rightArm.Move(turn, pivot, shift);
                _looseWeapon?.Move(turn, pivot, shift);
            }
            _recording?.After(Unity(view), Unity(turn), Unity(shift));
        }

        // Back to the pose the frame had before the weapon pose, so nothing is ever moved twice.
        private static void PutBack()
        {
            _leftArm?.PutBack();
            _rightArm?.PutBack();
            _looseWeapon?.PutBack();
        }

        // One part the pose moves. The animator writes most bones afresh every frame, but not every bone, and never a held
        // item's own placement, so the pose is taken off again unless something has written the part since.
        private sealed class PosedPart
        {
            private Vec _basePosition, _writtenPosition;
            private Quat _baseRotation, _writtenRotation;
            private bool _written;

            internal PosedPart(Transform part) => Part = part;

            internal Transform Part { get; }

            internal void Move(Quat turn, Vec pivot, Vec shift)
            {
                if (!Alive(Part)) return;
                _basePosition = LocalPosition(Part);
                _baseRotation = LocalRotation(Part);
                // Moved by the change through its local place: a world place written back far out on the map is rounded.
                var arm = Position(Part) - pivot;
                SetRotation(Part, turn * Rotation(Part));
                LocalOffsets.Move(Part, Unity(Vec.Transform(arm, turn) - arm + shift));
                _writtenPosition = LocalPosition(Part);
                _writtenRotation = LocalRotation(Part);
                _written = true;
            }

            internal void PutBack()
            {
                if (!_written) return;
                _written = false;
                if (!Alive(Part) || LocalPosition(Part) != _writtenPosition || LocalRotation(Part) != _writtenRotation) return;
                SetLocalPosition(Part, _basePosition);
                SetLocalRotation(Part, _baseRotation);
            }
        }

        private static void BeginContext(ScriptableRenderContext context, NativeCameras cameras)
        {
            var punch = FovPunch * _cameraMotion;
            // A sight's own view is drawn against the main camera's FOV; Optics owns it while the eye is at one.
            if (_punched || _punchFailed || punch < .01f || cameras == null || !Held.IsHeld || PhotoMode.Active || SightMagnification > 0)
                return;
            try
            {
                if (!Alive(_camera)) return;
                for (var i = 0; i < cameras.Count; i++)
                {
                    var camera = cameras[i];
                    if (camera == null || camera.Pointer != _camera.Pointer) continue;
                    _savedFov = _camera.fieldOfView;
                    // Marked first, so a throw part way through is still undone.
                    _punched = true;
                    _camera.fieldOfView = _savedFov + punch;
                    return;
                }
            }
            catch (Exception error) { PunchFailed(error); }
        }

        // Once the main camera has drawn the frame, the arms go back to the game's own pose, so the next Update (a shot's
        // spawn point, physics, anything reading the bones) never sees the weapon pose. ApplyPose puts back again
        // first, for a frame the main camera never drew.
        private static void EndCamera(ScriptableRenderContext context, Camera camera)
        {
            // A photo's renders keep the pose until the frame's own draw.
            if (camera == null || _camera == null || camera.Pointer != _camera.Pointer || PhotoMode.Capturing) return;
            try { PutBack(); }
            catch (Exception error)
            {
                if (!_putBackFailed) RuntimeEntryPoint.LogSource?.LogWarning("The weapon pose stays on until the next frame: " + error);
                _putBackFailed = true;
            }
            Unpunch();
        }

        private static void EndContext(ScriptableRenderContext context, NativeCameras cameras) => Unpunch();

        private static void Unpunch()
        {
            if (!_punched) return;
            _punched = false;
            try
            {
                if (Alive(_camera)) _camera.fieldOfView = _savedFov;
            }
            catch (Exception error) { PunchFailed(error); }
        }

        // Nothing may throw into the render pipeline; the punch stays off until the next claim.
        private static void PunchFailed(Exception error)
        {
            _punchFailed = true;
            RuntimeEntryPoint.LogSource?.LogWarning("The FOV punch is off: " + error);
        }

        private const string AimKind = "weapon.aim";

        // The game's look pitch as its player animator reads it: PlayerAnimatorControl sets it from the camera's pitch (down
        // positive, over 82 degrees with a gun in hand, clamped to -1..0.75, less 0.1), and the arms and the weapon move with
        // it as the aim pose tilts.
        private const string PitchParameter = "normCamX";

        // The view's yaw against the legs as the same animator reads it (LookLeftAndRight): 10 at 60 degrees right, clamped
        // there, where the feet turn under the body. It holds whatever the player last turned by while standing, so it
        // differs from one session to the next, and the aim pose leans with it, the same either way (a rifle's sight line
        // up to 0.2 degrees between 0 and 8, a pistol's some hundredths).
        private const string TwistParameter = "normCamY";
        private const float TwistDegrees = 6;

        // The game's own aim pose of one weapon against the camera, as its weapon.aim definition holds it: what its sights
        // are lined up at. The aim is then a fixed offset for each value of the game's look parameters, blended by the
        // game's own aim, never a correction of the game's pose as it moves.
        private sealed class AimRest
        {
            internal int Item;
            // The animator layer the game raises the aim on, and its states that are the aim: raised, held, fired, cycled.
            internal string Layer;
            internal int[] States;
            // The animator floats the poses were baked over (none, one or two) and their hashes.
            internal string[] Parameters;
            internal int[] Hashes;
            // The aim states the weapon is held still in with poses of their own, the main one first. The other aim states
            // take the main one's.
            internal AimGroup[] Groups;
            internal AimPose[] Poses;
            internal AimAnchor[] Anchors;
            // The game aims the shot from the eye through a point on the weapon; true sends it where the sights point instead
            // while the aim is up, crossing their line at Zero metres (0: along it). Speed is the shot's own in m/s where it
            // is given, as the game flies it with no drag to speak of: the weapon's bullet is not always the one it fires
            // (the rifles' falls three times as far by 100 m as their shots do, and the crossbow's bolt leaves at 150).
            internal bool ShotAlongSights;
            internal float Zero, Speed;
        }

        // One state's poses, a grid over the parameters' baked values (each list ascending, one value 0 for a parameter
        // there is none of), from Start with the first parameter counting fastest.
        private sealed record AimGroup(int State, int Start, float[] First, float[] Second);

        // What holds the rear sight at the eye through a loop of one animator layer's state (the aim's own layer where
        // Layer is null): the shift in the camera's frame, in metres, that takes out where the loop carries it in each of
        // equal parts of a round, from the round's start, each at its part's middle. A drawn bow's string is held at the
        // face, so its peep stays at the eye while the bow sways; the game moves the whole bow, peep and all, a few
        // millimetres about the eye with its full-draw idle every second and with the body's idle every 8.9 s, the body's
        // more looking down than up (2.3 mm at 30 degrees down, 1.35 at 30 up). So a loop may have a table at each point of
        // a grid over the aim's parameters, as the poses have, Shift[row * First.Length + i] the one at First[i] and
        // Second[row]; one that sways the same at every view has one, at 0.
        private sealed record AimAnchor(string Layer, int State, float[] First, float[] Second, Vec[][] Shift);

        private sealed class AimPose
        {
            internal int State;
            // The parameters' values the pose was held at.
            internal Vec2 At;
            // The sights frame in the camera's space at the aim's rest: its place in metres, its turn and its scale.
            internal Vector3 Frame;
            internal Quaternion Turn;
            internal float Scale;
        }

        private static readonly Dictionary<int, AimRest> Aims = new();
        private static bool _aimCommand, _shotHooked;
        private static IntPtr _aimFor;
        private static AimRest _aim;
        private static Transform _aimFrame, _constraintTransform;
        // The held weapon's shot constraint, kept so that the game's calls into the shot hook find this wrapper in the
        // runtime's pool rather than making one each frame.
        private static ProjectileTransformConstraint _constraint;
        private static Vec _aimRear, _aimFront;
        private static int _aimLayer = -1, _aimState, _aimGroup, _shotFrame = int.MinValue;
        private static float _aimWeight, _aimEye, _aimBehind, _zeroDrop;
        // How far a magnifying sight at the eye holds the weapon on the view, eased in and out over SightHoldSeconds.
        private static float _sightHold;
        private const float SightHoldSeconds = .12f;
        private static Vec2 _aimAt;
        // The held weapon's aim per pose, worked out once for its sights: the turn about the sights frame that lays the sight
        // line along the view and the shift that puts the rear sight where its eye point has it, in the camera's frame.
        private static Quat[] _aimTurns = Array.Empty<Quat>();
        private static Vec[] _aimShifts = Array.Empty<Vec>();
        // Each of the aim's anchors' layer in the animator, -1 where it has none of that name.
        private static int[] _anchorLayers = Array.Empty<int>();
        // This frame's turn and shift of the aim in the camera's frame, at the weight it is up, for a shot sent along the sights.
        private static Quat _shotTurn = Quat.Identity;
        private static Vec _shotShift;
        // The last shot hook's work, for the shot check: the game's direction, where the sights pointed from and along, and
        // the frame it sent the shot their way.
        private static Vec _gameShot, _sightFrom, _sightAlong;
        private static int _sentFrame = int.MinValue;
        // The owner's hip cone in degrees, and where in a unit disc the next shot goes inside it, rolled after each shot so
        // the gun points one way until it fires.
        private static float _hipCone;
        private static Vec2 _hipRoll;
        private static readonly System.Random HipRandom = new();
        private static AimRecording _recording;
        private static ShotRecording _shots;
        private static string _lastRecording = "nothing baked or traced in this session";

        // At the Loader's start with the other kinds, so the aims a mod ships are read, and checked, on a server too; a
        // reload of the definitions reads them again.
        internal static void InstallAims()
        {
            Definitions.TryRegisterKind<AimRest>(AimKind, 1, TryParseAim);
            Definitions.Reloaded += _ => ReadAims();
            ReadAims();
        }

        // With the first sights or claim: the developer's bake and trace, for a player who draws a weapon.
        private static void RegisterAimCommand()
        {
            if (_aimCommand) return;
            _aimCommand = true;
            ServerHosting.RegisterCommand("weapon.aim", "weapon.aim [bake|trace [seconds] [pitch ...] [twist degree ...] [anchor] | shots [metres] "
                + "[seconds] | heap [runs]]: the held weapon's aim. bake records the game's own aim: start with the sights down, aim and hold still for the "
                + "seconds (default 4; a round of the aim's own idle and the body's 8.9 s together takes both out, 12.7 s for a pistol; a rifle "
                + "holds the body still while aimed, so a round of its own 10.7 s) at each pitch and twist, which it turns the view "
                + "to (pitch degrees up, twist the view's degrees right of the legs; none holds the view where it is), fire a few shots once it turns "
                + "the view back, then lower the sights and wait 2 s; it is written to UserData/weapon-aim as a weapon.aim definition and used at "
                + "once. anchor (kept by a weapon whose aim has one) also holds the rear sight at the eye through the aim's own loop and the body's "
                + "idle, as a drawn bow's string is held at the face: the seconds then need a whole round of the aim's loop, and of the body's "
                + "(10 s) for that one. trace writes the weapon against the camera every "
                + "frame (default 20 s, or the seconds at each pitch and twist). shots "
                + "follows each shot's bullet to the metres (default 25) for the seconds (default 60) against where the sights pointed. heap counts "
                + "what the weapon pose allocates on both heaps over the runs (default 1000).", AimCommand);
        }

        private static void ReadAims()
        {
            Aims.Clear();
            foreach (var aim in Definitions.All<AimRest>())
            {
                Aims[aim.Item] = aim;
                // Hooked as the definitions are read, never part way through play.
                if (aim.ShotAlongSights && !GameBuild.IsDedicatedServer) HookShot();
            }
            _aimFor = IntPtr.Zero;
        }

        private static bool TryParseAim(DefId id, JsonElement json, out AimRest aim, out string error)
        {
            aim = null;
            error = "";
            if (json.ValueKind != JsonValueKind.Object || !json.TryGetProperty("item", out var item) || !item.TryGetInt32(out var itemId) || itemId <= 0)
            {
                error = "an aim names the item it is for";
                return false;
            }
            if (!json.TryGetProperty("layer", out var layer) || layer.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(layer.GetString()))
            {
                error = "an aim names the animator layer the game raises it on";
                return false;
            }
            if (!json.TryGetProperty("poses", out var list) || list.ValueKind != JsonValueKind.Array || list.GetArrayLength() == 0)
            {
                error = "an aim lists its poses";
                return false;
            }
            var states = new List<int>();
            if (json.TryGetProperty("states", out var stateList) && stateList.ValueKind == JsonValueKind.Array)
                foreach (var state in stateList.EnumerateArray())
                    if (state.TryGetInt32(out var hash)) states.Add(hash);
            if (states.Count == 0)
            {
                error = "an aim lists the layer's states that are the aim";
                return false;
            }
            var parameters = new List<string>();
            if (json.TryGetProperty("params", out var named))
            {
                if (named.ValueKind == JsonValueKind.Array)
                    foreach (var name in named.EnumerateArray())
                        parameters.Add(name.ValueKind == JsonValueKind.String ? name.GetString() : null);
                if (named.ValueKind != JsonValueKind.Array || parameters.Count is 0 or > 2 || parameters.Exists(string.IsNullOrEmpty))
                {
                    error = "\"params\" names the one or two animator floats the poses were baked over";
                    return false;
                }
            }
            // The first form of the schema: one float in "param" and one value in each pose's "at".
            if (json.TryGetProperty("param", out var one))
            {
                if (parameters.Count > 0 || one.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(one.GetString()))
                {
                    error = "\"param\" names the one animator float the poses were baked over (\"params\" lists one or two, not both)";
                    return false;
                }
                parameters.Add(one.GetString());
            }
            var along = false;
            if (json.TryGetProperty("shot", out var shot))
            {
                var value = shot.ValueKind == JsonValueKind.String ? shot.GetString() : null;
                if (value is not ("game" or "sights"))
                {
                    error = "\"shot\" is \"game\" or \"sights\"";
                    return false;
                }
                along = value == "sights";
            }
            float zero = 0, speed = 0;
            if (json.TryGetProperty("zero", out var zeroed) && (!along || !zeroed.TryGetSingle(out zero) || !float.IsFinite(zero) || zero <= 0))
            {
                error = "\"zero\" is the metres a shot sent along the sights (\"shot\": \"sights\") crosses their line at";
                return false;
            }
            if (json.TryGetProperty("speed", out var fast) && (zero <= 0 || !fast.TryGetSingle(out speed) || !float.IsFinite(speed) || speed <= 0))
            {
                error = "\"speed\" is a zeroed shot's speed leaving the muzzle, in m/s";
                return false;
            }
            var poses = new List<AimPose>();
            var order = new List<int>();
            var i = 0;
            foreach (var entry in list.EnumerateArray())
            {
                var numbers = new float[10];
                if (!entry.TryGetProperty("state", out var state) || !state.TryGetInt32(out var hash) || !TryNumbers(entry, "frame", numbers, 0, 3)
                    || !TryNumbers(entry, "turn", numbers, 3, 4) || !entry.TryGetProperty("scale", out var scale) || !scale.TryGetSingle(out numbers[7])
                    || numbers[7] <= 0)
                {
                    error = "pose " + i + " needs its state, frame (mm), turn and scale";
                    return false;
                }
                if (parameters.Count > 0 && !TryNumbers(entry, "at", numbers, 8, parameters.Count))
                {
                    error = "pose " + i + " needs \"at\", the values of " + string.Join(" and ", parameters) + " it was held at";
                    return false;
                }
                var turn = new Quaternion(numbers[3], numbers[4], numbers[5], numbers[6]);
                var length = MathF.Sqrt(turn.x * turn.x + turn.y * turn.y + turn.z * turn.z + turn.w * turn.w);
                if (length < .5f)
                {
                    error = "pose " + i + " has no turn";
                    return false;
                }
                poses.Add(new AimPose
                {
                    State = hash, At = new Vec2(numbers[8], numbers[9]), Frame = new Vector3(numbers[0], numbers[1], numbers[2]) / 1000,
                    Turn = new Quaternion(turn.x / length, turn.y / length, turn.z / length, turn.w / length), Scale = numbers[7],
                });
                if (!order.Contains(hash)) order.Add(hash);
                i++;
            }
            // Grouped by state in the order the states first come, each a grid: the second parameter's rows, the first's
            // values along each.
            poses.Sort((a, b) => a.State != b.State ? order.IndexOf(a.State).CompareTo(order.IndexOf(b.State))
                : a.At.Y != b.At.Y ? a.At.Y.CompareTo(b.At.Y) : a.At.X.CompareTo(b.At.X));
            var groups = new AimGroup[order.Count];
            var start = 0;
            for (var g = 0; g < groups.Length; g++)
            {
                var end = start;
                while (end < poses.Count && poses[end].State == order[g]) end++;
                var first = new List<float>();
                var second = new List<float>();
                for (var p = start; p < end; p++)
                {
                    if (!first.Contains(poses[p].At.X)) first.Add(poses[p].At.X);
                    if (!second.Contains(poses[p].At.Y)) second.Add(poses[p].At.Y);
                }
                first.Sort();
                var full = first.Count * second.Count == end - start;
                for (var p = start; full && p < end; p++) full = poses[p].At.X == first[(p - start) % first.Count];
                if (!full)
                {
                    error = "state " + order[g] + "'s poses are not one to each point of a grid over " + (parameters.Count > 0 ? string.Join(" and ", parameters) : "nothing");
                    return false;
                }
                groups[g] = new AimGroup(order[g], start, first.ToArray(), second.ToArray());
                start = end;
            }
            var anchored = new List<AimAnchor>();
            if (json.TryGetProperty("anchor", out var anchors))
            {
                if (anchors.ValueKind != JsonValueKind.Array)
                {
                    error = "\"anchor\" lists the shifts over states' loops";
                    return false;
                }
                // Each loop's tables, in the order the loops first come, with the parameters' values each was baked at.
                var loops = new List<(string Layer, int State, List<(Vec2 At, bool Placed, Vec[] Shift)> Tables)>();
                var k = 0;
                foreach (var entry in anchors.EnumerateArray())
                {
                    // On the aim's own layer the state is one it has poses for; on another, any of that layer's.
                    string on = null;
                    if (entry.TryGetProperty("layer", out var follows) && (follows.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(on = follows.GetString())))
                    {
                        error = "an anchor's \"layer\" names the animator layer whose loop it follows";
                        return false;
                    }
                    if (on == layer.GetString()) on = null;
                    if (!entry.TryGetProperty("state", out var state) || !state.TryGetInt32(out var hash) || (on == null && !order.Contains(hash))
                        || !entry.TryGetProperty("shift", out var shifts) || shifts.ValueKind != JsonValueKind.Array || shifts.GetArrayLength() < 4)
                    {
                        error = "anchor " + k + " names a state (on the aim's layer, one with poses) and lists at least 4 shifts (mm) over a round of its loop";
                        return false;
                    }
                    var at = new float[2];
                    var placed = entry.TryGetProperty("at", out _);
                    if (placed && (parameters.Count == 0 || !TryNumbers(entry, "at", at, 0, parameters.Count)))
                    {
                        error = "anchor " + k + "'s \"at\" gives the values of " + (parameters.Count > 0 ? string.Join(" and ", parameters) : "the parameters, of which the aim has none")
                            + " it was baked at";
                        return false;
                    }
                    var table = new Vec[shifts.GetArrayLength()];
                    var n = 0;
                    foreach (var shift in shifts.EnumerateArray())
                        if (!TryVector(shift, out table[n++]))
                        {
                            error = "anchor " + k + "'s shift " + (n - 1) + " is not three numbers (mm)";
                            return false;
                        }
                    var loop = loops.FindIndex(l => l.Layer == on && l.State == hash);
                    if (loop < 0)
                    {
                        loops.Add((on, hash, new List<(Vec2, bool, Vec[])>()));
                        loop = loops.Count - 1;
                    }
                    loops[loop].Tables.Add((new Vec2(at[0], at[1]), placed, table));
                    k++;
                }
                // Each loop's tables a grid like the poses: the second parameter's rows, the first's values along each.
                foreach (var (on, hash, tables) in loops)
                {
                    var length = tables[0].Shift.Length;
                    tables.Sort((a, b) => a.At.Y != b.At.Y ? a.At.Y.CompareTo(b.At.Y) : a.At.X.CompareTo(b.At.X));
                    var first = new List<float>();
                    var second = new List<float>();
                    foreach (var table in tables)
                    {
                        if (!first.Contains(table.At.X)) first.Add(table.At.X);
                        if (!second.Contains(table.At.Y)) second.Add(table.At.Y);
                    }
                    first.Sort();
                    var full = first.Count * second.Count == tables.Count && (tables.Count == 1 || !tables.Exists(t => !t.Placed));
                    for (var p = 0; full && p < tables.Count; p++) full = tables[p].At.X == first[p % first.Count] && tables[p].Shift.Length == length;
                    if (!full)
                    {
                        error = "state " + hash + "'s anchor tables are not one to each point of a grid over " + string.Join(" and ", parameters)
                            + " (\"at\"), all of one length, or one alone";
                        return false;
                    }
                    anchored.Add(new AimAnchor(on, hash, first.ToArray(), second.ToArray(), tables.ConvertAll(t => t.Shift).ToArray()));
                }
            }
            aim = new AimRest
            {
                Item = itemId, Layer = layer.GetString(), States = states.ToArray(), Parameters = parameters.ToArray(),
                Hashes = parameters.ConvertAll(HandTrack.ParameterHash).ToArray(), Groups = groups, Poses = poses.ToArray(), Anchors = anchored.ToArray(),
                ShotAlongSights = along, Zero = zero, Speed = speed,
            };
            return true;
        }

        // A list of the count's numbers; one number may stand alone.
        private static bool TryNumbers(JsonElement entry, string name, float[] into, int at, int count)
        {
            if (!entry.TryGetProperty(name, out var array)) return false;
            if (count == 1 && array.ValueKind == JsonValueKind.Number) return array.TryGetSingle(out into[at]) && float.IsFinite(into[at]);
            if (array.ValueKind != JsonValueKind.Array || array.GetArrayLength() != count) return false;
            foreach (var number in array.EnumerateArray())
                if (!number.TryGetSingle(out into[at++]) || !float.IsFinite(into[at - 1])) return false;
            return true;
        }

        // Three numbers in millimetres, as metres.
        private static bool TryVector(JsonElement array, out Vec value)
        {
            value = default;
            if (array.ValueKind != JsonValueKind.Array || array.GetArrayLength() != 3) return false;
            Span<float> v = stackalloc float[3];
            var i = 0;
            foreach (var number in array.EnumerateArray())
            {
                if (!number.TryGetSingle(out var n) || !float.IsFinite(n)) return false;
                v[i++] = n;
            }
            value = new Vec(v[0], v[1], v[2]) / 1000;
            return true;
        }

        // Once per weapon taken out, or when its sights or the definitions change: nothing here runs while it is held.
        private static bool ResolveAim()
        {
            if (_aimFor == _heldPointer) return _aim != null;
            _aimFor = _heldPointer;
            _aim = null;
            if (_heldPointer == IntPtr.Zero || !TryActiveSights(_heldPointer, out var sights) || !Aims.TryGetValue(_itemId, out var aim)
                || !TryFindLayer(aim.Layer, out _aimLayer) || !HandAnimation.Engine(out _))
                return false;
            var count = aim.Poses.Length;
            if (_aimTurns.Length < count)
            {
                _aimTurns = new Quat[count];
                _aimShifts = new Vec[count];
            }
            for (var i = 0; i < count; i++)
            {
                var rest = aim.Poses[i];
                var rear = rest.Frame + rest.Turn * (sights.Rear * rest.Scale);
                var line = rest.Frame + rest.Turn * (sights.Front * rest.Scale) - rear;
                if (line.sqrMagnitude < 1e-10f) return false;
                var turn = Quaternion.FromToRotation(line.normalized, Vector3.forward);
                var placed = rest.Frame + turn * (rear - rest.Frame);
                var eye = sights.Eye;
                _aimTurns[i] = Numerics(turn);
                _aimShifts[i] = new Vec(-placed.x, -placed.y - eye.x, eye.y > 0 ? eye.y - placed.z : 0);
            }
            if (_anchorLayers.Length < aim.Anchors.Length) _anchorLayers = new int[aim.Anchors.Length];
            for (var i = 0; i < aim.Anchors.Length; i++)
                _anchorLayers[i] = TryFindLayer(aim.Anchors[i].Layer ?? aim.Layer, out var layer) ? layer : -1;
            _aimFrame = sights.Frame is not null && Alive(sights.Frame) ? sights.Frame : _heldTransform;
            (_aimRear, _aimFront, _aimEye, _aimBehind) = (Numerics(sights.Rear), Numerics(sights.Front), sights.Eye.x, sights.Eye.y);
            _zeroDrop = aim.Zero > 0 ? Drop(aim, aim.Zero) : 0;
            _aimGroup = 0;
            _aim = aim;
            return true;
        }

        // How far the held weapon's shot falls below its line by a range, as the game flies it: leaving at its speed, slowed
        // by drag (BulletHandler.updateVelocity takes drag x air density x speed squared off it, so over x metres its speed
        // falls by e^-kx) and falling with the game's gravity. As the round loaded now flies, which follows any
        // BallisticTuning; the aim's own speed only where the game has no flight for it, else the weapon's own bullet.
        private static float Drop(AimRest aim, float range)
        {
            var handler = BulletHandler._instance;
            var settings = handler != null ? handler.ballisticSettings : null;
            if (settings != null && !settings.BulletDrop) return 0;
            if (!BallisticTuning.TryGetFlight(Held.AmmoItemId, out var speed, out var k)) (speed, k) = (aim.Speed, 0);
            if (speed <= 0)
            {
                var info = _weapon.bulletInfo;
                if (info == null || settings == null || info.maxSpeed <= 0) return 0;
                speed = info.maxSpeed;
                k = settings.BulletDrag ? info.precalculatedDrag * settings.AirDensity : 0;
            }
            var flight = k > 0 ? (MathF.Exp(k * range) - 1) / (k * speed) : range / speed;
            return -Physics.gravity.y * flight * flight / 2;
        }

        // A weapon's aim at its parameters' values: along each parameter the grid's monotone curve through the poses at
        // the four points about the value (Through), the end ones held past either end. It meets every baked pose and
        // moves smoothly through it as the view turns, where a straight blend between neighbours bends at each one.
        private static (Quat Turn, Vec Shift) AimAt(int group, Vec2 at)
        {
            var g = _aim.Groups[group];
            var (j, up) = Cell(g.Second, at.Y);
            Span<int> rows = stackalloc int[4];
            Around(g.Second.Length, j, rows);
            Span<Quat> turns = stackalloc Quat[4];
            Span<Vec> shifts = stackalloc Vec[4];
            for (var r = 0; r < 4; r++)
                (turns[r], shifts[r]) = r > 0 && rows[r] == rows[r - 1] ? (turns[r - 1], shifts[r - 1]) : AimAlong(g, rows[r], at.X);
            return Through(g.Second, rows, up, turns, shifts);
        }

        // One row of a group's poses (a value of its second parameter) at a value of its first.
        private static (Quat Turn, Vec Shift) AimAlong(AimGroup g, int row, float x)
        {
            var (i, across) = Cell(g.First, x);
            Span<int> points = stackalloc int[4];
            Around(g.First.Length, i, points);
            Span<Quat> turns = stackalloc Quat[4];
            Span<Vec> shifts = stackalloc Vec[4];
            var start = g.Start + row * g.First.Length;
            for (var p = 0; p < 4; p++)
            {
                turns[p] = _aimTurns[start + points[p]];
                shifts[p] = _aimShifts[start + points[p]];
            }
            return Through(g.First, points, across, turns, shifts);
        }

        // The four points of a grid of n values about the step from i: the one before, the step's two ends, the one after,
        // an end one repeated where the grid ends.
        private static void Around(int n, int i, Span<int> points)
        {
            points[0] = Math.Max(i - 1, 0);
            points[1] = i;
            points[2] = Math.Min(i + 1, n - 1);
            points[3] = Math.Min(i + 2, n - 1);
        }

        // The aim t of the way along the step between the middle two of four points: each axis of the shift, and the turn,
        // on the grid's monotone curve, keeping the bends the game's blend of the aim over the look makes
        // (MonotoneCurve.AlongBends).
        private static (Quat Turn, Vec Shift) Through(float[] values, ReadOnlySpan<int> points, float t, ReadOnlySpan<Quat> turns, ReadOnlySpan<Vec> shifts)
        {
            if (t <= 0 || points[2] == points[1]) return (turns[1], shifts[1]);
            float x0 = values[points[0]], x1 = values[points[1]], x2 = values[points[2]], x3 = values[points[3]];
            return (MonotoneCurve.AlongBends(x0, x1, x2, x3, turns[0], turns[1], turns[2], turns[3], t), Through(values, points, t, shifts));
        }

        // The same for shifts alone.
        private static Vec Through(float[] values, ReadOnlySpan<int> points, float t, ReadOnlySpan<Vec> shifts)
        {
            if (t <= 0 || points[2] == points[1]) return shifts[1];
            float x0 = values[points[0]], x1 = values[points[1]], x2 = values[points[2]], x3 = values[points[3]];
            return new Vec(MonotoneCurve.AlongBends(x0, x1, x2, x3, shifts[0].X, shifts[1].X, shifts[2].X, shifts[3].X, t),
                MonotoneCurve.AlongBends(x0, x1, x2, x3, shifts[0].Y, shifts[1].Y, shifts[2].Y, shifts[3].Y, t),
                MonotoneCurve.AlongBends(x0, x1, x2, x3, shifts[0].Z, shifts[1].Z, shifts[2].Z, shifts[3].Z, t));
        }

        // Where a value lies among ascending values: the one at or below it and how far on to the next, 0 past either end.
        private static (int Index, float Toward) Cell(float[] values, float at)
        {
            var i = 0;
            while (i < values.Length - 1 && values[i + 1] <= at) i++;
            return i == values.Length - 1 || at <= values[i] ? (i, 0) : (i, (at - values[i]) / (values[i + 1] - values[i]));
        }

        private static bool TryFindLayer(string name, out int layer)
        {
            layer = -1;
            if (!Alive(_animator)) return false;
            for (var i = 0; i < _animator.layerCount; i++)
                if (_animator.GetLayerName(i) == name)
                {
                    layer = i;
                    return true;
                }
            return false;
        }

        // The held weapon's baked aim at the weight the game has its aim up, from its own animator: 1 in an aim state, and
        // while the aim layer fades from one state to another, the fade's own progress into or out of the aim states, the
        // pose fading as the states do. The game's aim flag is not read: it drops while a shot still plays (the shotgun
        // pumps from the hip), and its hip fire has states of its own. Nor is an optic: one that takes the view as the eye
        // reaches it would otherwise drop the whole offset in a frame. A fixed turn about the sights frame and a shift in
        // the camera's frame for the game's look pitch as its animator has it, given about the wrist the other poses turn
        // about. The frame is where the game drew it (the hand layer puts the held thing back), so the hands' own turns
        // never move the aim. The animator is read through the engine's own calls, as the hand layer reads it: the
        // interop's wrappers box each value on the game's heap.
        private static (Quat Turn, Vec Shift, bool Aligned) AimOffset(Quat view, Vec pivot)
        {
            _aimWeight = 0;
            if (!ResolveAim() || !Alive(_animator) || !Alive(_aimFrame)) return (Quat.Identity, Vec.Zero, false);
            var current = HandAnimation.StateInfo(_animatorObject, _aimLayer, HandAnimation.CurrentState).m_FullPath;
            var next = current;
            var progress = 0f;
            if (HandAnimation.InTransition(_animatorObject, _aimLayer))
            {
                next = HandAnimation.StateInfo(_animatorObject, _aimLayer, HandAnimation.NextState).m_FullPath;
                progress = Math.Clamp(HandAnimation.TransitionTime(_animatorObject, _aimLayer), 0f, 1f);
            }
            var from = IsAimState(current);
            var to = IsAimState(next);
            _aimState = to ? next : current;
            _aimWeight = (from ? 1 - progress : 0) + (to ? progress : 0);
            if (_aimWeight <= 0) return (Quat.Identity, Vec.Zero, false);
            var hashes = _aim.Hashes;
            _aimAt = new Vec2(hashes.Length > 0 ? HandAnimation.Parameter(_animatorObject, hashes[0]) : 0,
                hashes.Length > 1 ? HandAnimation.Parameter(_animatorObject, hashes[1]) : 0);
            var first = GroupOf(from ? current : next);
            _aimGroup = to ? GroupOf(next) : first;
            var (aimTurn, aimShift) = AimAt(first, _aimAt);
            if (_aimGroup != first)
            {
                var (nextTurn, nextShift) = AimAt(_aimGroup, _aimAt);
                aimTurn = Quat.Slerp(aimTurn, nextTurn, progress);
                aimShift = Vec.Lerp(aimShift, nextShift, progress);
            }
            if (_aim.Anchors.Length > 0) aimShift += Anchors();
            _shotTurn = Quat.Slerp(Quat.Identity, aimTurn, _aimWeight);
            _shotShift = aimShift * _aimWeight;
            HoldOnView(view);
            _shotFrame = FrameCount();
            var turn = view * _shotTurn * Quat.Inverse(view);
            var arm = Position(_aimFrame) - pivot;
            return (turn, Vec.Transform(_shotShift, view) + arm - Vec.Transform(arm, turn), true);
        }

        // While a magnifying sight is at the eye the sights are laid on the view as the weapon is drawn this frame, not as the
        // bake holds the aim pose: the aim's idle, a raise that settles a little differently each time and the hands' layers
        // all turn the weapon by fractions of a degree, which the optic magnifies into a picture that shakes against the view
        // around it.
        private static void HoldOnView(Quat view)
        {
            var hold = Math.Min(_sightHold, _aimWeight);
            if (hold <= 0) return;
            var inverse = Quat.Inverse(view);
            // From the eye through the rig, not as world places: far out on the map those are rounded to a tenth of a
            // millimetre, which turned the sights a few hundredths of a degree from frame to frame.
            var frame = LocalToWorld(_aimFrame);
            var origin = Numerics(LocalOffsets.Between(_view, _aimFrame));
            var at = Vec.Transform(origin, inverse);
            var rear = Vec.Transform(origin + Axes(frame, _aimRear), inverse);
            var line = Vec.Transform(Axes(frame, _aimFront - _aimRear), inverse);
            if (line.LengthSquared() < 1e-10f) return;
            var turn = FromTo(line, Vec.UnitZ);
            var placed = at + Vec.Transform(rear - at, turn);
            var shift = new Vec(-placed.X, -placed.Y - _aimEye, _aimBehind > 0 ? _aimBehind - placed.Z : 0);
            _shotTurn = Quat.Slerp(_shotTurn, turn, hold);
            _shotShift = Vec.Lerp(_shotShift, shift, hold);
        }

        // The anchors' shift now: each at its state's time into its loop on its own layer, fading out and in with its state
        // as that layer fades from one state to the next.
        private static Vec Anchors()
        {
            var shift = Vec.Zero;
            var anchors = _aim.Anchors;
            for (var i = 0; i < anchors.Length; i++)
            {
                var layer = _anchorLayers[i];
                if (layer < 0) continue;
                var anchor = anchors[i];
                var stays = 1f;
                if (HandAnimation.InTransition(_animatorObject, layer))
                {
                    stays = 1 - Math.Clamp(HandAnimation.TransitionTime(_animatorObject, layer), 0f, 1f);
                    var next = HandAnimation.StateInfo(_animatorObject, layer, HandAnimation.NextState);
                    if (next.m_FullPath == anchor.State) shift += AnchorAt(anchor, next.m_NormalizedTime) * (1 - stays);
                }
                var current = HandAnimation.StateInfo(_animatorObject, layer, HandAnimation.CurrentState);
                if (current.m_FullPath == anchor.State) shift += AnchorAt(anchor, current.m_NormalizedTime) * stays;
            }
            return shift;
        }

        // An anchor at a time into its loop and the aim's parameters as they are now: each of its tables about them
        // played at the time, and the grid's monotone curve through those, as the poses are.
        private static Vec AnchorAt(AimAnchor anchor, float time)
        {
            if (anchor.Shift.Length == 1) return Loop(anchor.Shift[0], time);
            var (j, up) = Cell(anchor.Second, _aimAt.Y);
            Span<int> rows = stackalloc int[4];
            Around(anchor.Second.Length, j, rows);
            Span<Vec> shifts = stackalloc Vec[4];
            for (var r = 0; r < 4; r++) shifts[r] = r > 0 && rows[r] == rows[r - 1] ? shifts[r - 1] : AnchorAlong(anchor, rows[r], time);
            return Through(anchor.Second, rows, up, shifts);
        }

        private static Vec AnchorAlong(AimAnchor anchor, int row, float time)
        {
            var (i, across) = Cell(anchor.First, _aimAt.X);
            Span<int> points = stackalloc int[4];
            Around(anchor.First.Length, i, points);
            Span<Vec> shifts = stackalloc Vec[4];
            var start = row * anchor.First.Length;
            for (var p = 0; p < 4; p++) shifts[p] = p > 0 && points[p] == points[p - 1] ? shifts[p - 1] : Loop(anchor.Shift[start + points[p]], time);
            return Through(anchor.First, points, across, shifts);
        }

        // A loop's value at a time into it: each axis on the grid's monotone curve (MonotoneCurve) through the four parts
        // about it, round the loop, each part's value at its middle.
        private static Vec Loop(Vec[] parts, float time)
        {
            var n = parts.Length;
            var x = (time - MathF.Floor(time)) * n - .5f;
            var i = (int)MathF.Floor(x);
            var t = x - i;
            Vec a = parts[(i + n - 1) % n], b = parts[(i + n) % n], c = parts[(i + 1) % n], d = parts[(i + 2) % n];
            return new Vec(MonotoneCurve.Along(-1, 0, 1, 2, a.X, b.X, c.X, d.X, t), MonotoneCurve.Along(-1, 0, 1, 2, a.Y, b.Y, c.Y, d.Y, t),
                MonotoneCurve.Along(-1, 0, 1, 2, a.Z, b.Z, c.Z, d.Z, t));
        }

        private static int GroupOf(int state)
        {
            for (var i = 1; i < _aim.Groups.Length; i++)
                if (_aim.Groups[i].State == state) return i;
            return 0;
        }

        private static void HookShot()
        {
            if (_shotHooked) return;
            _shotHooked = true;
            try
            {
                // Every frame (LastUpdate) and again in FireWeapon right before the shot leaves.
                var harmony = new HarmonyLib.Harmony(RuntimeEntryPoint.PluginGuid + ".sons-weapon-shot");
                harmony.Patch(AccessTools.Method(typeof(ProjectileTransformConstraint), nameof(ProjectileTransformConstraint.UpdateConstraint), Type.EmptyTypes),
                    postfix: new HarmonyMethod(typeof(WeaponHandling), nameof(AfterConstraint)));
            }
            catch (Exception error)
            {
                RuntimeEntryPoint.LogSource?.LogWarning("Shots leave as the game aims them, not along the sights: " + error.Message);
            }
        }

        // The game turns the shot to go from the eye through its own point on the weapon. With the aim up, the shot of a
        // weapon that asks for it goes where the sights point instead, as the aim draws them: the game's sight line now,
        // carried by the aim's last turn and shift, so the shot follows the sights through the sway. Zeroed, it leaves the
        // muzzle for the point their line of sight (the eye's, above the line by the eye's height) reaches at the zero
        // range, raised by what the bullet falls on the way, and so meets it there; otherwise it runs along the line. As the
        // aim comes up or goes down the shot turns from the game's way to the sights' by the weight the aim is up.
        private static void AfterConstraint(ProjectileTransformConstraint __instance)
        {
            if (__instance is null || _constraint is null || __instance.Pointer != _constraint.Pointer || !Alive(_constraintTransform)) return;
            var shot = Rotation(_constraintTransform);
            _gameShot = Forward(shot);
            var hip = HipTurn();
            if (_aim is not { ShotAlongSights: true } || _aimWeight <= 0 || FrameCount() - _shotFrame > 1 || !Alive(_aimFrame) || !Alive(_view))
            {
                if (hip != Quat.Identity) SetRotation(_constraintTransform, hip * shot);
                return;
            }
            var view = Rotation(_view);
            var turn = view * _shotTurn * Quat.Inverse(view);
            var frame = LocalToWorld(_aimFrame);
            var at = new Vec(frame.m03, frame.m13, frame.m23);
            var rear = Point(frame, _aimRear);
            var along = Vec.Normalize(Vec.Transform(Axes(frame, _aimFront - _aimRear), turn));
            _sightFrom = at + Vec.Transform(rear - at, turn) + Vec.Transform(_shotShift + new Vec(0, _aimEye, 0), view);
            var hold = Math.Min(_sightHold, _aimWeight);
            if (hold > 0)
            {
                _sightFrom = Vec.Lerp(_sightFrom, Position(_view), hold);
                along = Vec.Normalize(Vec.Lerp(along, Forward(view), hold));
            }
            _sightAlong = along;
            _sentFrame = FrameCount();
            if (_aim.Zero > 0) _zeroDrop = Drop(_aim, _aim.Zero);
            var sent = SightShot(_sightFrom, along, Position(Alive(_shotOrigin) ? _shotOrigin : _constraintTransform));
            SetRotation(_constraintTransform, hip * Quat.Slerp(Quat.Identity, FromTo(_gameShot, sent), _aimWeight) * shot);
        }

        // From the origin to where a line of sight is at the aim's zero, raised by what the bullet falls on the way; along
        // the line where the aim has no zero.
        private static Vec SightShot(Vec from, Vec along, Vec origin)
        {
            var zero = _aim.Zero;
            return zero > 0 ? from + along * (zero - Vec.Dot(from - Position(_view), along)) + new Vec(0, _zeroDrop, 0) - origin : along;
        }

        internal static float HipCone => _hipCone;

        internal static void SetHipCone(float degrees)
        {
            _hipCone = float.IsFinite(degrees) ? Math.Clamp(degrees, 0, 15) : 0;
            if (_hipCone <= 0) return;
            // The first shot gets a roll too, whoever hooked the shot first (the sights' aims may have).
            if (_hipRoll == default) RollHip();
            if (!_shotHooked && !GameBuild.IsDedicatedServer) HookShot();
        }

        // Uniform over the disc, so a cone's edge is as likely as its middle for the same area.
        private static void RollHip()
        {
            var radius = MathF.Sqrt((float)HipRandom.NextDouble());
            var angle = (float)HipRandom.NextDouble() * 2 * MathF.PI;
            _hipRoll = new Vec2(radius * MathF.Cos(angle), radius * MathF.Sin(angle));
        }

        // The turn this shot takes inside the hip cone, about the view's own up and right, by how far the aim is down: its
        // weight where the gun has an aim, else the game's aim flag.
        private static Quat HipTurn()
        {
            if (_hipCone <= 0 || !Alive(_view)) return Quat.Identity;
            var down = 1 - (_aim != null ? Math.Clamp(_aimWeight, 0, 1) : Held.Aiming ? 1 : 0);
            var cone = _hipCone * down * MathF.PI / 180;
            if (cone <= 0) return Quat.Identity;
            var view = Rotation(_view);
            return Quat.CreateFromAxisAngle(Vec.Transform(Vec.UnitY, view), _hipRoll.X * cone)
                * Quat.CreateFromAxisAngle(Vec.Transform(Vec.UnitX, view), -_hipRoll.Y * cone);
        }

        private static bool IsAimState(int state)
        {
            foreach (var aimed in _aim.States)
                if (aimed == state) return true;
            return false;
        }

        private static string DescribeAim()
        {
            if (!Alive(_heldTransform)) return "no aim";
            if (!Aims.TryGetValue(_itemId, out var aim)) return "no baked aim for item " + _itemId + ": aiming is the game's own pose";
            var c = CultureInfo.InvariantCulture;
            var text = "aim baked for item " + _itemId + " on layer " + aim.Layer + ", " + aim.States.Length + " aim state(s), " + aim.Poses.Length + " pose(s)"
                + (aim.Parameters.Length > 0 ? " over " + string.Join(" x ", aim.Parameters) : "")
                + (aim.ShotAlongSights ? ", the shot along the sights" + (aim.Zero > 0 ? " zeroed at " + aim.Zero.ToString("0.#", c) + " m" : "") : "")
                + (aim.Anchors.Length > 0 ? ", the rear sight anchored at the eye through the loops of "
                    + string.Join(" and ", Array.ConvertAll(aim.Anchors, a => (a.Layer ?? aim.Layer) + " state " + a.State.ToString(c)
                        + (a.Shift.Length > 1 ? " (" + a.Shift.Length + " views)" : ""))) : "");
            if (_aim == null)
                return text + ", not in use (" + (!Sights.ContainsKey(_heldPointer) ? "no sights" : _aimLayer < 0 ? "no such layer"
                    : !HandAnimation.Engine(out var missing) ? missing : "a sight line of no length") + ")";
            var (turn, shift) = AimAt(_aimGroup, _aimAt);
            var at = "";
            for (var i = 0; i < aim.Parameters.Length; i++) at += string.Format(c, " {0} {1:0.000}", aim.Parameters[i], i == 0 ? _aimAt.X : _aimAt.Y);
            return text + (aim.Zero > 0 ? string.Format(c, " (the bullet falls {0:0} mm by then)", _zeroDrop * 1000) : "")
                + string.Format(c, "; weight {0:0.00} in state {1}{2}, at full aim it moves the weapon {3:0.0} mm and turns it {4:0.00} deg",
                    _aimWeight, _aimState, at.Length > 0 ? " at" + at : "", shift.Length() * 1000, 2 * MathF.Acos(Math.Min(1, Math.Abs(turn.W))) * 180 / MathF.PI);
        }

        private static ServerHostReply AimCommand(ServerHostRequest request)
        {
            var words = (request.Arguments ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (words.Length == 0)
                return ServerHostReply.Ok(null, DescribeSights() + "; " + (_recording != null || _shots != null ? "recording" : "last: " + _lastRecording));
            const string Usage = "weapon.aim [bake|trace [seconds] [pitch ...] [twist degree ...] [anchor] | shots [metres] [seconds] | heap [runs]]";
            var c = CultureInfo.InvariantCulture;
            // The numbers after the word: the seconds and the pitches, the metres and seconds, or the runs; the twists after "twist".
            var numbers = new List<float>();
            var twists = new List<float>();
            var into = numbers;
            var anchored = false;
            for (var i = 1; i < words.Length; i++)
            {
                if (words[i] == "anchor")
                {
                    anchored = true;
                    continue;
                }
                if (words[i] == "twist" && into == numbers)
                {
                    into = twists;
                    continue;
                }
                if (!float.TryParse(words[i], NumberStyles.Float, c, out var number) || !float.IsFinite(number))
                    return ServerHostReply.Fail("invalid-arguments", "'" + words[i] + "' is not a number: " + Usage);
                into.Add(number);
            }
            if (_recording != null || _shots != null) return ServerHostReply.Fail("busy", "a bake, trace or shot check is already running");
            if (words[0] == "heap") return HeapCommand(numbers.Count > 0 ? (int)Math.Clamp(numbers[0], 1, 100000) : 1000);
            if (!Held.IsHeld || !Alive(_heldTransform) || !Alive(_wrist) || !Alive(_view) || !Alive(_animator) || !Sights.ContainsKey(_heldPointer))
                return ServerHostReply.Fail("no-sights", "take out a weapon with sights first");
            if (words[0] == "shots")
            {
                var metres = numbers.Count > 0 ? Math.Clamp(numbers[0], 5, 500) : 25;
                var lasting = numbers.Count > 1 ? Math.Clamp(numbers[1], 5, 600) : 60;
                _shots = new ShotRecording(metres, lasting);
                return ServerHostReply.Ok(null, "following each shot to " + metres.ToString("0.#", c) + " m for " + lasting.ToString("0", c) + " s");
            }
            var bake = words[0] == "bake";
            if ((!bake && words[0] != "trace") || (anchored && !bake)) return ServerHostReply.Fail("invalid-arguments", Usage);
            var seconds = numbers.Count > 0 ? Math.Clamp(numbers[0], 1f, 60f) : bake ? 4f : 20f;
            var pitches = numbers.Count > 1 ? numbers.GetRange(1, numbers.Count - 1).ToArray() : Array.Empty<float>();
            if (bake && Held.Aiming) return ServerHostReply.Fail("aiming", "start a bake with the sights down, then aim");
            if ((pitches.Length > 0 && (!Alive(_pitch) || _pitch.lockRotation)) || (twists.Count > 0 && (!Alive(_yaw) || _yaw.lockRotation)))
                return ServerHostReply.Fail("no-look", "the view can't be turned now");
            // A weapon whose aim has an anchor keeps one when baked again.
            anchored |= Aims.TryGetValue(_itemId, out var shipped) && shipped.Anchors.Length > 0;
            _recording = new AimRecording(bake, seconds, pitches, twists.ToArray(), anchored);
            var views = Math.Max(1, pitches.Length) * Math.Max(1, twists.Count);
            var each = seconds.ToString("0.#", c) + " s" + (pitches.Length + twists.Count > 0 ? " at each of " + views + " views" : "");
            return ServerHostReply.Ok(null, bake ? "baking" + (anchored ? " with the rear sight anchored" : "") + ": aim now and hold still; it records " + each
                + " once the aim has been up 1 s" : "tracing " + each);
        }

        private static void EndRecording(string result)
        {
            _recording = null;
            _lastRecording = result;
            RuntimeEntryPoint.LogSource?.LogInfo("weapon.aim: " + result);
        }

        private static string AimFile(string name)
        {
            var folder = Path.Combine(LoaderPaths.UserDataDirectory, "weapon-aim");
            Directory.CreateDirectory(folder);
            return Path.Combine(folder, name);
        }

        // A developer's bake of the game's own aim pose, or a trace of the weapon against the camera every frame. Both read
        // the pose in the weapon pose layer, the game's before anything of ours moves the arms, and nothing here runs in play.
        private sealed class AimRecording
        {
            private const float SettleSeconds = 1f, AfterSeconds = 2f, WaitSeconds = 30f;
            // How long the view is left at each pitch and twist the recording turns it to before its frames count: the game's
            // torso follows the view over some tenths of a second.
            private const float TurnSeconds = 1.5f;
            // A trace row: time, aiming, weight, the camera's elevation, the frame's place and turn as the game has it and as
            // drawn, the wrist, both sights as the game has them and as drawn, the shot line, the aim's turn and shift, the
            // game's look pitch and twist parameters, then each animator layer's weight and time into its state (the state
            // goes in the row's states) and each float parameter's value.
            private const int Columns = 48;

            // Parts of a round an anchor is baked in: at 60 frames a second a 4 s bake of a one-second loop still puts 15
            // frames in each. Fitted on half of a trace of the drawn bow (12-03) and played on the other half, 16 parts left
            // the peep 0.8 mm from the eye on average where the game's loop had it 2.1 mm away; 8 parts 0.9, 24 parts 0.8.
            private const int AnchorParts = 16;

            private readonly bool _bake, _anchored;
            private readonly float _seconds, _total, _began = Time.unscaledTime;
            private readonly float[] _pitches, _twists;
            private readonly int _pitchHash, _twistHash, _layers = _animator.layerCount, _width;
            // The animator's float parameters, all read with the layers: what else the game's pose might follow.
            private readonly List<(string Name, int Hash)> _floats = new();
            private readonly IntPtr _held = _heldPointer;
            private readonly int _item = _itemId;
            private readonly (Vector3 Rear, Vector3 Front, Transform Frame, Vector2 Eye) _sights = Sights[_heldPointer];
            private float _aimedAt = -1, _startedAt = -1, _loweredAt = -1, _restDown, _turnedRight;
            // The view the recording turns to (a pitch, a twist or one of each), -1 before the first and once they are done.
            private int _segment = -1;
            // Each layer's state with the sights down, as they came up and once they had been down a while again, the states
            // each showed while they were up, and the frames of the still part.
            private int[] _restStates, _raisedFrom, _settled;
            private HashSet<int>[] _aimed;
            private readonly List<Sample> _samples = new();

            // A frame of the still part: the pose, each layer's state, how far into it and its weight, which layers were
            // fading, at which of the views, the look pitch and twist parameters, the view's elevation and when.
            private readonly record struct Sample(Vector3 Frame, Quaternion Turn, float Scale, int[] States, float[] Times, float[] Weights, float[] Floats,
                long Fading, int Segment, Vec2 At, float Elevation, float Time)
            {
                internal bool Counts(int layer, int state, int segment) => States[layer] == state && (Fading & (1L << layer)) == 0 && (segment < 0 || Segment == segment);
            }
            private readonly float[] _rows;
            private readonly int[] _rowStates;
            private int _rowCount;

            internal AimRecording(bool bake, float seconds, float[] pitches, float[] twists, bool anchored)
            {
                _bake = bake;
                _anchored = anchored;
                _seconds = seconds;
                _pitches = pitches;
                _twists = twists;
                _total = pitches.Length + twists.Length > 0 ? Views * (TurnSeconds + seconds) : seconds;
                foreach (var parameter in _animator.parameters)
                {
                    if (parameter.type != AnimatorControllerParameterType.Float) continue;
                    _floats.Add((parameter.name, parameter.nameHash));
                    if (parameter.name == PitchParameter) _pitchHash = parameter.nameHash;
                    else if (parameter.name == TwistParameter) _twistHash = parameter.nameHash;
                }
                if (bake) return;
                // Room for 300 frames a second; nothing is made while it runs.
                _width = Columns + 2 * _layers + _floats.Count;
                _rows = new float[(int)(_total * 300) * _width];
                _rowStates = new int[(int)(_total * 300) * (_layers + 1)];
            }

            // Every pitch at every twist, the pitch counting fastest.
            private int Views => Math.Max(1, _pitches.Length) * Math.Max(1, _twists.Length);

            private Transform Frame => _sights.Frame is not null && Alive(_sights.Frame) ? _sights.Frame : _heldTransform;

            // Which view the recording holds t seconds into its still part, turning to it as it moves on and back to where it
            // was once done: -1 then. Its frames count once the view has been there TurnSeconds; with none to turn to, at once.
            private int Segment(float t, out bool settled)
            {
                settled = true;
                if (_pitches.Length + _twists.Length == 0) return t < _seconds ? 0 : -1;
                var span = TurnSeconds + _seconds;
                var segment = t < span * Views ? (int)(t / span) : -1;
                if (segment != _segment)
                {
                    if (_segment < 0) _restDown = _pitch._targetAngles.x;
                    if (_pitches.Length > 0) TurnView(segment >= 0 ? -_pitches[segment % _pitches.Length] : _restDown);
                    if (_twists.Length > 0) Twist(segment >= 0 ? _twists[segment / Math.Max(1, _pitches.Length)] : float.NaN);
                    _segment = segment;
                }
                settled = segment >= 0 && t - segment * span >= TurnSeconds;
                return segment;
            }

            // The view turned right of the legs by the degrees as the game's twist reads it, and NaN back to where it was. The
            // turn goes on the yaw's target and follow angles, as the look channel turns it.
            private void Twist(float degrees)
            {
                if (!Alive(_yaw)) return;
                var by = float.IsNaN(degrees) ? -_turnedRight : degrees - _animator.GetFloat(_twistHash) * TwistDegrees;
                _yaw.OffsetTargetAngles(0, by);
                _yaw.OffsetFollowAngles(0, by);
                if (LookOpen) _appliedYaw += by;
                _turnedRight += by;
            }

            // Pitch down positive, as the look channel turns it, so an owner doesn't read the turn as the player's pull.
            private static void TurnView(float down)
            {
                if (!Alive(_pitch)) return;
                var limit = _pitch._rotationRange.x * .5f;
                var by = Mathf.Clamp(down, -limit, limit) - _pitch._targetAngles.x;
                _pitch.OffsetTargetAngles(by, 0);
                _pitch.OffsetFollowAngles(by, 0);
                if (LookOpen) _appliedPitch += by;
            }

            internal void End(string result)
            {
                if (_segment >= 0 && _pitches.Length > 0) TurnView(_restDown);
                if (_segment >= 0 && _twists.Length > 0) Twist(float.NaN);
                _segment = -1;
                EndRecording(result);
            }

            internal void Before(Quaternion view)
            {
                var now = Time.unscaledTime;
                if (_heldPointer != _held)
                {
                    End("stopped: the weapon was put away");
                    return;
                }
                if (_bake)
                {
                    Bake(view, now);
                    return;
                }
                if (_startedAt < 0) _startedAt = now;
                Segment(now - _startedAt, out _);
                var inverse = Quaternion.Inverse(view);
                var eye = _view.position;
                var frame = Frame;
                _gameFrame = inverse * (frame.position - eye);
                _gameTurn = inverse * frame.rotation;
                _gameWrist = inverse * (_wrist.position - eye);
                _gameRear = inverse * (frame.TransformPoint(_sights.Rear) - eye);
                _gameFront = inverse * (frame.TransformPoint(_sights.Front) - eye);
            }

            // With the sights down, each layer's state; once they are up, every state each layer shows until they come down
            // (the raise, the hold, shots and their cycling); and after the first second, the pose at each pitch for the
            // bake's seconds.
            private void Bake(Quaternion view, float now)
            {
                var layers = _animator.layerCount;
                if (_restStates == null)
                {
                    _restStates = new int[layers];
                    _aimed = new HashSet<int>[layers];
                    for (var i = 0; i < layers; i++)
                    {
                        _restStates[i] = _animator.GetCurrentAnimatorStateInfo(i).m_FullPath;
                        _aimed[i] = new HashSet<int>();
                    }
                    return;
                }
                var settled = false;
                var segment = _startedAt >= 0 ? Segment(now - _startedAt, out settled) : -1;
                var still = segment >= 0;
                // A shot's state can outlast the aim (an emptied crossbow): what the layer rests in once the sights have been
                // down a while is not an aim state, though a shot still playing as they came down is. The game drops its aim
                // for a moment by itself too (the shotgun pumps from the hip and comes back up), so a short drop goes on.
                if (_loweredAt >= 0 && Held.Aiming) _loweredAt = -1;
                else if (_loweredAt >= 0 || (!Held.Aiming && _startedAt >= 0 && !still))
                {
                    if (_loweredAt < 0) _loweredAt = now;
                    if (now - _loweredAt < AfterSeconds) return;
                    _settled = new int[layers];
                    for (var i = 0; i < layers; i++) _settled[i] = _animator.GetCurrentAnimatorStateInfo(i).m_FullPath;
                    End(FinishBake());
                    return;
                }
                if (!Held.Aiming)
                {
                    if (_startedAt >= 0) End("stopped: the sights came down before the still part was done");
                    else if (now - _began > WaitSeconds) End("stopped: nobody aimed within " + WaitSeconds + " s");
                    _aimedAt = -1;
                    return;
                }
                var states = new int[layers];
                var times = new float[layers];
                var weights = new float[layers];
                var floats = new float[_floats.Count];
                for (var i = 0; i < floats.Length; i++) floats[i] = _animator.GetFloat(_floats[i].Hash);
                var fading = 0L;
                for (var i = 0; i < layers; i++)
                {
                    var info = _animator.GetCurrentAnimatorStateInfo(i);
                    (states[i], times[i], weights[i]) = (info.m_FullPath, info.m_NormalizedTime, _animator.GetLayerWeight(i));
                    _aimed[i].Add(states[i]);
                    if (!_animator.IsInTransition(i)) continue;
                    fading |= 1L << i;
                    _aimed[i].Add(_animator.GetNextAnimatorStateInfo(i).m_FullPath);
                }
                if (_aimedAt < 0)
                {
                    _aimedAt = now;
                    _raisedFrom = states;
                }
                if (now - _aimedAt < SettleSeconds) return;
                if (_startedAt < 0)
                {
                    _startedAt = now;
                    segment = Segment(0, out settled);
                    still = true;
                }
                if (still)
                {
                    if (!settled) return;
                    var inverse = Quaternion.Inverse(view);
                    var frame = Frame;
                    _samples.Add(new Sample(inverse * (frame.position - _view.position), inverse * frame.rotation, frame.lossyScale.x, states, times, weights,
                        floats, fading, segment, new Vec2(_pitchHash != 0 ? _animator.GetFloat(_pitchHash) : 0, _twistHash != 0 ? _animator.GetFloat(_twistHash) : 0),
                        MathF.Asin(Math.Clamp(_view.forward.y, -1f, 1f)) * 180 / MathF.PI, now));
                }
                else if (now - _startedAt > _total + WaitSeconds) End("stopped: the sights stayed up " + WaitSeconds + " s after the still part");
            }

            // The pose read before the weapon pose moved the arms, and again after.
            private Vector3 _gameFrame, _gameRear, _gameFront, _gameWrist;
            private Quaternion _gameTurn;

            internal void After(Quaternion view, Quaternion turn, Vector3 shift)
            {
                if (_bake || _recording != this) return;
                var now = Time.unscaledTime;
                var inverse = Quaternion.Inverse(view);
                var eye = _view.position;
                var frame = Frame;
                var row = _rowCount * _width;
                if (row + _width > _rows.Length || now - _startedAt >= _total)
                {
                    End(FinishTrace());
                    return;
                }
                var states = _rowCount++ * (_layers + 1);
                _rowStates[states] = _aimState;
                var r = _rows;
                for (var i = 0; i < _layers; i++)
                {
                    var info = _animator.GetCurrentAnimatorStateInfo(i);
                    _rowStates[states + 1 + i] = info.m_FullPath;
                    r[row + Columns + i] = _animator.GetLayerWeight(i);
                    r[row + Columns + _layers + i] = info.m_NormalizedTime;
                }
                for (var i = 0; i < _floats.Count; i++) r[row + Columns + 2 * _layers + i] = _animator.GetFloat(_floats[i].Hash);
                r[row] = now - _startedAt;
                r[row + 1] = Held.Aiming ? 1 : 0;
                r[row + 2] = _aimWeight;
                r[row + 3] = _view.forward.y;
                Put(r, row + 4, _gameFrame);
                Put(r, row + 7, _gameTurn);
                Put(r, row + 11, inverse * (frame.position - eye));
                Put(r, row + 14, inverse * frame.rotation);
                Put(r, row + 18, _gameWrist);
                Put(r, row + 21, _gameRear);
                Put(r, row + 24, _gameFront);
                Put(r, row + 27, inverse * (frame.TransformPoint(_sights.Rear) - eye));
                Put(r, row + 30, inverse * (frame.TransformPoint(_sights.Front) - eye));
                Put(r, row + 33, inverse * (Unity(_lineOrigin) - eye));
                Put(r, row + 36, inverse * Unity(_lineDirection));
                Put(r, row + 39, inverse * turn * view);
                Put(r, row + 43, inverse * shift);
                r[row + 46] = _pitchHash != 0 ? _animator.GetFloat(_pitchHash) : 0;
                r[row + 47] = _twistHash != 0 ? _animator.GetFloat(_twistHash) : 0;
            }

            private static void Put(float[] row, int at, Vector3 v)
            {
                row[at] = v.x;
                row[at + 1] = v.y;
                row[at + 2] = v.z;
            }

            private static void Put(float[] row, int at, Quaternion q)
            {
                row[at] = q.x;
                row[at + 1] = q.y;
                row[at + 2] = q.z;
                row[at + 3] = q.w;
            }

            // The layer the aim is on: of those whose state while held still differs from the one with the sights down, the
            // steadiest (a blink or a face changes now and then), then one named for the aim, then the first. Its aim states
            // are every state it showed while the sights were up but those it rested in with them down; each it was held
            // still in, out of any fade, often enough at every view has a mean pose at each, on a grid over the look
            // parameters the views turned (a pitch's value the mean of normCamX over its frames, a twist's of normCamY), with
            // how far the game's own sway carried the weapon about it. The other layers' states and weights while it was
            // held still go into the report. The definition is read back with the shipped ones' parser, so a bake is used
            // exactly as its file would be.
            private string FinishBake()
            {
                var count = _samples.Count;
                if (count < 10) return "not baked: only " + count + " frames were recorded";
                if ((_pitches.Length > 0 && _pitchHash == 0) || (_twists.Length > 0 && _twistHash == 0))
                    return "not baked: the game's animator has no " + (_pitchHash == 0 ? PitchParameter : TwistParameter);
                int layer = -1, steadiest = 0;
                for (var i = 0; i < _restStates.Length; i++)
                {
                    var (mode, frames) = Mode(i);
                    if (mode == _restStates[i] || frames < steadiest) continue;
                    if (frames == steadiest && (layer < 0 || !_animator.GetLayerName(i).Contains("aim", StringComparison.OrdinalIgnoreCase)
                        || _animator.GetLayerName(layer).Contains("aim", StringComparison.OrdinalIgnoreCase)))
                        continue;
                    (layer, steadiest) = (i, frames);
                }
                if (layer < 0) return "not baked: no layer of the game's animator changed with the aim";
                var states = new List<int>(_aimed[layer]);
                states.Remove(_restStates[layer]);
                states.Remove(_raisedFrom[layer]);
                states.Remove(_settled[layer]);
                var seen = new Dictionary<(int State, int Segment), int>();
                var held = new Dictionary<int, int>();
                foreach (var sample in _samples)
                {
                    if ((sample.Fading & (1L << layer)) != 0) continue;
                    var key = (sample.States[layer], sample.Segment);
                    seen[key] = seen.TryGetValue(key, out var n) ? n + 1 : 1;
                    held[key.Item1] = held.TryGetValue(key.Item1, out var m) ? m + 1 : 1;
                }
                var order = new List<int>(held.Keys);
                order.Sort((a, b) => held[b].CompareTo(held[a]));
                var name = _animator.GetLayerName(layer);
                var c = CultureInfo.InvariantCulture;
                var rows = Math.Max(1, _pitches.Length);
                var first = Axis(_pitches.Length, segment => segment % rows, at => at.X);
                var second = Axis(_twists.Length, segment => segment / rows, at => at.Y);
                var report = new StringBuilder(string.Format(c, "baked item {0} from {1} still frames: layer {2}, {3} aim state(s) ({4})",
                    _item, count, name, states.Count, string.Join(" ", states)));
                var poses = new List<string>();
                var anchors = new List<string>();
                foreach (var state in order)
                {
                    if (!states.Contains(state)) continue;
                    var baked = new List<(AimPose Pose, Vec2 At, int Segment, float Elevation, int Frames, float Moved, float Turned, string Over)>();
                    foreach (var (twist, twistAt) in second)
                        foreach (var (pitch, pitchAt) in first)
                        {
                            var segment = twist * rows + pitch;
                            if (!seen.TryGetValue((state, segment), out var frames) || frames < Math.Max(10, count / Views / 5)) continue;
                            var pose = Mean(layer, state, segment, out var moved, out var turned, out var elevation, out var over);
                            baked.Add((pose, new Vec2(pitchAt, twistAt), segment, elevation, frames, moved, turned, over));
                        }
                    // A state held still at only some of the views has no grid; it takes the main state's poses.
                    if (baked.Count != first.Count * second.Count)
                    {
                        if (baked.Count > 0) report.Append("; state ").Append(state.ToString(c)).Append(" held still at ").Append(baked.Count).Append(" of ")
                            .Append(first.Count * second.Count).Append(" views: left out");
                        continue;
                    }
                    report.Append("; state ").Append(state.ToString(c)).Append(':');
                    // Each view's parameters as its pose and its anchor tables list them.
                    var ats = new Dictionary<int, string>();
                    foreach (var (pose, at, segment, elevation, frames, moved, turned, over) in baked)
                    {
                        var values = (_pitches.Length > 0 ? at.X.ToString("0.####", c) : "") + (_pitches.Length > 0 && _twists.Length > 0 ? ", " : "")
                            + (_twists.Length > 0 ? at.Y.ToString("0.####", c) : "");
                        ats[segment] = values.Length > 0 ? "\"at\": [" + values + "], " : "";
                        poses.Add(string.Format(c, "        {{ \"state\": {0}, {1}\"frame\": [{2:0.###}, {3:0.###}, {4:0.###}], \"turn\": [{5:0.######}, {6:0.######}, {7:0.######}, {8:0.######}], \"scale\": {9:0.######} }}",
                            state, ats[segment], pose.Frame.x * 1000, pose.Frame.y * 1000, pose.Frame.z * 1000,
                            pose.Turn.x, pose.Turn.y, pose.Turn.z, pose.Turn.w, pose.Scale));
                        report.Append(string.Format(c, " {0:0.0} deg up{1} ({2} {3:0.000}, {4} {5:0.00}) {6} frames, {7}, sway {8:0.0} mm {9:0.00} deg;", elevation,
                            _twists.Length > 0 ? ", twist " + _twists[segment / rows].ToString("0.#", c) : "", PitchParameter, pose.At.X, TwistParameter, pose.At.Y,
                            frames, over, moved * 1000, turned));
                    }
                    if (!_anchored) continue;
                    // The body's idle goes with the main state, the one held longest: a table at each view, in the poses' order.
                    var (aimLoop, bodyLoops, bodyState) = AnchorOf(layer, state, baked.ConvertAll(view => (view.Pose, view.Segment)), anchors.Count == 0,
                        out var anchoring);
                    report.Append(' ').Append(anchoring).Append(';');
                    if (aimLoop != null) anchors.Add(AnchorJson(null, state, "", aimLoop));
                    if (bodyLoops == null) continue;
                    foreach (var view in baked) anchors.Add(AnchorJson(_animator.GetLayerName(0), bodyState, ats[view.Segment], bodyLoops[view.Segment]));
                }
                if (poses.Count == 0) return "not baked: the weapon was never held still in one aim state at every view on " + name;
                report.Append("; while held still").Append(DescribeLayers(layer));
                var parameters = new List<string>();
                if (_pitches.Length > 0) parameters.Add("\"" + PitchParameter + "\"");
                if (_twists.Length > 0) parameters.Add("\"" + TwistParameter + "\"");
                Aims.TryGetValue(_item, out var shipped);
                var json = "{\n  \"kind\": \"" + AimKind + "\",\n  \"schema\": 1,\n  \"definitions\": [\n    {\n      \"id\": \"item" + _item
                    + "\",\n      \"item\": " + _item + ",\n      \"layer\": \"" + name + "\",\n"
                    + (parameters.Count > 0 ? "      \"params\": [" + string.Join(", ", parameters) + "],\n" : "")
                    + (shipped is { ShotAlongSights: true } ? "      \"shot\": \"sights\",\n" : "")
                    + (shipped is { Zero: > 0 } ? "      \"zero\": " + shipped.Zero.ToString("0.###", c) + ",\n" : "")
                    + (shipped is { Speed: > 0 } ? "      \"speed\": " + shipped.Speed.ToString("0.#", c) + ",\n" : "")
                    + "      \"states\": [" + string.Join(", ", states) + "],\n      \"poses\": [\n" + string.Join(",\n", poses) + "\n      ]"
                    + (anchors.Count > 0 ? ",\n      \"anchor\": [\n" + string.Join(",\n", anchors) + "\n      ]" : "") + "\n    }\n  ]\n}\n";
                using var document = JsonDocument.Parse(json);
                if (!TryParseAim(default, document.RootElement.GetProperty("definitions")[0], out var aim, out var error)) return "not baked: " + error;
                var path = AimFile(_item + ".json");
                File.WriteAllText(path, json);
                Aims[_item] = aim;
                _aimFor = IntPtr.Zero;
                return report + " written to " + path + " and in use";
            }

            // An anchor table as its definition lists it, the shifts in millimetres; on the aim's own layer where none is
            // named, and at the view's parameters where they are given (as "\"at\": [...], ").
            private static string AnchorJson(string layer, int state, string at, Vec[] loop)
            {
                var c = CultureInfo.InvariantCulture;
                var shifts = Array.ConvertAll(loop, v => string.Format(c, "[{0:0.###}, {1:0.###}, {2:0.###}]", v.X * 1000, v.Y * 1000, v.Z * 1000));
                return "        { " + (layer != null ? "\"layer\": \"" + layer + "\", " : "") + "\"state\": " + state.ToString(c) + ", " + at + "\"shift\": ["
                    + string.Join(", ", shifts) + "] }";
            }

            // One axis of the grid: each of its views (a pitch or a twist) as the parameter read over all its frames, in the
            // order baked, a single 0 for an axis not turned. Past the clamp of the game's pitch two pitches read the same;
            // the first is kept.
            private List<(int Index, float At)> Axis(int count, Func<int, int> index, Func<Vec2, float> value)
            {
                var axis = new List<(int, float)>();
                for (var i = 0; i < Math.Max(1, count); i++)
                {
                    float sum = 0;
                    var n = 0;
                    foreach (var sample in _samples)
                        if (index(sample.Segment) == i)
                        {
                            sum += value(sample.At);
                            n++;
                        }
                    var at = count > 0 && n > 0 ? sum / n : 0;
                    if (n > 0 && !axis.Exists(other => Math.Abs(other.Item2 - at) < .002f)) axis.Add((i, at));
                }
                return axis;
            }

            // Every layer but the aim's while held still: the states it showed, in how many frames, and its weight's range;
            // then every float parameter's range.
            private string DescribeLayers(int aim)
            {
                var c = CultureInfo.InvariantCulture;
                var text = new StringBuilder();
                for (var i = 0; i < _restStates.Length; i++)
                {
                    if (i == aim) continue;
                    var seen = new Dictionary<int, int>();
                    float least = float.MaxValue, most = float.MinValue;
                    foreach (var sample in _samples)
                    {
                        seen[sample.States[i]] = seen.TryGetValue(sample.States[i], out var n) ? n + 1 : 1;
                        least = Math.Min(least, sample.Weights[i]);
                        most = Math.Max(most, sample.Weights[i]);
                    }
                    text.Append(string.Format(c, " {0} weight {1:0.###}-{2:0.###}", _animator.GetLayerName(i), least, most));
                    foreach (var (state, frames) in seen) text.Append(' ').Append(state.ToString(c)).Append('x').Append(frames.ToString(c));
                    text.Append(';');
                }
                for (var i = 0; i < _floats.Count; i++)
                {
                    float least = float.MaxValue, most = float.MinValue;
                    foreach (var sample in _samples)
                    {
                        least = Math.Min(least, sample.Floats[i]);
                        most = Math.Max(most, sample.Floats[i]);
                    }
                    text.Append(string.Format(c, " {0} {1:0.####}", _floats[i].Name, least)).Append(most > least ? string.Format(c, "-{0:0.####}", most) : "");
                }
                return text.ToString();
            }

            // A loop's round in seconds, from how far its layer's state time ran between two frames; 0 when it hardly ran.
            private static float Round(in Sample begin, in Sample end, int layer)
            {
                var ran = end.Times[layer] - begin.Times[layer];
                return ran > .05f ? (end.Time - begin.Time) / ran : 0;
            }

            // A layer's commonest state while held still, and in how many frames.
            private (int State, int Frames) Mode(int layer)
            {
                var seen = new Dictionary<int, int>();
                int mode = 0, most = 0;
                foreach (var sample in _samples)
                {
                    var n = seen[sample.States[layer]] = seen.TryGetValue(sample.States[layer], out var c) ? c + 1 : 1;
                    if (n > most) (most, mode) = (n, sample.States[layer]);
                }
                return (mode, most);
            }

            // The mean pose of a state at one of the views (all of them for -1). Two loops sway the weapon while it is held
            // still: the aim state's own (a rifle's aim idle goes round in 10.7 s) and the body's idle on the base layer (8.9 s,
            // a quarter of a degree either way), and a mean over part of either leans to wherever that part had it. So each
            // frame is weighted by its length and by a round of each loop convolved, rising over the shorter round, level,
            // and falling again, which takes both out. Otherwise whole rounds of the aim state's loop are taken (all the
            // frames with fewer than one), and the report says why: the view too short for both, or the body's idle held
            // still, as the game holds it while a rifle is aimed (BaseIdleSpeedMultiplier 0), where the pose keeps the
            // place in its round the body stopped at.
            private AimPose Mean(int layer, int state, int segment, out float moved, out float turned, out float elevation, out string over)
            {
                Sample begin = default, end = default;
                var any = false;
                foreach (var sample in _samples)
                {
                    if (!sample.Counts(layer, state, segment)) continue;
                    if (!any) begin = sample;
                    end = sample;
                    any = true;
                }
                var aim = Round(begin, end, layer);
                var body = layer != 0 && begin.States[0] == end.States[0] ? Round(begin, end, 0) : 0;
                var both = aim > 0 && body > 0 && end.Time - begin.Time >= aim + body;
                var loops = MathF.Floor(end.Times[layer] - begin.Times[layer]);
                var until = both || loops < 1 ? float.PositiveInfinity : begin.Times[layer] + loops;
                var c = CultureInfo.InvariantCulture;
                over = both ? string.Format(c, "a round of the aim's {0:0.00} s and the body's {1:0.00} s", aim, body)
                    : (loops >= 1 ? loops.ToString(c) + " round(s) of the aim's loop" : "part of a round")
                        + (layer == 0 ? ""
                            : begin.States[0] != end.States[0] ? ", the body's idle changed state"
                            : body == 0 ? string.Format(c, ", the body's idle held still at {0:0.00} of its round", begin.Times[0] % 1)
                            : aim > 0 ? string.Format(c, ", too short a view to take the body's {0:0.00} s out too ({1:0.0} s)", body, aim + body)
                            : "");
                float Weight(in Sample sample, float since)
                {
                    if (!both) return since;
                    var u = sample.Time - begin.Time;
                    return since * Math.Max(0, Math.Min(Math.Min(u, aim), Math.Min(body, aim + body - u)));
                }
                Vector3 frame = default;
                float x = 0, y = 0, z = 0, w = 0, scale = 0, total = 0, previous = begin.Time;
                var at = Vec2.Zero;
                elevation = 0;
                foreach (var sample in _samples)
                {
                    if (!sample.Counts(layer, state, segment) || sample.Times[layer] >= until) continue;
                    var weight = Weight(sample, sample.Time - previous);
                    previous = sample.Time;
                    if (weight <= 0) continue;
                    var q = sample.Turn;
                    // Sums one hemisphere, so q and -q, the same turn, add up.
                    var sign = begin.Turn.x * q.x + begin.Turn.y * q.y + begin.Turn.z * q.z + begin.Turn.w * q.w < 0 ? -weight : weight;
                    x += q.x * sign;
                    y += q.y * sign;
                    z += q.z * sign;
                    w += q.w * sign;
                    frame += sample.Frame * weight;
                    scale += sample.Scale * weight;
                    at += sample.At * weight;
                    elevation += sample.Elevation * weight;
                    total += weight;
                }
                var length = MathF.Sqrt(x * x + y * y + z * z + w * w);
                var mean = new AimPose
                {
                    State = state, At = at / total, Frame = frame / total, Scale = scale / total,
                    Turn = new Quaternion(x / length, y / length, z / length, w / length),
                };
                elevation /= total;
                moved = turned = 0;
                foreach (var sample in _samples)
                {
                    if (!sample.Counts(layer, state, segment) || sample.Times[layer] >= until) continue;
                    moved = Math.Max(moved, (sample.Frame - mean.Frame).magnitude);
                    var q = sample.Turn;
                    var dot = Math.Min(1f, Math.Abs(q.x * mean.Turn.x + q.y * mean.Turn.y + q.z * mean.Turn.z + q.w * mean.Turn.w));
                    turned = Math.Max(turned, 2 * MathF.Acos(dot) * 180 / MathF.PI);
                }
                return mean;
            }

            // A still frame for an anchor: its view, its times into the aim's state and the body's, whether the body's loop
            // counts in it, and how far the aim at its view's mean pose puts the rear sight off where it puts it at that pose.
            private readonly record struct Stray(int Segment, float Time, float Aim, float Body, bool Bodied, Vec Off);

            // A state's anchors from its still frames at the baked views: where the aim at each view's mean pose puts the
            // rear sight in each frame (turned about the sights frame as it turns them in play) against where it puts it at
            // that pose, as the sum of a rest of the view's own, the aim's loop by its part of the state's round, and, where
            // asked, the body's idle by its part of the base layer's round, a table at each view, each loop's parts summing
            // to nothing; each fitted to what the others leave, back and forth until settled. The body's idle sways the bow
            // more looking down than up (12-03: 2.3 mm at 30 degrees down, 2.0 level, 1.35 at 30 up, the same shape), so
            // each view has its own table, and needs a whole round of it in one state: over less, the view's rest and the
            // part of the round it saw can't be told apart (one table fitted from 3 s views left the peep 2.2 mm from the
            // eye on a trace it wasn't fitted to, where the aim's loop alone left it 0.9). The anchors are the loops with
            // their sign turned, the shift that takes each out; null where a loop's frames don't fill every part (the body's
            // at every view). The report says how far the rear sight strayed across the view about its rest, root mean
            // square and at worst, and how far once anchored.
            private (Vec[] Aim, Dictionary<int, Vec[]> Body, int BodyState) AnchorOf(int layer, int state, List<(AimPose Pose, int Segment)> views, bool body,
                out string report)
            {
                var c = CultureInfo.InvariantCulture;
                var aims = new Dictionary<int, (Quaternion Turn, Vector3 Rear)>();
                foreach (var (pose, segment) in views)
                {
                    var rear = pose.Frame + pose.Turn * (_sights.Rear * pose.Scale);
                    var line = pose.Frame + pose.Turn * (_sights.Front * pose.Scale) - rear;
                    var turn = Quaternion.FromToRotation(line.normalized, Vector3.forward);
                    aims[segment] = (turn, pose.Frame + turn * (rear - pose.Frame));
                }
                body &= layer != 0;
                var bodyState = body ? Mode(0).State : 0;
                // How far each view's frames ran round the body's loop in its one state.
                var spans = new Dictionary<int, (float Least, float Most)>();
                foreach (var sample in _samples)
                {
                    if (!body || !sample.Counts(layer, state, -1) || !sample.Counts(0, bodyState, -1)) continue;
                    var t = sample.Times[0];
                    spans[sample.Segment] = spans.TryGetValue(sample.Segment, out var s) ? (Math.Min(s.Least, t), Math.Max(s.Most, t)) : (t, t);
                }
                var frames = new List<Stray>();
                foreach (var sample in _samples)
                {
                    if (!sample.Counts(layer, state, -1) || !aims.TryGetValue(sample.Segment, out var aim)) continue;
                    var bodied = body && sample.Counts(0, bodyState, -1) && spans.TryGetValue(sample.Segment, out var span) && span.Most - span.Least >= 1;
                    frames.Add(new Stray(sample.Segment, sample.Time, sample.Times[layer], sample.Times[0], bodied,
                        Numerics(sample.Frame + aim.Turn * (sample.Turn * (_sights.Rear * sample.Scale)) - aim.Rear)));
                }
                var aimFilled = Filled(frames, f => f.Aim, f => true);
                if (aimFilled < AnchorParts)
                {
                    report = "not anchored: the still frames fill " + aimFilled + " of the " + AnchorParts + " parts of the aim's round (hold the aim longer)";
                    return default;
                }
                var byView = new Dictionary<int, List<Stray>>();
                foreach (var f in frames)
                {
                    if (!byView.TryGetValue(f.Segment, out var list)) byView[f.Segment] = list = new List<Stray>();
                    list.Add(f);
                }
                var bodyLoops = new Dictionary<int, Vec[]>();
                if (body)
                    foreach (var (segment, list) in byView)
                        if (Filled(list, f => f.Body, f => f.Bodied) == AnchorParts) bodyLoops[segment] = new Vec[AnchorParts];
                var withBody = body && bodyLoops.Count == views.Count;
                var aimLoop = new Vec[AnchorParts];
                var rests = new Dictionary<int, Vec>();
                Vec Rest(in Stray f) => rests.TryGetValue(f.Segment, out var r) ? r : Vec.Zero;
                Vec BodyPart(in Stray f) => withBody && f.Bodied ? bodyLoops[f.Segment][Part(f.Body)] : Vec.Zero;
                for (var round = 0; round < 40; round++)
                {
                    Fit(frames, aimLoop, f => f.Aim, f => true, f => f.Off - Rest(f) - BodyPart(f));
                    if (withBody)
                        foreach (var (segment, list) in byView)
                            Fit(list, bodyLoops[segment], f => f.Body, f => f.Bodied, f => f.Off - Rest(f) - aimLoop[Part(f.Aim)]);
                    foreach (var (segment, list) in byView)
                    {
                        var sum = Vec.Zero;
                        foreach (var f in list) sum += f.Off - aimLoop[Part(f.Aim)] - BodyPart(f);
                        rests[segment] = sum / list.Count;
                    }
                }
                var aimAnchor = Array.ConvertAll(aimLoop, v => -v);
                var bodyAnchors = new Dictionary<int, Vec[]>();
                if (withBody)
                    foreach (var (segment, loop) in bodyLoops) bodyAnchors[segment] = Array.ConvertAll(loop, v => -v);
                var before = Spread(frames.ConvertAll(f => f.Off - Rest(f)));
                var held = Spread(frames.ConvertAll(f => f.Off - Rest(f) + Loop(aimAnchor, f.Aim)));
                report = string.Format(c, "the rear sight strayed {0:0.0} mm across the view ({1:0.0} at worst), anchored to the aim's {2:0.00} s loop {3:0.0} ({4:0.0})",
                    before.Mean * 1000, before.Worst * 1000, Period(frames, f => f.Aim, f => true), held.Mean * 1000, held.Worst * 1000);
                if (withBody)
                {
                    var both = Spread(frames.ConvertAll(f => f.Off - Rest(f) + Loop(aimAnchor, f.Aim) + (f.Bodied ? Loop(bodyAnchors[f.Segment], f.Body) : Vec.Zero)));
                    // How far the body's idle carries the rear sight at its least and most swaying view.
                    float least = float.MaxValue, most = 0;
                    foreach (var loop in bodyAnchors.Values)
                    {
                        var reach = 0f;
                        foreach (var v in loop) reach = Math.Max(reach, MathF.Sqrt(v.X * v.X + v.Y * v.Y));
                        (least, most) = (Math.Min(least, reach), Math.Max(most, reach));
                    }
                    report += string.Format(c, " and the body's {0:0.00} s idle too (reaching {1:0.0} to {2:0.0} mm over the views) {3:0.0} ({4:0.0})",
                        Period(frames, f => f.Body, f => f.Bodied), least * 1000, most * 1000, both.Mean * 1000, both.Worst * 1000);
                }
                else if (body)
                    report += ", the body's idle not: " + bodyLoops.Count + " of the " + views.Count
                        + " views held a whole round of it in one state, and each needs one (bake 10 s a view)";
                return (aimAnchor, withBody ? bodyAnchors : null, bodyState);
            }

            // Which of the anchor's parts of a round a time into a loop falls in.
            private static int Part(float time) => Math.Min((int)((time - MathF.Floor(time)) * AnchorParts), AnchorParts - 1);

            // How many parts of a loop's round the frames it counts put at least 3 frames in.
            private static int Filled(List<Stray> frames, Func<Stray, float> time, Func<Stray, bool> counts)
            {
                var n = new int[AnchorParts];
                foreach (var f in frames)
                    if (counts(f)) n[Part(time(f))]++;
                return Array.FindAll(n, k => k >= 3).Length;
            }

            // A loop's parts as the mean of what the frames it counts leave in each, less the parts' own mean.
            private static void Fit(List<Stray> frames, Vec[] loop, Func<Stray, float> time, Func<Stray, bool> counts, Func<Stray, Vec> left)
            {
                var sums = new Vec[AnchorParts];
                var n = new int[AnchorParts];
                foreach (var f in frames)
                {
                    if (!counts(f)) continue;
                    var p = Part(time(f));
                    sums[p] += left(f);
                    n[p]++;
                }
                var centre = Vec.Zero;
                for (var i = 0; i < AnchorParts; i++) centre += loop[i] = sums[i] / n[i];
                centre /= AnchorParts;
                for (var i = 0; i < AnchorParts; i++) loop[i] -= centre;
            }

            // A loop's round in seconds over the frames it counts, view by view: the time they took against how far round
            // they ran.
            private static float Period(List<Stray> frames, Func<Stray, float> time, Func<Stray, bool> counts)
            {
                var spans = new Dictionary<int, (Stray First, Stray Last)>();
                foreach (var f in frames)
                    if (counts(f)) spans[f.Segment] = spans.TryGetValue(f.Segment, out var s) ? (s.First, f) : (f, f);
                float seconds = 0, rounds = 0;
                foreach (var (first, last) in spans.Values)
                {
                    seconds += last.Time - first.Time;
                    rounds += time(last) - time(first);
                }
                return rounds > 0 ? seconds / rounds : 0;
            }

            // How far the rear sight lies across the view from its mean, root mean square and at worst.
            private static (float Mean, float Worst) Spread(List<Vec> placed)
            {
                var mean = Vec.Zero;
                foreach (var p in placed) mean += p;
                mean /= placed.Count;
                float squares = 0, worst = 0;
                foreach (var p in placed)
                {
                    var across = (p.X - mean.X) * (p.X - mean.X) + (p.Y - mean.Y) * (p.Y - mean.Y);
                    squares += across;
                    worst = Math.Max(worst, across);
                }
                return (MathF.Sqrt(squares / placed.Count), MathF.Sqrt(worst));
            }

            private string FinishTrace()
            {
                var text = new StringBuilder();
                var c = CultureInfo.InvariantCulture;
                text.Append(string.Format(c, "# item {0}; sights rear {1:0.######} {2:0.######} {3:0.######}, front {4:0.######} {5:0.######} {6:0.######} in the frame's space; eye {7:0.###} {8:0.###} m; ",
                    _item, _sights.Rear.x, _sights.Rear.y, _sights.Rear.z, _sights.Front.x, _sights.Front.y, _sights.Front.z, _sights.Eye.x, _sights.Eye.y));
                text.Append(DescribeAim()).Append('\n');
                text.Append("# camera space, metres; turns as quaternions x y z w; ").Append(_pitches.Length + _twists.Length > 0
                    ? "pitches " + string.Join(" ", Array.ConvertAll(_pitches, p => p.ToString(c))) + " deg up at twists "
                        + string.Join(" ", Array.ConvertAll(_twists, p => p.ToString(c))) + " deg right, " + TurnSeconds.ToString(c) + " s to turn then "
                        + _seconds.ToString(c) + " s each\n"
                    : "the view where the player held it\n");
                text.Append("t,aiming,weight,state,elevation,game_x,game_y,game_z,game_qx,game_qy,game_qz,game_qw,drawn_x,drawn_y,drawn_z,drawn_qx,drawn_qy,drawn_qz,drawn_qw,"
                    + "wrist_x,wrist_y,wrist_z,game_rear_x,game_rear_y,game_rear_z,game_front_x,game_front_y,game_front_z,rear_x,rear_y,rear_z,front_x,front_y,front_z,"
                    + "shot_x,shot_y,shot_z,shot_dx,shot_dy,shot_dz,turn_qx,turn_qy,turn_qz,turn_qw,shift_x,shift_y,shift_z," + PitchParameter + "," + TwistParameter);
                for (var i = 0; i < _layers; i++)
                {
                    var layer = _animator.GetLayerName(i).Replace(',', ' ');
                    text.Append(',').Append(layer).Append("_state,").Append(layer).Append("_weight,").Append(layer).Append("_time");
                }
                foreach (var (name, _) in _floats) text.Append(",float_").Append(name);
                text.Append('\n');
                for (var i = 0; i < _rowCount; i++)
                {
                    var row = i * _width;
                    var states = i * (_layers + 1);
                    text.Append(_rows[row].ToString("0.0000", c)).Append(',').Append(_rows[row + 1].ToString(c)).Append(',').Append(_rows[row + 2].ToString("0.0000", c))
                        .Append(',').Append(_rowStates[states].ToString(c));
                    for (var j = 3; j < Columns; j++) text.Append(',').Append(_rows[row + j].ToString("0.0000000", c));
                    for (var j = 0; j < _layers; j++)
                        text.Append(',').Append(_rowStates[states + 1 + j].ToString(c)).Append(',').Append(_rows[row + Columns + j].ToString("0.####", c))
                            .Append(',').Append(_rows[row + Columns + _layers + j].ToString("0.#####", c));
                    for (var j = 0; j < _floats.Count; j++) text.Append(',').Append(_rows[row + Columns + 2 * _layers + j].ToString("0.####", c));
                    text.Append('\n');
                }
                var path = AimFile("trace-" + _item + "-" + DateTime.Now.ToString("HHmmss", c) + ".csv");
                File.WriteAllText(path, text.ToString());
                return "traced item " + _item + ": " + _rowCount + " frames written to " + path;
            }
        }
    }
}
