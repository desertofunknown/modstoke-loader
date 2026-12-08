// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Globalization;
using Construction.Utils;
using HarmonyLib;
using Modstoke.Loader;
using Modstoke.Sons.Gameplay;
using Modstoke.Sons.Npc;
using RedLoader;
using global::Sons.Ai.Vail;
using global::Sons.TerrainDetail;
using UnityEngine;
using Vector3 = System.Numerics.Vector3;

namespace Modstoke.Sons;

/// <param name="Locator">The tree's world locator, as <see cref="WorldLocatorReads"/> reads it.</param>
/// <param name="Loaded">Its cuttable tree is near a player now, so a fall shows the trunk and logs.</param>
public readonly record struct TreeInfo(Guid Locator, Vector3 Position, bool Loaded);

public enum TreeFellerKind : byte { Unknown, Player, Npc, Companion }

public readonly record struct TreeFeller(TreeFellerKind Kind, PlayerKey Player = default, int NpcId = 0, int FamilyId = 0)
{
    public override string ToString() => Kind switch
    {
        TreeFellerKind.Player => "player " + Player,
        TreeFellerKind.Npc => "npc " + NpcId + (FamilyId != 0 ? " (family " + FamilyId + ")" : ""),
        TreeFellerKind.Companion => "companion",
        _ => "unknown"
    };
}

/// <param name="StumpOnly">It becomes its stump with no fall and no logs.</param>
/// <param name="Waits">Out of every player's sight while its place is loaded: it stands until that place unloads and is
/// made its stump then.</param>
public readonly record struct TreeFellResult(NpcActionStatus Status, bool StumpOnly, string Detail, bool Waits = false)
{
    public bool Ok => Status == NpcActionStatus.Done;
    public override string ToString() => Status + (Waits ? " (a stump once its place unloads)" : StumpOnly ? " (stump only)" : "")
        + (string.IsNullOrEmpty(Detail) ? "" : ": " + Detail);
}

/// <param name="Locator">The tree's world locator when the fall was asked through <see cref="WorldTrees.Fell"/>; empty for
/// any other fall (a player's, Kelvin's, an NPC's weapon), which the game tells by place only.</param>
/// <param name="StumpOnly">Far from players: the tree became its stump with no fall and no logs.</param>
public readonly record struct TreeFall(Guid Locator, Vector3 Position, TreeFeller By, bool StumpOnly);

/// <summary>Standing trees near a place, and felling one for an NPC, on the authority.</summary>
/// <remarks>
/// A fall is the game's own (<c>WorldObjectLocator.TriggerTreeFall</c>, as Kelvin fells): the stump, the falling trunk,
/// its logs, the event every client gets, the save and regrowth stay the game's. It costs what a player's fell costs, so
/// a tree falls only where a player can see it (within 150 m, the ground and walls clear between his eyes and the
/// trunk), one fall at a time for each family. A tree no player sees keeps standing while its place is loaded: it is made
/// its stump once the place unloads, recorded into the world's save, and <see cref="Felled"/> tells it then; a save made
/// while it waits records it as its stump. A tree whose
/// place no player has loaded becomes its stump at once. A fall asked here does not count in the island's tally of trees
/// the player cut; its noise is the game's, made at this machine's player as Kelvin's are. <see cref="Felled"/> names who
/// felled every tree: this machine's player, a joined player, Kelvin or an NPC. <c>TreeFelled</c> stays a player's own
/// event (this machine's, or a joined player's on the server): a fall asked here, Kelvin's, or one from an NPC's weapon is
/// not told as one.
/// </remarks>
public static class WorldTrees
{
    private const float NearPlayerMetres = 150f, FallSeconds = 10f, BuiltAgainstMetres = 8f, EyeMetres = 1.6f, TrunkMetres = 3f, ShortMetres = 1.5f,
        WaitStepSeconds = 1f;
    private const int MaximumChecked = 24;
    private static Il2CppSystem.Collections.Generic.List<WorldObjectLocator> _found;
    private static readonly Dictionary<Guid, (string Owner, float Until)> Reserved = new();
    private static readonly Dictionary<Guid, (WorldLocatorId Id, Vector3 Place, TreeFeller By)> Unseen = new();
    private static readonly Dictionary<int, float> NextFall = new();
    private static readonly List<(float Metres, int Index)> Sorted = new();
    private static readonly Collider[] Hits = new Collider[8];
    private static readonly List<Guid> Lapsed = new();
    private static float _nextWait;
    private static long _skippedHouses, _skippedBuilt, _skippedReserved, _fells, _stumps, _waited;
    private static int _fellDepth;
    private static bool _companion;
    private static readonly List<IDisposable> Subscriptions = new();

