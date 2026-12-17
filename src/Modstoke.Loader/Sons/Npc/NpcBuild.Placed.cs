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
using global::Sons.Ai.Vail.Inventory;
using global::Sons.Crafting.Structures;
using global::Sons.Inventory;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UnityEngine;
using HeldItemStorageInteraction = global::Sons.Gameplay.HeldItemStorageInteraction;
using Vector3 = System.Numerics.Vector3;

namespace Modstoke.Sons.Npc;

/// <summary>A blueprint of the game's book, by its recipe id.</summary>
/// <param name="Ingredients">Items it takes in all, logs and sticks counted one by one.</param>
public readonly record struct NpcRecipe(int Id, string Name, int Ingredients, bool FreeForm);

/// <summary>How a blueprint an NPC was filling ended. Raised from the Loader's tick.</summary>
public readonly record struct NpcFilling(int Token, int RecipeId, bool Built, int Added, string Detail);

/// <summary>An item a rack, shelf or holder holds, and how many.</summary>
public readonly record struct NpcStock(int ItemId, int Count);

/// <summary>How hanging items on a rack a hook a frame ended. Raised from the Loader's tick.</summary>
/// <param name="Token">The rack's GameObject instance id, as <see cref="NpcBuild.Stock"/> answered it.</param>
/// <param name="Hung">Items hung in all.</param>
public readonly record struct NpcStocking(int Token, int ItemId, int Hung, int Asked, string Detail);

public static partial class NpcBuild
{
    private const float FindNodeMetres = 0.75f, FillMinutes = 10f, StockMetres = 3f, LadderOff = 0.3f, PlankStep = 0.15f, WarmGhostApart = 12f;
    private const int MaximumRungs = 24, MaximumPlanks = 64, PlankAsks = 8, WarmGhostFrames = 30, MaximumRoots = 256, MaximumTaken = 12;
    private static readonly List<Filling> Fillings = new();
    private static readonly List<NpcFilling> Filled = new();
    private static readonly List<Stocking> Stockings = new();
    private static readonly List<NpcStocking> Stocked = new();
    private static readonly Dictionary<IntPtr, (Transform Root, Holder[] Holders)> RootHolders = new();
    private static readonly HashSet<IntPtr> NodesBefore = new();
    private static readonly List<(LadderStructure Ladder, IPlaceElementProfile Profile, int Rungs)> Ladders = new();
    private static readonly List<Flooring> Floorings = new();
    // Blueprints mods named for the warm, where it put their ghosts down, and the ghosts found there.
    private static readonly List<int> WarmRecipes = new();
    private static readonly List<UnityEngine.Vector3> WarmGhostPlaces = new();
    private static readonly List<StructureCraftingNode> WarmGhosts = new();

    // A rope bridge getting its floor: the floor structure first, then a plank a frame from one end to the other. Along is
    // where the search for the next plank's place has got to, Last where the last plank went, both in metres from From.
    private sealed class Flooring
    {
        internal BridgeRopeStructure Rope;
        internal BridgeFloorStructure Floor;
        internal NpcScope By;
        internal IPlaceElementProfile Profile;
        internal StructureElement Plank;
        internal UnityEngine.Vector3 From, To;
        internal int Planks, Laid;
        internal float Along, Last = float.MinValue;
    }

    // A blueprint ghost being filled, an ingredient a frame. Its node is found once the game has made it; Complete is
    // read after each item, since a node that goes is gone whether it was built or taken down.
    private sealed class Filling
    {
        internal int Token, RecipeId, Added;
        internal StructureCraftingNode Node;
        internal NpcScope By;
        internal UnityEngine.Vector3 At;
        internal float Until;
        internal bool Fill, Complete;
    }

    // Items going up on a rack a hook a frame, from the frame after the call.
    private sealed class Stocking
    {
        internal int Token, ItemId, Asked, Hung;
        internal Holder Rack;
    }

    /// <summary>A blueprint has been built, or its filling stopped.</summary>
    public static event Action<NpcFilling> FillEnded;

    /// <summary>A rack being stocked a hook a frame has all it was asked, or takes no more.</summary>
    public static event Action<NpcStocking> StockEnded;

    /// <summary>Names a blueprint the caller's NPCs will place, so its first ghost of a session goes down while the world comes up.</summary>
    /// <remarks>A recipe's first ghost costs the game's placement 1 to 3 ms more than the next. Each recipe named before a
    /// world loads is put down out of sight under its loading screen, empty, and cancelled again.</remarks>
    public static void WarmBlueprint(int recipeId)
    {
        if (!WarmRecipes.Contains(recipeId)) WarmRecipes.Add(recipeId);
    }

    internal static IReadOnlyList<int> WarmedBlueprints => WarmRecipes;

    /// <summary>The blueprints of the game's book, in its own order, those whose name holds <paramref name="filter"/>.</summary>
    public static int CopyRecipes(Span<NpcRecipe> into, string filter = null)
    {
        if (!StructureCraftingSystem.TryGetInstance(out var system) || !Live(system._recipeDatabase)) return 0;
        var recipes = system._recipeDatabase._recipes;
        var written = 0;
        for (var i = 0; recipes is not null && i < recipes.Count && written < into.Length; i++)
        {
            var recipe = recipes[i];
            if (!Live(recipe)) continue;
            var name = recipe.name;
            if (!string.IsNullOrEmpty(filter) && name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0) continue;
            var count = 0;
            var ingredients = recipe._ingredients;
            for (var k = 0; ingredients is not null && k < ingredients.Count; k++)
                if (ingredients[k] is { } ingredient) count += ingredient.Count;
            into[written++] = new NpcRecipe(recipe._id, name, count, recipe._useFreeFormStructures);
        }
        return written;
    }

