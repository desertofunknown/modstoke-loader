// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Modstoke.Loader;
using Modstoke.Sons.Gameplay;
using global::Sons.Ai.Vail;
using UnityEngine;

namespace Modstoke.Sons.Npc;

/// <summary>The <c>ai.*</c> console commands: what the AI sees and costs now, and a dump of its decision data.</summary>
internal static partial class AiCommands
{
    private const string GroupsFile = "ai-groups.txt";

    internal static void Register()
    {
        ServerHosting.RegisterCommand("ai.inspect", "ai.inspect [n]: awareness, concealment and cost now, with the n NPCs nearest each "
            + "player (default 6).", request => Inspect(request.Arguments));
        ServerHosting.RegisterCommand("ai.act", "ai.act <flee|withdraw|stepback|home|frighten|enrage|calm|stash|unstash|approach|watch|rearm|torch|notorch|light|nolight|search|throw|throwat|cover|sight|surround|run|borrow|bash|climb|prayspot|pray|mourn|ignite|fire|ring|party> [nearest|<npc id>|family <id>] [...]: "
            + "asks an NPC action of the nearest cannibal to you, one NPC or one family, and prints the answer. search goes to where "
            + "you stand or to x y z; throw takes a reach in metres, then aim degrees, degrees per metre, spread and pitch; throwat takes the "
            + "target NPC's id, then a reach and the same aim; both end with load <name> <damage> <speed> [drag] to throw with those numbers; cover sends it to the nearest place within metres (12 unless given) where your eyes do not reach it; sight says how much of it your eyes reach; light takes metres; run takes a group "
            + "name, then force and a reach; borrow the same, then the animator parameters it needs; bash and climb take a structure (type:instance or "
            + "last), climb then window; prayspot puts a prayer spot for the family at x y z or your place, then minutes; pray sends them "
            + "to it; mourn takes the dead NPC's id; ignite sets that body burning (its id as the NPC); fire takes a group run at their village's camp "
            + "fire (WorldSitByFire, or DanceInVillage Dance by Fire), then a thought; ring takes FightClub or FightClubJoin, open first lets "
            + "the ring take a fight now; party takes x y z or your place, then an event name.", request => Act(request.Arguments));
        ServerHosting.RegisterCommand("ai.fights", "ai.fights [n]: the last n hits between NPCs (default 16): who hit whom, how and how hard.",
            request => Recent(request.Arguments, NpcFights.Describe));
        ServerHosting.RegisterCommand("ai.throws", "ai.throws [n | npc <id>]: the last n throws actions started (default 16), with what they carried, "
            + "how far, how deep the thrower stood, what they hit and where each came down; npc shows what that NPC's throw fires, how it aims and how long it flies.", request => Throws(request.Arguments));
        ServerHosting.RegisterCommand("ai.fires", "ai.fires [n]: the last n things that caught fire (default 16), and whose fire it was when the "
            + "fire's own source names them.", request => Recent(request.Arguments, NpcFire.Describe));
        ServerHosting.RegisterCommand("ai.bodies", "ai.bodies [n]: the last n dead bodies carried, dropped, burned or gone (default 16).",
            request => Recent(request.Arguments, NpcBodies.Describe));
        ServerHosting.RegisterCommand("ai.policy", "ai.policy [hold <group> [seconds] [nearest|<npc id>|family <id>] | watch <group> | release | bench [seconds]]: "
            + "the thought policy's subscriptions and counts; hold defers a group's thoughts, watch only counts them; bench times the hook.",
            request => Policy(request.Arguments));
        ServerHosting.RegisterCommand("ai.truce", "ai.truce [hold|release <family> [steam id] | exempt|include <npc id> | clear]: the pairs of a family "
            + "and a player it passes over as a target, and the hook's counts; hold and release act on this machine's player or the one named, for tests.",
            request => Truce(request.Arguments));
        ServerHosting.RegisterCommand("ai.villages", "ai.villages [family | zone <id> | hide|show|native <zone> <index> [owner] | grow <zone> <index> "
            + "<startDay> [minPop chance lifeDays cooldownDays] | population <zone> <max|native> | release <zone|0> [owner]]: the cannibal villages the "
            + "game has placed; with a "
            + "family or zone, what that village is built of and its holds; the rest hold pieces for tests (owner modstoke unless given).",
            request => VillagesHeld(request.Arguments));
        ServerHosting.RegisterCommand("ai.families", "ai.families [family]: whose each village is now, and the families keyed so far with the key "
            + "each keeps across world loads (its number and its newest member then); with a number, that family's key and village.",
            request => Families(request.Arguments));
        ServerHosting.RegisterCommand("ai.spawn", "ai.spawn <type>[,<type>...] [count] [metres]: for tests, spawns that many actors of the "
            + "game's types (such as Danny or HeavyMale, taken in turn; none named lists the cannibal types) in a ring that far round this "
            + "machine's player (on a dedicated server, the first player in the world), as a family of their own.", request => Spawn(request.Arguments));
        RegisterBuild();
        RegisterRig();
        RegisterAnim();
        ServerHosting.RegisterCommand("ai.groups", "ai.groups: writes every AI group and thought per actor type to UserData/"
            + GroupsFile + ".", _ => Groups());
    }

