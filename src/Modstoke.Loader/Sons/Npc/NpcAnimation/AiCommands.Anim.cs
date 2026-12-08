// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Globalization;
using Modstoke.Loader;
using Modstoke.Sons.Gameplay;
using UnityEngine;

namespace Modstoke.Sons.Npc;

// The clips mods bring for NPC rigs, on any side: given to the animators this machine runs, a state started on the
// server, and what an animator here plays now, which is how a client shows whether it has the clip.
internal static partial class AiCommands
{
    private const float ClipMetres = 100f, CrossFadeSeconds = 0.25f;

    private static void RegisterAnim()
    {
        ServerHosting.RegisterCommand("ai.anim", "ai.anim [apply [metres] | sets [metres] | wear <npc id> <set|default> | set <npc id|nearest> <parameter> "
            + "<true|false|number> | play <npc id|nearest> <state> | state [npc id|nearest] [state]]: the clips mods bring for NPC rigs; apply gives the "
            + "NPCs this machine runs within metres of its player (100 unless given, every one on a dedicated server) the set each should wear; sets lists "
            + "those NPCs with their network entity, the set each wears here and should wear, and the clip it plays; wear puts an NPC in a named set of "
            + "clips on the server, which tells Modstoke clients; set sets an NPC's animator parameter on the server, so its controller takes its own "
            + "transition, which the game sends on to every client; play crossfades an NPC into a state by its full path (Base Layer...), seen on the "
            + "server's machine only, since the game sends on only the transitions a controller has; state reads what an NPC's base layer plays on this "
            + "machine, and whether it is the state named.", request => Anim(request.Arguments));
    }

