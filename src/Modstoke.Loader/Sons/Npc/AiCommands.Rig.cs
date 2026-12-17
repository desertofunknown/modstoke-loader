// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Globalization;
using Modstoke.Loader;
using Modstoke.Sons.Gameplay;
using UnityEngine;

namespace Modstoke.Sons.Npc;

// The test rig, on the authority: where this machine's player stands and looks, standing him up, test viewers the game
// counts as a player's eyes (for a dedicated server with nobody near a village), and a fixed target: the player taken to
// a distance from an NPC that stays put (a tied mutant), facing it, or an NPC put down in front of him with every group
// of its rig held until released (that holds a calm NPC; one in a fight walks back to him within seconds), a tied
// mutant the game counts as an enemy, to throw at, and a death with nobody's hand in it, for what comes after one; and
// a player who defends himself: turns to the nearest cannibal and shoots it with the gun in his hand.
internal static partial class AiCommands
{
    private const float TargetMetres = 28f, TargetMinutes = 10f, AimMostSeconds = 20f;
    // The defending player: picks the nearest cannibal this often, turns at most this fast (a quick player's flick), and
    // fires only with the view this close to its chest.
    private const float DefendPickSeconds = .4f, DefendTurnDegrees = 300f, DefendOnDegrees = 4f, DefendMostSeconds = 600f;
    private static readonly List<(int Id, GameObject Eye)> Viewers = new();
    private static readonly List<IDisposable> TargetHolds = new();
    private static int _target, _viewerId, _aimNpc, _foe;
    private static float _aimHeight, _aimUntil, _foeUntil;
    // A place the view is held on instead of an NPC: a pickup or anything else that shows a prompt when looked at.
    private static Vector3 _aimPlace;
    private static bool _aimAtPlace;
    private static NpcInfo[] _near = new NpcInfo[64];
    private static int _defendNpc, _shots, _reloads, _picks;
    private static float _defendUntil, _defendEvery, _defendMetres, _nextPick, _nextShot, _defendStarted;

    private static void RegisterRig()
    {
        ServerHosting.RegisterCommand("ai.rig", "ai.rig where | stand | light | viewer add [x y z] | viewer remove <id|all> | viewer list | "
            + "face <npc id|at x y z> [metres] | aim <npc id> [height] [seconds] | aim at x y z [seconds] | target [nearest|<npc id>] [metres] [minutes] | target release | "
            + "foe <npc id> [minutes] | foe release | kill <npc id|nearest> | hurt <npc id|nearest> [share] | defend <seconds> [every] [metres] | defend stop: "
            + "the test rig; where and stand read and stand "
            + "up this machine's player, light sets the molotov or torch in his hand alight, viewer adds eyes the game counts as a player's (at x y z, or where you stand), face takes you to that "
            + "distance from an NPC that stays put (a tied mutant) or a place, facing it, aim says how far to turn the view onto an NPC's chest (or the height given) "
            + "or onto a place, and, with seconds, keeps the view on it that long, "
            + "and target puts an NPC down in front of you and holds every group "
            + "its rig has (a calm one stays; one in a fight walks back to you). face and target are 28 m unless given. foe switches a tied captive's own "
            + "stimulus back on, so the game counts it as an enemy and throws at it where it is tied (10 min unless given). kill puts an NPC down with the game's own "
            + "damage and nobody's hand in it; hurt takes it down to that share of its health (0.05 unless given), so a cannibal falls dying. defend "
            + "turns you to the nearest living cannibal within the metres (15 unless given) and fires the gun in your hand at it every that many seconds "
            + "(1.5 unless given, 0 to only turn), reloading it when empty (single player).", request => Rig(request.Arguments));
        GameRuntime.WorldChanged += _ => ForgetRig();
    }

