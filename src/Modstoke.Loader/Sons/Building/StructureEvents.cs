// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Construction;
using HarmonyLib;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using Modstoke.Loader;
using Modstoke.Sons.Gameplay;
using Modstoke.Sons.Npc;
using UnityEngine;
using Vector3 = System.Numerics.Vector3;

namespace Modstoke.Sons;

/// <summary>A free-form structure by the game's own save key.</summary>
public readonly record struct StructureRef(ushort TypeId, uint InstanceId)
{
    public bool IsValid => TypeId != 0 || InstanceId != 0;
    public override string ToString() => TypeId + ":" + InstanceId;
}

public enum StructureKind : byte { Other, Wall, Palisade, Gate, Door, Floor, Stairs, Ladder, Bridge, Fence, Spikes, Effigy, Fire, Shelter, Raft }

public enum StructureOrigin : byte { Unknown, Player, Npc, Companion }

/// <summary>A structure built or destroyed in play.</summary>
/// <param name="Token">The structure's GameObject instance id, as <see cref="Npc.NpcBuildResult.Token"/> gives it.</param>
/// <param name="Element">The name of its first element, such as <c>CannibalEffigyHeadScreamElement</c>.</param>
/// <param name="Player">Who built it, or for a destroyed one the nearest player (then <paramref name="Guess"/> is true).</param>
/// <param name="NpcId">The NPC that built or destroyed it through <see cref="Npc.NpcBuild"/>; 0 otherwise.</param>
public readonly record struct StructureChange(StructureRef Structure, int Token, StructureKind Kind, string Element, Vector3 Position,
    bool Destroyed, StructureOrigin Origin, PlayerKey Player, int NpcId, int FamilyId, bool Guess);

/// <summary>A structure as it stands now.</summary>
/// <param name="TopMetres">World height of its top.</param>
/// <param name="BottomMetres">World height of its base.</param>
/// <param name="Health">0 to 1; 1 for one never damaged.</param>
public readonly record struct StructureInfo(StructureRef Structure, StructureKind Kind, string Element, Vector3 Position, float TopMetres,
    float BottomMetres, float Health, bool Completed);

/// <summary>Free-form structures built and destroyed in play, by players, NPCs and Kelvin, on the authority.</summary>
/// <remarks>
/// The game's own database callbacks are taken only once a world's structures have loaded, and given back before the
/// world closes, so a load or a quit with thousands of pieces costs nothing; <see cref="Loaded"/> is raised once with
/// how many came with the save. A callback copies a few fields into a ring and <see cref="Changed"/> is raised from the
/// Loader's tick at the end of that frame, never inside the game's code. Who built it comes from what was running:
/// <see cref="Npc.NpcBuild"/>, the game's NPC build calls (Kelvin's fires, shelters and walls; a cannibal's effigy), a
/// joined player's placement request, or this machine's player. Who destroyed it is not recorded by the game: the change
/// names the nearest player and says it is a guess. Blueprint (screw) structures are not free-form; their completion
/// is told by <c>StructureCompleted</c>.
/// </remarks>
public static class StructureEvents
{
    public const int MaximumNear = 32;
    private const int RingSize = 256, MaximumKinds = 512, MaximumHits = 256;
    private const float LocalBuilderMetres = 30f;
    private static readonly StructureChange[] Ring = new StructureChange[RingSize];
    private static readonly Structure[] Created = new Structure[RingSize];
    private static readonly Dictionary<ushort, StructureKind> Kinds = new();
    private static readonly IntPtr[] Seen = new IntPtr[MaximumNear];
    private static readonly StructureInfo[] Near = new StructureInfo[MaximumNear];
    private static int _head, _count;
    private static long _overflow, _told;
    private static bool _registered, _installed, _failed, _logging;
    private static Il2CppSystem.Action<Structure> _created, _destroying;
    // A native array: a managed one given to the query is copied in, and the hits never come back to it.
    private static Il2CppReferenceArray<Collider> _hits;
    private static int _requestFrame = -10;
    private static PlayerKey _requestPlayer;
    private static int _npcScope, _npcFamily, _npcDepth, _vailDepth, _effigyDepth;
    // Structures a call of ours replaced through the game's own change (a palisade turned into a gate). The game's
    // database takes them down a frame or more later, outside the call; they are told as the call's then.
    private static readonly List<(IntPtr Structure, int Npc, int Family, int Frame)> Replaced = new();
    private const int ReplacedFrames = 300;
    // Structures made while muted, and so never told, gone included: a destroy the database runs later is skipped too.
    // Each is forgotten after a while, since a later structure can take its address.
    private static readonly Dictionary<IntPtr, int> Muted = new();
    private static int _muteDepth;
    private const double SlowNearMs = 2;
    private static long _slowNear;
    private static string _slowestNear;