    /// <summary>A stake sharpened in the ground: the game's defence spike, which a player makes by sharpening a stick he
    /// has stood up. It hurts whatever runs into it.</summary>
    public static NpcBuildResult Spikes(Vector3 at, float yawDegrees, NpcScope by = default)
    {
        if (!Ready(out var early)) return Note(early);
        if (!TryPlacement(system => system._sharpenStickIntoDefenseDB, out var profile, out var prefab))
            return Note(Refuse(NpcActionStatus.NoWorld, "the game's spike placement is not loaded"));
        if (!Spend()) return Note(Refuse(NpcActionStatus.Budget, null));
        return Note(Build("spikes", by, _ =>
        {
            var spikes = StructureCreationUtils.GetNewDefenseStructure(U(at), Yaw(yawDegrees));
            if (!Live(spikes)) return null;
            // As the sharpening does it: the stake comes in at the structure's next element place, under its element root.
            var stake = UnityEngine.Object.Instantiate(prefab, spikes.CalcNextElementPosition(prefab), spikes.CalcNextElementRotation(prefab));
            stake.transform.SetParent(spikes.ElementRoot, true);
            RuntimeStructureDatabase.InsertedStructureElement(spikes, stake);
            return spikes.gameObject;
        }));
    }

    /// <summary>A stick ladder against a log wall, on the side a builder stands: the structure at once, then its rungs a
    /// frame apart, as many as the game's ladder takes up that wall.</summary>
    /// <remarks>
    /// As the game's ladder placement sets one up (<c>SetupLadder</c>), the ladder and the wall hold each other, the wall
    /// by the face the ladder is on: the game reads the ladder's height from what holds it, and a ladder with nothing
    /// there has no height at all. Its foot goes on the ground at the wall's nearest point to <paramref name="from"/>.
    /// Refused for anything but a standing log wall (the game leans no ladder on a palisade), for a face that already
    /// has one, and where the wall is too low for a rung.
    /// </remarks>
    public static NpcBuildResult Ladder(StructureRef wall, Vector3 from, NpcScope by = default)
    {
        if (!Ready(out var early)) return Note(early);
        if (!StructureEvents.TryFind(wall, out var support) || StructureEvents.KindOf(support) != StructureKind.Wall)
            return Note(Refuse(NpcActionStatus.NoTarget, wall + " is not a standing log wall; the game leans ladders on nothing else"));
        if (!TryPlacement(system => system._ladderProfileDB, out var profile, out var prefab))
            return Note(Refuse(NpcActionStatus.NoWorld, "the game's ladder placement is not loaded"));
        var height = support.CalcTopHeight() - support.CalcBottomHeight();
        var rungs = Math.Min((int)(height / prefab._size.y), MaximumRungs);
        if (rungs <= 0) return Note(Refuse(NpcActionStatus.Refused, wall + " stands " + height.ToString("0.##", CultureInfo.InvariantCulture) + " m: too low for a rung"));
        // The wall's two faces are its links 4 and 5 (TryGetLadderSnapPointFromWall), one ladder each.
        var face = StructureSnapping.IsTargetingLeftSide(support, U(from)) ? Directions.Above : Directions.Under;
        if (Live(support.GetStructureAtDir(face))) return Note(Refuse(NpcActionStatus.Refused, wall + " already has a ladder on that side"));
        if (!Spend()) return Note(Refuse(NpcActionStatus.Budget, null));
        var builder = U(from);
        var foot = support.transform.position;
        var nearest = float.MaxValue;
        foreach (var part in support.GetComponentsInChildren<Collider>())
        {
            if (!Live(part)) continue;
            var point = part.ClosestPointOnBounds(builder);
            var metres = (point - builder).sqrMagnitude;
            if (metres >= nearest) continue;
            nearest = metres;
            foot = point;
        }
        var toWall = foot - builder;
        toWall.y = 0;
        if (toWall.sqrMagnitude < 0.01f) toWall = support.transform.forward;
        foot.y = support.CalcBottomHeight();
        // A ladder's forward runs along the wall, turned one way or the other by the face it is on (the place axis
        // TryGetLadderSnapPointFromWall gives SetupLadder); faced at the wall it stood edge-on, its rungs into the logs.
        var along = support.transform.forward * (face == Directions.Under ? 1f : -1f);
        LadderStructure made = null;
        var built = Build("ladder", by, _ =>
        {
            made = StructureCreationUtils.GetNewLadder(foot - toWall.normalized * LadderOff, Quaternion.LookRotation(along, UnityEngine.Vector3.up));
            if (!Live(made)) return null;
            made.SetStructureAtDir(Directions.Back, support.TryCast<IStructure>());
            support.SetStructureAtDir(face, made.TryCast<IStructure>());
            return made.gameObject;
        });
        if (!built.Ok || !Live(made)) return Note(built);
        Ladders.Add((made, profile.TryCast<IPlaceElementProfile>(), Math.Min(made.CalcMaxElements(prefab), rungs)));
        return Note(built with { Detail = "Ladder against " + wall + " (" + height.ToString("0.##", CultureInfo.InvariantCulture) + " m), its rungs to follow a frame apart" });
    }

