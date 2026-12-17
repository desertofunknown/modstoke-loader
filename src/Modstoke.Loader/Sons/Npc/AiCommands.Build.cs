// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Globalization;
using Modstoke.Loader;
using Modstoke.Sons.Gameplay;
using Vector3 = System.Numerics.Vector3;

namespace Modstoke.Sons.Npc;

// The console for building, village pieces, trees, climb places and the barrier read, for tests on the authority.
internal static partial class AiCommands
{
    private const float HereMetres = 4f;
    private static StructureRef _last;
    private static readonly TreeInfo[] Trees = new TreeInfo[32];
    private static readonly Action<NpcPlanting> PlantLog = ended => RuntimeEntryPoint.LogSource?.LogInfo("[Build] planting " + ended.Token + " by npc "
        + ended.NpcId + ": " + ended.Outcome + (ended.Structure.IsValid ? " " + ended.Structure : "") + " (" + ended.Detail + ")");
    private static readonly Action<NpcFilling> FillLog = ended => RuntimeEntryPoint.LogSource?.LogInfo("[Build] ghost " + ended.Token + " of blueprint "
        + ended.RecipeId + ": " + (ended.Built ? "built" : "not built") + " after " + ended.Added + " item(s) (" + ended.Detail + ")");
    private static readonly Action<NpcStocking> StockLog = ended => RuntimeEntryPoint.LogSource?.LogInfo("[Build] rack " + ended.Token + ": "
        + ended.Hung + " of " + ended.Asked + " item(s) " + ended.ItemId + " hung (" + ended.Detail + ")");