    private static ServerHostReply Rig(string arguments)
    {
        var args = arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (!GameplayAuthority.IsAuthority) return ServerHostReply.Ok(null, "the rig runs on the server, not here");
        try
        {
            return (args.Length > 0 ? args[0] : "where") switch
            {
                "where" => ServerHostReply.Ok(null, Pose()),
                "stand" => ServerHostReply.Ok(null, Stand()),
                "light" => ServerHostReply.Ok(null, Light()),
                "viewer" => ServerHostReply.Ok(null, Viewer(args)),
                "face" => ServerHostReply.Ok(null, Face(args)),
                "aim" => ServerHostReply.Ok(null, AimView(args)),
                "target" => ServerHostReply.Ok(null, Target(args)),
                "foe" => ServerHostReply.Ok(null, Foe(args)),
                "kill" => ServerHostReply.Ok(null, Kill(args)),
                "hurt" => ServerHostReply.Ok(null, Hurt(args)),
                "defend" => ServerHostReply.Ok(null, Defend(args)),
                _ => ServerHostReply.Fail("invalid-arguments", "unknown: " + args[0])
            };
        }
        catch (Exception error) { return ServerHostReply.Fail("failed", error.GetType().Name + " " + error.Message); }
    }

    private static string Pose()
    {
        var player = TheForest.Utils.LocalPlayer.Transform;
        if (!LiveObject(player)) return "no local player";
        var view = TheForest.Utils.LocalPlayer.MainCamTr;
        var angles = LiveObject(view) ? view.eulerAngles : player.eulerAngles;
        var pitch = angles.x > 180 ? angles.x - 360 : angles.x;
        var fp = TheForest.Utils.LocalPlayer.FpCharacter;
        var stance = LiveObject(fp) ? (fp.Grounded ? "grounded" : "in the air") + (fp.IsCrouchActive ? ", crouched" : "") + (fp.Sitting ? ", sitting" : "")
            : "no character";
        var p = player.position;
        var eyes = LiveObject(view) ? view.position.y - p.y : 0;
        return "at " + At(new System.Numerics.Vector3(p.x, p.y, p.z)) + ", facing " + angles.y.ToString("0", CultureInfo.InvariantCulture) + ", pitch "
            + pitch.ToString("0", CultureInfo.InvariantCulture) + ", eyes " + eyes.ToString("0.00", CultureInfo.InvariantCulture) + " m up; " + stance;
    }

    // Crouch let go and the game's own stand-up, as the stand input does.
    private static string Stand()
    {
        var fp = TheForest.Utils.LocalPlayer.FpCharacter;
        if (!LiveObject(fp)) return "no local player";
        var before = Pose();
        if (fp.IsCrouchActive) fp.disableToggledCrouch();
        fp.StandUp();
        return "before: " + before + "\nnow: " + Pose();
    }

    // A held molotov or torch set alight the way the game's own fire lights one, in place of the lighter key.
    private static string Light()
    {
        var player = TheForest.Utils.LocalPlayer.Transform;
        if (!LiveObject(player)) return "no local player";
        var molotov = player.GetComponentInChildren<global::Sons.Weapon.MolotovWeaponController>();
        if (LiveObject(molotov))
        {
            molotov.Burn();
            return "lit the molotov in hand";
        }
        var torch = player.GetComponentInChildren<global::Sons.Weapon.TorchWeaponController>();
        if (!LiveObject(torch)) return "nothing in hand to light";
        torch.Burn();
        return "lit the torch in hand";
    }

