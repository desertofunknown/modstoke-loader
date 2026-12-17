// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Globalization;
using Construction;
using Endnight.Types;
using Modstoke.Loader;
using Modstoke.Sons.Gameplay;
using global::Sons.Ai.Vail;
using global::Sons.Crafting.Structures;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UnityEngine;
using Vector3 = System.Numerics.Vector3;

namespace Modstoke.Sons.Npc;

/// <param name="Token">The built structure's GameObject instance id, which the later <see cref="StructureChange"/> carries.</param>
/// <param name="Structure">Its save key; default until the game's database has registered it.</param>
public readonly record struct NpcBuildResult(NpcActionStatus Status, int Token, StructureRef Structure, Vector3 Position, string Detail)
{
    public bool Ok => Status == NpcActionStatus.Done;
    public override string ToString() => Status + (Structure.IsValid ? " " + Structure : "") + (string.IsNullOrEmpty(Detail) ? "" : ": " + Detail);
}

/// <summary>One entry of the game's cannibal build data.</summary>
/// <param name="EnabledInGame">The game's own flag, which only its random choices read; <see cref="NpcBuild"/> builds any id.</param>
/// <param name="Carried">A male can carry it and plant it (it has a held form).</param>
public readonly record struct NpcBuildable(int Id, int Level, bool EnabledInGame, bool Carried, string Element);

/// <summary>Builds what the game lets Kelvin and the cannibals build, on the authority: effigies and totems, palisades and their gates, fires, shelters.</summary>
/// <remarks>
/// Each call is the game's own NPC build call (<c>IConstructionVailActions</c>), so the result is an ordinary saved
/// structure every client sees, the way Kelvin's walls and the cannibals' effigies are; a fire is laid from the same
/// pieces as the game's call, a piece a frame. At most one build starts a frame; a second in the same frame answers
/// Budget. What a call builds or destroys is told by
/// <see cref="StructureEvents"/> with the NPC named by the scope. <see cref="Plant"/> is the played route: a male walks
/// to the place with the game's own walk and plants it there (with the game's clip where its rig has effigy hands).
/// </remarks>
public static partial class NpcBuild
{
    private const float AwayMostMetres = 12f, FireAtMetres = 0.5f, PostApart = 0.45f, WarmHoldSeconds = 5f, ShoreMetres = 0.3f;
    private static int _waterMask = -1;
    private const int LightFrames = 2, MaximumHits = 64;
    // Where the warm builds, and its palisade beside the fire; a palisade runs along its own forward, here north.
    private static readonly UnityEngine.Vector3 WarmPlace = new(-1950f, 300f, -1950f), WarmPalisade = new(4f, 0f, 0f);
    private static readonly NpcBuildable[] Warmed = new NpcBuildable[16];
    private static readonly List<Laying> Layings = new();
    private static readonly List<Structure> WarmBuilt = new();
    private static int _warmStep = -1;
    private static bool _warmDone;
    // A native array: a managed one given to the query is copied in, and the hits never come back to it.
    private static Il2CppReferenceArray<Collider> _hits;
    private static StructureElement _spare;
    private static GameObject _spares;
    private static int _frame = -1;
    private static long _built, _refused, _woken, _made;

    // A fire being laid, a piece a frame.
    private sealed class Laying
    {
        internal FireStructure Fire;
        internal int Pieces, LightFrame;
    }

    public static (long Built, long Refused) Counts => (_built, _refused);

    /// <summary>The game's cannibal build data, in its own order.</summary>
    public static int CopyBuildables(Span<NpcBuildable> into)
    {
        if (!TryData(out var items)) return 0;
        var written = 0;
        for (var i = 0; i < items.Count && written < into.Length; i++)
        {
            var item = items[i];
            if (item is null || item.WasCollected) continue;
            into[written++] = new NpcBuildable(i, item.level, item.enabled, Live(item.carriedPrefab), Live(item.buildElementPrefab) ? item.buildElementPrefab.name : "");
        }
        return written;
    }

    /// <summary>Ground near a place that is clear for a build, as the game checks its own effigy spots (away from bases).</summary>
    /// <param name="clearMetres">The room needed above the ground, at most 6; 0 checks no room, only the ground.</param>
    /// <param name="awayMetres">Above 0 (at most 12), ground with anything built that near is refused too: walls, floors,
    /// blueprint builds and the rest, whoever built them, but not fires or effigies. The reason names the nearest.</param>
    /// <remarks>The game's check takes the nearest ground its NPCs walk outside bases, up to 8 m from the place. Ground
    /// the sea washes over (less than 0.3 m above the game's sea level) or inside a lake's or river's water is refused:
    /// the game's own check takes the sea floor.</remarks>
    public static bool TryPlace(Vector3 near, float clearMetres, out Vector3 ground, out string reason, float awayMetres = 0)
    {
        ground = default;
        reason = null;
        if (!Ready(out var early)) { reason = early.Detail ?? early.Status.ToString(); return false; }
        try
        {
            using var capture = Timings.MeasureCapture("Npc.Build");
            if (!VailWorldSimulation.ValidateBuildLocation(U(near), Math.Clamp(clearMetres, 0f, 6f), true, out var found, 8f))
            {
                reason = "no clear ground within 8 m";
                return false;
            }
            ground = new Vector3(found.x, found.y, found.z);
            if (Wet(found, out reason)) return false;
            return awayMetres <= 0 || !TryFindBuilt(found, Math.Min(awayMetres, AwayMostMetres), out reason);
        }
        catch (Exception error)
        {
            reason = error.GetType().Name + ": " + error.Message;
            return false;
        }
    }

