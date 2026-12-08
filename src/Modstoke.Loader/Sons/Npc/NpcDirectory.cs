// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using HarmonyLib;
using Modstoke.Loader;
using Modstoke.Sons.Gameplay;
using global::Sons.Ai.Vail;
using Vector3 = System.Numerics.Vector3;

namespace Modstoke.Sons.Npc;

/// <summary>An NPC's kind, as the game classes its actor types.</summary>
public enum NpcKind : byte { None, Cannibal, Creepy, Animal, Other }

/// <summary>One NPC as the directory last saw it.</summary>
/// <param name="Id">The world simulation's UniqueId: the one identity that survives pooling, activation and saves.</param>
/// <param name="TypeId">The game's actor type (VailActorTypeId).</param>
/// <param name="IsReal">True while the game runs it as a full actor near a player, false while it is simulated offscreen.</param>
public readonly record struct NpcInfo(int Id, int TypeId, NpcKind Kind, int FamilyId, bool IsReal, bool IsDead, Vector3 Position);

/// <summary>An NPC that died.</summary>
/// <param name="Killer">The player whose hit killed it, when this authority saw that hit; None otherwise.</param>
public readonly record struct NpcDeath(int Id, int TypeId, NpcKind Kind, bool KilledByPlayer, PlayerKey Killer, Vector3 Position);

/// <summary>Every NPC on the authority by its durable id, with the full actors near players followed as they come and go.</summary>
/// <remarks>
/// Game thread, authority only (single player, listen host, dedicated server); a client sees nothing here. The full
/// actors are read from the game's own registry five times a second, spread over frames, so Activated and Deactivated
/// trail the game by up to half a second, and only while something listens to them or awareness is on. The game pools
/// actors and reuses their objects for other NPCs: key anything that must last by <see cref="NpcInfo.Id"/>.
/// </remarks>
public static class NpcDirectory
{
    /// <summary>Most NPCs one <see cref="ReadWorld"/> call copies.</summary>
    public const int MaximumPage = 256;

    // A killing hit can leave a cannibal crawling, dying, for many seconds before the game counts the death.
    private const float KillMemorySeconds = 60f;
    private static readonly Dictionary<int, Tracked> Active = new();
    private static readonly List<int> Gone = new();
    private static readonly List<(NpcDeath Death, int Instance)> Deaths = new();
    private static readonly Dictionary<int, (PlayerKey Player, float At)> Kills = new();
    private static IDisposable _killSubscription;

    internal sealed class Tracked
    {
        internal int Id, TypeId, InstanceId, Pass, Pairs, Family;
        internal NpcKind Kind;
        internal VailActor Actor;
        internal UnityEngine.Vector3 Position;
        internal bool Dead;

        // A dead actor may have lost its family; the one it had alive stands.
        internal NpcInfo Info => new(Id, TypeId, Kind, Actor is { WasCollected: false } actor && actor && actor.FamilyId != 0 ? actor.FamilyId : Family, true, Dead,
            new Vector3(Position.x, Position.y, Position.z));
    }

    /// <summary>A full actor appeared near a player (authority).</summary>
    public static event Action<NpcInfo> Activated;

    /// <summary>A full actor went back to the offscreen simulation, or was removed (authority).</summary>
    public static event Action<NpcInfo> Deactivated;

    /// <summary>An NPC died, near a player or offscreen (authority). Raised on the next tick, once the killing hit is known.</summary>
    public static event Action<NpcDeath> Died;

    /// <summary>Full actors the directory follows now.</summary>
    public static int ActiveCount => Active.Count;

    internal static Dictionary<int, Tracked>.ValueCollection Followed => Active.Values;

    internal static bool Wanted => Activated != null || Deactivated != null || Died != null || NpcAwareness.Enabled;

    /// <summary>A full actor by id, as of the last sample. Offscreen NPCs answer through <see cref="ReadWorld"/>.</summary>
    public static bool TryGet(int id, out NpcInfo info)
    {
        info = default;
        if (!Active.TryGetValue(id, out var tracked)) return false;
        info = tracked.Info;
        return true;
    }

    /// <summary>
    /// The durable id of the full actor behind a Unity instance id, such as the NodeId of an NpcHurt or NpcKilled event.
    /// </summary>
    /// <remarks>Authority. Ask in the frame the event arrives: the game pools actors and gives the object to another NPC later.</remarks>
    public static bool TryGetId(ulong instanceId, out int id)
    {
        id = 0;
        var instance = (int)(uint)instanceId;
        foreach (var tracked in Active.Values)
            if (tracked.InstanceId == instance) { id = tracked.Id; return true; }
        var manager = VailActorManager._instance;
        var actors = manager is null || manager.WasCollected || !manager ? null : manager._activeActors;
        if (actors is null || actors.WasCollected) return false;
        for (var i = 0; i < actors.Count; i++)
        {
            var actor = actors[i];
            if (actor is null || actor.WasCollected || !actor || actor.GetInstanceID() != instance) continue;
            id = actor._worldSimUniqueId;
            return id != 0;
        }
        return false;
    }