    /// <summary>A rope bridge between two beams, as a player strings one: the rope from the side of each beam that faces
    /// the other, then its floor, a plank a frame from one end to the other.</summary>
    /// <remarks>
    /// The game's own steps (<c>CreateNewBridgeRope</c>, <c>SetupBridgeFloor</c>): the rope holds both beams and each beam
    /// the rope by that side, the rope gets its strands from the game's rope placement, and the floor hangs under the rope
    /// with planks from the game's floor placement. Refused for anything but two standing beams, for a side that already
    /// holds a rope or a floor, and past the game's longest bridge.
    /// </remarks>
    public static NpcBuildResult Bridge(StructureRef from, StructureRef to, NpcScope by = default)
    {
        if (!Ready(out var early)) return Note(early);
        if (!TryBeam(from, out var first, out var firstSupport) || !TryBeam(to, out var second, out var secondSupport) || first.Pointer == second.Pointer)
            return Note(Refuse(NpcActionStatus.NoTarget, "a bridge needs two standing beams; " + from + " and " + to + " are not"));
        if (!TryPlacement(system => system._bridgeRopeProfileDB, out var ropeProfile, out var ropePiece) || !TryPlacement(system => system._bridgeFloorProfileDB, out var floorProfile, out var plank))
            return Note(Refuse(NpcActionStatus.NoWorld, "the game's bridge placement is not loaded"));
        if (!TryActions(out var actions) || actions.GetOrFetchConstructionManager() is not { } manager || !Live(manager))
            return Note(Refuse(NpcActionStatus.NoWorld, "the game's construction manager is not loaded"));
        var (start, startSide) = RopeSide(firstSupport, second.transform.position);
        var (end, endSide) = RopeSide(secondSupport, first.transform.position);
        if (!firstSupport.CanHostNewBridgeRope(startSide)) return Note(Refuse(NpcActionStatus.Refused, from + " holds a rope or floor on the side toward " + to));
        if (!secondSupport.CanHostNewBridgeRope(endSide)) return Note(Refuse(NpcActionStatus.Refused, to + " holds a rope or floor on the side toward " + from));
        var length = UnityEngine.Vector3.Distance(start, end);
        var longest = Live(manager.Settings) ? manager.Settings.Targeting.MaxRopeBridgeLength : float.MaxValue;
        if (length > longest)
            return Note(Refuse(NpcActionStatus.Refused, "the beams are " + length.ToString("0.#", CultureInfo.InvariantCulture) + " m apart; the game strings a bridge "
                + longest.ToString("0.#", CultureInfo.InvariantCulture) + " m at most"));
        if (!Spend()) return Note(Refuse(NpcActionStatus.Budget, null));
        BridgeRopeStructure rope = null;
        var built = Build("bridge", by, _ =>
        {
            rope = StructureCreationUtils.GetNewBridgeRope(start, Quaternion.LookRotation(end - start, UnityEngine.Vector3.up));
            if (!Live(rope)) return null;
            rope.SetStructureAtDir(0, first.TryCast<IStructure>());
            rope.SetStructureAtDir(1, second.TryCast<IStructure>());
            firstSupport.SetBridgeRope(startSide, rope);
            secondSupport.SetBridgeRope(endSide, rope);
            // A rope with one strand, as the game's placement adds, read unfinished at half health in play: it takes all.
            var strands = ropeProfile.TryCast<IPlaceElementProfile>();
            var most = Math.Max(1, rope.CalcMaxElements(ropePiece));
            for (var i = 0; i < most && rope.CountElements() < most; i++) manager.AddElementToStructure(rope, strands);
            return rope.gameObject;
        });
        if (!built.Ok || !Live(rope)) return Note(built);
        // The game's count can be one more than the places the floor has; the laying stops at the rope's end.
        var planks = Math.Min(BridgeFloorStructure.Utils.CalcMaxElementsFromSupport(rope, plank), MaximumPlanks);
        Floorings.Add(new Flooring { Rope = rope, By = by, Profile = floorProfile.TryCast<IPlaceElementProfile>(), Plank = plank, From = start, To = end, Planks = planks });
        return Note(built with { Detail = "Bridge from " + from + " to " + to + ", " + length.ToString("0.#", CultureInfo.InvariantCulture) + " m; its floor of up to "
            + planks + " plank(s) to follow a frame apart" });
    }

    private static bool TryBeam(StructureRef key, out Structure beam, out IBridgeRopeSupport support)
    {
        support = null;
        if (!StructureEvents.TryFind(key, out beam) || beam.TryCast<BeamStructure>() == null) return false;
        support = beam.TryCast<IBridgeRopeSupport>();
        return support != null;
    }

    // The side of a beam a rope leaves from toward a place: its back side is the game's Right (CreateNewBridgeRope).
    private static (UnityEngine.Vector3 Snap, Directions Side) RopeSide(IBridgeRopeSupport beam, UnityEngine.Vector3 toward)
    {
        var back = beam.GetBridgeRopeSnapPos(true);
        var front = beam.GetBridgeRopeSnapPos(false);
        return (back - toward).sqrMagnitude < (front - toward).sqrMagnitude ? (back, Directions.Right) : (front, Directions.Left);
    }