    // The game's own spawn teleport, on the NPC's side the player came from, then the stand-up.
    private static string Face(string[] args)
    {
        var at = 1;
        var player = TheForest.Utils.LocalPlayer.Transform;
        Vector3 target;
        string what;
        if (args.Length > at && args[at] == "at")
        {
            at++;
            if (!TryPlace(args, ref at, out var place) || args.Length < 5) return "face at x y z [metres]";
            if (!LiveObject(player)) return "no local player";
            (target, what) = (new Vector3(place.X, place.Y, place.Z), "the place");
        }
        else
        {
            if (!TryScope(args, ref at, out var scope, out var why) || !scope.IsNpc) return why ?? "face takes one NPC, or at x y z";
            var actor = NpcDirectory.FindActor(scope.Id);
            if (actor == null || !LiveObject(player)) return "npc " + scope.Id + " is not real near a local player";
            (target, what) = (actor.transform.position, "npc " + scope.Id);
        }
        var metres = args.Length > at && TryNumber(args[at], out var m) ? Math.Clamp(m, 3f, 80f) : TargetMetres;
        var away = player.position - target;
        away.y = 0;
        if (away.sqrMagnitude < 0.01f) away = Vector3.forward;
        away.Normalize();
        var spot = target + away * metres;
        if (Physics.Raycast(spot + Vector3.up * 30f, Vector3.down, out var ground, 60f, 1 << 26 | 1)) spot = ground.point;
        TheForest.Utils.LocalPlayer.TeleportToForPlayerSpawn(spot, Quaternion.LookRotation(-away));
        var stood = Stand();
        var flat = new Vector3(target.x - spot.x, 0, target.z - spot.z).magnitude;
        return what + " " + flat.ToString("0.0", CultureInfo.InvariantCulture) + " m in front of you, from "
            + At(new System.Numerics.Vector3(spot.x, spot.y, spot.z)) + "\n" + stood;
    }

    // How far the view has to turn, across and up or down, to look at an NPC (pitch positive down, as the camera's own
    // angle). With seconds, the view is kept on it every frame that long, through the player's own look rotators, so the
    // shot the mouse then fires is aimed wherever the NPC walks: the shot itself stays the player's.
    private static string AimView(string[] args)
    {
        var at = 1;
        if (args.Length > at && args[at] == "at") return AimAtPlace(args);
        if (!TryScope(args, ref at, out var scope, out var why) || !scope.IsNpc) return why ?? "aim takes one NPC, or at x y z";
        var height = args.Length > at && TryNumber(args[at], out var h) ? h : 1.2f;
        at++;
        if (!Sight(scope.Id, height, out var metres, out var across, out var down)) return "npc " + scope.Id + " is not real near a local player";
        var held = "";
        if (args.Length > at && TryNumber(args[at], out var seconds))
        {
            (_aimNpc, _aimHeight, _aimUntil, _aimAtPlace) = (scope.Id, height, Time.unscaledTime + Math.Clamp(seconds, 0.5f, AimMostSeconds), false);
            held = ", held " + Math.Clamp(seconds, 0.5f, AimMostSeconds).ToString("0.#", CultureInfo.InvariantCulture) + " s";
        }
        return "npc " + scope.Id + " at " + metres.ToString("0.0", CultureInfo.InvariantCulture) + " m: turn " + across.ToString("0.00", CultureInfo.InvariantCulture)
            + " " + down.ToString("0.00", CultureInfo.InvariantCulture) + held;
    }

    private static string AimAtPlace(string[] args)
    {
        if (args.Length < 5 || !TryNumber(args[2], out var x) || !TryNumber(args[3], out var y) || !TryNumber(args[4], out var z))
            return "aim at x y z [seconds]";
        var place = new Vector3(x, y, z);
        if (!SightTo(place, out var metres, out var across, out var down)) return "no local player";
        var held = "";
        if (args.Length > 5 && TryNumber(args[5], out var seconds))
        {
            var hold = Math.Clamp(seconds, 0.5f, AimMostSeconds);
            (_aimNpc, _aimPlace, _aimAtPlace, _aimUntil) = (0, place, true, Time.unscaledTime + hold);
            held = ", held " + hold.ToString("0.#", CultureInfo.InvariantCulture) + " s";
        }
        return "the place at " + metres.ToString("0.0", CultureInfo.InvariantCulture) + " m: turn " + across.ToString("0.00", CultureInfo.InvariantCulture)
            + " " + down.ToString("0.00", CultureInfo.InvariantCulture) + held;
    }

