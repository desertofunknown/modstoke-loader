// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Globalization;
using Construction;
using HarmonyLib;
using Modstoke.Loader;
using Modstoke.Sons.Gameplay;
using global::Sons.Ai.Vail;
using global::Sons.Ai.Vail.StimuliTypes;
using UnityEngine;
using Vector3 = System.Numerics.Vector3;

namespace Modstoke.Sons.Npc;

public enum NpcPlantOutcome : byte
{
    Planted,
    /// <summary>Another NPC planted at the spot first (with its own effigy).</summary>
    Taken,
    /// <summary>The planter was drawn into a fight; it put the effigy away.</summary>
    Fought,
    Died,
    /// <summary>It did not get there in the time given.</summary>
    Lapsed,
    Cancelled
}

/// <param name="Structure">What stands at the spot when it was planted.</param>
public readonly record struct NpcPlanting(int Token, int NpcId, NpcPlantOutcome Outcome, StructureRef Structure, string Detail);

public static partial class NpcBuild
{
    private const float WatchSeconds = 2f, ReachExtra = 5f, ClearMetres = 1.5f, FightAnger = 20f, ArrivedMetres = 3f;
    private const int Retries = 2;
    private static readonly List<Order> Orders = new();
    private static readonly List<(int Token, int Npc, NpcPlantOutcome Outcome, StructureRef Structure, string Detail)> Ended = new();
    private static readonly Queue<(bool Sharpen, UnityEngine.Vector3 At)> _ringPosts = new();
    private static StructureRef _ringWall;
    private static Order _placing;
    private static bool _hooked, _hookFailed;
    private static int _tokens;
    private static float _nextWatch;

    private sealed class Order
    {
        internal int Token, Npc, Family, BuildId, Carried, Off, Tries;
        internal UnityEngine.Vector3 Ground;
        internal float Yaw, Started, Until;
        internal GameObject Stimulus;
        internal bool Done, Bare;
    }

    /// <summary>How each planting ended. Raised from the Loader's tick.</summary>
    public static event Action<NpcPlanting> PlantEnded;