    /// <summary>A structure was built or destroyed. Raised on the game thread, after the frame's game code.</summary>
    public static event Action<StructureChange> Changed;

    /// <summary>The world's structures have loaded and changes are told from now on; how many there were.</summary>
    public static event Action<int> Loaded;

    public static bool Watching => _registered;

    /// <summary>A structure by its key, if it stands.</summary>
    public static bool TryRead(StructureRef structure, out StructureInfo info)
    {
        info = default;
        if (!GameplayAuthority.IsAuthority || !GameRuntime.IsWorldLoaded || !structure.IsValid) return false;
        try { return TryFind(structure, out var found) && Describe(found, out info); }
        catch (Exception error)
        {
            GameplayRuntime.ReportHandler("structure read", error);
            return false;
        }
    }

    /// <summary>The nearest structure of a kind within a radius (Other matches any kind).</summary>
    public static bool TryFindAt(Vector3 place, float radius, StructureKind kind, out StructureInfo info)
    {
        info = default;
        var near = Near;
        var count = CopyNear(place, radius, near);
        var best = float.MaxValue;
        for (var i = 0; i < count; i++)
        {
            if (kind != StructureKind.Other && near[i].Kind != kind) continue;
            var metres = Vector3.DistanceSquared(near[i].Position, place);
            if (metres >= best) continue;
            best = metres;
            info = near[i];
        }
        return best < float.MaxValue;
    }

    /// <summary>Structures with a part within a radius, each once, at most <see cref="MaximumNear"/>.</summary>
    /// <remarks>Every log and element is a collider of its own: the first 256 colliders the physics query finds are
    /// read, which near a large base may leave out structures further in.</remarks>
    // Compiled optimized at once (under the loading screen, by the warm-up): left to the runtime's tiers, its loops were
    // compiled again in the middle of the tenth call, on the game thread, 5.5-6.3 ms in that one read every launch.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static int CopyNear(Vector3 at, float radius, Span<StructureInfo> into)
    {
        if (!GameplayAuthority.IsAuthority || !GameRuntime.IsWorldLoaded) return 0;
        try
        {
            using var capture = Timings.MeasureCapture("Building.Structures");
            var started = Stopwatch.GetTimestamp();
            var paused = GC.GetTotalPauseDuration();
            // A call into the game boxes what it returns on its heap, so its collections are counted only while a capture
            // runs, which is where the slow read's mark lands.
            var measuring = PerformanceCapture.Active;
            var collections = measuring ? Il2CppSystem.GC.CollectionCount(0) : -1;
            _hits ??= new Il2CppReferenceArray<Collider>(MaximumHits);
            var hits = Physics.OverlapSphereNonAlloc(new UnityEngine.Vector3(at.X, at.Y, at.Z), radius, _hits, global::Sons.Ai.Vail.VailActor.StructureLayerMask.value);
            var queried = Stopwatch.GetTimestamp();
            var written = 0;
            var limit = Math.Min(into.Length, MaximumNear);
            long finding = 0, reading = 0, slowest = 0;
            ulong cycles = 0, slowCycles = 0;
            var slowJit = TimeSpan.Zero;
            var slow = -1;
            var slowParts = LastParts;
            for (var i = 0; i < hits && written < limit; i++)
            {
                var before = Stopwatch.GetTimestamp();
                var structure = _hits[i] is { WasCollected: false } hit && hit ? hit.GetComponentInParent<Structure>() : null;
                var live = Live(structure);
                var found = Stopwatch.GetTimestamp();
                finding += found - before;
                if (!live) continue;
                ulong startCycles = 0, endCycles = 0;
                var startJit = measuring ? System.Runtime.JitInfo.GetCompilationTime(true) : TimeSpan.Zero;
                if (measuring) QueryThreadCycleTime(CurrentThread, out startCycles);
                // One structure's many colliders are read once.
                var pointer = structure.Pointer;
                var seen = false;
                for (var j = 0; j < written && !seen; j++) seen = Seen[j] == pointer;
                if (seen) continue;
                var described = Describe(structure, out var info);
                var read = Stopwatch.GetTimestamp() - found;
                if (measuring) QueryThreadCycleTime(CurrentThread, out endCycles);
                reading += read;
                cycles += endCycles - startCycles;
                if (!described) continue;
                if (read > slowest)
                {
                    (slowest, slow, slowParts, slowCycles) = (read, written, LastParts, endCycles - startCycles);
                    if (measuring) slowJit = System.Runtime.JitInfo.GetCompilationTime(true) - startJit;
                }
                Seen[written] = pointer;
                into[written++] = info;
            }
            var clearing = Stopwatch.GetTimestamp();
            for (var i = 0; i < hits; i++) _hits[i] = null;
            var took = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            LastNear = (took, Millis(queried - started), Millis(finding), Millis(reading), hits, written);
            if (took >= SlowNearMs)
            {
                // How busy this thread was in the slowest read against the other reads' pace: near 1 when it was working
                // (our code, or the game's collector marking on it), well under 1 when it was held off its core.
                var others = reading - slowest;
                var busy = others > 0 && cycles > slowCycles && slowest > 0
                    ? slowCycles / (double)slowest / ((cycles - slowCycles) / (double)others) : -1;
                NoteSlowNear(slow >= 0 ? into[slow] : default, Millis(slowest), slowParts, busy, slowJit.TotalMilliseconds, Millis(Stopwatch.GetTimestamp() - clearing),
                    (GC.GetTotalPauseDuration() - paused).TotalMilliseconds, collections < 0 ? -1 : Il2CppSystem.GC.CollectionCount(0) - collections);
            }
            return written;
        }
        catch (Exception error)
        {
            GameplayRuntime.ReportHandler("structures near", error);
            return 0;
        }
    }