    /// <summary>Puts down the ghost of a blueprint of the game's book, as a player places one, and has it filled an
    /// ingredient a frame the way Kelvin fills one, until it is built.</summary>
    /// <param name="fill">False leaves the ghost empty.</param>
    /// <returns>Done with a token; the end follows in <see cref="FillEnded"/>.</returns>
    /// <remarks>The ghost is the game's networked node, so every client sees it fill and the finished build is a saved
    /// structure like a player's, told as built by <paramref name="by"/>. The game checks nothing of the place here: what
    /// stands there is built through.</remarks>
    public static NpcBuildResult Blueprint(int recipeId, Vector3 at, float yawDegrees, bool fill = true, NpcScope by = default)
    {
        if (!Ready(out var early)) return Note(early);
        if (!StructureCraftingSystem.TryGetInstance(out var system) || !Live(system._recipeDatabase))
            return Note(Refuse(NpcActionStatus.NoWorld, "the game's blueprints are not loaded"));
        if (!system._recipeDatabase.TryGetRecipeById(recipeId, out var recipe) || !Live(recipe) || !Live(recipe._structureNodePrefab))
            return Note(Refuse(NpcActionStatus.NoTarget, "no blueprint " + recipeId + " with a ghost in the game's book"));
        if (!Spend()) return Note(Refuse(NpcActionStatus.Budget, null));
        try
        {
            using var capture = Timings.MeasureCapture("Npc.Build");
            var filling = new Filling { Token = ++_tokens, RecipeId = recipeId, By = by, At = U(at), Until = Time.unscaledTime + FillMinutes * 60f, Fill = fill };
            using (Scope(by)) filling.Node = PlaceGhost(system, recipe, filling.At, Yaw(yawDegrees));
            Fillings.Add(filling);
            return Note(new NpcBuildResult(NpcActionStatus.Done, filling.Token, default, at, recipe.name + " ghost placed"
                + (Live(filling.Node) ? ", " + Remaining(filling.Node) + " item(s) to go" : ", its node not yet made") + (fill ? "; filling an item a frame" : "")));
        }
        catch (Exception error) { return Note(Fault(error)); }
    }

    /// <summary>Puts items on the rack, shelf or holder of a finished blueprint nearest a place (within 3 m) that takes
    /// them: on a weapon rack's hooks the way a player hangs a weapon there, on any other holder the way Kelvin stocks one.</summary>
    /// <remarks>
    /// A rack's hook holds one item, in a copy of the slot the rack has for that item, made when it is hung
    /// (<c>HeldItemStorageInteraction.TryAddItem</c>), so a rack takes only the items it has slots for, one a free hook; the
    /// refusal names them. A hook costs about a millisecond, so the call only finds the rack and a free hook: the items go
    /// up a hook a frame from the next, and <see cref="StockEnded"/> tells how many. The items are the authority's, saved
    /// with the rack and seen by every client.
    /// </remarks>
    public static NpcBuildResult Stock(Vector3 near, int itemId, int count)
    {
        if (!Ready(out var early)) return Note(early);
        if (!Spend()) return Note(Refuse(NpcActionStatus.Budget, null));
        try
        {
            using var capture = Timings.MeasureCapture("Npc.Build");
            var holders = FindHolders(U(near), out var met);
            if (holders.Count == 0)
                return Note(Refuse(NpcActionStatus.NoTarget, "no rack, shelf or holder within " + StockMetres.ToString("0", CultureInfo.InvariantCulture) + " m (" + met + ")"));
            var asked = Math.Max(1, count);
            foreach (var holder in holders)
            {
                var token = holder.Root.gameObject.GetInstanceID();
                if (holder.Hands is not null)
                {
                    if (!HasFreeHook(holder, itemId)) continue;
                    Stockings.Add(new Stocking { Token = token, ItemId = itemId, Asked = asked, Rack = holder });
                    return Note(new NpcBuildResult(NpcActionStatus.Done, token, default, N(holder.Root.position),
                        holder.Name + " takes item " + itemId + ": " + asked + " to hang, a hook a frame from the next; it holds " + Holding(holder)));
                }
                if (holder.Group._itemId != itemId) continue;
                var taken = holder.Group.TryCast<IVailDropTarget>()?.TryAddItem(itemId, asked) ?? 0;
                var detail = holder.Name + " took " + taken + " of " + asked + " item(s) " + itemId + "; it holds " + Holding(holder);
                return Note(taken > 0 ? new NpcBuildResult(NpcActionStatus.Done, token, default, N(holder.Root.position), detail)
                    : Refuse(NpcActionStatus.Refused, detail));
            }
            return Note(Refuse(NpcActionStatus.Refused, "nothing within " + StockMetres.ToString("0", CultureInfo.InvariantCulture) + " m has a free slot for item " + itemId
                + "; " + string.Join("; ", holders.ConvertAll(holder => holder.Name + " takes " + Takes(holder)))));
        }
        catch (Exception error) { return Note(Fault(error)); }
    }

    /// <summary>Takes items off the holder of a finished blueprint nearest a place (within 3 m) that holds them, the way a
    /// player takes the last one put there but into nobody's hands: a log holder's logs, a stick rack's sticks.</summary>
    /// <remarks>Weapon racks are left alone. The answer says how many came off; a holder with fewer gives what it has.</remarks>
    public static NpcBuildResult Take(Vector3 near, int itemId, int count)
    {
        if (!Ready(out var early)) return Note(early);
        if (!Spend()) return Note(Refuse(NpcActionStatus.Budget, null));
        try
        {
            using var capture = Timings.MeasureCapture("Npc.Build");
            var holders = FindHolders(U(near), out var met);
            foreach (var holder in holders)
            {
                if (holder.Hands is not null || holder.Group._itemId != itemId) continue;
                var manager = holder.Group._storage._itemInstanceManager;
                var before = manager is null ? 0 : manager.GetItemCount(itemId);
                var asked = Math.Clamp(count, 1, MaximumTaken);
                for (var i = 0; i < asked && i < before; i++) holder.Group.RemoveItem(true);
                var taken = before - (manager is null ? 0 : manager.GetItemCount(itemId));
                var detail = holder.Name + " gave " + taken + " of " + asked + " item(s) " + itemId + "; it holds " + Holding(holder);
                return Note(taken > 0 ? new NpcBuildResult(NpcActionStatus.Done, holder.Root.gameObject.GetInstanceID(), default, N(holder.Root.position), detail)
                    : Refuse(NpcActionStatus.Refused, detail));
            }
            return Note(Refuse(NpcActionStatus.NoTarget, "no holder of item " + itemId + " within " + StockMetres.ToString("0", CultureInfo.InvariantCulture) + " m (" + met + ")"));
        }
        catch (Exception error) { return Note(Fault(error)); }
    }

