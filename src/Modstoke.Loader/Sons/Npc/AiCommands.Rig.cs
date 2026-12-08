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
// mutant the game counts as an enemy, to throw at, and a death with nobody's hand in it, for what comes after one.
internal static partial class AiCommands
{
    private const float TargetMetres = 28f, TargetMinutes = 10f, AimMostSeconds = 20f;
    private static readonly List<(int Id, GameObject Eye)> Viewers = new();
    private static readonly List<IDisposable> TargetHolds = new();
    private static int _target, _viewerId, _aimNpc, _foe;
    private static float _aimHeight, _aimUntil, _foeUntil;

    private static void RegisterRig()
    {
        ServerHosting.RegisterCommand("ai.rig", "ai.rig where | stand | light | viewer add [x y z] | viewer remove <id|all> | viewer list | "
            + "face <npc id|at x y z> [metres] | aim <npc id> [height] [seconds] | target [nearest|<npc id>] [metres] [minutes] | target release | "
            + "foe <npc id> [minutes] | foe release | kill <npc id|nearest>: the test rig; where and stand read and stand "
            + "up this machine's player, light sets the molotov or torch in his hand alight, viewer adds eyes the game counts as a player's (at x y z, or where you stand), face takes you to that "
            + "distance from an NPC that stays put (a tied mutant) or a place, facing it, aim says how far to turn the view onto an NPC's chest (or the height given) "
            + "and, with seconds, keeps the view on it that long, "
            + "and target puts an NPC down in front of you and holds every group "
            + "its rig has (a calm one stays; one in a fight walks back to you). face and target are 28 m unless given. foe switches a tied captive's own "
            + "stimulus back on, so the game counts it as an enemy and throws at it where it is tied (10 min unless given). kill puts an NPC down with the game's own "
            + "damage and nobody's hand in it.", request => Rig(request.Arguments));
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
        if (!TryScope(args, ref at, out var scope, out var why) || !scope.IsNpc) return why ?? "aim takes one NPC";
        var height = args.Length > at && TryNumber(args[at], out var h) ? h : 1.2f;
        at++;
        if (!Sight(scope.Id, height, out var metres, out var across, out var down)) return "npc " + scope.Id + " is not real near a local player";
        var held = "";
        if (args.Length > at && TryNumber(args[at], out var seconds))
        {
            (_aimNpc, _aimHeight, _aimUntil) = (scope.Id, height, Time.unscaledTime + Math.Clamp(seconds, 0.5f, AimMostSeconds));
            held = ", held " + Math.Clamp(seconds, 0.5f, AimMostSeconds).ToString("0.#", CultureInfo.InvariantCulture) + " s";
        }
        return "npc " + scope.Id + " at " + metres.ToString("0.0", CultureInfo.InvariantCulture) + " m: turn " + across.ToString("0.00", CultureInfo.InvariantCulture)
            + " " + down.ToString("0.00", CultureInfo.InvariantCulture) + held;
    }

    // Every frame: a foe whose time is up let go; while an aim is held, the view turned the rest of the way onto the NPC.
    internal static void TickRig()
    {
        if (_foe != 0 && Time.unscaledTime > _foeUntil) ReleaseFoe();
        if (_aimNpc == 0) return;
        if (Time.unscaledTime > _aimUntil || !Sight(_aimNpc, _aimHeight, out _, out var across, out var down))
        {
            _aimNpc = 0;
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

    private static bool Sight(int npc, float height, out float metres, out float across, out float down)
    {
        metres = across = down = 0;
        var actor = NpcDirectory.FindActor(npc);
        var view = TheForest.Utils.LocalPlayer.MainCamTr;
        if (actor == null || !LiveObject(view)) return false;
        var line = actor.transform.position + Vector3.up * height - view.position;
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
        _aimNpc = 0;
        _foe = 0;
        Viewers.Clear();
    }

    private static bool LiveObject(UnityEngine.Object value) => value is not null && !value.WasCollected && value;
}