    // The last read near a place, in milliseconds: all of it, the physics query, finding each collider's structure, and
    // the structures' reads; what it met.
    internal static (double Took, double Query, double Finding, double Reading, int Colliders, int Structures) LastNear { get; private set; }

    // A read over 2 ms is marked on the capture with what it met, for the one-off reads of 5 to 6 ms seen in sieges: the
    // query, the finding, the reads (the slowest by part), the hits let go of and the rest, and whether either collector
    // ran inside it (our runtime's pauses, the game's finished collections, counted only while a capture runs: -1 otherwise).
    private static void NoteSlowNear(in StructureInfo slowest, double slowestMs, ReadParts parts, double busy, double jitMs, double clearingMs,
        double pausedMs, int collections)
    {
        _slowNear++;
        var (took, query, finding, reading, colliders, structures) = LastNear;
        var described = parts.Check + parts.Position + parts.Health + parts.Top + parts.Name + parts.Completed + parts.Key;
        _slowestNear = Ms(took) + " ms: query " + Ms(query) + " ms, " + colliders + " collider(s) traced to their structures in " + Ms(finding) + " ms, "
            + structures + " structure(s) read in " + Ms(reading) + " ms, the hits let go of in " + Ms(clearingMs) + " ms, the rest "
            + Ms(took - query - finding - reading - clearingMs) + " ms; the slowest " + slowest.Kind
            + " " + slowest.Structure + " " + slowest.Element + " " + Ms(slowestMs) + " ms (alive " + Ms(Millis(parts.Check)) + ", position "
            + Ms(Millis(parts.Position)) + ", health " + Ms(Millis(parts.Health)) + ", top " + Ms(Millis(parts.Top)) + ", kind and element "
            + Ms(Millis(parts.Name)) + ", finished " + Ms(Millis(parts.Completed)) + ", key " + Ms(Millis(parts.Key)) + ", before the read "
            + Ms(slowestMs - Millis(described)) + "; the thread busy at " + (busy < 0 ? "?" : busy.ToString("0.00", CultureInfo.InvariantCulture))
            + " of the other reads' pace, " + Ms(jitMs) + " ms of it compiling code); our collector paused " + Ms(pausedMs) + " ms, "
            + (collections < 0 ? "the game's collections not counted (no capture)" : "the game's collected " + collections + " time(s)");
        PerformanceCapture.Mark("structures-near-slow", _slowestNear);
    }