    /// <summary>What the racks, shelves and holders of finished blueprints within 3 m of a place hold, by item.</summary>
    public static int CopyStock(Vector3 near, Span<NpcStock> into)
    {
        if (!GameplayAuthority.IsAuthority || !GameRuntime.IsWorldLoaded) return 0;
        var written = 0;
        foreach (var holder in FindHolders(U(near), out _))
            foreach (var (item, count) in Held(holder))
            {
                var at = 0;
                while (at < written && into[at].ItemId != item) at++;
                if (at < written) into[at] = into[at] with { Count = into[at].Count + count };
                else if (written < into.Length) into[written++] = new NpcStock(item, count);
            }
        return written;
    }

    /// <summary>Whether a finished blueprint of a recipe stands within some metres of a place, and where its root is.</summary>
    /// <remarks>A finished blueprint is a networked object at the top of its hierarchy named for its recipe (the
    /// StorageLogsLargeRecipe builds a StorageLogsLargeStructure); a ghost still filling is not one. Reads the physics
    /// scene, so once in a while, not a frame.</remarks>
    public static bool TryFindBuilt(Vector3 near, int recipeId, float metres, out Vector3 at) => TryFindBuilt(near, recipeId, metres, out at, out _);

    internal static bool TryFindBuilt(Vector3 near, int recipeId, float metres, out Vector3 at, out string met)
    {
        at = default;
        met = "";
        if (!GameplayAuthority.IsAuthority || !GameRuntime.IsWorldLoaded) return false;
        if (!StructureCraftingSystem.TryGetInstance(out var system) || !Live(system._recipeDatabase)
            || !system._recipeDatabase.TryGetRecipeById(recipeId, out var recipe) || !Live(recipe))
        {
            met = "no blueprint " + recipeId + " in the game's book";
            return false;
        }
        var name = Plain(recipe.name);
        var built = (name.EndsWith("Recipe", StringComparison.Ordinal) ? name.Substring(0, name.Length - "Recipe".Length) : name) + "Structure";
        try
        {
            using var capture = Timings.MeasureCapture("Npc.Build.Holders");
            var place = U(near);
            _hits ??= new Il2CppReferenceArray<Collider>(MaximumHits);
            var hits = Physics.OverlapSphereNonAlloc(place, metres, _hits, ~0, QueryTriggerInteraction.Collide);
            var roots = new HashSet<IntPtr>();
            var names = new List<string>();
            var best = float.MaxValue;
            for (var i = 0; i < hits; i++)
            {
                var hit = _hits[i];
                _hits[i] = null;
                if (!Live(hit)) continue;
                var top = hit.transform.root;
                if (!roots.Add(top.Pointer)) continue;
                var called = Plain(top.name);
                if (names.Count < 6) names.Add(called);
                if (called != built) continue;
                var distance = (top.position - place).sqrMagnitude;
                if (distance >= best) continue;
                best = distance;
                at = N(top.position);
            }
            met = hits + " collider(s)" + (names.Count > 0 ? " of " + string.Join(", ", names) : "") + "; looked for " + built;
            return best < float.MaxValue;
        }
        catch (Exception error)
        {
            met = error.GetType().Name + ": " + error.Message;
            return false;
        }
    }

    // A rack (the hands that hang an item on each of its hooks) or a holder whose own slots take items (a drop target with
    // its storage), on a finished blueprint.
    private readonly record struct Holder(Transform Root, string Name, HeldItemStorageInteraction[] Hands, InWorldLayoutItemGroup Group);

    // The holders on finished blueprints within reach, nearest first. A finished blueprint is a networked object at the
    // top of its hierarchy (the weapon rack's colliders are not under its slots); the scene's big roots the sphere also
    // meets are not. A rack's slot templates are layout groups with no storage of their own and are left to its hooks.
    private static List<Holder> FindHolders(UnityEngine.Vector3 place, out string met)
    {
        using var capture = Timings.MeasureCapture("Npc.Build.Holders");
        var holders = new List<Holder>();
        var roots = new HashSet<IntPtr>();
        var names = new List<string>();
        _hits ??= new Il2CppReferenceArray<Collider>(MaximumHits);
        var hits = Physics.OverlapSphereNonAlloc(place, StockMetres, _hits, ~0, QueryTriggerInteraction.Collide);
        for (var i = 0; i < hits; i++)
        {
            var hit = _hits[i];
            _hits[i] = null;
            if (!Live(hit)) continue;
            var root = hit.transform.root;
            if (!roots.Add(root.Pointer)) continue;
            if (names.Count < 4) names.Add(Plain(root.name));
            holders.AddRange(HoldersOf(root));
        }
        holders.Sort((a, b) => (a.Root.position - place).sqrMagnitude.CompareTo((b.Root.position - place).sqrMagnitude));
        met = hits + " collider(s)" + (names.Count > 0 ? " of " + string.Join(", ", names) : "");
        return holders;
    }