    private static void RegisterBuild()
    {
        ServerHosting.RegisterCommand("ai.structures", "ai.structures [n | log | quiet]: the last n structures built or destroyed and by whom, and the "
            + "watch's state; log writes each change to the log from now on (and planting, filling and stocking endings), quiet stops it.",
            request =>
            {
                var lines = new List<string>();
                var argument = request.Arguments.Trim();
                if (argument is "log" or "quiet")
                {
                    StructureEvents.Log(argument == "log");
                    NpcBuild.PlantEnded -= PlantLog;
                    NpcBuild.FillEnded -= FillLog;
                    NpcBuild.StockEnded -= StockLog;
                    if (argument == "log")
                    {
                        NpcBuild.PlantEnded += PlantLog;
                        NpcBuild.FillEnded += FillLog;
                        NpcBuild.StockEnded += StockLog;
                    }
                }
                StructureEvents.Describe(lines, int.TryParse(argument, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 12);
                return ServerHostReply.Ok(null, string.Join("\n", lines));
            });
        ServerHosting.RegisterCommand("ai.build", "ai.build list | info <ref|last> | effigy <id> [here|x y z] [yaw] | palisade [here] | post <ref|last> [here] | "
            + "sharpen <ref|last> | fire | shelter | spikes [here|x y z] [yaw] | ladder <ref|last> [here|x y z] | bridge <ref> <ref> | destroy <ref|last> | ring <radius> [gap] [logs] [sharp] | "
            + "plant <npc|nearest> <id> [x y z] | cancel <token> | recipes [filter] | blueprint <recipe id> [here|x y z] [yaw] [empty] | "
            + "stock <item id> [count] [here|x y z] | take <item id> [count] [here|x y z] | holds [here|x y z] | built <recipe id> [metres] [here|x y z] | warm [recipe id ...] | near [radius] [x y z] | graphs [ref] | "
            + "import <name> [here|x y z] [yaw] | export <name> [radius] | gate <ref|last> [end] [x y z] | refresh [radius] [load] | clear [radius] | "
            + "ground [here|x y z] [clear] [away]: "
            + "the game's NPC builds; info reads one structure; ground says what TryPlace finds there (clear 0 and away 6 unless given); "
            + "here is 4 m in front of you (a server with no player takes x y z), ref is type:instance, ring lays a palisade circle around you "
            + "with a gap (logs asks that many posts at each place), sharpened if asked; "
            + "blueprint puts down a ghost of the game's book and fills it an item a frame (empty leaves it), stock puts items on the rack or "
            + "shelf nearest the place that takes them (a rack's a hook a frame), holds lists what those near the place hold, "
            + "warm names blueprints whose first ghost each world's warm puts down under its loading screen (NpcBuild.WarmBlueprint),ladder leans one on a log wall from the side the place is on, bridge strings a rope bridge and its floor between two beams, near times the structure read a siege makes (25 m unless given), graphs lists the navigation graphs and which kinds of NPC walk a bridge's or base's walkway (that of the structure given); "
            + "import loads a fixture (UserData/Structures/<name>.json) in the game's own save format, export writes the structures near you the same way, "
            + "gate sets a gate into a palisade of five posts the game's way, made from the side you stand on and hung from its first post (end: its last), "
            + "refresh sets the climb places and path cuts of walls near you again, clear takes down what stands near you.",
            request => Build(request.Arguments));
        ServerHosting.RegisterCommand("ai.trees", "ai.trees [radius] | fell <nearest|n> [npc <id>] [stump] | reserve <n> | tally | regrow | bushes [m] | "
            + "logs [m]: standing trees near you, a fell for an NPC, the island's tally of trees players cut, and NPCs at work at trees, bushes and logs; "
            + "regrow runs the game's own regrowth of cut trees now, the pass it makes when a player sleeps, for tests; bushes and logs list the berry "
            + "bushes and loose logs near you.", request => TreesCommand(request.Arguments));
        ServerHosting.RegisterCommand("ai.climb", "ai.climb add [here] [width length] | remove <id|all> | list: climb places the game's climbers use, "
            + "facing you.", request => Climb(request.Arguments));
        ServerHosting.RegisterCommand("ai.barrier", "ai.barrier [nearest|<npc id>]: what stands between that NPC and you, and what its rig can do about it.",
            request => Barrier(request.Arguments));
    }

    private static ServerHostReply Build(string arguments)
    {
        var args = arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (!GameplayAuthority.IsAuthority) return ServerHostReply.Ok(null, "the server builds, not here");
        if (args.Length == 0) args = new[] { "list" };
        var lines = new List<string>();
        try
        {
            var at = 1;
            NpcBuildResult result;
            switch (args[0])
            {
                case "list":
                    var items = new NpcBuildable[16];
                    var count = NpcBuild.CopyBuildables(items);
                    for (var i = 0; i < count; i++)
                        lines.Add("  " + items[i].Id + " " + items[i].Element + ", level " + items[i].Level + (items[i].EnabledInGame ? ", on in the game" : ", off in the game")
                            + (items[i].Carried ? ", carried" : ""));
                    NpcBuild.Describe(lines);
                    return ServerHostReply.Ok(null, count + " buildable(s)\n" + string.Join("\n", lines));
                case "effigy":
                    if (args.Length < 2 || !int.TryParse(args[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var id))
                        return ServerHostReply.Fail("invalid-arguments", "effigy <id>");
                    at = 2;
                    if (!Where(args, ref at, out var place, out var yaw)) return ServerHostReply.Fail("unavailable", "no place given and no local player");
                    if (NpcBuild.TryPlace(place, 0.5f, out var ground, out _)) place = ground;
                    result = NpcBuild.Effigy(place, args.Length > at && TryNumber(args[at], out var turned) ? turned : yaw, id);
                    break;
                case "palisade":
                    if (!Where(args, ref at, out place, out yaw)) return ServerHostReply.Fail("unavailable", "no local player");
                    result = NpcBuild.StartPalisade(place, yaw + 90f);
                    break;
                case "info":
                    if (!TryRef(args, 1, out var read)) return ServerHostReply.Fail("invalid-arguments", "info <type:instance|last>");
                    if (!StructureEvents.TryRead(read, out var piece)) return ServerHostReply.Ok(null, read + ": none standing");
                    return ServerHostReply.Ok(null, read + ": " + piece.Kind + " " + piece.Element + " at " + At(piece.Position) + ", base "
                        + piece.BottomMetres.ToString("0.##", CultureInfo.InvariantCulture) + " m, top " + piece.TopMetres.ToString("0.##", CultureInfo.InvariantCulture)
                        + " m, health " + piece.Health.ToString("0.###", CultureInfo.InvariantCulture) + (piece.Completed ? "" : ", not finished") + Stimuli(read));
                case "post" or "sharpen" or "destroy" or "ladder":
                    if (!TryRef(args, 1, out var target)) return ServerHostReply.Fail("invalid-arguments", args[0] + " <type:instance|last>");
                    at = 2;
                    if (args[0] == "destroy") result = NpcBuild.Destroy(target);
                    else if (!Where(args, ref at, out place, out _)) return ServerHostReply.Fail("unavailable", "no place given and no local player");
                    else result = args[0] switch
                    {
                        "post" => NpcBuild.AddPost(target, place),
                        "sharpen" => NpcBuild.Sharpen(target, place),
                        _ => NpcBuild.Ladder(target, place)
                    };
                    break;
                case "bridge":
                    if (!TryRef(args, 1, out var one) || !TryRef(args, 2, out var other)) return ServerHostReply.Fail("invalid-arguments", "bridge <beam ref> <beam ref>");
                    result = NpcBuild.Bridge(one, other);
                    break;
                case "fire" or "shelter" or "spikes":
                    if (!Where(args, ref at, out place, out yaw)) return ServerHostReply.Fail("unavailable", "no place given and no local player");
                    if (args.Length > at && TryNumber(args[at], out var faced)) yaw = faced;
                    result = args[0] switch
                    {
                        "fire" => NpcBuild.Fire(place, yaw),
                        "shelter" => NpcBuild.Shelter(place, yaw),
                        _ => NpcBuild.Spikes(OnGround(place), yaw)
                    };
                    break;
                case "recipes":
                    var recipes = new NpcRecipe[256];
                    var listed = NpcBuild.CopyRecipes(recipes, args.Length > 1 ? args[1] : null);
                    for (var i = 0; i < listed; i++)
                        lines.Add("  " + recipes[i].Id + " " + recipes[i].Name + ", " + recipes[i].Ingredients + " item(s)" + (recipes[i].FreeForm ? ", free-form" : ""));
                    return ServerHostReply.Ok(null, listed + " blueprint(s)\n" + string.Join("\n", lines));
                case "blueprint":
                    if (args.Length < 2 || !int.TryParse(args[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var recipe))
                        return ServerHostReply.Fail("invalid-arguments", "blueprint <recipe id> [here|x y z] [yaw] [empty]");
                    at = 2;
                    if (!Where(args, ref at, out place, out yaw)) return ServerHostReply.Fail("unavailable", "no place given and no local player");
                    if (args.Length > at && TryNumber(args[at], out var turn)) yaw = turn;
                    result = NpcBuild.Blueprint(recipe, OnGround(place), yaw, Array.IndexOf(args, "empty") < 0);
                    break;
                case "stock":
                    if (args.Length < 2 || !int.TryParse(args[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var item))
                        return ServerHostReply.Fail("invalid-arguments", "stock <item id> [count] [here|x y z]");
                    // Three numbers alone are the place; a count comes before them.
                    var asked = 1;
                    at = 2;
                    if (args.Length != 5 && args.Length > 2 && int.TryParse(args[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var given)) (asked, at) = (given, 3);
                    if (!Where(args, ref at, out place, out _)) return ServerHostReply.Fail("unavailable", "no place given and no local player");
                    result = NpcBuild.Stock(place, item, asked);
                    break;
                case "take":
                    if (args.Length < 2 || !int.TryParse(args[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var taking))
                        return ServerHostReply.Fail("invalid-arguments", "take <item id> [count] [here|x y z]");
                    var wanted = 1;
                    at = 2;
                    if (args.Length != 5 && args.Length > 2 && int.TryParse(args[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var many)) (wanted, at) = (many, 3);
                    if (!Where(args, ref at, out place, out _)) return ServerHostReply.Fail("unavailable", "no place given and no local player");
                    result = NpcBuild.Take(place, taking, wanted);
                    break;
                case "built":
                    if (args.Length < 2 || !int.TryParse(args[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var builtRecipe))
                        return ServerHostReply.Fail("invalid-arguments", "built <recipe id> [metres] [here|x y z]");
                    var builtWithin = 4f;
                    at = 2;
                    if (args.Length != 5 && args.Length > 2 && TryNumber(args[2], out var builtMetres)) (builtWithin, at) = (builtMetres, 3);
                    if (!Where(args, ref at, out place, out _)) return ServerHostReply.Fail("unavailable", "no place given and no local player");
                    var standing = NpcBuild.TryFindBuilt(place, builtRecipe, builtWithin, out var builtAt, out var builtMet);
                    return ServerHostReply.Ok(null, "blueprint " + builtRecipe + (standing ? " built at " + At(builtAt) : " not built") + " within "
                        + builtWithin.ToString("0.#", CultureInfo.InvariantCulture) + " m of " + At(place) + " (" + builtMet + ")");
                case "holds":
                    if (!Where(args, ref at, out place, out _)) return ServerHostReply.Fail("unavailable", "no place given and no local player");
                    var stocked = new NpcStock[32];
                    var kinds = NpcBuild.CopyStock(place, stocked);
                    for (var i = 0; i < kinds; i++) lines.Add("  " + stocked[i].Count + " of item " + stocked[i].ItemId);
                    return ServerHostReply.Ok(null, kinds + " kind(s) of item held within 3 m of " + At(place) + (kinds > 0 ? "\n" + string.Join("\n", lines) : ""));
                case "near":
                    // As stock: three numbers alone are the place, a radius comes before them.
                    var within = args.Length != 4 && args.Length > 1 && TryNumber(args[1], out var reach) ? reach : 25f;
                    at = args.Length == 4 ? 1 : 2;
                    if (!Where(args, ref at, out place, out _)) return ServerHostReply.Fail("unavailable", "no place given and no local player");
                    var near = new StructureInfo[StructureEvents.MaximumNear];
                    var nearby = StructureEvents.CopyNear(place, within, near);
                    var (took, query, finding, reading, colliders, _) = StructureEvents.LastNear;
                    lines.Add(nearby + " structure(s) within " + within.ToString("0", CultureInfo.InvariantCulture) + " m of " + At(place) + ": " + Ms(took)
                        + " ms, the query " + Ms(query) + " ms (" + colliders + " collider(s)), their structures found in " + Ms(finding) + " ms, the reads "
                        + Ms(reading) + " ms");
                    for (var i = 0; i < nearby; i++) lines.Add("  " + near[i].Kind + " " + near[i].Structure + " " + near[i].Element + " at " + At(near[i].Position));
                    return ServerHostReply.Ok(null, string.Join("\n", lines));
                case "graphs":
                    Graphs(lines, TryRef(args, 1, out var walkway) ? walkway : default);
                    return ServerHostReply.Ok(null, string.Join("\n", lines));
                case "ground":
                    if (!Where(args, ref at, out place, out _)) return ServerHostReply.Fail("unavailable", "no place given and no local player");
                    var clear = args.Length > at && TryNumber(args[at], out var c) ? c : 0f;
                    var away = args.Length > at + 1 && TryNumber(args[at + 1], out var a) ? a : 6f;
                    return ServerHostReply.Ok(null, "ground at " + At(place) + " -> " + (NpcBuild.TryPlace(place, clear, out var found, out var refused, away)
                        ? "clear at " + At(found) + ", " + Vector3.Distance(found, place).ToString("0.##", CultureInfo.InvariantCulture) + " m off" : "refused: " + refused));
                case "ring":
                    var radius = args.Length > 1 && TryNumber(args[1], out var r) ? r : 9f;
                    var gap = args.Length > 2 && TryNumber(args[2], out var g) ? g : 2f;
                    var logs = args.Length > 3 && int.TryParse(args[3], NumberStyles.None, CultureInfo.InvariantCulture, out var l) ? l : 1;
                    var sharp = Array.IndexOf(args, "sharp") > 0;
                    at = args.Length;
                    if (!TryPlace(args, ref at, out var centre) || !Facing(out var facing)) return ServerHostReply.Fail("unavailable", "no local player");
                    return ServerHostReply.Ok(null, NpcBuild.Ring(centre, radius, gap, facing, logs, sharp));
                case "plant":
                    if (!TryScope(args, ref at, out var scope, out var why) || !scope.IsNpc) return ServerHostReply.Fail("invalid-arguments", why ?? "plant takes one NPC");
                    if (args.Length <= at || !int.TryParse(args[at++], NumberStyles.Integer, CultureInfo.InvariantCulture, out var build))
                        return ServerHostReply.Fail("invalid-arguments", "plant <npc|nearest> <id> [x y z]");
                    if (!Where(args, ref at, out place, out yaw)) return ServerHostReply.Fail("unavailable", "no place given and no local player");
                    result = NpcBuild.Plant(scope.Id, place, yaw + 180f, build);
                    break;
                case "import":
                    return ImportFixture(args);
                case "export":
                    return ExportFixture(args);
                case "gate":
                    return GateFixture(args);
                case "clear":
                    return ClearFixture(args);
                case "refresh":
                    return RefreshFixture(args);
                case "cancel":
                    return ServerHostReply.Ok(null, args.Length > 1 && int.TryParse(args[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var token)
                        && NpcBuild.CancelPlant(token) ? "called off" : "no such planting");
                case "warm":
                    for (var i = 1; i < args.Length; i++)
                    {
                        if (!int.TryParse(args[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out var named))
                            return ServerHostReply.Fail("invalid-arguments", "warm [recipe id ...]");
                        NpcBuild.WarmBlueprint(named);
                    }
                    return ServerHostReply.Ok(null, NpcBuild.WarmedBlueprints.Count == 0 ? "no blueprint is named for the warm"
                        : "blueprint(s) " + string.Join(", ", NpcBuild.WarmedBlueprints) + " go down under each world's loading screen from the next");
                default:
                    return ServerHostReply.Fail("invalid-arguments", "unknown: " + args[0]);
            }
            if (result.Structure.IsValid) _last = result.Structure;
            return ServerHostReply.Ok(null, args[0] + " -> " + result + (result.Ok ? " at " + At(result.Position) + ", token " + result.Token : ""));
        }
        catch (Exception error) { return ServerHostReply.Fail("failed", error.GetType().Name + " " + error.Message); }
    }

    private static ServerHostReply TreesCommand(string arguments)
    {
        var args = arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (!GameplayAuthority.IsAuthority) return ServerHostReply.Ok(null, "the server fells trees, not here");
        if (args.Length > 0 && args[0] == "tally")
            return ServerHostReply.Ok(null, "players have cut " + WorldTrees.PlayerCutTrees + " tree(s) on this island");
        if (args.Length > 0 && args[0] == "regrow")
        {
            // The pass picks the trees off the game thread; they stand again as the game applies its picks.
            global::Sons.TerrainDetail.WorldObjectLocatorManager.CheckRegrowTrees(1f, 1, 1000, true);
            return ServerHostReply.Ok(null, "the game's regrowth pass ran; its picks stand again shortly (ai.trees to see)");
        }
        var lines = new List<string>();
        var at = 0;
        if (!TryPlace(args, ref at, out var here)) return ServerHostReply.Fail("unavailable", "no local player");
        if (args.Length > 0 && args[0] is "bushes" or "logs")
        {
            var metres = args.Length > 1 && TryNumber(args[1], out var m) ? m : 40f;
            if (args[0] == "bushes")
            {
                var bushes = new BushInfo[16];
                var found = NpcTrees.FindBushes(here, metres, bushes);
                lines.Add(found + " berry bush(es) within " + metres.ToString("0", CultureInfo.InvariantCulture) + " m");
                for (var i = 0; i < found; i++) lines.Add("  " + bushes[i].Kind + " at " + At(bushes[i].Position) + ", " + Distance(bushes[i].Position, here) + " m");
            }
            else
            {
                Span<LogInfo> logs = stackalloc LogInfo[16];
                var found = NpcLogs.Find(here, metres, logs);
                lines.Add(found + " loose log(s) within " + metres.ToString("0", CultureInfo.InvariantCulture) + " m"
                    + (NpcLogs.Skipped is { Length: > 0 } skipped ? "; passed over " + skipped : ""));
                for (var i = 0; i < found; i++)
                    lines.Add("  log " + logs[i].Id + " at " + At(logs[i].Position) + ", " + Distance(logs[i].Position, here) + " m, pulled toward "
                        + (MathF.Atan2(logs[i].Pull.X, logs[i].Pull.Z) * 180f / MathF.PI).ToString("0", CultureInfo.InvariantCulture) + " degrees");
            }
            return ServerHostReply.Ok(null, string.Join("\n", lines));
        }
        var radius = args.Length > 0 && TryNumber(args[0], out var r) ? r : 30f;
        var count = WorldTrees.Find(here, args.Length > 0 && args[0] is "fell" or "reserve" ? 60f : radius, Trees);
        if (args.Length > 1 && args[0] is "fell" or "reserve")
        {
            var index = args[1] == "nearest" ? 0 : int.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : -1;
            if (index < 0 || index >= count) return ServerHostReply.Fail("invalid-arguments", "no tree " + args[1] + " of " + count);
            var tree = Trees[index];
            if (args[0] == "reserve") return ServerHostReply.Ok(null, WorldTrees.Reserve(tree.Locator, "console", 300) ? "reserved for 5 min" : "not reserved");
            var by = new TreeFeller(TreeFellerKind.Unknown);
            for (var i = 2; i < args.Length - 1; i++)
                if (args[i] == "npc" && int.TryParse(args[i + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var npc))
                    by = new TreeFeller(TreeFellerKind.Npc, default, npc, NpcDirectory.TryGet(npc, out var info) ? info.FamilyId : 0);
            var stump = Array.IndexOf(args, "stump") > 0;
            var result = WorldTrees.Fell(tree.Locator, tree.Position - here, by, stump);
            return ServerHostReply.Ok(null, "fell " + tree.Locator + " at " + At(tree.Position) + " -> " + result + "; players have cut " + WorldTrees.PlayerCutTrees);
        }
        lines.Add(count + " standing tree(s) within " + radius.ToString("0", CultureInfo.InvariantCulture) + " m");
        for (var i = 0; i < count; i++)
            lines.Add("  " + i + " " + Trees[i].Locator + " at " + At(Trees[i].Position) + ", " + Distance(Trees[i].Position, here) + " m"
                + (Trees[i].Loaded ? ", loaded" : ""));
        WorldTrees.Describe(lines);
        NpcTrees.Describe(lines);
        return ServerHostReply.Ok(null, string.Join("\n", lines));
    }

    private static string Distance(Vector3 a, Vector3 b) => Vector3.Distance(a, b).ToString("0.#", CultureInfo.InvariantCulture);

    private static ServerHostReply Climb(string arguments)
    {
        var args = arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (!GameplayAuthority.IsAuthority) return ServerHostReply.Ok(null, "the server places climb spots, not here");
        if (args.Length > 0 && args[0] == "add")
        {
            var at = args.Length > 1 && args[1] == "here" ? 2 : 1;
            if (!Where(args.Length > 1 && args[1] == "here" ? new[] { "add", "here" } : new[] { "add" }, ref at, out var place, out var yaw))
                return ServerHostReply.Fail("unavailable", "no local player");
            var width = args.Length > at && TryNumber(args[at], out var w) ? w : 0.6f;
            var length = args.Length > at + 1 && TryNumber(args[at + 1], out var l) ? l : 1f;
            var radians = yaw * MathF.PI / 180f;
            var right = new Vector3(MathF.Cos(radians), 0, -MathF.Sin(radians));
            var result = NpcClimbPlaces.Add(place, right, out var id, width, length);
            return ServerHostReply.Ok(null, "add -> " + result + (result.Ok ? " (id " + id + ") at " + At(place) : ""));
        }
        if (args.Length > 1 && args[0] == "remove")
        {
            if (args[1] == "all")
            {
                NpcClimbPlaces.Reset();
                return ServerHostReply.Ok(null, "all removed");
            }
            return ServerHostReply.Ok(null, int.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out var id) && NpcClimbPlaces.Remove(id) ? "removed" : "no such place");
        }
        var places = new ClimbPlace[NpcClimbPlaces.Maximum];
        var count = NpcClimbPlaces.Copy(places);
        var lines = new List<string> { count + " climb place(s)" };
        for (var i = 0; i < count; i++) lines.Add("  " + places[i].Id + " at " + At(places[i].Centre) + ", " + places[i].Width + " x " + places[i].Length + " m");
        return ServerHostReply.Ok(null, string.Join("\n", lines));
    }

    private static ServerHostReply Barrier(string arguments)
    {
        var args = arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (!GameplayAuthority.IsAuthority) return ServerHostReply.Ok(null, "the server reads barriers, not here");
        var at = 0;
        if (!TryScope(args, ref at, out var scope, out var why) || !scope.IsNpc) return ServerHostReply.Fail("invalid-arguments", why ?? "one NPC");
        if (!GameplayAuthority.TryGetLocalKey(out var me)) return ServerHostReply.Fail("unavailable", "no local player");
        NpcActions.TryReadRig(scope.Id, out var rig);
        if (!NpcActions.TryReadBarrier(scope.Id, me, out var b)) return ServerHostReply.Ok(null, "npc " + scope.Id + " (" + rig + "): no read");
        var line = "npc " + scope.Id + " (" + rig + "), structure damage " + (NpcActions.StructureDamageAllowed ? "on" : "off") + ": ";
        if (!b.Blocked) line += "not blocked (" + b.Detail + "), " + b.Metres.ToString("0.#", CultureInfo.InvariantCulture) + " m";
        else if (b.Kind == NpcBarrierKind.None) line += "blocked, " + b.Detail;
        else
            line += "blocked by " + b.Kind + " " + b.Structure + " " + b.Metres.ToString("0.#", CultureInfo.InvariantCulture) + " m, top "
                + b.Height.ToString("0.##", CultureInfo.InvariantCulture) + " m, climbable " + Yes(b.Climbable) + ", window " + Yes(b.Window) + ", spiked "
                + Yes(b.Spiked) + ", bashable " + Yes(b.Bashable) + ", health " + b.Health.ToString("0.##", CultureInfo.InvariantCulture) + " (" + b.Detail + ")";
        line += "; rig " + (b.CanClimb ? "climbs" : "does not climb") + ", " + (b.CanBash ? b.BashBorrowed ? "bashes (borrowed)" : "bashes" : "does not bash");
        return ServerHostReply.Ok(null, line);
    }

    private static ServerHostReply VillagesHeld(string arguments)
    {
        var args = arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var lines = new List<string>();
        if (!GameplayAuthority.IsAuthority) return ServerHostReply.Ok(null, "villages are read by the server, not here");
        int Number(int index) => args.Length > index && int.TryParse(args[index], NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 0;
        var owner = "modstoke";
        switch (args.Length > 0 ? args[0] : "")
        {
            case "hide" or "show" or "native" when args.Length >= 3:
                if (args.Length > 3) owner = args[3];
                var hold = args[0] == "hide" ? VillageHold.Hidden : args[0] == "show" ? VillageHold.Shown : VillageHold.Native;
                lines.Add(args[0] + " zone " + Number(1) + " #" + Number(2) + " -> " + NpcVillages.Hold(owner, Number(1), Number(2), hold));
                NpcVillages.DescribeHolds(lines);
                return ServerHostReply.Ok(null, string.Join("\n", lines));
            case "grow" when args.Length >= 4:
                float F(int index, float fallback) => args.Length > index && TryNumber(args[index], out var v) ? v : fallback;
                lines.Add("grow -> " + NpcVillages.SetGrowth(owner, Number(1), Number(2), new VillageGrowth(Number(3), (int)F(4, 0), F(5, 100), F(6, 0), F(7, 0))));
                NpcVillages.DescribeHolds(lines);
                return ServerHostReply.Ok(null, string.Join("\n", lines));
            case "population" when args.Length >= 3:
                lines.Add("population -> " + NpcVillages.SetMaxPopulation(owner, Number(1), args[2] == "native" ? null : Number(2)));
                return ServerHostReply.Ok(null, string.Join("\n", lines));
            case "release" when args.Length >= 2:
                if (args.Length > 2) owner = args[2];
                NpcVillages.Release(owner, Number(1));
                lines.Add("released the holds of " + owner + " in " + (Number(1) == 0 ? "every village" : "zone " + Number(1)));
                if (Number(1) != 0) Zone(lines, Number(1));
                else NpcVillages.DescribeHolds(lines);
                return ServerHostReply.Ok(null, string.Join("\n", lines));
            case "zone" when args.Length >= 2:
                Zone(lines, Number(1));
                return ServerHostReply.Ok(null, string.Join("\n", lines));
            case var family when int.TryParse(family, NumberStyles.Integer, CultureInfo.InvariantCulture, out var f):
                if (NpcVillages.TryGet(f, out var village)) Zone(lines, village.ZoneId);
                else lines.Add("family " + f + " lives in no village");
                return ServerHostReply.Ok(null, string.Join("\n", lines));
        }
        NpcVillages.Describe(lines);
        NpcVillages.DescribeHolds(lines);
        return ServerHostReply.Ok(null, string.Join("\n", lines));
    }

    private static void Zone(List<string> lines, int zone)
    {
        if (!NpcVillages.TryGetZone(zone, out var village))
        {
            lines.Add("no village has zone " + zone);
            return;
        }
        lines.Add("zone " + village.ZoneId + " " + village.Name + ", family " + village.FamilyId + ", " + village.Population + "/" + village.MaxPopulation + " people"
            + (village.Creepy ? ", taken by mutants" : ""));
        if (NpcVillages.TryReadFire(village.FamilyId, out var fire))
        {
            lines.Add("  camp fire at " + At(fire.Position) + (fire.Lit ? ", lit" : ", out") + ", " + fire.Taken + " of " + fire.Seats + " seat(s) taken");
            NpcVillages.DescribeSeats(village.FamilyId, lines);
        }
        if (NpcVillages.TryReadRing(village.FamilyId, out var ring))
            lines.Add("  fight ring at " + At(ring.Position) + ", " + ring.Metres.ToString("0", CultureInfo.InvariantCulture) + " m from the centre, "
                + (ring.Fighting ? "a fight on between npc " + ring.FirstNpc + " and npc " + ring.SecondNpc : ring.Waiting ? "npc " + ring.FirstNpc + " waiting" : ring.RestsHours > 0 ? "resting " + ring.RestsHours.ToString("0.#", CultureInfo.InvariantCulture) + " h more" : "open")
                + ", " + ring.Taken + " of " + ring.Places + " place(s) held");
        for (var index = 0; index < 128; index++)
        {
            if (!NpcVillages.TryReadObject(zone, index, out var piece, out var growth)) continue;
            lines.Add("  " + piece.Index + " " + piece.Name + (piece.Shown ? ", shown" : ", hidden") + (piece.Hold != VillageHold.Native ? ", held " + piece.Hold.ToString().ToLowerInvariant() : "")
                + (piece.Broken ? ", broken" : "") + "; day " + (growth.StartDay == int.MaxValue ? "never" : growth.StartDay.ToString(CultureInfo.InvariantCulture))
                + ", pop " + growth.MinPopulation + ", " + growth.ChancePercent.ToString("0", CultureInfo.InvariantCulture) + " %, life " + growth.LifetimeDays
                + ", cooldown " + growth.CooldownDays);
        }
        NpcVillages.DescribeHolds(lines);
    }

    // "here" (or nothing): 4 m in front of this machine's player; or x y z, which a dedicated server, with no player of
    // its own, needs (facing north there). The yaw is the way the player faces.
    private static bool Where(string[] args, ref int at, out Vector3 place, out float yaw)
    {
        place = default;
        var facing = Facing(out yaw);
        if (args.Length > at && args[at] == "here") at++;
        if (args.Length >= at + 3 && TryNumber(args[at], out var x) && TryNumber(args[at + 1], out var y) && TryNumber(args[at + 2], out var z))
        {
            at += 3;
            place = new Vector3(x, y, z);
            return true;
        }
        if (!facing) return false;
        var player = TheForest.Utils.LocalPlayer.Transform;
        var radians = yaw * MathF.PI / 180f;
        var ahead = player.position + new UnityEngine.Vector3(MathF.Sin(radians), 0, MathF.Cos(radians)) * HereMetres;
        place = new Vector3(ahead.x, ahead.y, ahead.z);
        return true;
    }

    // The way the view faces: a turn of the view does not turn the player's body.
    private static bool Facing(out float yaw)
    {
        yaw = 0;
        var player = TheForest.Utils.LocalPlayer.Transform;
        if (player is null || player.WasCollected || !player) return false;
        var view = TheForest.Utils.LocalPlayer.MainCamTr;
        yaw = view is { WasCollected: false } camera && camera ? camera.eulerAngles.y : player.eulerAngles.y;
        return true;
    }

    private static bool TryRef(string[] args, int at, out StructureRef structure)
    {
        structure = default;
        if (args.Length <= at) return false;
        if (args[at] == "last") { structure = _last; return _last.IsValid; }
        var parts = args[at].Split(':');
        if (parts.Length != 2 || !ushort.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var type)
            || !uint.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var instance)) return false;
        structure = new StructureRef(type, instance);
        return true;
    }

    // The game's navigation graphs and the graphs each kind of NPC walks on. A base's or a bridge's own walkway is an A*
    // NavmeshAdd (NavMeshCustomMeshAdd.SetupNavMeshAdd) on the graphs of its mask; given one, its mask, its links to the
    // ground and the node nearest its middle are read, and each kind is said to walk it or not. A bridge floor's walkway
    // is an object of its own at the scene's root, made once the floor is finished (GenerateNavMesh), which the floor
    // keeps. Without one, graph 0 is the walkway's (mask 1).
    private static void Graphs(List<string> lines, StructureRef walkway)
    {
        var astar = AstarPath.active;
        var graphs = astar is { WasCollected: false } && astar && astar.data is { } data ? data.graphs : null;
        lines.Add((graphs?.Length ?? 0) + " navigation graph(s)");
        for (var i = 0; graphs is not null && i < graphs.Length; i++)
            if (graphs[i] is { } graph) lines.Add("  " + i + " " + graph.name + " (" + graph.GetIl2CppType().Name + ")");
        var added = 1;
        if (walkway.IsValid)
        {
            var custom = !StructureEvents.TryFind(walkway, out var built) ? null
                : built.TryCast<Construction.BridgeFloorStructure>() is { } floor ? floor._navMeshAdd
                : built.GetComponentInChildren<global::Sons.Ai.NavMeshCustomMeshAdd>(true);
            if (custom is not { WasCollected: false } || !custom)
                lines.Add(walkway + " has no walkway of its own; graph 0 is a walkway's (mask 1)");
            else
            {
                var add = custom._navMeshAdd;
                added = add is { WasCollected: false } && add ? add.graphMask.value : 0;
                lines.Add(walkway + "'s walkway: " + (add is { WasCollected: false } && add && add.enabled ? "on" : "off") + ", graph mask " + added + ", "
                    + custom.GetValidLinkCount() + " link(s) to the ground of " + (custom._navAddLinks?.Count ?? 0));
                var first = built.GetFirstRealElement();
                var last = built.GetLastElement();
                if (graphs is not null && first is { WasCollected: false } && first && last is { WasCollected: false } && last)
                {
                    var middle = (first.transform.position + last.transform.position) * 0.5f;
                    var nearest = astar.GetNearest(middle);
                    lines.Add("  its middle " + At(N(middle)) + ": " + (nearest.node is { } node
                        ? "the nearest node is at " + At(N(nearest.position)) + " on graph " + node.GraphIndex + ", " + (nearest.position - middle).magnitude.ToString("0.##", CultureInfo.InvariantCulture) + " m off"
                        : "no node near"));
                }
            }
        }
        var seen = new HashSet<(int, int)>();
        foreach (var npc in NpcDirectory.Followed)
        {
            if (npc.Actor is not { WasCollected: false } actor || !actor) continue;
            var mask = actor.GetNavGraphMask().value;
            if (!seen.Add((npc.TypeId, mask))) continue;
            lines.Add("  " + NpcDirectory.TypeName(npc.TypeId) + " (" + npc.Kind + "): graph mask " + mask + ((mask & added) != 0 ? ", walks the walkway's graph" : ", not the walkway's graph: never on it"));
        }
    }

    // The terrain or rock under a place, where a cast from above finds it within 20 m; else the place as given.
    private static Vector3 OnGround(Vector3 place)
    {
        var ground = global::Sons.Ai.AiUtilities.GetStaticGroundHeight(new UnityEngine.Vector3(place.X, place.Y + 2f, place.Z), 30f);
        return float.IsFinite(ground) && Math.Abs(ground - place.Y) < 20f ? place with { Y = ground } : place;
    }

    private static string Yes(bool value) => value ? "yes" : "no";

    private static Vector3 N(UnityEngine.Vector3 v) => new(v.x, v.y, v.z);

    private static string At(Vector3 p) => "(" + p.X.ToString("0.#", CultureInfo.InvariantCulture) + ", " + p.Y.ToString("0.#", CultureInfo.InvariantCulture) + ", "
        + p.Z.ToString("0.#", CultureInfo.InvariantCulture) + ")";
}