    /// <summary>Builds an effigy or totem of the game's build data outright, facing <paramref name="yawDegrees"/>.</summary>
    /// <param name="buildId">An index of <see cref="CopyBuildables"/>; out of range is refused (the game would quietly clamp it).</param>
    public static NpcBuildResult Effigy(Vector3 at, float yawDegrees, int buildId, NpcScope by = default)
    {
        if (!Ready(out var early)) return Note(early);
        if (!TryData(out var items) || buildId < 0 || buildId >= items.Count)
            return Note(Refuse(NpcActionStatus.NoBehaviour, "build id " + buildId + " is outside the game's " + (items?.Count ?? 0) + " effigies"));
        if (!Spend()) return Note(Refuse(NpcActionStatus.Budget, null));
        return Note(Build("effigy " + buildId, by, actions => actions.BuildEffigy(U(at), Yaw(yawDegrees), buildId)));
    }

    /// <summary>Starts a palisade with its first post, as Kelvin starts a perimeter.</summary>
    public static NpcBuildResult StartPalisade(Vector3 at, float yawDegrees, NpcScope by = default)
    {
        if (!Ready(out var early)) return Note(early);
        if (!Spend()) return Note(Refuse(NpcActionStatus.Budget, null));
        return Note(Build("palisade", by, actions => actions.StartDefensiveWall(U(at), Yaw(yawDegrees))));
    }

    /// <summary>Adds a post to a palisade, standing on the ground at a place as its first post stands.</summary>
    public static NpcBuildResult AddPost(StructureRef palisade, Vector3 at, NpcScope by = default)
    {
        if (!Ready(out var early)) return Note(early);
        if (!StructureEvents.TryFind(palisade, out var wall)) return Note(Refuse(NpcActionStatus.NoTarget, "no palisade " + palisade));
        if (!TryActions(out var vail) || !Live(vail._pillarPrefab)) return Note(Refuse(NpcActionStatus.NoWorld, "the game's NPC build calls are not ready"));
        if (!Spend()) return Note(Refuse(NpcActionStatus.Budget, null));
        // The game's call puts the post's middle where it is told, so a post given the ground stood half sunk. The first
        // post stands on its pilar's ground point raised half its length less what it sinks (CalcNextElementPosition);
        // each post added is raised the same.
        var post = vail._pillarPrefab;
        var lift = 0.5f * (post._size.z - 2f * post._profile._extremityToSnapPositionOffset);
        return Note(Act("post", by, wall, actions => actions.TryAddPillarToWall(wall.gameObject, U(at) + UnityEngine.Vector3.up * lift)));
    }

    /// <summary>Sharpens the palisade post nearest a place.</summary>
    public static NpcBuildResult Sharpen(StructureRef palisade, Vector3 near, NpcScope by = default)
    {
        if (!Ready(out var early)) return Note(early);
        if (!StructureEvents.TryFind(palisade, out var wall)) return Note(Refuse(NpcActionStatus.NoTarget, "no palisade " + palisade));
        var element = NearestElement(wall, U(near));
        if (element == null) return Note(Refuse(NpcActionStatus.NoTarget, "the palisade has no posts"));
        if (!Spend()) return Note(Refuse(NpcActionStatus.Budget, null));
        return Note(Act("sharpen", by, wall, actions => actions.TrySharpenWallPillar(element.gameObject)));
    }