    // Every frame: a foe whose time is up let go; while an aim is held, the view turned the rest of the way onto the NPC or place.
    internal static void TickRig()
    {
        if (_foe != 0 && Time.unscaledTime > _foeUntil) ReleaseFoe();
        if (_defendUntil > 0) TickDefend();
        if (_aimNpc == 0 && !_aimAtPlace) return;
        var sighted = _aimAtPlace ? SightTo(_aimPlace, out _, out var across, out var down) : Sight(_aimNpc, _aimHeight, out _, out across, out down);
        if (Time.unscaledTime > _aimUntil || !sighted)
        {
            (_aimNpc, _aimAtPlace) = (0, false);
            return;
        }
        var body = TheForest.Utils.LocalPlayer.MainRotator;
        var view = TheForest.Utils.LocalPlayer.CamRotator;
        if (!LiveObject(body) || !LiveObject(view)) return;
        // Half the way each frame: the rotators move the view in their own update, which may come after this one.
        body.OffsetTargetAngles(0, across * 0.5f);
        body.OffsetFollowAngles(0, across * 0.5f);
        view.OffsetTargetAngles(down * 0.5f, 0);
        view.OffsetFollowAngles(down * 0.5f, 0);
    }

    private static string Defend(string[] args)
    {
        if (args.Length > 1 && args[1] == "stop") return StopDefending();
        if (GameplayAuthority.Mode != GameplayMode.Offline) return "defend is for single player";
        if (args.Length < 2 || !TryNumber(args[1], out var seconds)) return "defend <seconds> [every] [metres] | defend stop";
        _defendEvery = args.Length > 2 && TryNumber(args[2], out var every) ? Math.Clamp(every, 0f, 30f) : 1.5f;
        _defendMetres = args.Length > 3 && TryNumber(args[3], out var metres) ? Math.Clamp(metres, 3f, 60f) : 15f;
        var now = Time.unscaledTime;
        (_defendStarted, _defendUntil, _nextPick, _nextShot, _defendNpc, _shots, _reloads, _picks) =
            (now, now + Math.Clamp(seconds, 1f, DefendMostSeconds), now, now + _defendEvery, 0, 0, 0, 0);
        (_aimNpc, _aimAtPlace) = (0, false);
        var gun = HeldGun();
        return "defending " + Math.Clamp(seconds, 1f, DefendMostSeconds).ToString("0.#", CultureInfo.InvariantCulture) + " s: turning to the nearest cannibal within "
            + _defendMetres.ToString("0.#", CultureInfo.InvariantCulture) + " m"
            + (_defendEvery <= 0 ? "" : gun == null ? ", no gun in hand to fire" : ", firing the held " + gun.name + " every "
                + _defendEvery.ToString("0.#", CultureInfo.InvariantCulture) + " s");
    }

    private static string StopDefending()
    {
        if (_defendUntil <= 0) return "not defending";
        _defendUntil = 0;
        return "defended " + (Time.unscaledTime - _defendStarted).ToString("0", CultureInfo.InvariantCulture) + " s: " + _picks + " turn(s) to a new cannibal, "
            + _shots + " shot(s), " + _reloads + " reload(s)";
    }

