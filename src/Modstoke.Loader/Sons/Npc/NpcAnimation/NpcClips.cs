// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using HarmonyLib;
using Modstoke.Loader;
using Modstoke.Sons.Gameplay;
using RedLoader;
using global::Sons.Ai.Vail;
using UnityEngine;

namespace Modstoke.Sons.Npc;

/// <summary>Clips a mod brings for the game's NPC rigs, played in a state the rig's controller already has.</summary>
/// <remarks>
/// The rigs are Generic: a clip binds by transform path and must be made on that rig's skeleton. The game's replicator
/// sends clients the transitions the server's animator takes, never a clip, so a machine that has the clip plays it in
/// that state and one that lacks it, a vanilla client among them, plays the state's own clip. Pick a state whose own
/// clip is a fair stand-in, or one the game never plays, and start it on the server by its parameter. The clips go onto
/// an animator by an override controller, one per controller of the game's and set of clips, made and first worn while
/// the world loads for every NPC type it can spawn. Each animator is handed its override as its actor wakes on the
/// authority or its copy attaches on a client, a few a frame; the animator keeps its state.
/// Clips come in sets. Every NPC wears the default set; a named set, on top of the default, only the NPCs the authority
/// puts in it (<see cref="TryWear"/>), so a slot the game's own AI also plays keeps its own clip on everyone else. The
/// authority tells Modstoke clients which NPC wears which set by the NPC's network entity, in one world value
/// (<c>modstoke/npc.clips</c>), at join and within half a second of a change; a client without that set shows the
/// default. Game thread.
/// </remarks>
public static class NpcClips
{
    // A hand-over costs 0.3 to 0.5 ms, so a village waking at once is spread over frames.
    private const double HandOverMs = 0.6;
    private const float PublishSeconds = 0.5f;
    private const int CopiesKept = 512;
    // Each set's clips by the game clip they replace; the default set is "".
    private static readonly Dictionary<string, Dictionary<string, AnimationClip>> Sets = new(StringComparer.Ordinal);
    private static readonly Dictionary<(IntPtr Controller, string Set), AnimatorOverrideController> Overrides = new();
    // Every override made, with the game's controller under it and its set.
    private static readonly Dictionary<IntPtr, (RuntimeAnimatorController Native, string Set)> Ours = new();
    private static readonly Queue<(Animator Animator, string Set)> Waiting = new();
    // Animators put back in the default set while awake, still wearing the set's override until they sleep.
    private static readonly Dictionary<IntPtr, Animator> Unworn = new();
    private static readonly List<IntPtr> Asleep = new();
    // The authority's NPCs in a named set by their durable id, kept offscreen and back until they die or the world ends.
    private static readonly Dictionary<int, string> Worn = new();
    // A client's: the sets the server sent by entity, and each NPC copy's replicator by its entity.
    private static readonly Dictionary<ulong, string> Received = new();
    private static readonly Dictionary<ulong, CoopMecanimReplicator> Copies = new();
    private static readonly List<Wearer> Wearers = new();
    private static readonly List<ulong> Stale = new();
    private static NetStateKey<Wearer[]> _key;
    private static Wearer[] _sent = Array.Empty<Wearer>();
    private static float _nextPublish;
    private static int _applied, _builtAtLoad, _builtInPlay;
    private static double _loadMs, _worstBuildMs, _worstHandOverMs;
    private static bool _hooked;

    private readonly record struct Wearer(ulong Entity, string Set);

    /// <summary>
    /// Plays the clip named <paramref name="clip"/>, from a bundle beside the mod's assembly, wherever a rig's controller
    /// plays its own <paramref name="nativeClip"/>, on every NPC.
    /// </summary>
    /// <remarks>Call it while the mod starts: an animator given the clips before a later call keeps the earlier set.</remarks>
    public static bool TryReplace(Assembly owner, string bundleFile, string clip, string nativeClip, out string problem)
        => TryReplace(owner, bundleFile, clip, nativeClip, null, out problem);