    /// <summary>Copies the full actors followed now; returns how many were copied.</summary>
    public static int CopyActive(Span<NpcInfo> into)
    {
        var count = 0;
        foreach (var tracked in Active.Values)
        {
            if (count == into.Length) break;
            into[count++] = tracked.Info;
        }
        return count;
    }

    /// <summary>
    /// Copies one page of the world simulation's whole list, offscreen NPCs included, from <paramref name="start"/>.
    /// Returns how many were copied (at most <see cref="MaximumPage"/>), with the list's length in <paramref name="total"/>.
    /// </summary>
    /// <remarks>Authority, game thread. The list is the game's own and reorders as NPCs spawn and die, so a walk in pages
    /// can skip or repeat an NPC; it suits a survey, not an exact census.</remarks>
    public static int ReadWorld(int start, Span<NpcInfo> into, out int total)
    {
        total = 0;
        if (!GameplayAuthority.IsAuthority) return 0;
        var sim = VailWorldSimulation._instance;
        if (sim is null || sim.WasCollected || !sim) return 0;
        var actors = sim._actors;
        if (actors is null || actors.WasCollected) return 0;
        total = actors.Count;
        var count = 0;
        for (var i = Math.Max(0, start); i < total && count < into.Length && count < MaximumPage; i++)
        {
            var actor = actors[i];
            if (actor is null || actor.WasCollected) continue;
            var type = actor._typeId;
            var position = actor._position;
            into[count++] = new NpcInfo(actor._uniqueId, (int)type, KindOf(type), actor._FamilyId_k__BackingField,
                actor._IsRealActor_k__BackingField, actor.IsDead(),
                new Vector3(position.x, position.y, position.z));
        }
        return count;
    }

    /// <summary>The kind of an actor type (<see cref="NpcInfo.TypeId"/>, <see cref="AwarenessMark.TypeId"/>), on any side.</summary>
    public static NpcKind KindOf(int typeId) => KindOf((VailActorTypeId)typeId);

    /// <summary>The game's own name for an actor type, such as Fingers or HeavyMale.</summary>
    public static string TypeName(int typeId) => ((VailActorTypeId)typeId).ToString();

    internal static NpcKind KindOf(VailActorTypeId type) => VailTypes.GetActorClass(type) switch
    {
        VailActorClassId.Cannibal => NpcKind.Cannibal,
        VailActorClassId.Creepy => NpcKind.Creepy,
        VailActorClassId.Animal => NpcKind.Animal,
        VailActorClassId.Other => NpcKind.Other,
        _ => NpcKind.None
    };

    internal static void Install(HarmonyLib.Harmony harmony, Action<string> warning)
    {
        try
        {
            var died = AccessTools.Method(typeof(VailWorldSimulation), nameof(VailWorldSimulation.OnActorDied),
                    new[] { typeof(WorldSimActor), typeof(bool) })
                ?? throw new MissingMethodException(nameof(VailWorldSimulation), nameof(VailWorldSimulation.OnActorDied));
            harmony.Patch(died, postfix: new HarmonyMethod(typeof(NpcDirectory), nameof(AfterDied)) { priority = HarmonyLib.Priority.Last });
        }
        catch (Exception error)
        {
            warning?.Invoke("NPC deaths are not followed: " + error.Message);
        }
        _killSubscription ??= GameplayEvents.Subscribe(GameplayEventKind.NpcKilled, OnKilled);
    }

    // The live actor behind an id: the followed one when the directory runs, else found in the game's registry.
    internal static VailActor FindActor(int id)
    {
        if (id == 0) return null;
        if (Active.TryGetValue(id, out var tracked) && tracked.Actor is { WasCollected: false } followed && followed
            && followed.isActiveAndEnabled && followed._worldSimUniqueId == id) return followed;
        var manager = VailActorManager._instance;
        var actors = manager is null || manager.WasCollected || !manager ? null : manager._activeActors;
        if (actors is null || actors.WasCollected) return null;
        for (var i = 0; i < actors.Count; i++)
        {
            var actor = actors[i];
            if (actor is not null && !actor.WasCollected && actor && actor.isActiveAndEnabled && actor._worldSimUniqueId == id) return actor;
        }
        return null;
    }