    private static ServerHostReply Anim(string arguments)
    {
        var args = arguments.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
        try
        {
            switch (args.Length > 0 ? args[0] : "")
            {
                case "":
                    var lines = new List<string>();
                    NpcClips.Describe(lines);
                    return ServerHostReply.Ok(null, string.Join("\n", lines));
                case "apply":
                    return ServerHostReply.Ok(null, ApplyClips(MetresIn(args)));
                case "sets":
                    return ServerHostReply.Ok(null, ListSets(MetresIn(args)));
                case "wear":
                    if (!GameplayAuthority.IsAuthority) return ServerHostReply.Ok(null, "NPCs are put in sets on the server, not here");
                    if (args.Length < 3 || !int.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out var npc))
                        return ServerHostReply.Fail("invalid-arguments", "wear <npc id> <set|default>");
                    var set = args[2] == "default" ? null : args[2];
                    return ServerHostReply.Ok(null, NpcClips.TryWear(npc, set) ? "npc " + npc + " wears " + NpcClips.Named(set ?? "")
                        : "npc " + npc + " is not a full actor here, or no mod registered the set " + args[2]);
                case "set":
                    if (!GameplayAuthority.IsAuthority) return ServerHostReply.Ok(null, "parameters are set on the server, not here");
                    if (args.Length < 3) return ServerHostReply.Fail("invalid-arguments", "set <npc id|nearest> <parameter> <true|false|number>");
                    return ServerHostReply.Ok(null, SetParameter(args[1], args[2]));
                case "play":
                    if (!GameplayAuthority.IsAuthority) return ServerHostReply.Ok(null, "states are started on the server, not here");
                    if (args.Length < 3) return ServerHostReply.Fail("invalid-arguments", "play <npc id|nearest> <state>");
                    return ServerHostReply.Ok(null, PlayState(args[1], args[2]));
                case "state":
                    return ServerHostReply.Ok(null, ReadState(args.Length > 1 ? args[1] : "nearest", args.Length > 2 ? args[2] : null));
                default:
                    return ServerHostReply.Fail("invalid-arguments", "unknown: " + args[0]);
            }
        }
        catch (Exception error) { return ServerHostReply.Fail("failed", error.GetType().Name + " " + error.Message); }
    }

    private static float MetresIn(string[] args)
        => args.Length > 1 && float.TryParse(args[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var metres) ? metres : ClipMetres;

    private static string ApplyClips(float metres)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var npcs = NpcsNear(metres, out var within);
        var given = 0;
        var notes = new List<string>();
        foreach (var (animator, entity, id) in npcs)
        {
            if (NpcClips.TryApply(animator, NpcClips.SetOf(id, entity), out var note)) given++;
            notes.Add("  " + animator.name + ": " + note);
        }
        return "gave " + given + " of " + npcs.Count + " NPC animator(s) " + within + "their clips in "
            + Ms(System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds) + " ms\n" + string.Join("\n", notes);
    }

    // Each NPC near, by its network entity (the one name the server and every client share), so the machines' lists compare.
    private static string ListSets(float metres)
    {
        var npcs = NpcsNear(metres, out var within);
        var lines = new List<string> { npcs.Count + " NPC animator(s) " + within + "on this " + (GameplayAuthority.IsAuthority ? "authority" : "client") };
        foreach (var (animator, entity, id) in npcs)
        {
            var line = "  entity " + (entity == 0 ? "none" : (entity >> 32) + "-" + (uint)entity) + (id != 0 ? ", npc " + id : "") + ": wears "
                + NpcClips.Wears(animator) + ", should wear " + NpcClips.Named(NpcClips.SetOf(id, entity));
            var clips = animator.GetCurrentAnimatorClipInfo(0);
            for (var i = 0; i < clips.Length; i++)
                if (clips[i].clip is { WasCollected: false } clip && clip) line += "; plays " + clip.name + " " + F(clips[i].weight);
            lines.Add(line);
        }
        return string.Join("\n", lines);
    }

    private static List<(Animator Animator, ulong Entity, int Id)> NpcsNear(float metres, out string within)
    {
        var player = TheForest.Utils.LocalPlayer.Transform;
        var here = !GameRuntime.Environment.IsDedicatedServer && LiveObject(player);
        within = here ? "within " + F(metres) + " m " : "";
        return NpcClips.Near(here ? player.position : Vector3.zero, here ? metres : 1e5f);
    }

    private static string SetParameter(string who, string setting)
    {
        var animator = AnimatorOf(who, out var name);
        if (animator == null) return name;
        var parts = setting.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2) return "set <npc id|nearest> <parameter> <true|false|number>";
        var hash = Animator.StringToHash(parts[0]);
        if (bool.TryParse(parts[1], out var on)) animator.SetBool(hash, on);
        else if (float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var value)) animator.SetFloat(hash, value);
        else return "not true, false or a number: " + parts[1];
        return name + ": " + parts[0] + " = " + parts[1];
    }

    private static string PlayState(string who, string state)
    {
        var animator = AnimatorOf(who, out var name);
        if (animator == null) return name;
        var hash = Animator.StringToHash(state);
        if (!animator.HasState(0, hash)) return name + "'s controller has no state " + state;
        animator.CrossFadeInFixedTime(hash, CrossFadeSeconds, 0);
        return name + " crossfades into " + state + " (" + animator.runtimeAnimatorController.name + ")";
    }

    private static string ReadState(string who, string state)
    {
        var animator = AnimatorOf(who, out var name);
        if (animator == null) return name;
        var info = animator.IsInTransition(0) ? animator.GetNextAnimatorStateInfo(0) : animator.GetCurrentAnimatorStateInfo(0);
        var line = name + " (" + animator.runtimeAnimatorController.name + "): base layer state " + info.fullPathHash + " at "
            + F(info.normalizedTime) + (animator.IsInTransition(0) ? ", crossfading in" : "");
        if (state != null) line += ", " + (info.fullPathHash == Animator.StringToHash(state) ? "is " : "is not ") + state;
        var clips = animator.GetCurrentAnimatorClipInfo(0);
        for (var i = 0; i < clips.Length; i++)
            if (clips[i].clip is { WasCollected: false } clip && clip) line += "\n  clip " + clip.name + " weight " + F(clips[i].weight);
        return line;
    }

    // An NPC's animator on this machine: one by id on the authority, or the nearest to this machine's player on any side.
    private static Animator AnimatorOf(string who, out string name)
    {
        if (who != "nearest")
        {
            if (!int.TryParse(who, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || !GameplayAuthority.IsAuthority)
            {
                name = "npc ids are the server's; use nearest here";
                return null;
            }
            var actor = NpcDirectory.FindActor(id);
            name = "npc " + id;
            if (actor != null && LiveObject(actor._animator)) return actor._animator;
            name += " is not a full actor here";
            return null;
        }
        var player = TheForest.Utils.LocalPlayer.Transform;
        if (!LiveObject(player))
        {
            name = "no local player to be nearest to";
            return null;
        }
        Animator nearest = null;
        var best = float.MaxValue;
        foreach (var (animator, _, _) in NpcClips.Near(player.position, ClipMetres))
        {
            var distance = (animator.transform.position - player.position).sqrMagnitude;
            if (distance < best) (nearest, best) = (animator, distance);
        }
        name = nearest == null ? "no NPC within " + F(ClipMetres) + " m" : nearest.name + " " + F(Mathf.Sqrt(best)) + " m off";
        return nearest;
    }
}