    /// <summary>A tree fell or became a stump, and who did it.</summary>
    public static event Action<TreeFall> Felled;

    /// <summary>Standing trees within a radius, nearest first: none with a tree house, none Kelvin or a mod has
    /// reserved, none with something built within 8 m of it (a zipline, platform or wall leaning on it).</summary>
    /// <remarks>Trees are taken nearest first and every one given is checked; at most 24 are checked for something
    /// built, so a crowded spot can give fewer than asked.</remarks>
    public static int Find(Vector3 centre, float radius, Span<TreeInfo> into)
    {
        if (!GameplayAuthority.IsAuthority || !GameRuntime.IsWorldLoaded) return 0;
        try
        {
            using var capture = Timings.MeasureCapture("World.Trees");
            var manager = TreeManager._instance;
            if (!Live(manager)) return 0;
            _found ??= new Il2CppSystem.Collections.Generic.List<WorldObjectLocator>();
            _found.Clear();
            var from = new UnityEngine.Vector3(centre.X, centre.Y, centre.Z);
            manager.GetTreesInSphere(_found, from, Math.Clamp(radius, 1, 200));
            Sweep();
            Sorted.Clear();
            for (var i = 0; i < _found.Count; i++)
                if (_found[i] is { WasCollected: false } tree) Sorted.Add(((tree.Position - from).sqrMagnitude, i));
            Sorted.Sort((a, b) => a.Metres.CompareTo(b.Metres));
            var robby = global::Sons.Gameplay.Robby._treeClearTargets;
            // A tree made a stump while its place was not loaded keeps its standing state there; the save's record says.
            var saved = WorldObjectLocatorManager.TryGetInstance(out var locators) && Live(locators) ? locators._saveData : null;
            var recorded = saved is { WasCollected: false } ? saved.GetStates() : null;
            var unapplied = saved is { WasCollected: false } ? saved.GetUnappliedStates() : null;
            var written = 0;
            var checkedBuilt = 0;
            foreach (var (_, index) in Sorted)
            {
                if (written == into.Length || checkedBuilt == MaximumChecked) break;
                var tree = _found[index];
                if (!tree.IsTree || tree.GetState() != WorldObjectState.Default || Down(recorded, tree.UniqueId) || Down(unapplied, tree.UniqueId)) continue;
                if (manager.HasStructure(tree)) { _skippedHouses++; continue; }
                var id = IdOf(tree);
                if (Reserved.ContainsKey(id) || Unseen.ContainsKey(id) || robby is not null && !robby.WasCollected && robby.ContainsKey(tree))
                {
                    _skippedReserved++;
                    continue;
                }
                var at = tree.Position;
                checkedBuilt++;
                if (Physics.OverlapSphereNonAlloc(at, BuiltAgainstMetres, Hits, VailActor.StructureLayerMask.value) > 0)
                {
                    Array.Clear(Hits);
                    _skippedBuilt++;
                    continue;
                }
                into[written++] = new TreeInfo(id, new Vector3(at.x, at.y, at.z), tree.CurrentLodTransform is { WasCollected: false } lod && lod);
            }
            _found.Clear();
            return written;
        }
        catch (Exception error)
        {
            GameplayRuntime.ReportHandler("tree find", error);
            return 0;
        }
    }

    /// <summary>Keeps a tree out of <see cref="Find"/> for a while, so two woodcutters don't go for one.</summary>
    public static bool Reserve(Guid tree, string owner, float seconds)
    {
        if (tree == Guid.Empty || Reserved.Count >= 256) return false;
        Reserved[tree] = (owner, Time.unscaledTime + Math.Clamp(seconds, 1, 3600));
        return true;
    }

    public static void Release(Guid tree) => Reserved.Remove(tree);

    /// <summary>Fells a tree toward a direction where a player can see it; out of sight it stands until its place unloads
    /// and becomes its stump then.</summary>
    public static TreeFellResult Fell(Guid tree, Vector3 direction, TreeFeller by) => Fell(tree, direction, by, false);

    /// <summary>Fells a tree <see cref="Find"/> gave, as <see cref="Fell(Guid, Vector3, TreeFeller)"/>; one whose place no
    /// player has loaded becomes its stump by its state alone.</summary>
    public static TreeFellResult Fell(TreeInfo tree, Vector3 direction, TreeFeller by) => Fell(tree.Locator, direction, by, false, tree.Position);