    /// <summary>As the other form, in the named <paramref name="set"/>: only on the NPCs put in it. Null is the default set.</summary>
    /// <remarks>
    /// A set name is 1-64 lowercase letters, digits, '.', '_' or '-', and goes on the wire: start it with the mod's own
    /// name. Register the same sets on the server and on clients.
    /// </remarks>
    public static bool TryReplace(Assembly owner, string bundleFile, string clip, string nativeClip, string set, out string problem)
    {
        set ??= "";
        if (set.Length > 0 && !GameplayNet.ValidId(set))
        {
            problem = "a set name is 1-64 lowercase letters, digits, '.', '_' or '-', not " + set + ".";
            return false;
        }
        if (!ItemArt.TryLoadBundle(owner, bundleFile, out var bundle, out problem)) return false;
        var loaded = ItemArt.Load<AnimationClip>(bundle, clip);
        if (loaded == null)
        {
            problem = bundleFile + " has no clip named " + clip + ".";
            return false;
        }
        if (!Sets.TryGetValue(set, out var swaps)) Sets[set] = swaps = new Dictionary<string, AnimationClip>(StringComparer.Ordinal);
        swaps[nativeClip] = loaded;
        Overrides.Clear();
        Hook();
        return true;
    }

    /// <summary>Puts an NPC in a named set of clips, or back in the default with null (authority).</summary>
    /// <remarks>
    /// It keeps the set while it goes offscreen and back, until it dies, the world ends or another call changes it. Its
    /// animator here is handed the set within frames and Modstoke clients within half a second. A body put back in the
    /// default keeps the set's clips until its actor sleeps in its pool, since the game's own controller back costs an
    /// awake animator a whole rebuild; a living NPC gets it back at once, as a set's slots are states the game plays too.
    /// False off the authority, for a set no mod registered here, and for an NPC that is not a full actor now.
    /// </remarks>
    public static bool TryWear(int npc, string set)
    {
        set ??= "";
        if (!GameplayAuthority.IsAuthority || set.Length > 0 && !Sets.ContainsKey(set)) return false;
        var actor = NpcDirectory.FindActor(npc);
        var animator = actor == null ? null : actor._animator;
        if (animator is null || animator.WasCollected || !animator) return false;
        if (set.Length == 0) Worn.Remove(npc);
        else Worn[npc] = set;
        _nextPublish = 0;
        // The rebuild costs 1.8 to 5.9 ms as a felling ends and 1.8 on a body (against 0.5 for a set going on); a body
        // plays none of the game's states, and asleep the swap took 0.01 ms.
        if (set.Length == 0 && actor.IsDead() && animator.runtimeAnimatorController is { WasCollected: false } controller && controller
            && Ours.ContainsKey(controller.Pointer))
        {
            Unworn[animator.Pointer] = animator;
            return true;
        }
        Unworn.Remove(animator.Pointer);
        Waiting.Enqueue((animator, set));
        return true;
    }

    // The set an NPC here should wear: the authority's own record by its id, a client's from the server by its entity.
    internal static string SetOf(int npc, ulong entity) => GameplayAuthority.IsAuthority ? Worn.GetValueOrDefault(npc, "") : Received.GetValueOrDefault(entity, "");

    /// <summary>Gives an animator its controller's override for the set, or its own controller back when the set replaces none of its clips.</summary>
    internal static bool TryApply(Animator animator, string set, out string note)
    {
        var controller = animator.runtimeAnimatorController;
        if (controller is null || controller.WasCollected || !controller)
        {
            note = "no controller";
            return false;
        }
        if (!Sets.ContainsKey(set)) set = "";
        var native = controller;
        if (Ours.TryGetValue(controller.Pointer, out var worn))
        {
            if (worn.Set == set)
            {
                note = "has " + Named(set) + " already";
                return true;
            }
            native = worn.Native;
        }
        var started = Stopwatch.GetTimestamp();
        AnimatorOverrideController swapped = null;
        if (Sets.ContainsKey(set) && !Overrides.TryGetValue((native.Pointer, set), out swapped))
        {
            Overrides[(native.Pointer, set)] = swapped = Build(native, set);
            var buildMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            _worstBuildMs = Math.Max(_worstBuildMs, buildMs);
            if (swapped != null) _builtInPlay++;
            RuntimeEntryPoint.LogSource?.LogInfo("[Npc] " + native.name + " read for the clips of " + Named(set) + " in play in " + Ms(buildMs) + " ms ("
                + (swapped != null ? "an override made" : "none of its clips") + "); no NPC type of this world's pools named it");
            started = Stopwatch.GetTimestamp();
        }
        if (swapped == null && native.Pointer == controller.Pointer)
        {
            note = "nothing of " + Named(set) + " to wear";
            return false;
        }
        Unworn.Remove(animator.Pointer);
        animator.runtimeAnimatorController = swapped != null ? swapped : native;
        var ms = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        _applied++;
        _worstHandOverMs = Math.Max(_worstHandOverMs, ms);
        note = (swapped != null ? swapped.name : native.name + ", its own again,") + " in " + Ms(ms) + " ms";
        return true;
    }