    // What a root holds, searched once while it stands: most roots by a village's rack hold nothing (the NPCs and the
    // player around it, the scene's big roots), and searching their children on every call cost 0.7-0.8 ms a call. A
    // finished blueprint is a new root, so a ghost's answer never stands for it.
    private static Holder[] HoldersOf(Transform root)
    {
        if (RootHolders.TryGetValue(root.Pointer, out var known) && Live(known.Root)) return known.Holders;
        if (RootHolders.Count >= MaximumRoots) RootHolders.Clear();
        var found = new List<Holder>();
        if (Live(root.GetComponent<BoltEntity>()))
        {
            var hands = root.GetComponentsInChildren<HeldItemStorageInteraction>(true);
            if (hands.Length > 0) found.Add(new Holder(root, Plain(root.name), hands, null));
            else
                foreach (var group in root.GetComponentsInChildren<InWorldLayoutItemGroup>(true))
                    if (Live(group) && Live(group._storage)) found.Add(new Holder(root, Plain(group.gameObject.name) + " of " + Plain(root.name), null, group));
        }
        var holders = found.ToArray();
        RootHolders[root.Pointer] = (root, holders);
        return holders;
    }

    // One item on the first free hook with a slot for it, the way a player hangs a weapon there.
    private static bool Hang(Holder rack, int itemId)
    {
        foreach (var hand in rack.Hands)
            if (Free(hand, itemId) && hand.TryAddItem(new ItemInstance(itemId))) return true;
        return false;
    }

    private static bool HasFreeHook(Holder rack, int itemId)
    {
        foreach (var hand in rack.Hands)
            if (Free(hand, itemId)) return true;
        return false;
    }

    private static bool Free(HeldItemStorageInteraction hand, int itemId)
        => Live(hand) && hand._itemStorageHookPoint is { } hook && Live(hook) && hook.IsAvailable() && hook.HasLayoutGroupTemplateForItem(itemId);

    // Item and count per filled hook of a rack (the slot it copied and the hook's storage), or the holder's own.
    private static List<(int Item, int Count)> Held(Holder holder)
    {
        var held = new List<(int, int)>();
        if (holder.Hands is null)
        {
            var manager = holder.Group._storage._itemInstanceManager;
            if (manager is not null) held.Add((holder.Group._itemId, manager.GetItemCount(holder.Group._itemId)));
            return held;
        }
        foreach (var hand in holder.Hands)
        {
            var hook = Live(hand) ? hand._itemStorageHookPoint : null;
            var slot = Live(hook) ? hook.GetLayoutItemGroup() : null;
            var manager = Live(slot) && Live(hook.Storage) ? hook.Storage._itemInstanceManager : null;
            if (manager is not null && manager.GetItemCount(slot._itemId) is var count and > 0) held.Add((slot._itemId, count));
        }
        return held;
    }

    private static string Holding(Holder holder)
    {
        var held = Held(holder);
        return held.Count == 0 ? "nothing" : string.Join(", ", held.ConvertAll(entry => entry.Count + " of " + entry.Item));
    }

    // The items a holder has slots for: the slot templates of a rack's hooks, a holder's own item.
    private static string Takes(Holder holder)
    {
        if (holder.Hands is null) return holder.Group._itemId.ToString(CultureInfo.InvariantCulture);
        var items = new SortedSet<int>();
        foreach (var hand in holder.Hands)
        {
            var slots = Live(hand) && Live(hand._itemStorageHookPoint) ? hand._itemStorageHookPoint._itemLayoutGroups : null;
            for (var i = 0; slots is not null && i < slots.Count; i++)
                if (Live(slots[i])) items.Add(slots[i]._itemId);
        }
        return items.Count == 0 ? "nothing" : string.Join(", ", items);
    }

    // Every frame from the tick: the next rung of the oldest ladder, else the next piece of the oldest bridge floor, else
    // the next item onto the oldest rack being stocked, else the next item into the oldest ghost being filled.
    private static void Placings()
    {
        if (Ladders.Count == 0 && Floorings.Count > 0)
        {
            LayFloor(Floorings[0]);
            return;
        }
        if (Ladders.Count > 0)
        {
            var (ladder, profile, rungs) = Ladders[0];
            if (!Live(ladder) || profile is null || ladder.CountElements() >= rungs)
            {
                Ladders.RemoveAt(0);
                return;
            }
            if (!Spend() || !TryActions(out var actions)) return;
            try
            {
                using var capture = Timings.MeasureCapture("Npc.Build");
                var manager = actions.GetOrFetchConstructionManager();
                if (!Live(manager))
                {
                    Ladders.RemoveAt(0);
                    return;
                }
                manager.AddElementToStructure(ladder, profile);
            }
            catch (Exception error)
            {
                Ladders.RemoveAt(0);
                Fault(error);
            }
            return;
        }
        if (Stockings.Count > 0)
        {
            HangNext(Stockings[0]);
            return;
        }
        if (Fillings.Count == 0) return;
        var filling = Fillings[0];
        if (!Live(filling.Node)) filling.Node = NewNode(filling.At);
        if (Time.unscaledTime >= filling.Until)
        {
            EndFill(filling, false, Live(filling.Node) ? "it was not finished in " + FillMinutes.ToString("0", CultureInfo.InvariantCulture) + " min" : "the game made no ghost there");
            return;
        }
        if (!Live(filling.Node))
        {
            // Made and gone again: built, or taken down (or finished by someone else).
            if (filling.Added > 0) EndFill(filling, filling.Complete, filling.Complete ? "built" : "gone before it was finished");
            return;
        }
        if (!filling.Fill)
        {
            EndFill(filling, false, "left empty");
            return;
        }
        if (!Spend()) return;
        try
        {
            using var capture = Timings.MeasureCapture("Npc.Build");
            var node = filling.Node.TryCast<IVailCraftingNode>();
            if (node is null || !node.GetNextItem(out var item, out _))
            {
                EndFill(filling, filling.Node.IsStructureComplete(), filling.Node.IsStructureComplete() ? "built" : "it wants nothing more and is not finished");
                return;
            }
            // The last item finishes it inside this call (StructureCompleted), so the build is told as the filler's.
            using var scope = Scope(filling.By);
            bool added;
            using (Timings.MeasureCapture("Npc.Build.Fill")) added = node.TryAddItem(item, 1);
            if (!added)
            {
                EndFill(filling, false, "the ghost took no item " + item);
                return;
            }
            filling.Added++;
            filling.Complete = !Live(filling.Node) || filling.Node.IsStructureComplete();
        }
        catch (Exception error)
        {
            EndFill(filling, false, error.GetType().Name + ": " + error.Message);
            Fault(error);
        }
    }