    // stumpOnly makes a loaded tree its stump now, seen or not: only for the test command.
    internal static TreeFellResult Fell(Guid tree, Vector3 direction, TreeFeller by, bool stumpOnly, Vector3? unloaded = null)
    {
        if (!GameplayAuthority.IsAuthority) return new(NpcActionStatus.NotAuthority, false, "only the host or server fells trees");
        if (!GameRuntime.IsWorldLoaded) return new(NpcActionStatus.NoWorld, false, null);
        try
        {
            using var capture = Timings.MeasureCapture("World.Trees");
            var id = WorldLocatorReads.CreateLookupId(tree, out var canonical);
            if (!WorldObjectLocatorManager.TryGetInstance(out var manager) || !Live(manager)) return new(NpcActionStatus.NoWorld, false, null);
            if (Unseen.ContainsKey(canonical)) return new(NpcActionStatus.Done, true, "it waits out of sight", true);
            if (!manager.TryGetHolder(id, out var holder) || !Live(holder))
            {
                // Away from every player its place is not loaded: the stump is the state alone.
                if (unloaded is not { } place || NearPlayer(new UnityEngine.Vector3(place.X, place.Y, place.Z)))
                    return new(NpcActionStatus.NoTarget, false, "no tree " + tree);
                Stump(id, null);
                Reserved.Remove(canonical);
                Raise(new TreeFall(canonical, place, by, true));
                RuntimeEntryPoint.LogSource?.LogInfo("[Trees] " + by + " felled " + canonical + " (stump only: its place is not loaded)");
                return new(NpcActionStatus.Done, true, "a stump");
            }
            var locator = holder.GetLocator();
            if (locator is null || locator.WasCollected || !locator.IsTree) return new(NpcActionStatus.NoTarget, false, "not a tree");
            if (locator.GetState() != WorldObjectState.Default) return new(NpcActionStatus.NoTarget, false, "it is already down");
            var at = locator.Position;
            var position = new Vector3(at.x, at.y, at.z);
            if (!stumpOnly && !(Seen(at) && locator.CurrentLodTransform is { WasCollected: false } lod && lod))
            {
                // Changing a loaded tree costs a fall's frame; unseen, it waits for its place to unload.
                Unseen[canonical] = (id, position, by);
                Reserved.Remove(canonical);
                RuntimeEntryPoint.LogSource?.LogInfo("[Trees] " + by + " felled " + canonical + " out of every player's sight: it stands until its place unloads");
                return new(NpcActionStatus.Done, true, "it waits out of sight", true);
            }
            var now = Time.unscaledTime;
            if (!stumpOnly && NextFall.TryGetValue(by.FamilyId, out var next) && now < next)
                return new(NpcActionStatus.Budget, false, "one fall at a time for each family, every " + FallSeconds + " s");
            var stats = VailWorldSimulation._instance is { WasCollected: false } sim && sim ? sim._playerWorldStats : null;
            var cut = stats is { WasCollected: false } ? stats.CutTrees : 0;
            _fellDepth++;
            try
            {
                using var native = Timings.MeasureCapture("World.Trees.Fall");
                if (stumpOnly) Stump(id, holder);
                else
                {
                    var toward = new UnityEngine.Vector3(direction.X, 0, direction.Z);
                    if (toward.sqrMagnitude < 0.01f) toward = UnityEngine.Vector3.forward;
                    if (!locator.TriggerTreeFall(toward.normalized)) return new(NpcActionStatus.Refused, false, "the game would not fell it");
                    locator.TriggerBreak();
                    NextFall[by.FamilyId] = now + FallSeconds;
                    _fells++;
                }
            }
            finally
            {
                _fellDepth--;
                if (stats is { WasCollected: false }) stats.CutTrees = cut;
            }
            Reserved.Remove(canonical);
            Raise(new TreeFall(canonical, position, by, stumpOnly));
            RuntimeEntryPoint.LogSource?.LogInfo("[Trees] " + by + " felled " + canonical + (stumpOnly ? " (stump only, asked)" : " (real fall)"));
            return new(NpcActionStatus.Done, stumpOnly, stumpOnly ? "a stump" : "falling");
        }
        catch (Exception error)
        {
            GameplayRuntime.ReportHandler("tree fell", error);
            return new(NpcActionStatus.Failed, false, error.GetType().Name + ": " + error.Message);
        }
    }