    // One override controller for every animator on that controller of the game's wearing that set: the default set's
    // clips, then the set's own over them.
    private static AnimatorOverrideController Build(RuntimeAnimatorController controller, string set)
    {
        Sets.TryGetValue("", out var shared);
        var own = set.Length > 0 ? Sets[set] : null;
        AnimatorOverrideController swapped = null;
        var clips = controller.animationClips;
        for (var i = 0; i < clips.Length; i++)
        {
            var native = clips[i];
            if (native is null) continue;
            var name = native.name;
            if ((own == null || !own.TryGetValue(name, out var clip)) && (shared == null || !shared.TryGetValue(name, out clip))) continue;
            swapped ??= new AnimatorOverrideController(controller) { name = controller.name + (set.Length == 0 ? " (Modstoke)" : " (Modstoke " + set + ")") };
            swapped[native] = clip;
        }
        if (swapped == null) return null;
        swapped.hideFlags |= HideFlags.DontUnloadUnusedAsset;
        Ours[swapped.Pointer] = (controller, set);
        return swapped;
    }

    // Put in by the first clips a mod brings, so a game without them runs none of it.
    private static void Hook()
    {
        if (_hooked) return;
        _hooked = true;
        try
        {
            var harmony = new HarmonyLib.Harmony(RuntimeEntryPoint.PluginGuid + ".sons-npc-clips");
            harmony.Patch(AccessTools.Method(typeof(VailWorldSimulation), nameof(VailWorldSimulation.Start))
                    ?? throw new MissingMethodException(nameof(VailWorldSimulation), nameof(VailWorldSimulation.Start)),
                postfix: new HarmonyMethod(typeof(NpcClips), nameof(AfterWorldStart)));
            harmony.Patch(AccessTools.Method(typeof(CoopMecanimReplicator), nameof(CoopMecanimReplicator.Attached))
                    ?? throw new MissingMethodException(nameof(CoopMecanimReplicator), nameof(CoopMecanimReplicator.Attached)),
                postfix: new HarmonyMethod(typeof(NpcClips), nameof(AfterAttached)));
        }
        catch (Exception error)
        {
            RuntimeEntryPoint.LogSource?.LogWarning("NPC clips are not made while worlds load nor given to clients' NPCs: " + error.Message);
        }
        _key = NetState.Register(GameplayNet.LoaderModule, "npc.clips", NetScope.World, new WearersCodec());
        _key.Changed += OnReceived;
        NpcDirectory.Activated += OnActivated;
        NpcDirectory.Died += death => Worn.Remove(death.Id);
        GlobalEvents.OnUpdate.Subscribe(Tick);
    }