    /// <summary>Has a regular or named male walk to a place and plant an effigy or totem there.</summary>
    /// <param name="buildId">What stands there afterwards, any id of <see cref="CopyBuildables"/>.</param>
    /// <param name="carried">What a rig with effigy hands carries on the way, which every client sees: an id with a held
    /// form (the heads), or -1 for <paramref name="buildId"/> when it has one and the first head otherwise. A rig
    /// without them carries nothing.</param>
    /// <param name="minutes">Real minutes it has to get there.</param>
    /// <returns>Done with the planting's token; the outcome follows in <see cref="PlantEnded"/>.</returns>
    /// <remarks>
    /// The game's own spot (a build stimulus) is put at the ground found for the place and the NPC runs
    /// <c>PlaceEffigy</c>, the game's walk there. A rig with effigy hands is handed the effigy, plays the 4.8 s placing
    /// clip and its distant yell, and when the clip's "place" event reaches the game's build this one is built instead,
    /// at the game's snapped point and facing the yaw asked; any other effigy the game builds is its own. A rig without
    /// effigy hands (the village males seen so far) carries nothing and plays no clip: the mark is built as it comes
    /// within 3 m of the spot. Refused for an NPC whose rig lacks the group.
    /// </remarks>
    public static NpcBuildResult Plant(int npcId, Vector3 at, float yawDegrees, int buildId, int carried = -1, float minutes = 8)
    {
        if (!Ready(out var early)) return Note(early);
        if (!_hooked) return Note(Refuse(NpcActionStatus.Failed, _hookFailed ? "the planting hooks are off for this session" : "the planting hooks are not in place"));
        if (!TryData(out var items) || buildId < 0 || buildId >= items.Count)
            return Note(Refuse(NpcActionStatus.NoBehaviour, "build id " + buildId + " is outside the game's effigies"));
        try
        {
            using var capture = Timings.MeasureCapture("Npc.Build");
            var actor = NpcDirectory.FindActor(npcId);
            if (actor == null) return Note(Refuse(NpcActionStatus.NotActive, "no full actor has that id now"));
            if (actor.IsDead() || actor.IsDying()) return Note(Refuse(NpcActionStatus.Dead, null));
            if (!NpcBehaviours.TryFind(actor, "PlaceEffigy", out _)) return Note(Refuse(NpcActionStatus.NoBehaviour, "its rig does not plant effigies"));
            var bare = actor._effigyEquip is not { WasCollected: false } hands || !hands;
            foreach (var other in Orders)
                if (other.Npc == npcId) return Note(Refuse(NpcActionStatus.Refused, "it is already planting " + other.Token));
            if (!TryPlace(at, ClearMetres, out var ground, out var why)) return Note(Refuse(NpcActionStatus.NoTarget, why));
            if (carried < 0) carried = HasHeld(items, buildId) ? buildId : 0;
            if (carried >= items.Count || !HasHeld(items, carried)) return Note(Refuse(NpcActionStatus.NoBehaviour, "build id " + carried + " has no held form"));
            var sim = VailWorldSimulation._instance;
            var prefab = sim._buildStimuli;
            if (!Live(prefab)) return Note(Refuse(NpcActionStatus.NoWorld, "the game's build spot is not loaded"));
            var spot = U(ground);
            var seconds = Math.Clamp(minutes, 0.5f, 30f) * 60f;
            // As the game places its own (AddEffigyBuildStimuli), but on the exact point instead of a scattered one.
            var stimulus = UnityEngine.Object.Instantiate(prefab, spot, Quaternion.identity);
            stimulus.name = "Modstoke build spot " + npcId;
            UnityEngine.Object.Destroy(stimulus, seconds + 5f);
            if (!bare) actor.SetHeldEffigy(carried);
            var distance = UnityEngine.Vector3.Distance(actor.transform.position, spot);
            var run = NpcActions.Run(NpcScope.Npc(npcId), "PlaceEffigy", true, distance + ReachExtra);
            if (!run.Ok)
            {
                if (!bare) actor.ClearHeldEffigy();
                UnityEngine.Object.Destroy(stimulus);
                return Note(Refuse(run.Status, "PlaceEffigy: " + run.Detail));
            }
            var order = new Order
            {
                Token = ++_tokens, Npc = npcId, Family = actor.FamilyId, BuildId = buildId, Carried = carried, Ground = spot, Yaw = yawDegrees,
                Started = Time.unscaledTime, Until = Time.unscaledTime + seconds, Stimulus = stimulus, Bare = bare
            };
            Orders.Add(order);
            return Note(new NpcBuildResult(NpcActionStatus.Done, order.Token, default, ground, "walking " + distance.ToString("0", CultureInfo.InvariantCulture)
                + " m, " + (bare ? "empty-handed (its rig holds no effigy; it is built as it arrives)" : "carrying effigy " + actor.GetHeldEffigyId())));
        }
        catch (Exception error) { return Note(Fault(error)); }
    }

    /// <summary>Calls a planting off: the NPC puts its effigy away and the spot is taken back.</summary>
    public static bool CancelPlant(int token)
    {
        foreach (var order in Orders)
            if (order.Token == token && !order.Done)
            {
                End(order, NpcPlantOutcome.Cancelled, default, "called off");
                return true;
            }
        return false;
    }