    private static ServerHostReply Inspect(string arguments)
    {
        var nearest = int.TryParse(arguments.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? Math.Clamp(n, 1, 32) : 6;
        var lines = new List<string>();
        try
        {
            if (!GameplayAuthority.IsAuthority) ClientLines(lines);
            else AuthorityLines(lines, nearest);
        }
        catch (Exception error)
        {
            lines.Add("stopped: " + error.GetType().Name + " " + error.Message);
        }
        return ServerHostReply.Ok(null, string.Join("\n", lines));
    }

    private static void ClientLines(List<string> lines)
    {
        lines.Add("client: awareness " + (NpcAwareness.Enabled ? "on" : "off (no mod enabled it)") + ", server "
            + (NetState.IsConnected ? "runs Modstoke gameplay" : "sends nothing") + ", " + NpcAwareness.Local.Count + " mark(s)");
        foreach (var mark in NpcAwareness.Local)
            lines.Add("  npc " + mark.NpcId + " " + TypeName(mark.TypeId) + ": " + mark.Level + " at " + mark.BearingDegrees + " deg");
    }

    private static void AuthorityLines(List<string> lines, int nearest)
    {
        var server = BoltNetwork.isRunning && BoltNetwork.isServer;
        lines.Add(GameplayAuthority.Mode + ": awareness " + (NpcAwareness.Enabled ? "on" : "off (no mod enabled it)") + ", pass "
            + NpcRuntime.Pass + " (" + Ms(NpcRuntime.LastPassSeconds * 1000) + " ms wall), " + NpcDirectory.ActiveCount + " full actors ("
            + string.Join(", ", new[] { NpcKind.Cannibal, NpcKind.Creepy, NpcKind.Animal, NpcKind.Other }
                .Select(kind => kind.ToString().ToLowerInvariant() + " " + AiTelemetry.ActiveCount(kind))) + "), "
            + AiTelemetry.WorldCount + " in the world simulation");
        lines.Add("game AI: world tick " + Ms(AiTelemetry.WorldTickMs) + " ms, offscreen tick " + Ms(AiTelemetry.SimpleTickMs) + " ms");
        lines.Add("ours, last 10 s: " + Ms(AiTelemetry.AverageMs) + " ms/frame average, " + Ms(AiTelemetry.PeakMs) + " ms worst frame; "
            + string.Join(", ", AiTelemetry.Costs.Select(c => c.Scope.ToString().ToLowerInvariant() + " " + Ms(c.AverageMs) + " avg / "
                + Ms(c.PeakMs) + " peak")));
        NpcThoughtPolicy.Describe(lines);
        NpcActions.Describe(lines);
        NpcGatherings.Describe(lines);
        lines.Add("awareness: " + NpcAwareness.Pairs.Count + " npc-player pair(s), " + NpcAwareness.ViewsSent + " view(s) sent");
        if (server)
        {
            lines.Add("concealment: " + PlayerConcealment.Mode + (PlayerConcealment.Hooked ? ", judged as reports arrive" : ", sweep only")
                + "; " + PlayerConcealment.Impossible + " impossible report(s), " + PlayerConcealment.Clamps + " clamped; "
                + PlayerConcealment.DescribeBounds());
            foreach (var grant in PlayerConcealment.Grantees()) lines.Add("  grant " + grant);
        }
        var time = Time.time;
        foreach (var player in AiPlayers.All)
        {
            lines.Add(PlayerLine(player));
            foreach (var npc in NpcDirectory.Followed.Where(npc => npc.Kind is NpcKind.Cannibal or NpcKind.Creepy && !npc.Dead)
                         .OrderBy(npc => (npc.Position - player.Position).sqrMagnitude).Take(nearest))
                lines.Add(NpcLine(npc, player, time));
        }
    }

    private static string PlayerLine(AiPlayer player)
    {
        var stimuli = player.Stimuli;
        var line = new StringBuilder("player " + player.Name + " at " + Position(player.Position));
        if (ServerPlayerEnvironment.TryRead(player.Key, out var environment))
            line.Append(environment.InWater ? ", in water" : "").Append(environment.OnRaft ? ", on a raft" : "");
        line.Append(environment.Armed ? ", armed (item " + environment.HeldItem + ")" : environment.HeldItem > 0 ? ", holding item " + environment.HeldItem
            : ", empty-handed");
        if (player.IsLocal && TheForest.Utils.LocalPlayer.Vitals is { WasCollected: false } vitals && vitals && vitals._health is { } health)
            line.Append(", health ").Append(F(health._currentValue));
        if (stimuli is not null && !stimuli.WasCollected && stimuli)
            line.Append(", AI reads visibility ").Append(F(stimuli._visibleRangeMultiplier)).Append(", illumination ")
                .Append(F(Math.Max(stimuli._illumination, stimuli._illumination2))).Append(", flags ").Append(stimuli._stimuliFlags);
        if (!player.IsLocal && PlayerConcealment.TryRead(player.Key, out var reading))
            line.Append("; reported ").Append(F(reading.Reported)).Append(", floor ").Append(F(reading.Floor))
                .Append(reading.Crouched ? " (crouched" : " (standing").Append(", stealth armour ").Append(F(reading.Camouflage)).Append(')')
                .Append(reading.Lit ? ", light in hand" : "").Append(", flags reported ")
                .Append((global::Sons.Ai.Vail.StimuliTypes.PlayerStimuli.Flags)reading.Flags).Append(", ").Append(reading.Impossible)
                .Append(" impossible, ").Append(reading.Clamped).Append(" clamped");
        line.Append("; ").Append(NpcAwareness.Pairs.Values.Count(p => p.Player == player.Key && p.Shown != AwarenessLevel.Unaware))
            .Append(" aware of them, ").Append(NpcAwareness.Sent.GetValueOrDefault(player.Key)).Append(" view(s) sent to them");
        return line.ToString();
    }

    private static string NpcLine(NpcDirectory.Tracked npc, AiPlayer player, float time)
    {
        var actor = npc.Actor;
        var offset = npc.Position - player.Position;
        var line = new StringBuilder("  npc " + npc.Id + " " + TypeName(npc.TypeId) + " " + F(offset.magnitude) + " m at " + Position(npc.Position));
        if (actor is null || actor.WasCollected || !actor) return line.Append(", gone").ToString();
        line.Append(": state ").Append(actor._currentState._name).Append(actor._isCombatAware ? ", in combat" : "")
            .Append(actor.IsAlerted() ? ", alerted" : "");
        var group = actor._activeGroup;
        if (group is not null && !group.WasCollected && group) line.Append(", group ").Append(group.name);
        var thought = actor._activeThought;
        if (thought is not null && !thought.WasCollected) line.Append(", thought ").Append(thought._thoughtMessage);
        line.Append(", family ").Append(actor.FamilyId);
        if (NpcActions.TryReadMood(npc.Id, out var fear, out var anger)) line.Append(", fear ").Append(F(fear)).Append(" anger ").Append(F(anger));
        if (NpcActions.EnergyOf(actor) is var energy and >= 0) line.Append(" energy ").Append(F(energy));
        if (NpcActions.TryReadReach(npc.Id, player.Key, out var reach))
            line.Append(reach.CanWalkTo ? ", can walk to them" : ", cannot walk to them").Append(", near ").Append(F(reach.NearMetres)).Append(" m")
                .Append(reach.WaterDepth > 0.05f ? ", in water " + F(reach.WaterDepth) + " m" : "");
        if (NpcActions.CountSpears(npc.Id) is var spears and > 0) line.Append(", ").Append(spears).Append(" spear(s)");
        if (actor._effigyEquip is { WasCollected: false } hands && hands && actor.GetHeldEffigyId() is var held and >= 0)
            line.Append(", holding effigy ").Append(held);
        if (NpcActions.TryGetLast(npc.Id, out var last))
            line.Append(", asked ").Append(last.Action).Append(' ').Append(F(time - last.GameTime)).Append(" s ago: ").Append(last.Result);
        var level = NpcAwareness.Pairs.TryGetValue((npc.Id, player.Key), out var pair) ? pair : null;
        line.Append(" -> ").Append(level?.Shown ?? AwarenessLevel.Unaware);
        if (level != null && float.IsFinite(level.SeenAge)) line.Append(" (saw them ").Append(F(level.SeenAge)).Append(" s ago)");
        var stimuli = player.Stimuli;
        if (stimuli is not null && !stimuli.WasCollected && stimuli)
        {
            // The range the actor's next sight check would use toward this player, from the game's own formula.
            var recently = actor.WasStimuliRecentlySeen(stimuli);
            var angle = Vector3.Angle(actor.transform.forward, -offset);
            var multiplier = VailActor.GetVisionRangeMultiplier(recently, actor._nightVision, stimuli);
            line.Append("; sees them out to ").Append(F(actor.GetVisionRange(recently, angle, stimuli))).Append(" m (x")
                .Append(F(multiplier)).Append(" for dark and visibility)");
        }
        return line.ToString();
    }

    private static readonly List<IDisposable> Holds = new();

    private static ServerHostReply Throws(string arguments)
    {
        var args = arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (args.Length != 2 || args[0] != "npc") return Recent(arguments, NpcActions.DescribeThrows);
        if (!GameplayAuthority.IsAuthority) return ServerHostReply.Ok(null, "kept by the server, not here");
        return int.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out var id)
            ? ServerHostReply.Ok(null, NpcActions.DescribeWeapon(id))
            : ServerHostReply.Fail("invalid-arguments", "ai.throws npc <id>");
    }