    // While the world loads, before any NPC wakes: an override for every NPC type the world's pools can spawn and every
    // set. A joined client's NPCs run the network copy of each controller, which their replicator puts on as they wake.
    private static void AfterWorldStart(VailWorldSimulation __instance)
    {
        if (__instance is null || __instance.WasCollected) return;
        try
        {
            using var timing = Timings.MeasureCapture("Npc.Clips.Load");
            var started = Stopwatch.GetTimestamp();
            Worn.Clear();
            Unworn.Clear();
            _sent = Array.Empty<Wearer>();
            // A client may hear the server's sets before its world starts.
            Received.Clear();
            if (!GameplayAuthority.IsAuthority && _key.TryGet(out var heard))
                foreach (var wearer in heard) Received[wearer.Entity] = wearer.Set;
            var pools = __instance._actorPools;
            var byType = pools is null || pools.WasCollected || !pools ? null : pools._poolsByType;
            if (byType is null || byType.WasCollected) return;
            var client = BoltNetwork.isRunning && BoltNetwork.isClient;
            var made = new List<AnimatorOverrideController>();
            var read = new HashSet<IntPtr>();
            for (var i = 0; i < byType.Count; i++)
            {
                var prefab = byType[i]?.prefab;
                if (prefab is null || prefab.WasCollected || !prefab) continue;
                var replicator = prefab.GetComponentInChildren<CoopMecanimReplicator>(true);
                var animator = replicator is { WasCollected: false } && replicator ? replicator._targetAnimator : prefab._animator;
                var controller = client ? replicator?._targetAnimatorController : animator is { WasCollected: false } && animator ? animator.runtimeAnimatorController : null;
                if (controller is null || controller.WasCollected || !controller || !read.Add(controller.Pointer)) continue;
                foreach (var set in Sets.Keys)
                {
                    if (Overrides.ContainsKey((controller.Pointer, set))) continue;
                    var one = Stopwatch.GetTimestamp();
                    var swapped = Overrides[(controller.Pointer, set)] = Build(controller, set);
                    _worstBuildMs = Math.Max(_worstBuildMs, Stopwatch.GetElapsedTime(one).TotalMilliseconds);
                    if (swapped != null) made.Add(swapped);
                }
            }
            _builtAtLoad += made.Count;
            // The first animator to wear an override sets up its bindings (2.3 ms for the male rig's in play), so a stand-in
            // wears each one now; and the hand-overs' code and wrappers are made ready, so the first NPC to wake pays for
            // its own binding alone.
            var worn = Stopwatch.GetTimestamp();
            if (made.Count > 0)
            {
                var stand = new GameObject("Modstoke NPC clips");
                var wearer = stand.AddComponent<Animator>();
                foreach (var swapped in made) wearer.runtimeAnimatorController = swapped;
                UnityEngine.Object.Destroy(stand);
            }
            var wornMs = Stopwatch.GetElapsedTime(worn).TotalMilliseconds;
            Warmup.Prepare(typeof(NpcClips), typeof(WearersCodec));
            Warmup.Touch(typeof(CoopMecanimReplicator), typeof(AnimatorOverrideController), typeof(BoltEntity));
            _loadMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            RuntimeEntryPoint.LogSource?.LogInfo("[Npc] clips: " + read.Count + " controller(s) read while the world loads, " + made.Count + " override(s) for "
                + Sets.Count + " set(s) made and worn in " + Ms(_loadMs) + " ms, the wearing " + Ms(wornMs) + " ms (" + (client ? "network copies" : "the AI's own") + ")");
        }
        catch (Exception error) { GameplayRuntime.ReportHandler("npc clips at load", error); }
    }

    // A client's NPC copy, new or taken from the pool for another NPC. The authority's own are handed theirs as they wake.
    private static void AfterAttached(CoopMecanimReplicator __instance)
    {
        if (__instance is null || __instance.WasCollected || __instance._isPlayer || GameplayAuthority.IsAuthority) return;
        var animator = __instance._targetAnimator;
        var entity = __instance.entity;
        if (animator is null || animator.WasCollected || !animator || entity is null || entity.WasCollected || !entity) return;
        var id = entity.networkId.PackedValue;
        if (Copies.Count >= CopiesKept) Prune();
        Copies[id] = __instance;
        Waiting.Enqueue((animator, Received.GetValueOrDefault(id, "")));
    }

    private static void OnActivated(NpcInfo npc)
    {
        var actor = NpcDirectory.FindActor(npc.Id);
        var animator = actor == null ? null : actor._animator;
        if (animator is { WasCollected: false } && animator) Waiting.Enqueue((animator, Worn.GetValueOrDefault(npc.Id, "")));
    }

    // On a client: the server's sets changed, so each copy whose set did is handed its new one.
    private static void OnReceived(Wearer[] wearers)
    {
        if (GameplayAuthority.IsAuthority) return;
        var before = new Dictionary<ulong, string>(Received);
        Received.Clear();
        foreach (var wearer in wearers) Received[wearer.Entity] = wearer.Set;
        foreach (var (entity, set) in Received)
            if (!before.Remove(entity, out var was) || was != set) HandTo(entity, set);
        foreach (var entity in before.Keys) HandTo(entity, "");
    }

    private static void HandTo(ulong entity, string set)
    {
        if (!Copies.TryGetValue(entity, out var replicator)) return;
        if (Carries(replicator, entity)) Waiting.Enqueue((replicator._targetAnimator, set));
        else Copies.Remove(entity);
    }

    private static bool Carries(CoopMecanimReplicator replicator, ulong entity)
    {
        if (replicator is null || replicator.WasCollected || !replicator) return false;
        var animator = replicator._targetAnimator;
        var copy = replicator.entity;
        return animator is { WasCollected: false } && animator && copy is { WasCollected: false } && copy && copy.isAttached && copy.networkId.PackedValue == entity;
    }