    // The floor under the rope first, as SetupBridgeFloor hangs it, then the planks from one end to the other, each where
    // the floor's own placement puts the plank nearest a point on the rope (with the rope's sag). The placement looks only
    // so far from each plank's place, and a point it finds none near got a plank at the world's origin in play, so each
    // point is asked first; the search for the next goes on from just past the last plank, a few asks a frame.
    private static void LayFloor(Flooring flooring)
    {
        // By reference: the interop's == reads a floor broken mid-way as null, and a second floor would be hung.
        if (!Live(flooring.Rope) || flooring.Floor is not null && !Live(flooring.Floor) || flooring.Laid >= flooring.Planks)
        {
            Floorings.RemoveAt(0);
            return;
        }
        if (!Spend() || !TryActions(out var actions)) return;
        try
        {
            using var capture = Timings.MeasureCapture("Npc.Build");
            using var scope = Scope(flooring.By);
            if (flooring.Floor is null)
            {
                var rope = flooring.Rope.transform;
                flooring.Floor = StructureCreationUtils.GetNewBridgeFloor(rope.position, Quaternion.LookRotation(rope.forward, UnityEngine.Vector3.up));
                if (!Live(flooring.Floor))
                {
                    Floorings.RemoveAt(0);
                    return;
                }
                flooring.Floor.SetStructureAtDir(Directions.Under, flooring.Rope.TryCast<IStructure>());
                flooring.Rope.SetStructureAtDir(Directions.Above, flooring.Floor.TryCast<IStructure>());
                return;
            }
            // As the game's floor placement adds each plank: a world point handed to the floor, which finds the plank
            // place nearest it between the rope's two strands and adds the sag (BridgeFloorStructure.AddElement).
            var manager = actions.GetOrFetchConstructionManager();
            var placement = flooring.Floor.TryCast<ITargetablePlacement>();
            if (!Live(manager) || placement == null)
            {
                Floorings.RemoveAt(0);
                return;
            }
            var line = flooring.To - flooring.From;
            var length = line.magnitude;
            var along = line / length;
            for (var asked = 0; asked < PlankAsks; asked++, flooring.Along += PlankStep)
            {
                if (flooring.Along > length)
                {
                    Floorings.RemoveAt(0);
                    return;
                }
                var point = flooring.From + along * flooring.Along;
                flooring.Floor.CalcClosestElementPlacement(flooring.Plank, point, 0, out var place, out _, out _);
                var at = UnityEngine.Vector3.Dot(place - flooring.From, along);
                if (at < flooring.Last + PlankStep || (place - (flooring.From + along * at)).sqrMagnitude > 1f) continue;
                manager.AddElementToStructure(placement, point, flooring.Profile);
                flooring.Last = at;
                flooring.Laid++;
                return;
            }
        }
        catch (Exception error)
        {
            Floorings.RemoveAt(0);
            Fault(error);
        }
    }

    private static void HangNext(Stocking stocking)
    {
        if (!Live(stocking.Rack.Root))
        {
            EndStock(stocking, "the rack is gone");
            return;
        }
        if (!Spend()) return;
        try
        {
            using var capture = Timings.MeasureCapture("Npc.Build");
            if (!Hang(stocking.Rack, stocking.ItemId)) EndStock(stocking, "no free hook takes it; it holds " + Holding(stocking.Rack));
            else if (++stocking.Hung >= stocking.Asked) EndStock(stocking, "it holds " + Holding(stocking.Rack));
        }
        catch (Exception error)
        {
            EndStock(stocking, error.GetType().Name + ": " + error.Message);
            Fault(error);
        }
    }

    private static void EndFill(Filling filling, bool built, string detail)
    {
        Fillings.Remove(filling);
        Filled.Add(new NpcFilling(filling.Token, filling.RecipeId, built, filling.Added, detail));
    }

    private static void EndStock(Stocking stocking, string detail)
    {
        Stockings.Remove(stocking);
        Stocked.Add(new NpcStocking(stocking.Token, stocking.ItemId, stocking.Hung, stocking.Asked, stocking.Rack.Name + ": " + detail));
    }

    private static void RaiseEnded()
    {
        Raise(FillEnded, Filled, "npc filling");
        Raise(StockEnded, Stocked, "npc stocking");
    }

    private static void Raise<T>(Action<T> handlers, List<T> ended, string what)
    {
        if (ended.Count == 0) return;
        foreach (var end in ended)
        {
            if (handlers == null) break;
            foreach (var handler in handlers.GetInvocationList())
            {
                try { ((Action<T>)handler)(end); }
                catch (Exception error) { GameplayRuntime.ReportHandler(what, error); }
            }
        }
        ended.Clear();
    }