    private static double Millis(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

    private static string Ms(double ms) => ms.ToString("0.00", CultureInfo.InvariantCulture);

    /// <summary>The keys of every standing structure of one type, added to a set: one pass over the game's list of it.</summary>
    public static int CopyKeys(ushort typeId, HashSet<StructureRef> into)
    {
        if (!GameplayAuthority.IsAuthority || !GameRuntime.IsWorldLoaded || into == null) return 0;
        try
        {
            using var capture = Timings.MeasureCapture("Building.Structures");
            var database = RuntimeStructureDatabase._instance;
            var lists = Live(database) ? database._structureLists : null;
            if (lists is null || lists.WasCollected || typeId >= lists.Length) return 0;
            var list = lists[typeId];
            if (list is null || list.WasCollected) return 0;
            var added = 0;
            for (var i = 0; i < list.Count; i++)
                if (list[i] is { } structure && Live(structure) && into.Add(new StructureRef(typeId, structure.InstanceID))) added++;
            return added;
        }
        catch (Exception error)
        {
            GameplayRuntime.ReportHandler("structure keys", error);
            return 0;
        }
    }

    /// <summary>The kind of a live structure, as the changes name it.</summary>
    public static StructureKind KindOf(Structure structure) => Live(structure) ? Kind(structure) : StructureKind.Other;

    internal static StructureRef RefOf(Structure structure) => Live(structure) ? new StructureRef(structure.TypeID, structure.InstanceID) : default;

    internal static bool TryFind(StructureRef key, out Structure structure)
    {
        structure = null;
        var database = RuntimeStructureDatabase._instance;
        var lists = Live(database) ? database._structureLists : null;
        if (lists is null || lists.WasCollected || key.TypeId >= lists.Length) return false;
        var list = lists[key.TypeId];
        if (list is null || list.WasCollected) return false;
        for (var i = 0; i < list.Count; i++)
        {
            var candidate = list[i];
            if (!Live(candidate) || candidate.InstanceID != key.InstanceId) continue;
            structure = candidate;
            return true;
        }
        return false;
    }

    internal static bool Describe(Structure structure, out StructureInfo info)
    {
        info = default;
        var entered = Stopwatch.GetTimestamp();
        if (!Live(structure)) return false;
        var started = Stopwatch.GetTimestamp();
        var position = structure.transform.position;
        var placed = Stopwatch.GetTimestamp();
        var health = HealthOf(structure);
        var weighed = Stopwatch.GetTimestamp();
        float top;
        try { top = structure.CalcTopHeight(); }
        catch (Exception) { top = position.y; }
        var topped = Stopwatch.GetTimestamp();
        var kind = Kind(structure);
        var element = ElementName(structure);
        var named = Stopwatch.GetTimestamp();
        var completed = structure.IsCompleted();
        var finished = Stopwatch.GetTimestamp();
        info = new StructureInfo(RefOf(structure), kind, element, Copy(position), top, position.y, health, completed);
        LastParts = new ReadParts(started - entered, placed - started, weighed - placed, topped - weighed, named - topped, finished - named,
            Stopwatch.GetTimestamp() - finished);
        return true;
    }

    // One read's parts in stopwatch ticks, for the slow read's mark: whether it is alive, where it stands, its health, its
    // top, its kind and element, whether it is finished, and its key.
    private readonly record struct ReadParts(long Check, long Position, long Health, long Top, long Name, long Completed, long Key);

    private static ReadParts LastParts;

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryThreadCycleTime(IntPtr thread, out ulong cycles);

    // GetCurrentThread's pseudo handle.
    private static readonly IntPtr CurrentThread = new(-2);

    // 0 to 1, as the game's destruction keeps it; 0 for one gone. The game keeps health only for a structure damaged in
    // this session: for any other its TryGetStructureHealth works one out on every call, walking every element, and
    // throws it away. That counts each element the structure lacks against it (its CalcMaxElements less the children of
    // its element root), so only one with elements missing, unfinished or broken before the last load, is worked out.
    internal static float HealthOf(Structure structure)
    {
        if (!Live(structure)) return 0;
        var manager = StructureDestructionManager._instance;
        var kept = Live(manager) ? manager._structureHealth : null;
        if (kept is not null && !kept.WasCollected && kept.TryGetValue(structure, out var entry) && entry is not null)
        {
            var max = entry._MaxHealth_k__BackingField;
            return max > 0 ? Math.Clamp(entry._Health_k__BackingField / max, 0, 1) : 1f;
        }
        var elements = structure.ElementRoot;
        if (Live(elements) && elements.childCount >= structure.CalcMaxElements()) return 1f;
        return StructureDestructionManager.TryGetStructureHealth(structure, out var now, out var most) && most > 0 ? Math.Clamp(now / most, 0, 1) : 1f;
    }

    // NpcBuild opens this around its calls, so what they create or destroy is told as that NPC's.
    internal static Scope Npc(int npcId, int familyId)
    {
        _npcDepth++;
        (_npcScope, _npcFamily) = (npcId, familyId);
        return default;
    }

    // The game's NPC build calls: a cannibal's effigy, or Kelvin's fire, shelter or wall. Harmony brackets them.
    internal static void EnterVail(bool effigy)
    {
        _vailDepth++;
        if (effigy) _effigyDepth++;
    }

    internal static void LeaveVail(bool effigy)
    {
        if (_vailDepth > 0) _vailDepth--;
        if (effigy && _effigyDepth > 0) _effigyDepth--;
    }

    // Inside an NPC scope: the structure the game is about to replace is told as that NPC's when it goes.
    internal static void Replacing(Structure structure) => Replaced.Add((structure.Pointer, _npcScope, _npcFamily, Time.frameCount));

    // NpcBuild's warm-up opens this around its steps: what they make is never told, nor its end.
    internal static MuteScope Mute()
    {
        _muteDepth++;
        return default;
    }

    internal readonly struct MuteScope : IDisposable
    {
        public void Dispose()
        {
            if (_muteDepth > 0) _muteDepth--;
        }
    }

    // A structure nothing is told of from now on, also when the game's callbacks were not yet taken as it was made.
    internal static void Unheard(Structure structure)
    {
        if (Live(structure)) Muted[structure.Pointer] = Time.frameCount;
    }

    private static void ForgetUnheard()
    {
        List<IntPtr> old = null;
        foreach (var (structure, frame) in Muted)
            if (Time.frameCount - frame > ReplacedFrames) (old ??= new List<IntPtr>()).Add(structure);
        if (old != null) foreach (var structure in old) Muted.Remove(structure);
    }

    private static bool TakeReplaced(IntPtr structure, out int npc, out int family)
    {
        (npc, family) = (0, 0);
        var found = false;
        for (var i = Replaced.Count - 1; i >= 0; i--)
        {
            var replaced = Replaced[i];
            if (!found && replaced.Structure == structure) (npc, family, found) = (replaced.Npc, replaced.Family, true);
            else if (Time.frameCount - replaced.Frame <= ReplacedFrames) continue;
            Replaced.RemoveAt(i);
        }
        return found;
    }

    internal readonly struct Scope : IDisposable
    {
        public void Dispose()
        {
            if (_npcDepth > 0 && --_npcDepth == 0) _npcScope = _npcFamily = 0;
        }
    }

    internal static void Install(HarmonyLib.Harmony harmony, Action<string> warning)
    {
        if (_installed) return;
        _installed = true;
        try
        {
            foreach (var name in new[] { "BuildEffigy", "StartDefensiveWall", "BuildFire", "BuildTarp" })
            {
                var target = AccessTools.Method(typeof(ConstructionVailActions), "Sons_Ai_Vail_IConstructionVailActions_" + name)
                    ?? throw new MissingMethodException(nameof(ConstructionVailActions), name);
                harmony.Patch(target, prefix: new HarmonyMethod(typeof(StructureEvents), nameof(BeforeVail)),
                    finalizer: new HarmonyMethod(typeof(StructureEvents), nameof(AfterVail)));
            }
        }
        catch (Exception error)
        {
            warning?.Invoke("Structures the game's NPC build calls make are told with no builder: " + error.Message);
        }
        ServerFreeForm.Receiving += OnRequest;
    }

    // Every frame from the NPC runtime: takes or gives back the game's callbacks, then tells what the ring holds.
    internal static void Tick()
    {
        if (_failed) return;
        var live = GameplayAuthority.IsAuthority && GameRuntime.IsWorldLoaded && !GameplayFeeders.Restoring;
        try
        {
            if (live && !_registered && !RuntimeStructureDatabase.IsLoadingSave && Live(RuntimeStructureDatabase._instance)) Register();
            else if (!live && _registered) Unregister();
        }
        catch (Exception error)
        {
            _failed = true;
            RuntimeEntryPoint.LogSource?.LogWarning("Structure changes are not told until the game restarts: " + error.Message);
            try { Unregister(); }
            catch (Exception) { }
            return;
        }
        if (Muted.Count > 0) ForgetUnheard();
        if (_count == 0) return;
        using var capture = Timings.MeasureCapture("Building.Structures");
        var handlers = Changed;
        while (_count > 0)
        {
            var slot = (_head - _count + RingSize) % RingSize;
            var change = Ring[slot];
            var created = Created[slot];
            Created[slot] = null;
            _count--;
            if (created is not null)
            {
                // Gone again within the frame: its destruction is the change that counts.
                if (!Live(created)) continue;
                change = change with
                {
                    Structure = RefOf(created), Kind = Kind(created), Element = ElementName(created), Position = Copy(created.transform.position)
                };
            }
            Recent[_recentCount++ % Recent.Length] = change;
            if (handlers == null) continue;
            _told++;
            foreach (var handler in handlers.GetInvocationList())
            {
                try { ((Action<StructureChange>)handler)(change); }
                catch (Exception error) { GameplayRuntime.ReportHandler("structure change", error); }
            }
        }
    }

    // The console's own listener, so changes are kept and logged while nothing else listens.
    internal static void Log(bool on)
    {
        if (on && !_logging) Changed += Logged;
        else if (!on && _logging) Changed -= Logged;
        _logging = on;
    }

    private static void Logged(StructureChange change)
        => RuntimeEntryPoint.LogSource?.LogInfo("[Structures] " + (change.Destroyed ? "destroyed " : "created ") + change.Kind + " " + change.Structure + " "
            + change.Element + " at " + At(change.Position) + " by " + Who(change));

    internal static void Describe(List<string> lines, int last)
    {
        lines.Add("structures: " + (_failed ? "stopped after a fault" : _registered ? "watched" : "not watched (no world, or still loading)")
            + (_logging ? ", logged" : Changed == null ? ", nobody listens (ai.structures log)" : "")
            + ", " + _told + " change(s) told, " + _overflow + " lost to a full ring, " + Kinds.Count + " kind(s) known");
        var (took, query, finding, reading, colliders, structures) = LastNear;
        lines.Add("  reads near a place: the last " + Ms(took) + " ms (query " + Ms(query) + " ms, " + colliders + " collider(s) traced in " + Ms(finding) + " ms, "
            + structures + " structure(s) read in " + Ms(reading) + " ms); " + _slowNear + " over 2 ms" + (_slowestNear != null ? ", the last " + _slowestNear : ""));
        var start = Math.Max(0, _recentCount - Math.Clamp(last, 1, Recent.Length));
        for (var i = start; i < _recentCount; i++)
        {
            var c = Recent[i % Recent.Length];
            lines.Add("  " + (c.Destroyed ? "destroyed " : "created ") + c.Kind + " " + c.Structure + " " + c.Element + " at " + At(c.Position)
                + " by " + Who(c));
        }
    }

    internal static string Who(in StructureChange change) => change.Origin switch
    {
        StructureOrigin.Npc => change.NpcId != 0 ? "npc " + change.NpcId + " (family " + change.FamilyId + ")" : "npc",
        StructureOrigin.Companion => "companion",
        StructureOrigin.Player => "player " + change.Player + (change.Guess ? " (nearest player, a guess)" : ""),
        _ => "unknown"
    };

    // The structure types a change's kind and a read are told by, bound on the loading screen: the first of each in play
    // would bind it in that frame.
    internal static void WarmTypes()
        => Warmup.Touch(typeof(DecorationStructure), typeof(EffigyStructure), typeof(DefensiveWallGateStructure), typeof(DoorStructure),
            typeof(StairsStructure), typeof(FloorStructure), typeof(WalkwayStructure), typeof(LadderStructure), typeof(BridgeFloorStructure),
            typeof(BridgeRopeStructure), typeof(FenceStructure), typeof(FencePostStructure), typeof(DefenseStructure), typeof(FireStructure),
            typeof(TarpStructure), typeof(PresetTarpStructure), typeof(RaftStructure), typeof(StructureDestructionManager));

    internal static void Reset()
    {
        if (_registered)
            try { Unregister(); }
            catch (Exception) { }
        _count = 0;
        Kinds.Clear();
        Replaced.Clear();
        Muted.Clear();
    }

    private static readonly StructureChange[] Recent = new StructureChange[32];
    private static int _recentCount;

    private static void Register()
    {
        _created ??= new Action<Structure>(OnCreated);
        _destroying ??= new Action<Structure>(OnDestroying);
        RuntimeStructureDatabase.RegisterStructureCreatedAction(_created);
        RuntimeStructureDatabase.RegisterOnDestroyingStructureAction(_destroying);
        _registered = true;
        var count = 0;
        var lists = RuntimeStructureDatabase._instance._structureLists;
        if (lists is not null && !lists.WasCollected)
            for (var i = 0; i < lists.Length; i++)
                if (lists[i] is { WasCollected: false } list) count += list.Count;
        RuntimeEntryPoint.LogSource?.LogInfo("[Structures] " + count + " structure(s) came with the save; changes are told from now on.");
        var loaded = Loaded;
        if (loaded == null) return;
        foreach (var handler in loaded.GetInvocationList())
        {
            try { ((Action<int>)handler)(count); }
            catch (Exception error) { GameplayRuntime.ReportHandler("structures loaded", error); }
        }
    }

    private static void Unregister()
    {
        _registered = false;
        _count = 0;
        Array.Clear(Created);
        RuntimeStructureDatabase.UnregisterStructureCreatedAction(_created);
        RuntimeStructureDatabase.UnregisterOnDestroyingStructureAction(_destroying);
    }

    private static void BeforeVail() => EnterVail(false);

    private static Exception AfterVail(Exception __exception)
    {
        LeaveVail(false);
        return __exception;
    }

    // A joined player's placement is handled synchronously right after this, so what is created in the next frames is theirs.
    private static void OnRequest(FreeFormRequest request)
    {
        if (request?.RegisteredSteamId is not { } steam || steam == 0) return;
        _requestFrame = Time.frameCount;
        _requestPlayer = new PlayerKey(steam);
    }

    private static void OnCreated(Structure structure) => Record(structure, false);

    private static void OnDestroying(Structure structure) => Record(structure, true);

    private static void Record(Structure structure, bool destroyed)
    {
        if (Changed == null || !_registered) return;
        try
        {
            if (!Live(structure) || GameplayFeeders.Restoring) return;
            if (_muteDepth > 0)
            {
                Unheard(structure);
                return;
            }
            if (Muted.Count > 0 && Muted.ContainsKey(structure.Pointer)) return;
            var position = Copy(structure.transform.position);
            var origin = StructureOrigin.Unknown;
            var player = default(PlayerKey);
            int npc = 0, family = 0;
            var guess = false;
            if (_npcDepth > 0) (origin, npc, family) = (StructureOrigin.Npc, _npcScope, _npcFamily);
            else if (destroyed && Replaced.Count > 0 && TakeReplaced(structure.Pointer, out npc, out family)) origin = StructureOrigin.Npc;
            else if (_vailDepth > 0) origin = _effigyDepth > 0 ? StructureOrigin.Npc : StructureOrigin.Companion;
            else if (destroyed)
            {
                if (Nearest(position, NpcVillages.BlameMetres, out player)) (origin, guess) = (StructureOrigin.Player, true);
            }
            else if (Time.frameCount - _requestFrame <= 2) (origin, player) = (StructureOrigin.Player, _requestPlayer);
            else if (!GameplayAuthority.IsDedicated && GameplayAuthority.TryGetLocalKey(out var local)
                     && Nearest(position, LocalBuilderMetres, out var near) && near == local) (origin, player) = (StructureOrigin.Player, local);
            var change = new StructureChange(destroyed ? RefOf(structure) : default, structure.gameObject.GetInstanceID(),
                destroyed ? Kind(structure) : StructureKind.Other, destroyed ? ElementName(structure) : null, position, destroyed, origin, player, npc, family, guess);
            if (_count == RingSize) { _overflow++; _count--; }
            Ring[_head] = change;
            Created[_head] = destroyed ? null : structure;
            _head = (_head + 1) % RingSize;
            _count++;
        }
        catch (Exception error) { GameplayRuntime.ReportHandler("structure callback", error); }
    }

    private static bool Nearest(Vector3 at, float within, out PlayerKey player)
    {
        player = default;
        var now = Time.unscaledTime;
        if (now - AiPlayers.RefreshedAt > 1f || now < AiPlayers.RefreshedAt) AiPlayers.Refresh();
        var best = within * within;
        foreach (var candidate in AiPlayers.All)
        {
            var metres = Vector3.DistanceSquared(Copy(candidate.Position), at);
            if (metres > best) continue;
            best = metres;
            player = candidate.Key;
        }
        return player.IsValid;
    }

    // One cast cascade per structure type; decorations are told apart by their element.
    private static StructureKind Kind(Structure structure)
    {
        var type = structure.TypeID;
        if (Kinds.TryGetValue(type, out var kind)) return kind;
        if (structure.TryCast<DecorationStructure>() != null || structure.TryCast<EffigyStructure>() != null)
        {
            var element = ElementName(structure);
            return element.StartsWith("CannibalEffigy", StringComparison.Ordinal) || element.StartsWith("CannibalTotem", StringComparison.Ordinal)
                || structure.TryCast<EffigyStructure>() != null ? StructureKind.Effigy : StructureKind.Other;
        }
        kind = structure.TryCast<WallStructure>() != null ? StructureKind.Wall
            : structure.TryCast<DefensiveWallGateStructure>() != null ? StructureKind.Gate
            : structure.TryCast<DefensiveWallStructure>() != null ? StructureKind.Palisade
            : structure.TryCast<DoorStructure>() != null ? StructureKind.Door
            : structure.TryCast<StairsStructure>() != null ? StructureKind.Stairs
            : structure.TryCast<FloorStructure>() != null || structure.TryCast<WalkwayStructure>() != null ? StructureKind.Floor
            : structure.TryCast<LadderStructure>() != null ? StructureKind.Ladder
            : structure.TryCast<BridgeFloorStructure>() != null || structure.TryCast<BridgeRopeStructure>() != null ? StructureKind.Bridge
            : structure.TryCast<FenceStructure>() != null || structure.TryCast<FencePostStructure>() != null ? StructureKind.Fence
            : structure.TryCast<DefenseStructure>() != null ? StructureKind.Spikes
            : structure.TryCast<FireStructure>() != null ? StructureKind.Fire
            : structure.TryCast<TarpStructure>() != null || structure.TryCast<PresetTarpStructure>() != null ? StructureKind.Shelter
            : structure.TryCast<RaftStructure>() != null ? StructureKind.Raft
            : StructureKind.Other;
        if (Kinds.Count < MaximumKinds) Kinds[type] = kind;
        return kind;
    }

    private static string ElementName(Structure structure)
    {
        // A gate keeps its posts under an element root, so a child is no promise of an element.
        var element = structure.CountElements() > 0 ? structure.GetFirstElement() : null;
        var name = Live(element) ? element.gameObject.name : structure.gameObject.name;
        var clone = name.IndexOf("(Clone)", StringComparison.Ordinal);
        return clone > 0 ? name.Substring(0, clone).TrimEnd() : name;
    }

    private static string At(Vector3 p) => "(" + p.X.ToString("0", CultureInfo.InvariantCulture) + ", " + p.Y.ToString("0", CultureInfo.InvariantCulture)
        + ", " + p.Z.ToString("0", CultureInfo.InvariantCulture) + ")";

    private static Vector3 Copy(UnityEngine.Vector3 value) => new(value.x, value.y, value.z);

    private static bool Live(UnityEngine.Object value) => value is not null && !value.WasCollected && value;
}