    /// <summary>Lays a palisade ring around a place, a log a frame, with a gap facing <paramref name="gapYaw"/>. A test fixture.</summary>
    /// <param name="logs">Posts asked at each place; in the one two-log ring tried a second post did not stack on the first.</param>
    internal static string Ring(Vector3 centre, float radius, float gapMetres, float gapYaw, int logs = 1, bool sharpen = false)
    {
        logs = Math.Clamp(logs, 1, 3);
        if (_ringPosts.Count > 0) return "a ring is already being laid";
        radius = Math.Clamp(radius, 3f, 20f);
        var spacing = 0.55f;
        var count = (int)(2 * MathF.PI * radius / spacing);
        var gap = Math.Clamp(gapMetres, 0, radius * 3) / radius;
        var gapAt = gapYaw * MathF.PI / 180f;
        var first = true;
        for (var i = 0; i < count; i++)
        {
            var angle = gapAt + gap / 2 + i * (2 * MathF.PI - gap) / Math.Max(1, count - 1);
            var at = new UnityEngine.Vector3(centre.X + radius * MathF.Sin(angle), centre.Y, centre.Z + radius * MathF.Cos(angle));
            if (Physics.Raycast(at + UnityEngine.Vector3.up * 20f, UnityEngine.Vector3.down, out var hit, 40f, 1 << 26 | 1)) at = hit.point;
            if (first)
            {
                var started = StartPalisade(N(at), angle * 180f / MathF.PI + 90f);
                if (!started.Ok) return "the ring could not start: " + started;
                _ringWall = started.Structure;
                first = false;
            }
            else _ringPosts.Enqueue((false, at));
            for (var log = 1; log < logs; log++) _ringPosts.Enqueue((false, at));
            if (sharpen) _ringPosts.Enqueue((true, at + UnityEngine.Vector3.up * 2f));
        }
        return "ring of " + count + " posts of " + logs + " log(s)" + (sharpen ? ", sharpened" : "") + ", radius " + radius.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + " m, started as "
            + _ringWall + "; the rest follow a log a frame";
    }

    internal static void Install(HarmonyLib.Harmony harmony, Action<string> warning)
    {
        // The warm's fire and gate cost their first-use milliseconds in frames the loading screen still covers.
        WorldReveal.HoldUntil("NPC builds", () => _warmDone || !GameplayAuthority.IsAuthority, WarmHoldSeconds);
        try
        {
            var place = AccessTools.Method(typeof(CannibalBuildStimuli), nameof(CannibalBuildStimuli.OnInteractAnimEvent), new[] { typeof(VailActor), typeof(string) })
                ?? throw new MissingMethodException(nameof(CannibalBuildStimuli), nameof(CannibalBuildStimuli.OnInteractAnimEvent));
            var build = AccessTools.Method(typeof(VailWorldSimulation), nameof(VailWorldSimulation.BuildEffigy), new[] { typeof(UnityEngine.Vector3), typeof(int) })
                ?? throw new MissingMethodException(nameof(VailWorldSimulation), nameof(VailWorldSimulation.BuildEffigy));
            harmony.Patch(place, prefix: new HarmonyMethod(typeof(NpcBuild), nameof(BeforePlace)), finalizer: new HarmonyMethod(typeof(NpcBuild), nameof(AfterPlace)));
            harmony.Patch(build, prefix: new HarmonyMethod(typeof(NpcBuild), nameof(BeforeBuildEffigy)), finalizer: new HarmonyMethod(typeof(NpcBuild), nameof(AfterBuildEffigy)));
            _hooked = true;
        }
        catch (Exception error)
        {
            _hookFailed = true;
            warning?.Invoke("NPC planting is off: " + error.Message);
        }
    }