    // Copies of NPCs gone or taken for others since they were kept.
    private static void Prune()
    {
        Stale.Clear();
        foreach (var (entity, replicator) in Copies)
            if (!Carries(replicator, entity)) Stale.Add(entity);
        foreach (var entity in Stale) Copies.Remove(entity);
    }

    private static void Tick()
    {
        Publish();
        if (Unworn.Count > 0) GiveBack();
        if (Waiting.Count == 0) return;
        using var timing = Timings.MeasureCapture("Npc.Clips.HandOver");
        var started = Stopwatch.GetTimestamp();
        try
        {
            do
            {
                var (animator, set) = Waiting.Dequeue();
                if (animator is { WasCollected: false } && animator) TryApply(animator, set, out _);
            }
            while (Waiting.Count > 0 && Stopwatch.GetElapsedTime(started).TotalMilliseconds < HandOverMs);
        }
        catch (Exception error) { GameplayRuntime.ReportHandler("npc clips", error); }
    }

    // Animators put back in the default set while awake get the game's own controller once their object sleeps, its
    // actor back in the pool, where the swap rebuilds nothing until it wakes.
    private static void GiveBack()
    {
        Asleep.Clear();
        foreach (var (pointer, animator) in Unworn)
            if (animator is null || animator.WasCollected || !animator || !animator.gameObject.activeInHierarchy) Asleep.Add(pointer);
        if (Asleep.Count == 0) return;
        using var timing = Timings.MeasureCapture("Npc.Clips.HandOver");
        try
        {
            foreach (var pointer in Asleep)
            {
                Unworn.Remove(pointer, out var animator);
                var controller = animator is { WasCollected: false } && animator ? animator.runtimeAnimatorController : null;
                if (controller is null || controller.WasCollected || !controller || !Ours.TryGetValue(controller.Pointer, out var worn)) continue;
                var started = Stopwatch.GetTimestamp();
                animator.runtimeAnimatorController = worn.Native;
                _applied++;
                RuntimeEntryPoint.LogSource?.LogInfo("[Npc] " + animator.name + " asleep: " + worn.Native.name + " back from " + Named(worn.Set) + " in "
                    + Ms(Stopwatch.GetElapsedTime(started).TotalMilliseconds) + " ms");
            }
        }
        catch (Exception error) { GameplayRuntime.ReportHandler("npc clips", error); }
    }

    // On a server: the NPCs in a named set whose network copy exists now, by entity, sent on when that list changes.
    private static void Publish()
    {
        if (Worn.Count == 0 && _sent.Length == 0 || Time.unscaledTime < _nextPublish || !BoltNetwork.isRunning || !BoltNetwork.isServer) return;
        _nextPublish = Time.unscaledTime + PublishSeconds;
        using var timing = Timings.MeasureCapture("Npc.Clips.Publish");
        try
        {
            Wearers.Clear();
            foreach (var tracked in NpcDirectory.Followed)
            {
                if (!Worn.TryGetValue(tracked.Id, out var set)) continue;
                var networked = tracked.Actor is { WasCollected: false } actor && actor ? actor._actorNetworked : null;
                var entity = networked is { WasCollected: false } && networked ? networked.entity : null;
                if (entity is { WasCollected: false } && entity && entity.isAttached) Wearers.Add(new Wearer(entity.networkId.PackedValue, set));
            }
            Wearers.Sort((a, b) => a.Set == b.Set ? a.Entity.CompareTo(b.Entity) : string.CompareOrdinal(a.Set, b.Set));
            if (Unchanged()) return;
            var sent = Wearers.ToArray();
            if (_key.TrySet(sent)) _sent = sent;
        }
        catch (Exception error) { GameplayRuntime.ReportHandler("npc clip sets", error); }
    }

    private static bool Unchanged()
    {
        if (Wearers.Count != _sent.Length) return false;
        for (var i = 0; i < _sent.Length; i++)
            if (Wearers[i] != _sent[i]) return false;
        return true;
    }