    // The tree becomes its stump by its state alone, set here and sent to clients: through its holder when its place is
    // loaded, as the game's own fell does (which records it into the world's save), else recorded there directly, which
    // the next search reads (Find). The network call alone does nothing without Bolt, as in single player, and a tree no
    // player had loaded stood again after a reload; the game's own apply of a state counts it among the trees players cut.
    private static void Stump(WorldLocatorId id, WorldObjectLocatorHolder loaded)
    {
        if (loaded != null) loaded.SetState(WorldObjectState.Destroyed, Bolt.GlobalTargets.Others, false);
        else
        {
            WorldObjectLocatorManager.RecordState(id, WorldObjectState.Destroyed);
            WorldObjectLocator.SetStateNetwork(WorldObjectState.Destroyed, id, Bolt.GlobalTargets.Others);
        }
        _stumps++;
    }

    // Before the world is saved: each tree waiting out of sight is recorded as its stump, so a save made before its place
    // unloads keeps the fell. The wait goes on, and its stump is told as its place unloads.
    internal static void BeforeSave()
    {
        if (Unseen.Count == 0 || !GameplayAuthority.IsAuthority) return;
        try
        {
            foreach (var tree in Unseen.Values) WorldObjectLocatorManager.RecordState(tree.Id, WorldObjectState.Destroyed);
            RuntimeEntryPoint.LogSource?.LogInfo("[Trees] " + Unseen.Count + " tree(s) waiting out of sight recorded as stumps for the save");
        }
        catch (Exception error) { GameplayRuntime.ReportHandler("trees before a save", error); }
    }

    // Once a second while any tree waits out of sight: one whose place has unloaded is made its stump the cheap way. One a
    // player cut meanwhile is let go.
    private static void Tick()
    {
        if (Unseen.Count == 0) return;
        var now = Time.unscaledTime;
        if (now < _nextWait && now >= _nextWait - WaitStepSeconds) return;
        _nextWait = now + WaitStepSeconds;
        if (!GameplayAuthority.IsAuthority || !GameRuntime.IsWorldLoaded || !WorldObjectLocatorManager.TryGetInstance(out var manager) || !Live(manager))
        {
            Unseen.Clear();
            return;
        }
        using var capture = Timings.MeasureCapture("World.Trees.Unseen");
        Lapsed.Clear();
        foreach (var (canonical, tree) in Unseen)
        {
            if (!manager.TryGetHolder(tree.Id, out var holder) || !Live(holder))
            {
                Stump(tree.Id, null);
                _waited++;
                Raise(new TreeFall(canonical, tree.Place, tree.By, true));
                RuntimeEntryPoint.LogSource?.LogInfo("[Trees] " + tree.By + "'s tree " + canonical + " is a stump now: its place unloaded");
            }
            else if (holder.GetLocator() is not { WasCollected: false } locator || locator.GetState() == WorldObjectState.Default) continue;
            // Unloaded and made a stump, or cut by a player meanwhile.
            Lapsed.Add(canonical);
        }
        foreach (var canonical in Lapsed) Unseen.Remove(canonical);
    }

    // A player within 150 m with the ground and walls clear between his eyes and the trunk; the line stops short of it.
    private static bool Seen(UnityEngine.Vector3 at)
    {
        var now = Time.unscaledTime;
        if (now - AiPlayers.RefreshedAt > 1f || now < AiPlayers.RefreshedAt) AiPlayers.Refresh();
        var trunk = at + UnityEngine.Vector3.up * TrunkMetres;
        foreach (var player in AiPlayers.All)
        {
            var eye = player.Position + UnityEngine.Vector3.up * EyeMetres;
            var line = trunk - eye;
            var metres = line.magnitude;
            if (metres > NearPlayerMetres) continue;
            if (metres <= ShortMetres || !Physics.Linecast(eye, eye + line * ((metres - ShortMetres) / metres), SightMask, QueryTriggerInteraction.Ignore)) return true;
        }
        return false;
    }

    private static bool Down(Il2CppSystem.Collections.Generic.IReadOnlyDictionary<WorldLocatorId, WorldObjectState> states, WorldLocatorId id)
        => states is { WasCollected: false } && id is { WasCollected: false } && states.TryGetValue(id, out var state) && state != WorldObjectState.Default;

    private static int SightMask => Layers.TerrainMask | VailActor.StructureLayerMask.value;