    // Every frame while defending: the nearest living cannibal picked now and then, the view turned onto its chest at a
    // player's speed, and the gun fired once the view is on it.
    private static void TickDefend()
    {
        var now = Time.unscaledTime;
        if (now > _defendUntil)
        {
            StopDefending();
            return;
        }
        var view = TheForest.Utils.LocalPlayer.MainCamTr;
        if (!LiveObject(view)) return;
        if (now >= _nextPick)
        {
            _nextPick = now + DefendPickSeconds;
            if (_near.Length < NpcDirectory.ActiveCount) _near = new NpcInfo[NpcDirectory.ActiveCount * 2];
            var count = NpcDirectory.CopyActive(_near);
            var from = view.position;
            var (best, nearest) = (0, _defendMetres * _defendMetres);
            for (var i = 0; i < count; i++)
            {
                var npc = _near[i];
                if (npc.Kind != NpcKind.Cannibal || npc.IsDead || !npc.IsReal) continue;
                var dx = npc.Position.X - from.x;
                var dz = npc.Position.Z - from.z;
                var flat = dx * dx + dz * dz;
                if (flat < nearest) (best, nearest) = (npc.Id, flat);
            }
            if (best != 0 && best != _defendNpc) _picks++;
            _defendNpc = best;
        }
        if (_defendNpc == 0 || !Sight(_defendNpc, 1.2f, out _, out var across, out var down)) return;
        var body = TheForest.Utils.LocalPlayer.MainRotator;
        var eye = TheForest.Utils.LocalPlayer.CamRotator;
        if (!LiveObject(body) || !LiveObject(eye)) return;
        var most = DefendTurnDegrees * Time.unscaledDeltaTime;
        var turn = Mathf.Clamp(across, -most, most);
        var tilt = Mathf.Clamp(down, -most, most);
        body.OffsetTargetAngles(0, turn);
        body.OffsetFollowAngles(0, turn);
        eye.OffsetTargetAngles(tilt, 0);
        eye.OffsetFollowAngles(tilt, 0);
        if (_defendEvery <= 0 || now < _nextShot || Mathf.Abs(across) > DefendOnDegrees || Mathf.Abs(down) > DefendOnDegrees) return;
        var gun = HeldGun();
        if (gun == null) return;
        _nextShot = now + _defendEvery;
        var held = Combat.WeaponHandling.Held;
        if (held.IsHeld && held.Ammo <= 0)
        {
            if (!held.Reloading && gun.CanReload())
            {
                gun.Reload();
                _reloads++;
            }
            return;
        }
        gun.TriggerFireWeapon();
        _shots++;
    }

    private static global::Sons.Weapon.RangedWeaponController HeldGun()
    {
        var inventory = TheForest.Utils.LocalPlayer.Inventory;
        var item = LiveObject(inventory) ? inventory.RightHandItem?.ItemObject : null;
        var gun = LiveObject(item) ? item.GetComponentInChildren<global::Sons.Weapon.RangedWeaponController>(true) : null;
        return LiveObject(gun) ? gun : null;
    }

    private static bool Sight(int npc, float height, out float metres, out float across, out float down)
    {
        metres = across = down = 0;
        var actor = NpcDirectory.FindActor(npc);
        return actor != null && SightTo(actor.transform.position + Vector3.up * height, out metres, out across, out down);
    }

    private static bool SightTo(Vector3 target, out float metres, out float across, out float down)
    {
        metres = across = down = 0;
        var view = TheForest.Utils.LocalPlayer.MainCamTr;
        if (!LiveObject(view)) return false;
        var line = target - view.position;
        metres = line.magnitude;
        var yaw = Mathf.Atan2(line.x, line.z) * Mathf.Rad2Deg;
        var pitch = -Mathf.Asin(Mathf.Clamp(line.y / metres, -1f, 1f)) * Mathf.Rad2Deg;
        var angles = view.eulerAngles;
        across = Mathf.DeltaAngle(angles.y, yaw);
        down = pitch - (angles.x > 180 ? angles.x - 360 : angles.x);
        return true;
    }

    private static string Viewer(string[] args)
    {
        var lines = new List<string>();
        if (args.Length > 1 && args[1] == "add")
        {
            var at = 2;
            System.Numerics.Vector3 place;
            if (args.Length >= 5 && TryNumber(args[2], out var x) && TryNumber(args[3], out var y) && TryNumber(args[4], out var z)) place = new(x, y, z);
            else if (!TryPlace(args, ref at, out place)) return "no place given and no local player";
            var eye = new GameObject("Modstoke test viewer " + ++_viewerId);
            eye.transform.position = new UnityEngine.Vector3(place.X, place.Y + 1.6f, place.Z);
            eye.AddComponent<global::Sons.Player.PlayerViewLocation>();
            Viewers.Add((_viewerId, eye));
            lines.Add("viewer " + _viewerId + " at " + At(place));
        }
        else if (args.Length > 2 && args[1] == "remove")
        {
            for (var i = Viewers.Count - 1; i >= 0; i--)
            {
                if (args[2] != "all" && args[2] != Viewers[i].Id.ToString(CultureInfo.InvariantCulture)) continue;
                if (LiveObject(Viewers[i].Eye)) UnityEngine.Object.Destroy(Viewers[i].Eye);
                lines.Add("viewer " + Viewers[i].Id + " removed");
                Viewers.RemoveAt(i);
            }
        }
        var list = Endnight.Utilities.PlayerLocation.GetViewerList();
        lines.Add(Viewers.Count + " test viewer(s); the game counts " + (list is null ? 0 : list.Count) + " viewer(s)");
        foreach (var (id, eye) in Viewers)
        {
            if (!LiveObject(eye)) continue;
            var p = eye.transform.position;
            lines.Add("  " + id + " at " + At(new System.Numerics.Vector3(p.x, p.y, p.z)));
        }
        return string.Join("\n", lines);
    }