    // The game's placement of a ghost, as a player places one, and the node it made there.
    private static StructureCraftingNode PlaceGhost(StructureCraftingSystem system, StructureRecipe recipe, UnityEngine.Vector3 at, Quaternion yaw)
    {
        NodesBefore.Clear();
        var nodes = StructureCraftingNode.StructureNodes;
        for (var i = 0; nodes is not null && i < nodes.Count; i++)
            if (nodes[i] is { } node) NodesBefore.Add(node.Pointer);
        using (Timings.MeasureCapture("Npc.Build.Game"))
            system.PlaceStructureNode(recipe, at, yaw, false, null, false, false, null);
        return NewNode(at);
    }

    // A warm step: the empty ghost of a named blueprint, cancelled with the warm's other builds.
    private static void WarmGhost(int recipeId, UnityEngine.Vector3 at)
    {
        if (!StructureCraftingSystem.TryGetInstance(out var system) || !Live(system._recipeDatabase)
            || !system._recipeDatabase.TryGetRecipeById(recipeId, out var recipe) || !Live(recipe) || !Live(recipe._structureNodePrefab))
        {
            RuntimeEntryPoint.LogSource?.LogInfo("NPC builds: blueprint " + recipeId + " is not warmed: no such ghost in the game's book");
            return;
        }
        PlaceGhost(system, recipe, at, Quaternion.identity);
        WarmGhostPlaces.Add(at);
    }

    // The game makes a ghost's node a frame or more after the placing, and may set it lower: a warm ghost is a node
    // standing over one of the warm's places. True once each place has one.
    private static bool WarmGhostsMade()
    {
        WarmGhosts.Clear();
        var nodes = StructureCraftingNode.StructureNodes;
        for (var i = 0; nodes is not null && i < nodes.Count; i++)
        {
            if (!Live(nodes[i])) continue;
            var at = nodes[i].transform.position;
            foreach (var place in WarmGhostPlaces)
                if ((at.x - place.x) * (at.x - place.x) + (at.z - place.z) * (at.z - place.z) <= FindNodeMetres * FindNodeMetres)
                {
                    WarmGhosts.Add(nodes[i]);
                    break;
                }
        }
        return WarmGhosts.Count >= WarmGhostPlaces.Count;
    }

    // As a player's blueprint is cancelled: empty, the ghost hands nothing back and goes.
    private static void CancelWarmGhosts()
    {
        if (WarmGhostPlaces.Count == 0) return;
        WarmGhostsMade();
        foreach (var ghost in WarmGhosts) ghost.CancelStructure();
        WarmGhosts.Clear();
        WarmGhostPlaces.Clear();
    }

    // The ghost the game made at a place since the call: new in its list of nodes, or the one standing there.
    private static StructureCraftingNode NewNode(UnityEngine.Vector3 at)
    {
        var nodes = StructureCraftingNode.StructureNodes;
        StructureCraftingNode near = null;
        for (var i = 0; nodes is not null && i < nodes.Count; i++)
        {
            var node = nodes[i];
            if (!Live(node) || (node.transform.position - at).sqrMagnitude > FindNodeMetres * FindNodeMetres) continue;
            if (!NodesBefore.Contains(node.Pointer)) return node;
            near ??= node;
        }
        return near;
    }

    private static int Remaining(StructureCraftingNode node)
    {
        var needed = node._craftingIngredientLinks;
        var remaining = 0;
        for (var i = 0; needed is not null && i < needed.Count; i++)
            if (needed[i] is { Ingredient: { } ingredient } link) remaining += Math.Max(0, ingredient.Count - link.AppliedCount);
        return remaining;
    }

    // A placement's profile and the element it puts down, from the game's construction system.
    private static bool TryPlacement(Func<ConstructionSystem, ModuleProfileDatabase> database, out ModuleProfile profile, out StructureElement prefab)
    {
        profile = null;
        prefab = null;
        var system = SingletonBehaviour<ConstructionSystem>._instance;
        var found = Live(system) ? database(system) : null;
        if (!Live(found)) return false;
        profile = found._defaultItemPrefabs is { Length: > 0 } items ? items[0]?._profile
            : found._defaultItemTypePrefabs is { Length: > 0 } types ? types[0]?._profile : null;
        prefab = profile?.ElementPrefab;
        return profile is not null && Live(prefab);
    }

    private static void DescribePlacings(List<string> lines)
    {
        lines.Add("placings: " + Ladders.Count + " ladder(s) getting rungs, " + Floorings.Count + " bridge floor(s) being laid, " + Stockings.Count + " rack(s) being stocked, "
            + Fillings.Count + " ghost(s) being filled; " + (StructureCraftingNode.StructureNodes?.Count ?? 0) + " blueprint ghost(s) stand in the world");
        foreach (var flooring in Floorings)
            lines.Add("  bridge floor: " + flooring.Laid + " of " + flooring.Planks + " plank(s), from " + At(N(flooring.From)) + " to " + At(N(flooring.To)));
        foreach (var filling in Fillings)
            lines.Add("  ghost " + filling.Token + ": blueprint " + filling.RecipeId + " at " + At(N(filling.At)) + ", " + filling.Added + " item(s) in"
                + (Live(filling.Node) ? ", " + Remaining(filling.Node) + " to go" : ", node not found"));
    }

    private static void ForgetPlacings()
    {
        Ladders.Clear();
        Floorings.Clear();
        Fillings.Clear();
        Filled.Clear();
        Stockings.Clear();
        Stocked.Clear();
        NodesBefore.Clear();
        RootHolders.Clear();
    }
}