    private static ServerHostReply Recent(string arguments, Action<List<string>, int> describe)
    {
        if (!GameplayAuthority.IsAuthority) return ServerHostReply.Ok(null, "kept by the server, not here");
        var count = int.TryParse(arguments.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? Math.Clamp(n, 1, 48) : 16;
        var lines = new List<string>();
        describe(lines, count);
        return ServerHostReply.Ok(null, string.Join("\n", lines));
    }

    private static ServerHostReply Policy(string arguments)
    {
        var args = arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var lines = new List<string>();
        try
        {
            if (args.Length > 0 && args[0] == "bench")
            {
                var seconds = args.Length > 1 && TryNumber(args[1], out var s) ? Math.Clamp(s, 1, 120) : 10;
                NpcThoughtPolicy.StartBench(seconds);
                lines.Add("timing every thought the game tries for " + F(seconds) + " s; ai.policy shows the result");
            }
            else if (args.Length > 0 && args[0] == "release")
            {
                foreach (var hold in Holds) hold.Dispose();
                lines.Add(Holds.Count + " console hold(s) released");
                Holds.Clear();
            }
            else if (args.Length > 1 && args[0] == "watch")
            {
                Holds.Add(NpcThoughtPolicy.Subscribe(args[1], static _ => { }));
                lines.Add("counting " + args[1] + " until ai.policy release");
            }
            else if (args.Length > 1 && args[0] == "hold")
            {
                var at = 2;
                var seconds = float.PositiveInfinity;
                if (args.Length > at && TryNumber(args[at], out var s) && s > 0) { seconds = s; at++; }
                var scope = default(NpcScope);
                if (args.Length > at && !TryScope(args, ref at, out scope, out var why)) return ServerHostReply.Fail("invalid-arguments", why);
                Holds.Add(NpcThoughtPolicy.Hold(args[1], scope, seconds));
                lines.Add("holding " + args[1] + " for " + scope + (float.IsPositiveInfinity(seconds) ? " until ai.policy release" : " for " + F(seconds) + " s"));
            }
            NpcThoughtPolicy.Describe(lines);
        }
        catch (Exception error) { lines.Add("stopped: " + error.GetType().Name + " " + error.Message); }
        return ServerHostReply.Ok(null, string.Join("\n", lines));
    }

    private static ServerHostReply Act(string arguments)
    {
        var args = arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (args.Length == 0) return ServerHostReply.Fail("invalid-arguments", "ai.act <flee|home|frighten|search|throw|run|party> ...");
        var load = args[0] is "throw" or "throwat" ? TakeLoad(ref args) : null;
        try
        {
            var at = 1;
            NpcActionResult result;
            if (args[0] == "party")
            {
                if (!TryPlace(args, ref at, out var where)) return ServerHostReply.Fail("unavailable", "No place given and no local player to take one from.");
                result = NpcActions.SendParty(where, args.Length > at ? string.Join(' ', args, at, args.Length - at) : null);
                return ServerHostReply.Ok(null, "party to " + Position(new Vector3(where.X, where.Y, where.Z)) + " -> " + result);
            }
            if (!TryScope(args, ref at, out var scope, out var why)) return ServerHostReply.Fail("invalid-arguments", why);
            switch (args[0])
            {
                case "flee": result = NpcActions.Flee(scope); break;
                case "withdraw": result = NpcActions.Withdraw(scope); break;
                case "stepback": result = NpcActions.StepBack(scope, 45f); break;
                case "torch": result = NpcActions.CarryTorch(scope); break;
                case "notorch": result = NpcActions.CarryTorch(scope, false); break;
                case "light":
                    result = NpcActions.AddLight(scope, true, args.Length > at && TryNumber(args[at], out var lit) ? lit : NpcActions.LightMetres);
                    break;
                case "nolight": result = NpcActions.AddLight(scope, false); break;
                case "pray": result = NpcActions.Pray(scope); break;
                case "prayspot":
                    var spotFamily = scope.IsFamily ? scope.Id : NpcDirectory.TryGet(scope.Id, out var member) ? member.FamilyId : 0;
                    if (spotFamily == 0) return ServerHostReply.Fail("invalid-arguments", "prayspot takes a family, or an NPC of one");
                    if (!TryPlace(args, ref at, out var spot)) return ServerHostReply.Fail("unavailable", "No place given and no local player to take one from.");
                    result = NpcActions.PlacePrayer(spotFamily, spot, args.Length > at && TryNumber(args[at], out var minutes) ? minutes : 10);
                    break;
                case "mourn":
                    if (!scope.IsNpc || args.Length <= at || !int.TryParse(args[at], NumberStyles.Integer, CultureInfo.InvariantCulture, out var body))
                        return ServerHostReply.Fail("invalid-arguments", "mourn <npc|nearest> <dead npc id>");
                    result = NpcActions.Mourn(scope.Id, body);
                    break;
                case "ignite":
                    if (!scope.IsNpc) return ServerHostReply.Fail("invalid-arguments", "ignite <dead npc id>");
                    result = NpcBodies.Ignite(scope.Id);
                    break;
                case "throwat":
                    if (!scope.IsNpc || args.Length <= at || !int.TryParse(args[at], NumberStyles.Integer, CultureInfo.InvariantCulture, out var targetNpc))
                        return ServerHostReply.Fail("invalid-arguments", "throwat <npc|nearest> <target npc id> [reach [aim...]]");
                    at++;
                    var throwReach = args.Length > at && TryNumber(args[at], out var atMost) ? atMost : 0;
                    result = NpcActions.ThrowAt(scope.Id, targetNpc, throwReach, AimOf(args, at + 1), load);
                    break;
                case "cover" or "sight":
                    if (!scope.IsNpc) return ServerHostReply.Fail("invalid-arguments", args[0] + " takes one NPC");
                    if (!GameplayAuthority.TryGetLocalKey(out var shooter)) return ServerHostReply.Fail("unavailable", args[0] + " is from the local player; there is none here.");
                    if (args[0] == "sight")
                        return ServerHostReply.Ok(null, NpcActions.TryReadSight(scope.Id, shooter, out var sight)
                            ? "npc " + scope.Id + " at " + F(sight.Metres) + " m: " + (sight.Hidden ? "hidden" : sight.Clear ? "in plain sight" : "partly hidden") + ", "
                                + sight.Blocked + " of " + sight.Lines + " lines cut" + (sight.Blocker.Length > 0 ? " (first by " + sight.Blocker + ")" : "")
                            : "npc " + scope.Id + " is not real near you");
                    result = NpcActions.TakeCover(scope.Id, shooter, args.Length > at && TryNumber(args[at], out var coverMetres) ? coverMetres : NpcActions.CoverMetres);
                    if (result.Ok || result.Status == NpcActionStatus.NoBehaviour) return ServerHostReply.Ok(null, "cover " + scope + " -> " + result + "\n" + NpcActions.CoverNote);
                    break;
                case "surround":
                    if (!scope.IsNpc) return ServerHostReply.Fail("invalid-arguments", "surround takes one NPC");
                    if (!GameplayAuthority.TryGetLocalKey(out var ringed)) return ServerHostReply.Fail("unavailable", "surround goes round the local player; there is none here.");
                    // Behind the player unless a bearing is given.
                    var round = NpcActions.TryReadFacing(ringed, out var faces) ? faces + 180f : 0f;
                    if (args.Length > at && TryNumber(args[at], out var bearing))
                    {
                        round = bearing;
                        at++;
                    }
                    result = NpcActions.Surround(scope.Id, ringed, round, out var unseen, args.Length > at && TryNumber(args[at], out var ring) ? ring : NpcActions.SurroundMetres);
                    if (result.Ok) result = result with { Detail = result.Detail + (unseen ? ", out of your sight" : ", in your sight") };
                    break;
                case "home": result = NpcActions.ReturnHome(scope); break;
                case "frighten":
                    result = NpcActions.Frighten(scope, args.Length > at && TryNumber(args[at], out var fear) ? fear : 95);
                    break;
                case "enrage":
                    result = NpcActions.Enrage(scope, args.Length > at && TryNumber(args[at], out var anger) ? anger : 60);
                    break;
                case "calm":
                    result = NpcActions.Calm(scope, args.Length > at && TryNumber(args[at], out var calm) ? calm : 0);
                    break;
                case "stash": result = NpcActions.Stash(scope); break;
                case "unstash": result = NpcActions.Stash(scope, false); break;
                case "approach": result = NpcActions.Approach(scope, args.Length > at && TryNumber(args[at], out var near) ? near : 60); break;
                case "watch": result = NpcActions.Watch(scope, args.Length > at && TryNumber(args[at], out var seen) ? seen : 60); break;
                case "rearm": result = NpcActions.Rearm(scope); break;
                case "search":
                    if (!TryPlace(args, ref at, out var place)) return ServerHostReply.Fail("unavailable", "No place given and no local player to take one from.");
                    result = NpcActions.Search(scope, place);
                    break;
                case "throw":
                    if (!scope.IsNpc) return ServerHostReply.Fail("invalid-arguments", "throw takes one NPC");
                    if (!GameplayAuthority.TryGetLocalKey(out var me)) return ServerHostReply.Fail("unavailable", "throw aims at the local player; there is none here.");
                    var reach = args.Length > at && TryNumber(args[at], out var metres) ? metres : 0;
                    result = NpcActions.Throw(scope.Id, me, reach, AimOf(args, at + 1), load);
                    break;
                case "run":
                    if (args.Length <= at) return ServerHostReply.Fail("invalid-arguments", "run takes a group name");
                    var group = args[at++];
                    var force = args.Length > at && args[at] == "force";
                    if (force) at++;
                    result = NpcActions.Run(scope, group, force, args.Length > at && TryNumber(args[at], out var far) ? far : 0);
                    break;
                case "borrow":
                    if (args.Length <= at) return ServerHostReply.Fail("invalid-arguments", "borrow takes a group name");
                    var loan = args[at++];
                    var forced = args.Length > at && args[at] == "force";
                    if (forced) at++;
                    var reaching = args.Length > at && TryNumber(args[at], out var length) ? length : 0;
                    if (reaching > 0) at++;
                    result = NpcActions.Borrow(scope, loan, forced, reaching, args.Length > at ? args[at..] : Array.Empty<string>());
                    break;
                case "fire":
                    if (args.Length <= at) return ServerHostReply.Fail("invalid-arguments", "fire takes a group name, then a thought");
                    var sit = args[at++];
                    result = NpcActions.AtFire(scope, sit, args.Length > at ? string.Join(' ', args, at, args.Length - at) : null);
                    break;
                case "ring":
                    if (args.Length > at && args[at] == "open")
                    {
                        at++;
                        var ringFamily = scope.IsFamily ? scope.Id : NpcDirectory.TryGet(scope.Id, out var fighter) ? fighter.FamilyId : 0;
                        if (!NpcVillages.OpenRing(ringFamily)) return ServerHostReply.Fail("unavailable", "no fight ring stands by family " + ringFamily + "'s village");
                    }
                    result = NpcActions.AtRing(scope, args.Length > at ? args[at] : "FightClub");
                    break;
                case "bash" or "climb":
                    if (!scope.IsNpc) return ServerHostReply.Fail("invalid-arguments", args[0] + " takes one NPC");
                    if (!TryRef(args, at, out var piece)) return ServerHostReply.Fail("invalid-arguments", args[0] + " <npc|nearest> <type:instance|last>");
                    result = args[0] == "bash" ? NpcActions.Bash(scope.Id, piece) : NpcActions.Climb(scope.Id, piece, Array.IndexOf(args, "window") > at);
                    break;
                default: return ServerHostReply.Fail("invalid-arguments", "unknown action " + args[0]);
            }
            return ServerHostReply.Ok(null, args[0] + " " + scope + " -> " + result);
        }
        catch (Exception error) { return ServerHostReply.Fail("failed", error.GetType().Name + " " + error.Message); }
    }

    private static ServerHostReply Families(string arguments)
    {
        if (!GameplayAuthority.IsAuthority) return ServerHostReply.Ok(null, "families are known to the server, not here");
        var lines = new List<string>();
        NpcFamilies.Describe(lines, int.TryParse(arguments.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var family) ? family : 0);
        return ServerHostReply.Ok(null, string.Join("\n", lines));
    }

    // As the game's own spawner does it for one actor: a prefab from the pools, placed on the nav graph of the area the
    // player is in, made a full actor at once.
    private static ServerHostReply Spawn(string arguments)
    {
        if (!GameplayAuthority.IsAuthority || !GameRuntime.IsWorldLoaded) return ServerHostReply.Ok(null, "spawning runs on the authority, in a world");
        var words = arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var types = new List<VailActorTypeId>();
        foreach (var name in words.Length > 0 ? words[0].Split(',', StringSplitOptions.RemoveEmptyEntries) : Array.Empty<string>())
        {
            if (int.TryParse(name, out _) || !Enum.TryParse<VailActorTypeId>(name, true, out var named)) { types.Clear(); break; }
            types.Add(named);
        }
        if (types.Count == 0)
            return ServerHostReply.Ok(null, "ai.spawn <type>[,<type>...] [count] [metres]; cannibal types: " + string.Join(", ", Enum.GetValues<VailActorTypeId>()
                .Where(t => VailTypes.GetActorClass(t) == VailActorClassId.Cannibal)));
        var count = words.Length > 1 && int.TryParse(words[1], NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? Math.Clamp(n, 1, 12)
            : types.Count;
        var metres = words.Length > 2 && float.TryParse(words[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var m) ? Math.Clamp(m, 2f, 60f) : 12f;
        // Round this machine's player, or on a dedicated server round the first player in the world.
        var player = TheForest.Utils.LocalPlayer.Transform;
        Vector3 centre;
        if (player is not null && !player.WasCollected && player) centre = player.position;
        else if (AiPlayers.All.FirstOrDefault() is { } joined) centre = joined.Position;
        else return ServerHostReply.Ok(null, "no player to spawn round");
        if (!VailWorldSimulation.TryGetInstance(out var simulation)) return ServerHostReply.Ok(null, "no world simulation");
        foreach (var type in types)
        {
            var prefab = simulation._actorPools.GetPrefab(type);
            if (prefab is null || !prefab) return ServerHostReply.Ok(null, "the game has no prefab for " + type);
        }
        var family = VailWorldSimulation.NewFamily();
        var area = global::Sons.Areas.CaveEntranceManager.CurrentAreaMask;
        var ids = new List<int>();
        for (var i = 0; i < count; i++)
        {
            var angle = i * 2 * Mathf.PI / count;
            var at = centre + new Vector3(Mathf.Cos(angle) * metres, 1f, Mathf.Sin(angle) * metres);
            var prefab = simulation._actorPools.GetPrefab(types[i % types.Count]);
            var placed = simulation.SpawnActor(prefab, at, Pathfinding.GraphMask.everything, null, State.None, family, 0);
            if (placed == null) continue;
            placed.SetKeepAboveTerrain(true);
            placed.SetAreaMask(area);
            placed.SetGraphMask(simulation.GetNavGraphMaskForArea(area));
            var actor = simulation.ConvertToRealActor(placed, prefab);
            if (actor != null && actor) ids.Add(actor._worldSimUniqueId);
        }
        return ServerHostReply.Ok(null, "spawned " + ids.Count + " of " + count + " " + string.Join(",", types) + " " + metres.ToString("0.#", CultureInfo.InvariantCulture)
            + " m round the player as family " + family + (ids.Count > 0 ? ": npc " + string.Join(", ", ids) : ""));
    }

    private static ServerHostReply Truce(string arguments)
    {
        var args = arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var lines = new List<string>();
        if (!GameplayAuthority.IsAuthority) return ServerHostReply.Ok(null, "truces are held by the server, not here");
        if (args.Length > 0)
        {
            var id = args.Length > 1 && int.TryParse(args[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 0;
            switch (args[0])
            {
                case "clear":
                    NpcTruce.Clear();
                    lines.Add("cleared");
                    break;
                case "exempt" or "include" when id != 0:
                    NpcTruce.Exempt(id, args[0] == "exempt");
                    lines.Add("npc " + id + (args[0] == "exempt" ? " still sees them" : " passes over them with its family"));
                    break;
                case "hold" or "release" when id != 0:
                    var me = args.Length > 2 && ulong.TryParse(args[2], NumberStyles.None, CultureInfo.InvariantCulture, out var steam) ? new PlayerKey(steam)
                        : GameplayAuthority.TryGetLocalKey(out var local) ? local : PlayerKey.None;
                    if (!me.IsValid) return ServerHostReply.Fail("unavailable", "There is no local player here; name one by steam id.");
                    lines.Add(args[0] + " family " + id + " and player " + me + " -> " + (args[0] == "hold" ? NpcTruce.Hold(id, me) : NpcTruce.Release(id, me)));
                    break;
                default: return ServerHostReply.Fail("invalid-arguments", "ai.truce [hold|release <family> [steam id] | exempt|include <npc id> | clear]");
            }
        }
        NpcTruce.Describe(lines);
        return ServerHostReply.Ok(null, string.Join("\n", lines));
    }

    // "nearest" (or nothing): the living cannibal or mutant nearest the local player; a number: that NPC; "family n".
    internal static bool TryScope(string[] args, ref int at, out NpcScope scope, out string why)
    {
        scope = default;
        why = null;
        if (args.Length > at && args[at] == "family")
        {
            if (args.Length <= at + 1 || !int.TryParse(args[at + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var family))
            {
                why = "family takes an id";
                return false;
            }
            at += 2;
            scope = NpcScope.Family(family);
            return true;
        }
        if (args.Length > at && int.TryParse(args[at], NumberStyles.Integer, CultureInfo.InvariantCulture, out var id))
        {
            at++;
            scope = NpcScope.Npc(id);
            return true;
        }
        if (args.Length > at && args[at] == "nearest") at++;
        var player = TheForest.Utils.LocalPlayer.Transform;
        var manager = VailActorManager._instance;
        var actors = manager is null || manager.WasCollected || !manager ? null : manager._activeActors;
        if (player is null || player.WasCollected || !player || actors is null || actors.WasCollected)
        {
            why = "no local player or no world to find the nearest NPC in";
            return false;
        }
        var from = player.position;
        var best = float.MaxValue;
        for (var i = 0; i < actors.Count; i++)
        {
            var actor = actors[i];
            if (actor is null || actor.WasCollected || !actor || !actor.isActiveAndEnabled || actor._worldSimUniqueId == 0 || actor.IsDead()
                || NpcDirectory.KindOf(actor.TypeId) is not (NpcKind.Cannibal or NpcKind.Creepy)) continue;
            var distance = (actor.transform.position - from).sqrMagnitude;
            if (distance >= best) continue;
            best = distance;
            scope = NpcScope.Npc(actor._worldSimUniqueId);
        }
        if (scope.IsNpc) return true;
        why = "no living cannibal or mutant is active";
        return false;
    }

    internal static bool TryPlace(string[] args, ref int at, out System.Numerics.Vector3 place)
    {
        place = default;
        if (args.Length >= at + 3 && TryNumber(args[at], out var x) && TryNumber(args[at + 1], out var y) && TryNumber(args[at + 2], out var z))
        {
            at += 3;
            place = new System.Numerics.Vector3(x, y, z);
            return true;
        }
        var player = TheForest.Utils.LocalPlayer.Transform;
        if (player is null || player.WasCollected || !player) return false;
        var position = player.position;
        place = new System.Numerics.Vector3(position.x, position.y, position.z);
        return true;
    }

    private static bool TryNumber(string text, out float value) => float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);

    // A throw's aim from its arguments: vertical degrees and degrees a metre, then spread and pitch if given.
    private static NpcAim? AimOf(string[] args, int at)
        => args.Length > at + 1 && TryNumber(args[at], out var vertical) && TryNumber(args[at + 1], out var perMetre)
            ? new NpcAim(vertical, perMetre, args.Length > at + 2 && TryNumber(args[at + 2], out var spread) ? spread : float.NaN,
                PitchDegrees: args.Length > at + 3 && TryNumber(args[at + 3], out var pitch) ? pitch : float.NaN)
            : null;

    // A throw's load at the end of its arguments, taken off them: load <name> <damage> <speed> [drag].
    private static NpcLoad? TakeLoad(ref string[] args)
    {
        var at = Array.FindIndex(args, 1, a => a == "load");
        if (at < 0) return null;
        var rest = args[at..];
        args = args[..at];
        return rest.Length >= 4 && TryNumber(rest[2], out var damage) && TryNumber(rest[3], out var speed)
            ? new NpcLoad(rest[1], damage, speed, rest.Length > 4 && TryNumber(rest[4], out var drag) ? drag : float.NaN)
            : null;
    }

    // Every pool's prefab names the controllers its actors decide with; each controller is written once.
    private static ServerHostReply Groups()
    {
        var sim = VailWorldSimulation._instance;
        var pools = sim is null || sim.WasCollected || !sim ? null : sim._actorPools;
        var byType = pools is null || pools.WasCollected || !pools ? null : pools._poolsByType;
        if (byType is null || byType.WasCollected) return ServerHostReply.Fail("unavailable", "No world is loaded, so there are no AI pools to read.");
        var text = new StringBuilder();
        var written = new Dictionary<IntPtr, string>();
        int types = 0, groups = 0, thoughts = 0;
        text.Append("# AI groups and thoughts per actor type, ").Append(DateTime.UtcNow.ToString("u", CultureInfo.InvariantCulture)).Append('\n');
        for (var i = 0; i < byType.Count; i++)
        {
            var pool = byType[i];
            var prefab = pool is null || pool.WasCollected ? null : pool.prefab;
            if (prefab is null || prefab.WasCollected || !prefab) continue;
            types++;
            var type = pool.id.ToString();
            text.Append("\n== ").Append(type).Append(" (").Append((int)pool.id).Append("), prefab ").Append(prefab.name).Append('\n');
            Controller(text, written, type, "controller", prefab._controller, ref groups, ref thoughts);
            var overrides = prefab._overrideControllers;
            if (overrides is not null && !overrides.WasCollected)
                for (var o = 0; o < overrides.Count; o++)
                    Controller(text, written, type, "override", overrides[o], ref groups, ref thoughts);
            var world = prefab._worldSimController;
            if (world is null || world.WasCollected || !world) continue;
            text.Append("  offscreen ").Append(world.name).Append(':');
            var actions = world._actions;
            if (actions is not null && !actions.WasCollected)
                for (var a = 0; a < actions.Count; a++)
                    text.Append(' ').Append(actions[a]?._actionName);
            text.Append('\n');
        }
        var path = Path.Combine(LoaderPaths.UserDataDirectory, GroupsFile);
        try
        {
            Directory.CreateDirectory(LoaderPaths.UserDataDirectory);
            File.WriteAllText(path, text.ToString());
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return ServerHostReply.Fail("write-failed", path + ": " + error.Message);
        }
        return ServerHostReply.Ok(null, types + " actor types, " + written.Count + " controllers, " + groups + " groups, " + thoughts
            + " thoughts written to " + path);
    }

    private static void Controller(StringBuilder text, Dictionary<IntPtr, string> written, string type, string role,
        VailControllerBase controller, ref int groups, ref int thoughts)
    {
        if (controller is null || controller.WasCollected || !controller) return;
        text.Append("  ").Append(role).Append(' ').Append(controller.name);
        if (written.TryGetValue(controller.Pointer, out var first))
        {
            text.Append(" (as for ").Append(first).Append(")\n");
            return;
        }
        written[controller.Pointer] = type;
        text.Append('\n');
        var sets = controller._stateSets;
        if (sets is null || sets.WasCollected) return;
        for (var s = 0; s < sets.Count; s++)
        {
            var set = sets[s];
            if (set is null || set.WasCollected) continue;
            text.Append("    state ").Append(set._state._name).Append('\n');
            var list = set._groupsList;
            if (list is null || list.WasCollected) continue;
            for (var g = 0; g < list.Count; g++)
            {
                var group = list[g]?._group;
                if (group is null || group.WasCollected || !group) continue;
                groups++;
                text.Append("      group ").Append(group.name).Append(" priority ").Append(group._priorityValue?._id)
                    .Append(group._sequenceOnly ? " sequence-only" : "").Append(" cooldown ").Append(F(group._cooldownMin)).Append('-')
                    .Append(F(group._cooldownMax)).Append('\n');
                var list2 = group._thoughts;
                if (list2 is null || list2.WasCollected) continue;
                for (var t = 0; t < list2.Count; t++)
                {
                    var thought = list2[t];
                    if (thought is null || thought.WasCollected) continue;
                    thoughts++;
                    var sequence = thought._action?._sequence;
                    text.Append("        thought \"").Append(thought._thoughtMessage).Append("\" target ").Append(thought._stimuliTargetId)
                        .Append(" query ").Append(thought._stimuliQueryType).Append(" within ").Append(F(thought._maxDistance))
                        .Append(thought._visibleCheck ? " seen" : "").Append(" action ")
                        .Append(sequence is null || sequence.WasCollected || !sequence ? "-" : sequence.name)
                        .Append(" state ").Append(thought._state._name).Append(" energy ").Append(F(thought._energyCost));
                    var next = thought._nextGroups;
                    if (next is not null && !next.WasCollected && next.Count > 0)
                    {
                        text.Append(" then");
                        for (var x = 0; x < next.Count; x++)
                            text.Append(' ').Append(next[x] is { WasCollected: false } nextGroup && nextGroup ? nextGroup.name : "?");
                    }
                    text.Append('\n');
                }
            }
        }
    }

    private static string TypeName(int typeId) => ((VailActorTypeId)typeId).ToString();
    private static string Position(Vector3 p) => "(" + F(p.x) + ", " + F(p.y) + ", " + F(p.z) + ")";
    private static string F(float value) => value.ToString("0.##", CultureInfo.InvariantCulture);
    private static string Ms(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);
}