    /// <summary>Sets a gate into a palisade the way a player makes one with a log: its posts become the gate's and the log
    /// goes across them.</summary>
    /// <param name="from">Where the builder stands: the gate is made from that side of the palisade, as the game makes a
    /// player's from the side he looks from.</param>
    /// <param name="atLast">Hung from the palisade's last post instead of its first.</param>
    /// <remarks>
    /// Refused where the game offers a player no gate: a palisade of other than five posts, one that is not straight or
    /// has gaps, or one something is joined to or built on. The palisade goes, told as taken down by whoever built the
    /// gate, and the gate stands under a new key. The log comes from the game's gate placement; where that is not loaded
    /// the gate stands without it and is not finished.
    /// </remarks>
    public static NpcBuildResult Gate(StructureRef palisade, Vector3 from, bool atLast = false, NpcScope by = default)
    {
        if (!Ready(out var early)) return Note(early);
        if (!StructureEvents.TryFind(palisade, out var found) || found.TryCast<DefensiveWallStructure>() is not { } wall
            || found.TryCast<DefensiveWallGateStructure>() != null)
            return Note(Refuse(NpcActionStatus.NoTarget, palisade + " is not a standing palisade"));
        if (GateRefusal(wall) is { } why) return Note(Refuse(NpcActionStatus.Refused, why));
        if (!Spend()) return Note(Refuse(NpcActionStatus.Budget, null));
        try
        {
            using var capture = Timings.MeasureCapture("Npc.Build");
            using var scope = Scope(by);
            StructureEvents.Replacing(wall);
            var gate = MakeGate(wall, U(from), atLast, out var barred);
            if (!Live(gate)) return Note(Refuse(NpcActionStatus.Refused, "the game made no gate of " + palisade));
            return Note(new NpcBuildResult(NpcActionStatus.Done, gate.gameObject.GetInstanceID(), StructureEvents.RefOf(gate), N(gate.transform.position),
                "Gate, " + gate.CountElements() + " piece(s), " + (barred ? "a log across it" : "no log across it: the game's gate placement is not loaded")));
        }
        catch (Exception error) { return Note(Fault(error)); }
    }

    // The target the game's gate placement fills: the palisade and the end the gate hangs from, the side the player
    // stands on, and on the gate itself a link to its own side, which turns with it when it hangs from the last post. A
    // target left at its defaults has that link at Unspecified (-1), and the game's transform then throws on its links
    // after moving the posts, before it takes the palisade down.
    private static DefensiveWallGateStructure MakeGate(DefensiveWallStructure wall, UnityEngine.Vector3 from, bool atLast, out bool barred)
    {
        var side = StructureSnapping.IsTargetingLeftSide(wall, from) ? Directions.Left : Directions.Right;
        var target = new TargetInfo();
        target.Editing.Structure = wall;
        target.Editing.Direction = atLast ? Directions.Forward : Directions.Back;
        target.Support1.Direction = atLast ? side == Directions.Left ? Directions.Right : Directions.Left : side;
        target.Support2.Direction = side;
        StructureTransformationUtils.TransformDefensiveWallIntoGate(target);
        var gate = target.Editing.Structure?.TryCast<DefensiveWallGateStructure>();
        barred = Live(gate) && TryBar(gate);
        return gate;
    }

    // What the game's gate placement asks of a palisade before it offers a player a gate (TryGetGateSnapPointFromDefensiveWall).
    private static string GateRefusal(DefensiveWallStructure wall)
    {
        // The game asks for a finished one (five posts, the most a player's palisade holds); the NPC call adds posts past that.
        if (wall.CountElements() != wall.CalcMaxElements()) return "it has " + wall.CountElements() + " posts; the game makes a gate of " + wall.CalcMaxElements();
        if (!DefensiveWallGateStructure.Utils.IsDefensiveWallStraight(wall)) return "it is not straight";
        if (!DefensiveWallGateStructure.Utils.IsDefensiveWallContiguous(wall)) return "its posts have gaps";
        var links = wall._structures;
        if (links is not null && links.Length > (int)Directions.Right && (Live(links[(int)Directions.Left]) || Live(links[(int)Directions.Right])))
            return "something is joined to its side";
        if (FreeFormStructureLinkerManager.IsSupportingLinkedScrewStructures(wall) || FreeLinksManager.IsSupportingStructures(wall.TryCast<IStructure>()))
            return "something is built on it";
        return null;
    }

    // The log across a new gate, added as the game's gate placement adds it once it has made the gate.
    private static bool TryBar(DefensiveWallGateStructure gate)
    {
        var placements = SingletonBehaviour<ConstructionSystem>._instance;
        var database = Live(placements) ? placements._defensiveWallGateProfileDB : null;
        var profile = !Live(database) ? null
            : database._defaultItemPrefabs is { Length: > 0 } items ? items[0]?._profile
            : database._defaultItemTypePrefabs is { Length: > 0 } types ? types[0]?._profile : null;
        if (profile is null || !TryActions(out var actions)) return false;
        var manager = actions.GetOrFetchConstructionManager();
        if (!Live(manager)) return false;
        using (Timings.MeasureCapture("Npc.Build.Gate.Bar")) manager.AddElementToStructure(gate, profile.TryCast<IPlaceElementProfile>());
        return true;
    }