    // Grouped by set: its name once, then how many wear it and their entities, 8 bytes each.
    private sealed class WearersCodec : INetCodec<Wearer[]>
    {
        public void Write(BinaryWriter writer, in Wearer[] value)
        {
            var groups = 0;
            for (var i = 0; i < value.Length; i++)
                if (i == 0 || value[i].Set != value[i - 1].Set) groups++;
            writer.Write((byte)groups);
            for (var i = 0; i < value.Length;)
            {
                var end = i;
                while (end < value.Length && value[end].Set == value[i].Set) end++;
                writer.Write(value[i].Set);
                writer.Write((ushort)(end - i));
                for (; i < end; i++) writer.Write(value[i].Entity);
            }
        }

        public Wearer[] Read(BinaryReader reader)
        {
            var wearers = new List<Wearer>();
            for (int groups = reader.ReadByte(); groups > 0; groups--)
            {
                var set = reader.ReadString();
                if (!GameplayNet.ValidId(set)) throw new InvalidDataException();
                for (int count = reader.ReadUInt16(); count > 0; count--) wearers.Add(new Wearer(reader.ReadUInt64(), set));
            }
            return wearers.ToArray();
        }
    }

    // Every NPC animator this machine runs within metres of a place: the full actors, and a client's copies through the
    // game's replicator on each (players have one too), with its entity (0 offline or not yet networked) and, on the
    // authority, its id.
    internal static List<(Animator Animator, ulong Entity, int Id)> Near(Vector3 at, float metres)
    {
        var found = new List<(Animator, ulong, int)>();
        var seen = new HashSet<IntPtr>();
        var limit = metres * metres;
        void Add(Animator animator, BoltEntity entity, int id)
        {
            if (animator is null || animator.WasCollected || !animator || (animator.transform.position - at).sqrMagnitude > limit || !seen.Add(animator.Pointer)) return;
            found.Add((animator, entity is { WasCollected: false } && entity && entity.isAttached ? entity.networkId.PackedValue : 0, id));
        }
        // A client runs actors of its own for the copies, under ids that mean nothing to the server.
        var authority = GameplayAuthority.IsAuthority;
        var manager = VailActorManager._instance;
        var actors = manager is null || manager.WasCollected || !manager ? null : manager._activeActors;
        if (actors is not null && !actors.WasCollected)
            for (var i = 0; i < actors.Count; i++)
                if (actors[i] is { WasCollected: false } actor && actor)
                    Add(actor._animator, actor._actorNetworked is { WasCollected: false } networked && networked ? networked.entity : null, authority ? actor._worldSimUniqueId : 0);
        if (!authority)
            foreach (var replicator in UnityEngine.Object.FindObjectsOfType<CoopMecanimReplicator>())
                if (replicator is { WasCollected: false } && replicator && !replicator._isPlayer) Add(replicator._targetAnimator, replicator.entity, 0);
        return found;
    }

    // The set an animator wears now, by the override on it.
    internal static string Wears(Animator animator)
    {
        var controller = animator.runtimeAnimatorController;
        return controller is null || controller.WasCollected || !controller ? "no controller"
            : Ours.TryGetValue(controller.Pointer, out var worn) ? Named(worn.Set) : "the game's own clips";
    }

    internal static void Describe(List<string> lines)
    {
        lines.Add("npc clips: " + Sets.Count + " set(s); " + Ours.Count + " override controller(s), " + _builtAtLoad + " made while worlds loaded (the last load's in "
            + Ms(_loadMs) + " ms), " + _builtInPlay + " in play, the slowest " + Ms(_worstBuildMs) + " ms; " + _applied + " hand-over(s), the slowest in "
            + Ms(_worstHandOverMs) + " ms; " + Waiting.Count + " waiting, " + Unworn.Count + " keeping a set's clips until they sleep");
        foreach (var (set, swaps) in Sets)
            foreach (var (native, clip) in swaps)
                lines.Add("  " + Named(set) + ": " + native + " -> " + clip.name + " (" + clip.length.ToString("0.00", CultureInfo.InvariantCulture) + " s)");
        lines.Add(GameplayAuthority.IsAuthority
            ? "  " + Worn.Count + " NPC(s) in a named set here, " + _sent.Length + " sent to clients (version " + (_key?.Version ?? 0) + ")"
            : "  the server puts " + Received.Count + " NPC(s) in a named set (version " + (_key?.Version ?? 0) + "); " + Copies.Count + " copies known");
    }

    internal static string Named(string set) => set.Length == 0 ? "default" : set;

    private static string Ms(double ms) => ms.ToString("0.00", CultureInfo.InvariantCulture);
}