    /// <summary>The island's tally of trees cut by players (the game's own stat).</summary>
    public static int PlayerCutTrees => VailWorldSimulation._instance is { WasCollected: false } sim && sim && sim._playerWorldStats is { WasCollected: false } stats
        ? stats.CutTrees : 0;

    // True while a fall asked here or one of Kelvin's is in the game's code, so the feeders tell it as no player's.
    internal static bool Felling => _fellDepth > 0 || _companion;

    internal static void Install(HarmonyLib.Harmony harmony, Action<string> warning)
    {
        try
        {
            var target = AccessTools.Method(typeof(global::Sons.Gameplay.Robby), "Sons_Ai_Vail_IRobbyCallbacks_OnFellTree")
                ?? throw new MissingMethodException("Robby", "OnFellTree");
            harmony.Patch(target, prefix: new HarmonyMethod(typeof(WorldTrees), nameof(BeforeKelvin)),
                finalizer: new HarmonyMethod(typeof(WorldTrees), nameof(AfterKelvin)));
        }
        catch (Exception error)
        {
            warning?.Invoke("Trees Kelvin fells are not told apart: " + error.Message);
        }
        Subscriptions.Add(GameplayEvents.Subscribe(GameplayEventKind.TreeFelled, OnPlayerFell));
        GlobalEvents.OnUpdate.Subscribe(Tick);
    }

    internal static void Describe(List<string> lines)
        => lines.Add("trees: " + _fells + " felled, " + _stumps + " made stumps (" + _waited + " after waiting out of sight), " + Unseen.Count
            + " waiting out of sight now; skipped " + _skippedHouses + " with a tree house, " + _skippedBuilt + " built against, " + _skippedReserved
            + " reserved; " + Reserved.Count + " reserved now; players have cut " + PlayerCutTrees);

    private static void BeforeKelvin(UnityEngine.Vector3 __0)
    {
        _companion = true;
        if (Felled != null) Raise(new TreeFall(Guid.Empty, new Vector3(__0.x, __0.y, __0.z), new TreeFeller(TreeFellerKind.Companion), false));
    }

    private static Exception AfterKelvin(Exception __exception)
    {
        _companion = false;
        return __exception;
    }

    private static void OnPlayerFell(in GameplayEvent e)
    {
        if (!e.Actor.IsValid || Felled == null) return;
        Raise(new TreeFall(Guid.Empty, e.Position, new TreeFeller(TreeFellerKind.Player, e.Actor), false));
    }

    // From the feeder: a fell in the game's code with no player impact behind it, such as an NPC's weapon.
    internal static void FelledByNpc(UnityEngine.Vector3 at)
    {
        if (Felled != null && _fellDepth == 0) Raise(new TreeFall(Guid.Empty, new Vector3(at.x, at.y, at.z), new TreeFeller(TreeFellerKind.Npc), false));
    }

    private static void Raise(TreeFall fall)
    {
        var handlers = Felled;
        if (handlers == null) return;
        foreach (var handler in handlers.GetInvocationList())
        {
            try { ((Action<TreeFall>)handler)(fall); }
            catch (Exception error) { GameplayRuntime.ReportHandler("tree felled", error); }
        }
    }

    private static void Sweep()
    {
        if (Reserved.Count == 0) return;
        var now = Time.unscaledTime;
        Lapsed.Clear();
        foreach (var (id, reservation) in Reserved)
            if (now >= reservation.Until) Lapsed.Add(id);
        foreach (var id in Lapsed) Reserved.Remove(id);
    }

    private static bool NearPlayer(UnityEngine.Vector3 at)
    {
        var now = Time.unscaledTime;
        if (now - AiPlayers.RefreshedAt > 1f || now < AiPlayers.RefreshedAt) AiPlayers.Refresh();
        foreach (var player in AiPlayers.All)
            if ((player.Position - at).sqrMagnitude <= NearPlayerMetres * NearPlayerMetres) return true;
        return false;
    }

    internal static Guid IdOf(WorldObjectLocator tree)
    {
        var bytes = tree.UniqueId?._bytes;
        Span<byte> raw = stackalloc byte[16];
        if (bytes is not null && !bytes.WasCollected)
            for (var i = 0; i < Math.Min(12, bytes.Length); i++) raw[i] = bytes[i];
        return new Guid(raw);
    }

    internal static void Reset()
    {
        Reserved.Clear();
        Unseen.Clear();
        NextFall.Clear();
        _found?.Clear();
    }

    private static bool Live(UnityEngine.Object value) => value is not null && !value.WasCollected && value;
}