    /// <summary>The game's campfire, as Kelvin lays one. The structure stands and has its key at once; its pieces follow a
    /// frame apart and it burns about five frames later.</summary>
    /// <remarks>
    /// The game's BuildFire makes the fire structure, its fire piece and two sticks in one call (2 to 3.9 ms in play) and
    /// lights it two frames later. Here the same pieces come a frame apart. The fire piece is the heavy one, so one is
    /// made ahead while the world comes up, under an object that is off, where it is copied but none of its code runs;
    /// laid, it only wakes. After each use another is made in a frame no build has taken.
    /// </remarks>
    public static NpcBuildResult Fire(Vector3 at, float yawDegrees, NpcScope by = default)
    {
        if (!Ready(out var early)) return Note(early);
        if (!TryActions(out _)) return Note(Refuse(NpcActionStatus.NoWorld, "the game's NPC build calls are not ready"));
        if (!Spend()) return Note(Refuse(NpcActionStatus.Budget, null));
        var built = Build("fire", by, _ =>
        {
            var fire = StructureCreationUtils.GetNewFire(U(at), Yaw(yawDegrees));
            if (!Live(fire)) return null;
            Layings.Add(new Laying { Fire = fire });
            return fire.gameObject;
        });
        return Note(built.Ok ? built with { Detail = "Fire, its pieces laid over the next frames" } : built);
    }

    /// <summary>The fire standing at a place (within half a metre), by its key as it is now.</summary>
    /// <remarks>The game renumbers a type's keys when one of its structures goes, so a key kept for long can name
    /// another fire: one is found again by where it stands.</remarks>
    public static bool TryFindFire(Vector3 at, out StructureRef fire)
    {
        fire = default;
        if (!GameplayAuthority.IsAuthority || !GameRuntime.IsWorldLoaded || !TryFires(out var fires)) return false;
        var place = U(at);
        for (var i = 0; i < fires.Count; i++)
        {
            var candidate = fires[i];
            if (!Live(candidate) || (candidate.transform.position - place).sqrMagnitude > FireAtMetres * FireAtMetres) continue;
            fire = StructureEvents.RefOf(candidate);
            return true;
        }
        return false;
    }

    /// <summary>Whether a fire stands, and whether it burns.</summary>
    public static bool TryReadFire(StructureRef fire, out bool lit)
    {
        lit = false;
        if (!GameplayAuthority.IsAuthority || !GameRuntime.IsWorldLoaded || !StructureEvents.TryFind(fire, out var found)) return false;
        var burning = found.GetComponentInChildren<CookingFireNew>(true);
        if (!Live(burning)) return false;
        lit = burning.IsLit;
        return true;
    }

    /// <summary>Puts a fire out the way the game puts out its own: the flames go and a burnt-out fire stays.</summary>
    public static NpcBuildResult PutOut(StructureRef fire)
    {
        if (!Ready(out var early)) return Note(early);
        if (!StructureEvents.TryFind(fire, out var found)) return Note(Refuse(NpcActionStatus.NoTarget, "no fire " + fire));
        var burning = found.GetComponentInChildren<CookingFireNew>(true);
        if (!Live(burning)) return Note(Refuse(NpcActionStatus.NoBehaviour, fire + " is not a fire"));
        try
        {
            using var capture = Timings.MeasureCapture("Npc.Build");
            burning.Off();
            return Note(new NpcBuildResult(NpcActionStatus.Done, found.gameObject.GetInstanceID(), fire, N(found.transform.position), "put out"));
        }
        catch (Exception error) { return Note(Fault(error)); }
    }

    /// <summary>A tarp shelter, as Kelvin raises one.</summary>
    public static NpcBuildResult Shelter(Vector3 at, float yawDegrees, NpcScope by = default)
    {
        if (!Ready(out var early)) return Note(early);
        if (!Spend()) return Note(Refuse(NpcActionStatus.Budget, null));
        return Note(Build("shelter", by, actions => actions.BuildTarp(U(at), Yaw(yawDegrees))));
    }

    /// <summary>Takes a structure down the way the game's NPC calls do (it breaks into its pieces).</summary>
    /// <remarks>With no NPC or family named it is nobody's: the change names the nearest player, as a break in play does.</remarks>
    public static NpcBuildResult Destroy(StructureRef structure, NpcScope by = default)
    {
        if (!Ready(out var early)) return Note(early);
        if (!StructureEvents.TryFind(structure, out var found)) return Note(Refuse(NpcActionStatus.NoTarget, "no structure " + structure));
        if (!Spend()) return Note(Refuse(NpcActionStatus.Budget, null));
        var element = found.transform.childCount > 0 ? found.GetFirstElement() : null;
        var target = Live(element) ? element.gameObject : found.gameObject;
        var position = found.transform.position;
        try
        {
            using var capture = Timings.MeasureCapture("Npc.Build");
            if (by.IsNpc || by.IsFamily)
                using (Scope(by)) VailWorldSimulation.ConstructionActions.DestroyStructure(target);
            else VailWorldSimulation.ConstructionActions.DestroyStructure(target);
            return Note(new NpcBuildResult(NpcActionStatus.Done, 0, structure, N(position), "destroyed"));
        }
        catch (Exception error) { return Note(Fault(error)); }
    }