    private static string Target(string[] args)
    {
        if (args.Length > 1 && args[1] == "release") return ReleaseTarget();
        var at = 1;
        if (!TryScope(args, ref at, out var scope, out var why) || !scope.IsNpc) return why ?? "target takes one NPC";
        var metres = args.Length > at && TryNumber(args[at], out var m) ? Math.Clamp(m, 3f, 80f) : TargetMetres;
        var minutes = args.Length > at + 1 && TryNumber(args[at + 1], out var t) ? Math.Clamp(t, 0.5f, 60f) : TargetMinutes;
        var actor = NpcDirectory.FindActor(scope.Id);
        var player = TheForest.Utils.LocalPlayer.Transform;
        if (actor == null || !LiveObject(player) || !Facing(out var yaw)) return "npc " + scope.Id + " is not real near a local player";
        ReleaseTarget();
        var radians = yaw * MathF.PI / 180f;
        var forward = new UnityEngine.Vector3(MathF.Sin(radians), 0, MathF.Cos(radians));
        var spot = player.position + forward * metres;
        if (Physics.Raycast(spot + UnityEngine.Vector3.up * 30f, UnityEngine.Vector3.down, out var ground, 60f, 1 << 26 | 1)) spot = ground.point;
        actor.SetPositionAndRotation(spot, Quaternion.LookRotation(-forward), false);
        foreach (var name in NpcBehaviours.Names(actor)) TargetHolds.Add(NpcThoughtPolicy.Hold(name, scope, minutes * 60f));
        _target = scope.Id;
        var flat = new UnityEngine.Vector3(spot.x - player.position.x, 0, spot.z - player.position.z).magnitude;
        return "npc " + scope.Id + " put down at " + At(new System.Numerics.Vector3(spot.x, spot.y, spot.z)) + ", " + flat.ToString("0.0", CultureInfo.InvariantCulture)
            + " m in front of you, " + TargetHolds.Count + " group(s) held for " + minutes.ToString("0.#", CultureInfo.InvariantCulture) + " min";
    }

    // Capture switches a mutant's own stimulus off and its captive one on (VailActor.OnCapturedStateChanged), and the
    // game lets go of a throw's target whose stimulus is off, so a tied mutant took no throws. With its own back on, the
    // game counts it as an enemy again, still tied where it stands: the family may go for it as well as throw at it.
    private static string Foe(string[] args)
    {
        if (args.Length > 1 && args[1] == "release") return ReleaseFoe();
        var at = 1;
        if (!TryScope(args, ref at, out var scope, out var why) || !scope.IsNpc) return why ?? "foe takes one NPC";
        var minutes = args.Length > at && TryNumber(args[at], out var m) ? Math.Clamp(m, 0.5f, 60f) : TargetMinutes;
        var actor = NpcDirectory.FindActor(scope.Id);
        if (actor == null) return "npc " + scope.Id + " is not real near a local player";
        var own = actor._actorStimuli;
        if (!LiveObject(own) || !LiveObject(actor._capturedStimuli) || !actor._capturedStimuli.enabled) return "npc " + scope.Id + " is no captive";
        ReleaseFoe();
        own.enabled = true;
        (_foe, _foeUntil) = (scope.Id, Time.unscaledTime + minutes * 60f);
        return "npc " + scope.Id + " " + actor.TypeId + " counts as an enemy for " + minutes.ToString("0.#", CultureInfo.InvariantCulture) + " min (its stimulus is "
            + (own.isActiveAndEnabled ? "on" : "still off") + ")";
    }