    // Called once per actor per pass. Returns null for an actor that can't be read this time.
    internal static Tracked Touch(VailActor actor, int pass)
    {
        var id = actor._worldSimUniqueId;
        if (id == 0) return null;
        var transform = actor.transform;
        if (transform is null || transform.WasCollected || !transform) return null;
        if (!Active.TryGetValue(id, out var tracked) || tracked.Actor.Pointer != actor.Pointer)
        {
            if (tracked != null) Remove(tracked);
            var type = actor._id;
            tracked = new Tracked
            {
                Id = id, TypeId = (int)type, Kind = KindOf(type), Actor = actor, InstanceId = actor.GetInstanceID(),
                Position = transform.position, Dead = actor._isDead
            };
            Active[id] = tracked;
            if (tracked.Kind is NpcKind.Cannibal or NpcKind.Creepy) NpcBehaviours.Note(actor);
            Raise(Activated, tracked.Info, "activated");
        }
        tracked.Pass = pass;
        tracked.Position = transform.position;
        tracked.Dead = actor._isDead;
        if (!tracked.Dead && actor.FamilyId != 0) tracked.Family = actor.FamilyId;
        return tracked;
    }

    // After a full pass: an actor missing from the registry has gone back offscreen, died or been pooled.
    internal static void Sweep(int pass)
    {
        Gone.Clear();
        foreach (var tracked in Active.Values)
            if (tracked.Pass != pass) Gone.Add(tracked.Id);
        foreach (var id in Gone) Remove(Active[id]);
    }

    internal static void RaiseDeaths(float now)
    {
        if (Deaths.Count > 0)
        {
            var deaths = Deaths.ToArray();
            Deaths.Clear();
            foreach (var (death, instance) in deaths)
                Raise(Died, Kills.Remove(instance, out var kill) && now - kill.At <= KillMemorySeconds
                    ? death with { Killer = kill.Player } : death, "death");
        }
        if (Kills.Count == 0) return;
        Gone.Clear();
        foreach (var kill in Kills)
            if (now - kill.Value.At > KillMemorySeconds) Gone.Add(kill.Key);
        foreach (var instance in Gone) Kills.Remove(instance);
    }

    // A world ending or authority lost: every followed actor goes, with its Deactivated, so subscribers stay balanced.
    // The first actor to wake, leave or die in a session otherwise compiles every subscriber in that frame.
    internal static void WarmListeners()
    {
        Warmup.Listeners(Activated);
        Warmup.Listeners(Deactivated);
        Warmup.Listeners(Died);
    }

    internal static void Reset()
    {
        var followed = new Tracked[Active.Count];
        Active.Values.CopyTo(followed, 0);
        foreach (var tracked in followed) Remove(tracked);
        Deaths.Clear();
        Kills.Clear();
    }

    private static void Remove(Tracked tracked)
    {
        Active.Remove(tracked.Id);
        NpcAwareness.Forget(tracked);
        if (tracked.Dead && GameRuntime.IsWorldLoaded) NpcBodies.Watch(tracked.Actor, tracked.Info);
        Raise(Deactivated, tracked.Info with { IsReal = false }, "deactivated");
    }

    // Copied at once: the actor may be pooled for another NPC before the next tick. The killing hit reaches the event
    // bus at the end of this frame, so the killer is looked up when the death is raised, by the actor's object then.
    private static void AfterDied(WorldSimActor __0, bool __1)
    {
        if (Died == null || __0 is null || __0.WasCollected || !GameplayAuthority.IsAuthority) return;
        try
        {
            using var _ = AiTelemetry.Measure(AiScope.Hooks);
            var id = __0._uniqueId;
            var type = __0._typeId;
            var position = __0._position;
            Deaths.Add((new NpcDeath(id, (int)type, KindOf(type), __1, PlayerKey.None, new Vector3(position.x, position.y, position.z)),
                Active.TryGetValue(id, out var tracked) ? tracked.InstanceId : InstanceOf(id)));
        }
        catch (Exception error) { GameplayRuntime.ReportHandler("npc deaths", error); }
    }

    // An actor that died before a pass followed it: found in the game's registry by its id, once per death.
    private static int InstanceOf(int id)
    {
        var manager = VailActorManager._instance;
        var actors = manager is null || manager.WasCollected || !manager ? null : manager._activeActors;
        if (actors is null || actors.WasCollected) return 0;
        for (var i = 0; i < actors.Count; i++)
        {
            var actor = actors[i];
            if (actor is not null && !actor.WasCollected && actor._worldSimUniqueId == id) return actor.GetInstanceID();
        }
        return 0;
    }

    private static void OnKilled(in GameplayEvent e)
    {
        if (Died != null && e.Actor.IsValid && GameplayAuthority.IsAuthority) Kills[(int)(uint)e.NodeId] = (e.Actor, UnityEngine.Time.unscaledTime);
    }

    private static void Raise<T>(Action<T> handlers, T value, string area)
    {
        if (handlers == null) return;
        using var timing = Timings.MeasureCapture(area == "activated" ? "Npc.Directory.Activated" : area == "death" ? "Npc.Directory.Died"
            : "Npc.Directory.Deactivated");
        foreach (var handler in handlers.GetInvocationList())
        {
            try { ((Action<T>)handler)(value); }
            catch (Exception error) { GameplayRuntime.ReportHandler("npc " + area, error); }
        }
    }
}