    // While the world comes up: the build data, the ground check and a fire's spare piece, so the first build in play runs
    // warm; then, a step a frame, a fire laid and lit, a palisade of five posts made a gate, two effigies built and a ghost
    // of each blueprint mods named (WarmBlueprint) put down, which are taken down again (WarmStep).
    internal static void Warm(Vector3 at)
    {
        using var capture = Timings.MeasureCapture("Npc.Build.Warm");
        CopyBuildables(Warmed);
        TryPlace(at, ClearMetres, out _, out _, ClearMetres);
        if (!Ready(out _) || !TryActions(out var actions))
        {
            _warmDone = true;
            return;
        }
        MakeSpare(actions);
        _warmStep = 0;
    }

    // The game's first fire of a session cost 0.9 to 2 ms in GetNewFire and 1.8 to 2.1 in its light, its first gate 2.4
    // and its first effigy 2.6 (1.6 of it in BuildEffigy), a blueprint's first ghost 1 to 3 more than its next, all in
    // the player's frame: first-use code of the game's own. The warm pays for it while the screen is still dark, over the
    // sea and high up, where the posts clear no grass and nobody sees. Nothing is told or saved: the structures are muted
    // from the start and taken down within the second.
    private static void WarmStep()
    {
        if (!(GameRuntime.IsWorldStarting || GameplayAuthority.IsDedicated && GameRuntime.IsWorldLoaded) || !TryActions(out var actions))
        {
            EndWarm();
            return;
        }
        if (!Spend()) return;
        try
        {
            using var capture = Timings.MeasureCapture("Npc.Build.Warm");
            using var muted = StructureEvents.Mute();
            var step = _warmStep++;
            var fire = WarmBuilt.Count > 0 ? WarmBuilt[0].TryCast<FireStructure>() : null;
            var wall = WarmBuilt.Count > 1 ? WarmBuilt[1].TryCast<DefensiveWallStructure>() : null;
            switch (step)
            {
                case 0:
                    fire = StructureCreationUtils.GetNewFire(WarmPlace, Quaternion.identity);
                    if (!Live(fire)) EndWarm();
                    else KeepWarm(fire);
                    return;
                case 1:
                    fire.AddElement(actions._firePrefab);
                    return;
                case 2:
                    fire.AddElement(actions._firstStickPrefab);
                    return;
                case 3:
                    fire.AddElement(actions._secondStickPrefab);
                    return;
                case 4 or 5:
                    return;
                case 6:
                    var flames = fire.GetComponentInChildren<CookingFireNew>();
                    if (Live(flames)) flames.LightFireAction();
                    return;
                case 7:
                    var started = VailWorldSimulation.ConstructionActions.StartDefensiveWall(WarmPlace + WarmPalisade, Quaternion.identity);
                    var palisade = Live(started) ? started.GetComponentInParent<DefensiveWallStructure>() : null;
                    if (!Live(palisade)) EndWarm();
                    else KeepWarm(palisade);
                    return;
                case < 12:
                    var post = actions._pillarPrefab;
                    var lift = 0.5f * (post._size.z - 2f * post._profile._extremityToSnapPositionOffset);
                    VailWorldSimulation.ConstructionActions.TryAddPillarToWall(wall.gameObject, WarmPlace + WarmPalisade + new UnityEngine.Vector3(0, lift, PostApart * (step - 7)));
                    return;
                case 12:
                    if (GateRefusal(wall) is { } why) RuntimeEntryPoint.LogSource?.LogInfo("NPC builds: the gate is not warmed: " + why);
                    else if (MakeGate(wall, WarmPlace + WarmPalisade + UnityEngine.Vector3.right * 2f, false, out _) is { } gate && Live(gate)) KeepWarm(gate);
                    return;
                case 13 or 14:
                    // The game's first two effigies, the heads a village puts up first, through the same call as a family's.
                    Structure effigy = null;
                    Build("effigy", default, vail =>
                    {
                        var made = vail.BuildEffigy(WarmPlace - WarmPalisade + new UnityEngine.Vector3(0, 0, 2f * (step - 13)), Quaternion.identity, step - 13);
                        effigy = Live(made) ? made.GetComponentInParent<Structure>() : null;
                        return made;
                    });
                    if (Live(effigy)) KeepWarm(effigy);
                    return;
                case > 14 when step - 15 < WarmRecipes.Count:
                    // The blueprints mods named, a ghost a step in a row south of the fire.
                    WarmGhost(WarmRecipes[step - 15], WarmPlace - new UnityEngine.Vector3(0f, 0f, WarmGhostApart * (step - 14)));
                    return;
                case > 14 when step - 15 - WarmRecipes.Count < WarmGhostFrames && !WarmGhostsMade():
                    // The ghosts' nodes come a frame or more after their placing: waited for, so they go with the rest.
                    return;
                default:
                    var effigies = WarmBuilt.FindAll(built => Live(built) && StructureEvents.KindOf(built) == StructureKind.Effigy).Count;
                    RuntimeEntryPoint.LogSource?.LogInfo("NPC builds warmed while the world came up: a fire laid and lit"
                        + (WarmBuilt.Exists(built => Live(built) && built.TryCast<DefensiveWallGateStructure>() != null) ? ", a gate made" : "")
                        + ", " + effigies + " effigies built"
                        + (WarmGhostPlaces.Count > 0 ? ", " + WarmGhosts.Count + " of " + WarmGhostPlaces.Count + " blueprint ghost(s) put down" : "")
                        + "; taken down again");
                    EndWarm();
                    return;
            }
        }
        catch (Exception error)
        {
            EndWarm();
            GameplayRuntime.ReportHandler("npc build warm", error);
        }
    }