    // A foe the game has freed meanwhile keeps the stimulus the game gave it back.
    private static string ReleaseFoe()
    {
        var was = _foe;
        if (was == 0) return "no foe";
        _foe = 0;
        var actor = NpcDirectory.FindActor(was);
        if (actor == null || !LiveObject(actor._capturedStimuli) || !actor._capturedStimuli.enabled || !LiveObject(actor._actorStimuli))
            return "npc " + was + " let go; it is no captive now";
        actor._actorStimuli.enabled = false;
        return "npc " + was + " is a captive again";
    }

    // The health taken through the game's own damage, so the death is an ordinary one that no player is charged with.
    private static string Kill(string[] args)
    {
        var at = 1;
        if (!TryScope(args, ref at, out var scope, out var why) || !scope.IsNpc) return why ?? "kill takes one NPC";
        var actor = NpcDirectory.FindActor(scope.Id);
        if (actor == null || actor.IsDead()) return "npc " + scope.Id + " is not alive near a player";
        var health = actor.GetHealth();
        actor.DamageActor(health + 1000f, false);
        var p = actor.transform.position;
        return "npc " + scope.Id + " " + actor.TypeId + " of family " + actor.FamilyId + " at " + At(new System.Numerics.Vector3(p.x, p.y, p.z))
            + ": health " + health.ToString("0", CultureInfo.InvariantCulture) + " to " + actor.GetHealth().ToString("0", CultureInfo.InvariantCulture);
    }

    // Down to a share of its health (a twentieth unless given) through the game's own damage, nobody's hand in it: low
    // enough that a cannibal falls dying, as one beaten in a fight does.
    private static string Hurt(string[] args)
    {
        var at = 1;
        if (!TryScope(args, ref at, out var scope, out var why) || !scope.IsNpc) return why ?? "hurt takes one NPC";
        var share = args.Length > at && float.TryParse(args[at], NumberStyles.Float, CultureInfo.InvariantCulture, out var s) ? Math.Clamp(s, 0.01f, 1f) : 0.05f;
        var actor = NpcDirectory.FindActor(scope.Id);
        if (actor == null || actor.IsDead()) return "npc " + scope.Id + " is not alive near a player";
        var health = actor.GetHealth();
        var most = NpcActions.TryReadHealth(scope.Id, out _, out var maximum, out _) && maximum > 0 ? maximum : health;
        var damage = health - most * share;
        if (damage > 0) actor.DamageActor(damage, false);
        NpcActions.TryReadHealth(scope.Id, out var left, out _, out var dying);
        return "npc " + scope.Id + " " + actor.TypeId + " of family " + actor.FamilyId + ": health " + health.ToString("0", CultureInfo.InvariantCulture)
            + " to " + left.ToString("0", CultureInfo.InvariantCulture) + " of " + most.ToString("0", CultureInfo.InvariantCulture) + (dying ? ", dying" : "");
    }

    private static string ReleaseTarget()
    {
        foreach (var hold in TargetHolds) hold.Dispose();
        var released = TargetHolds.Count;
        TargetHolds.Clear();
        var was = _target;
        _target = 0;
        return was == 0 ? "no target" : "npc " + was + " released (" + released + " hold(s))";
    }

    private static void ForgetRig()
    {
        foreach (var hold in TargetHolds) hold.Dispose();
        TargetHolds.Clear();
        _target = 0;
        (_aimNpc, _aimAtPlace) = (0, false);
        _foe = 0;
        _defendUntil = 0;
        Viewers.Clear();
    }

    private static bool LiveObject(UnityEngine.Object value) => value is not null && !value.WasCollected && value;
}