    // Every frame from the NPC runtime: the warm's next step, a fire's next piece, a ladder's next rung, a rack's next item
    // or a ghost's next item, the ring's next post, the plantings watched every two seconds, endings told.
    internal static void Tick()
    {
        if (_warmStep >= 0) WarmStep();
        LayFires();
        Placings();
        RaiseEnded();
        if (_ringPosts.Count > 0 && _ringWall.IsValid)
        {
            var (sharpen, at) = _ringPosts.Peek();
            var post = sharpen ? Sharpen(_ringWall, N(at)) : AddPost(_ringWall, N(at));
            if (post.Status != NpcActionStatus.Budget) _ringPosts.Dequeue();
            if (post.Status is NpcActionStatus.NoTarget or NpcActionStatus.NoWorld) _ringPosts.Clear();
            // Posts added by the NPC call get no climb place or path cut of their own; the finished ring is given
            // the ones the game gives a palisade.
            if (_ringPosts.Count == 0 && StructureEvents.TryFind(_ringWall, out var ring) && ring.TryCast<DefensiveWallStructure>() is { } palisade)
                palisade.RefreshStimuli();
        }
        else if (_ringPosts.Count > 0 && !_ringWall.IsValid && StructureEvents.Watching)
            _ringPosts.Clear();
        var now = Time.unscaledTime;
        if (Orders.Count > 0 && now >= _nextWatch)
        {
            _nextWatch = now + WatchSeconds;
            using var capture = Timings.MeasureCapture("Npc.Build");
            for (var i = Orders.Count - 1; i >= 0; i--) Watch(Orders[i], now);
        }
        Orders.RemoveAll(order => order.Done);
        if (Ended.Count == 0) return;
        var handlers = PlantEnded;
        foreach (var (token, npc, outcome, structure, detail) in Ended)
        {
            if (handlers == null) break;
            var ended = new NpcPlanting(token, npc, outcome, structure, detail);
            foreach (var handler in handlers.GetInvocationList())
            {
                try { ((Action<NpcPlanting>)handler)(ended); }
                catch (Exception error) { GameplayRuntime.ReportHandler("npc planting", error); }
            }
        }
        Ended.Clear();
    }

    internal static void Reset()
    {
        foreach (var order in Orders)
            if (Live(order.Stimulus)) UnityEngine.Object.Destroy(order.Stimulus);
        Orders.Clear();
        Ended.Clear();
        _ringPosts.Clear();
        _ringWall = default;
        _placing = null;
        ForgetFires();
        ForgetPlacings();
        EndWarm();
        _warmDone = false;
    }

    // A planter that turns to look at someone is sent on again, twice; one that is angry or frightened has a fight on
    // its hands. Out of a player's range the game runs it offscreen, where nothing is played: it keeps its order until
    // its time is up.
    private static void Watch(Order order, float now)
    {
        if (order.Done) return;
        if (now >= order.Until) { End(order, NpcPlantOutcome.Lapsed, default, "it did not get there in time"); return; }
        if (!Live(order.Stimulus)) { End(order, NpcPlantOutcome.Lapsed, default, "the spot is gone"); return; }
        var actor = NpcDirectory.FindActor(order.Npc);
        if (actor == null)
        {
            if (NpcDirectory.TryGet(order.Npc, out var info) && info.IsDead) End(order, NpcPlantOutcome.Died, default, "it died");
            return;
        }
        if (actor.IsDead() || actor.IsDying()) { End(order, NpcPlantOutcome.Died, default, "it died"); return; }
        if (order.Bare && UnityEngine.Vector3.Distance(actor.transform.position, order.Ground) <= ArrivedMetres)
        {
            var built = Effigy(N(order.Ground), order.Yaw, order.BuildId, NpcScope.Npc(order.Npc));
            if (built.Status == NpcActionStatus.Budget) return;
            End(order, built.Ok ? NpcPlantOutcome.Planted : NpcPlantOutcome.Lapsed, built.Structure, built.Ok ? built.Detail + " as it arrived" : built.ToString());
            return;
        }
        var group = actor._activeGroup;
        if (group is not null && !group.WasCollected && group && group.name.StartsWith("PlaceEffigy", StringComparison.Ordinal))
        {
            order.Off = 0;
            return;
        }
        if (++order.Off < 2) return;
        NpcActions.TryReadActivity(order.Npc, out var activity);
        if (activity.Fighting && (activity.Anger >= FightAnger || activity.Scared))
        {
            End(order, NpcPlantOutcome.Fought, default, "drawn into a fight (" + activity.Group + ")");
            return;
        }
        if (order.Tries >= Retries)
        {
            End(order, NpcPlantOutcome.Lapsed, default, "it turned to " + (activity.Group ?? "something else"));
            return;
        }
        order.Tries++;
        order.Off = 0;
        if (!order.Bare && actor.GetHeldEffigyId() < 0) actor.SetHeldEffigy(order.Carried);
        var distance = UnityEngine.Vector3.Distance(actor.transform.position, order.Ground);
        NpcActions.Run(NpcScope.Npc(order.Npc), "PlaceEffigy", true, distance + ReachExtra);
    }