    private static void KeepWarm(Structure built)
    {
        WarmBuilt.Add(built);
        StructureEvents.Unheard(built);
    }

    private static void EndWarm()
    {
        _warmStep = -1;
        _warmDone = true;
        foreach (var built in WarmBuilt)
            if (Live(built)) RuntimeStructureDatabase.DestroyStructure(built);
        WarmBuilt.Clear();
        CancelWarmGhosts();
    }

    internal static void Describe(List<string> lines)
    {
        lines.Add("builds: " + _built + " done, " + _refused + " not; " + Orders.Count + " planting(s) under way, " + _ringPosts.Count + " ring post(s) queued");
        DescribeFires(lines);
        DescribePlacings(lines);
        foreach (var order in Orders)
            lines.Add("  planting " + order.Token + ": npc " + order.Npc + " takes build " + order.BuildId + " (carrying " + order.Carried + ") to "
                + At(N(order.Ground)) + ", " + F(Time.unscaledTime - order.Started) + " s so far");
    }

    // Every frame from the tick: the next piece of the oldest fire being laid, or with none a new spare, in a frame no
    // other build has taken.
    private static void LayFires()
    {
        if (Layings.Count == 0)
        {
            if (Live(_spares) && !Live(_spare) && TryActions(out var idle) && Spend())
                using (Timings.MeasureCapture("Npc.Build.Fire.Spare")) MakeSpare(idle);
            return;
        }
        var laying = Layings[0];
        if (!Live(laying.Fire))
        {
            Layings.RemoveAt(0);
            return;
        }
        if (laying.Pieces == 3 && Time.frameCount < laying.LightFrame || !Spend()) return;
        if (!TryActions(out var actions))
        {
            Layings.Clear();
            return;
        }
        try
        {
            using var capture = Timings.MeasureCapture("Npc.Build");
            var fire = laying.Fire;
            switch (laying.Pieces++)
            {
                case 0:
                    if (!TryWake(fire, actions._firePrefab))
                        using (Timings.MeasureCapture("Npc.Build.Fire.Make"))
                        {
                            fire.AddElement(actions._firePrefab);
                            _made++;
                        }
                    break;
                case 1:
                    using (Timings.MeasureCapture("Npc.Build.Fire.Stick")) fire.AddElement(actions._firstStickPrefab);
                    break;
                case 2:
                    using (Timings.MeasureCapture("Npc.Build.Fire.Stick")) fire.AddElement(actions._secondStickPrefab);
                    laying.LightFrame = Time.frameCount + LightFrames;
                    break;
                default:
                    Layings.RemoveAt(0);
                    using (Timings.MeasureCapture("Npc.Build.Fire.Light"))
                    {
                        var flames = fire.GetComponentInChildren<CookingFireNew>();
                        if (Live(flames) && !flames.IsLit) flames.LightFireAction();
                    }
                    break;
            }
        }
        catch (Exception error)
        {
            Layings.Remove(laying);
            Fault(error);
        }
    }

    // The fire piece copied under an object that is off: its code runs only once it is laid.
    private static void MakeSpare(ConstructionVailActions actions)
    {
        if (Live(_spare) || !Live(actions._firePrefab)) return;
        if (!Live(_spares))
        {
            _spares = new GameObject("Modstoke spare fire");
            _spares.SetActive(false);
        }
        var made = UnityEngine.Object.Instantiate(actions._firePrefab.gameObject, _spares.transform);
        _spare = Live(made) ? made.GetComponent<StructureElement>() : null;
    }

    // The spare goes where the game's AddElement makes a fire's first piece, the plain structure's way, and wakes there.
    private static bool TryWake(FireStructure fire, StructureElement prefab)
    {
        if (!Live(_spare)) return false;
        var piece = _spare;
        _spare = null;
        using var capture = Timings.MeasureCapture("Npc.Build.Fire.Wake");
        piece.transform.SetPositionAndRotation(fire.CalcNextElementPosition(prefab), fire.CalcNextElementRotation(prefab));
        piece.transform.SetParent(fire.ElementRoot, true);
        RuntimeStructureDatabase.InsertedStructureElement(fire, piece);
        _woken++;
        return true;
    }