    private static void End(Order order, NpcPlantOutcome outcome, StructureRef structure, string detail)
    {
        if (order.Done) return;
        order.Done = true;
        if (!order.Bare && outcome != NpcPlantOutcome.Planted && outcome != NpcPlantOutcome.Taken)
        {
            var actor = NpcDirectory.FindActor(order.Npc);
            try
            {
                if (actor != null && actor.GetHeldEffigyId() >= 0) actor.ClearHeldEffigy();
            }
            catch (Exception error) { GameplayRuntime.ReportHandler("npc planting", error); }
        }
        if (Live(order.Stimulus)) UnityEngine.Object.Destroy(order.Stimulus);
        Ended.Add((order.Token, order.Npc, outcome, structure, detail));
    }

    // The clip's "place" event at one of our spots by the NPC sent there (by its id: the pooled actor wearing it can
    // change on the way): the build that follows is ours.
    private static void BeforePlace(CannibalBuildStimuli __instance, VailActor __0, string __1)
    {
        _placing = null;
        if (Orders.Count == 0 || __1 != "place" || __instance is null) return;
        try
        {
            var spot = __instance.gameObject.Pointer;
            foreach (var order in Orders)
            {
                if (order.Done || !Live(order.Stimulus) || order.Stimulus.Pointer != spot) continue;
                if (__0 is not null && __0._worldSimUniqueId == order.Npc) _placing = order;
                else End(order, NpcPlantOutcome.Taken, default, "npc " + (__0 is null ? 0 : __0._worldSimUniqueId) + " planted there first");
                return;
            }
        }
        catch (Exception error) { Off(error); }
    }

    private static Exception AfterPlace(Exception __exception)
    {
        _placing = null;
        return __exception;
    }

    private static bool BeforeBuildEffigy(UnityEngine.Vector3 __0, ref bool __result)
    {
        var order = _placing;
        if (order == null)
        {
            StructureEvents.EnterVail(true);
            return true;
        }
        _placing = null;
        try
        {
            using var capture = Timings.MeasureCapture("Npc.Build");
            GameObject made;
            using (StructureEvents.Npc(order.Npc, order.Family))
                made = VailWorldSimulation.ConstructionActions.BuildEffigy(__0, Yaw(order.Yaw), order.BuildId);
            var structure = Live(made) ? made.GetComponentInParent<Structure>() : null;
            __result = Live(made);
            End(order, __result ? NpcPlantOutcome.Planted : NpcPlantOutcome.Lapsed, StructureEvents.RefOf(structure),
                __result ? Element(structure) + " at " + At(N(__0)) : "the game built nothing at the spot");
            // Nothing of the game's own ran, so the scope the finalizer closes is opened here too.
            StructureEvents.EnterVail(true);
            return false;
        }
        catch (Exception error)
        {
            Off(error);
            StructureEvents.EnterVail(true);
            return true;
        }
    }

    private static Exception AfterBuildEffigy(Exception __exception)
    {
        StructureEvents.LeaveVail(true);
        return __exception;
    }

    // A hook that throws switches planting off for the session; the game's own placing carries on.
    private static void Off(Exception error)
    {
        if (_hookFailed) return;
        _hookFailed = true;
        _hooked = false;
        RuntimeEntryPoint.LogSource?.LogWarning("NPC planting stopped for this session: " + error);
        foreach (var order in Orders) End(order, NpcPlantOutcome.Cancelled, default, "planting stopped");
    }

    private static bool HasHeld(Il2CppSystem.Collections.Generic.List<CannibalBuildData.BuildableItem> items, int id)
        => id >= 0 && id < items.Count && items[id] is { WasCollected: false } item && Live(item.carriedPrefab);
}