    private static bool TryActions(out ConstructionVailActions actions)
    {
        actions = VailWorldSimulation.ConstructionActions?.TryCast<ConstructionVailActions>();
        return Live(actions);
    }

    // The game's list of fire structures among its lists by type: the one whose standing structures are fires. A list
    // is indexed by key, so its first slot and those of structures gone are empty.
    private static bool TryFires(out Il2CppSystem.Collections.Generic.List<Structure> fires)
    {
        fires = null;
        var database = RuntimeStructureDatabase._instance;
        var lists = Live(database) ? database._structureLists : null;
        if (lists is null || lists.WasCollected) return false;
        for (var i = 0; i < lists.Length; i++)
        {
            if (lists[i] is not { WasCollected: false } list) continue;
            for (var k = 0; k < list.Count; k++)
            {
                if (!Live(list[k])) continue;
                if (list[k].TryCast<FireStructure>() == null) break;
                fires = list;
                return true;
            }
        }
        return false;
    }

    private static void DescribeFires(List<string> lines)
    {
        var standing = 0;
        if (TryFires(out var fires))
            for (var i = 0; i < fires.Count; i++)
                if (Live(fires[i])) standing++;
        lines.Add("fires: " + Layings.Count + " being laid, " + _woken + " laid on a spare piece and " + _made + " on a new one, a spare "
            + (Live(_spare) ? "ready" : "not ready") + "; " + standing + " fire structure(s) stand in the world");
    }

    private static void ForgetFires()
    {
        Layings.Clear();
        if (Live(_spares)) UnityEngine.Object.Destroy(_spares);
        _spare = null;
        _spares = null;
    }

    private static NpcBuildResult Build(string what, NpcScope by, Func<IConstructionVailActions, GameObject> build)
    {
        try
        {
            using var capture = Timings.MeasureCapture("Npc.Build");
            GameObject made;
            using (Scope(by))
            using (Timings.MeasureCapture("Npc.Build.Game"))
                made = build(VailWorldSimulation.ConstructionActions);
            if (!Live(made)) return Refuse(NpcActionStatus.Refused, "the game built no " + what + " there");
            var structure = made.GetComponentInParent<Structure>();
            var target = Live(structure) ? structure.gameObject : made;
            return new NpcBuildResult(NpcActionStatus.Done, target.GetInstanceID(), StructureEvents.RefOf(structure), N(target.transform.position),
                Live(structure) ? StructureEvents.KindOf(structure) + " " + Element(structure) : what);
        }
        catch (Exception error) { return Fault(error); }
    }

    private static NpcBuildResult Act(string what, NpcScope by, Structure structure, Func<IConstructionVailActions, bool> act)
    {
        try
        {
            using var capture = Timings.MeasureCapture("Npc.Build");
            bool done;
            using (Scope(by))
            using (Timings.MeasureCapture("Npc.Build.Game"))
                done = act(VailWorldSimulation.ConstructionActions);
            return done ? new NpcBuildResult(NpcActionStatus.Done, structure.gameObject.GetInstanceID(), StructureEvents.RefOf(structure),
                    N(structure.transform.position), what + ", " + structure.CountElements() + " piece(s)")
                : Refuse(NpcActionStatus.Refused, "the game would not " + what + " there");
        }
        catch (Exception error) { return Fault(error); }
    }

    private static StructureEvents.Scope Scope(NpcScope by)
    {
        var family = 0;
        if (by.IsNpc && NpcDirectory.TryGet(by.Id, out var npc)) family = npc.FamilyId;
        else if (by.IsFamily) family = by.Id;
        return StructureEvents.Npc(by.IsNpc ? by.Id : 0, family);
    }

    // The nearest thing built within the radius but a fire or an effigy, as a reason: a free-form structure by its kind
    // and key, a blueprint build by its name. Anything else on the structure layer is not a build.
    private static bool TryFindBuilt(UnityEngine.Vector3 at, float metres, out string what)
    {
        what = null;
        _hits ??= new Il2CppReferenceArray<Collider>(MaximumHits);
        var hits = Physics.OverlapSphereNonAlloc(at, metres, _hits, VailActor.StructureLayerMask.value);
        var best = float.MaxValue;
        for (var i = 0; i < hits; i++)
        {
            var hit = _hits[i];
            _hits[i] = null;
            if (!Live(hit)) continue;
            var off = (hit.ClosestPointOnBounds(at) - at).magnitude;
            if (off >= best) continue;
            string built;
            var structure = hit.GetComponentInParent<Structure>();
            if (Live(structure))
            {
                var kind = StructureEvents.KindOf(structure);
                if (kind is StructureKind.Fire or StructureKind.Effigy) continue;
                built = kind + " " + StructureEvents.RefOf(structure);
            }
            else if (hit.GetComponentInParent<ScrewStructure>() is { } screw && Live(screw)) built = Plain(screw.gameObject.name);
            else if (hit.GetComponentInParent<ElectricDeviceScrewStructure>() is { } device && Live(device)) built = Plain(device.gameObject.name);
            else continue;
            best = off;
            what = built + " stands " + F(off) + " m off";
        }
        return what != null;
    }

    private static StructureElement NearestElement(Structure structure, UnityEngine.Vector3 near)
    {
        StructureElement best = null;
        var bestMetres = float.MaxValue;
        var root = structure.transform;
        for (var i = 0; i < root.childCount; i++)
        {
            var element = root.GetChild(i).GetComponent<StructureElement>();
            if (!Live(element)) continue;
            var metres = (element.transform.position - near).sqrMagnitude;
            if (metres >= bestMetres) continue;
            bestMetres = metres;
            best = element;
        }
        return best;
    }

    private static bool TryData(out Il2CppSystem.Collections.Generic.List<CannibalBuildData.BuildableItem> items)
    {
        items = null;
        try
        {
            var data = VailWorldSimulation.CannibalBuildData();
            items = Live(data) ? data._effigies : null;
            return items is not null && !items.WasCollected;
        }
        catch (Exception) { return false; }
    }

    private static string Element(Structure structure)
    {
        if (!Live(structure)) return "";
        var element = structure.transform.childCount > 0 ? structure.GetFirstElement() : null;
        return Plain(Live(element) ? element.gameObject.name : structure.gameObject.name);
    }

    // Ground under the sea or a lake: below the game's sea level and a little more for the waves, or in a water volume (the
    // Water layer's triggers, as lakes and rivers are).
    private static bool Wet(UnityEngine.Vector3 ground, out string reason)
    {
        reason = null;
        var sea = global::Sons.Physics.WaterLevelSensor.GetOceanSeaLevel();
        if (float.IsFinite(sea) && ground.y < sea + ShoreMetres)
        {
            reason = "the sea washes over it (ground " + ground.y.ToString("0.##", CultureInfo.InvariantCulture) + ", sea level "
                + sea.ToString("0.##", CultureInfo.InvariantCulture) + ")";
            return true;
        }
        if (_waterMask < 0)
        {
            var layer = LayerMask.NameToLayer("Water");
            _waterMask = layer < 0 ? 0 : 1 << layer;
        }
        if (_waterMask != 0 && Physics.CheckBox(ground + UnityEngine.Vector3.up * 0.1f, new UnityEngine.Vector3(0.3f, 0.1f, 0.3f), Quaternion.identity,
                _waterMask, QueryTriggerInteraction.Collide))
        {
            reason = "it is under water";
            return true;
        }
        return false;
    }

    private static string Plain(string name)
    {
        var clone = name.IndexOf("(Clone)", StringComparison.Ordinal);
        return clone > 0 ? name.Substring(0, clone).TrimEnd() : name;
    }

    private static bool Ready(out NpcBuildResult early)
    {
        early = default;
        if (!GameplayAuthority.IsAuthority) early = Refuse(NpcActionStatus.NotAuthority, "only the host or server builds for NPCs");
        else if (!GameRuntime.IsWorldLoaded || VailWorldSimulation._instance is not { WasCollected: false } sim || !sim)
            early = Refuse(NpcActionStatus.NoWorld, null);
        else if (VailWorldSimulation.ConstructionActions is null || VailWorldSimulation.ConstructionActions.WasCollected)
            early = Refuse(NpcActionStatus.NoWorld, "the game's NPC build calls are not ready");
        else return true;
        return false;
    }

    private static bool Spend()
    {
        var frame = Time.frameCount;
        if (frame == _frame) return false;
        _frame = frame;
        return true;
    }

    private static NpcBuildResult Note(NpcBuildResult result)
    {
        if (result.Ok) _built++; else _refused++;
        return result;
    }

    private static NpcBuildResult Refuse(NpcActionStatus status, string detail) => new(status, 0, default, default, detail);

    private static NpcBuildResult Fault(Exception error)
    {
        GameplayRuntime.ReportHandler("npc build", error);
        return Refuse(NpcActionStatus.Failed, error.GetType().Name + ": " + error.Message);
    }

    private static Quaternion Yaw(float degrees) => Quaternion.Euler(0, degrees, 0);

    private static UnityEngine.Vector3 U(Vector3 value) => new(value.X, value.Y, value.Z);

    private static Vector3 N(UnityEngine.Vector3 value) => new(value.x, value.y, value.z);

    private static string At(Vector3 p) => "(" + F(p.X) + ", " + F(p.Y) + ", " + F(p.Z) + ")";

    private static string F(float value) => value.ToString("0.#", CultureInfo.InvariantCulture);

    private static bool Live(UnityEngine.Object value) => value is not null && !value.WasCollected && value;
}
