// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Diagnostics;
using HarmonyLib;
using Modstoke.Loader;
using Modstoke.Sons.Gameplay;
using global::Sons.Ai.Vail;
using global::Sons.Ai.Vail.StimuliTypes;
using Vector3 = System.Numerics.Vector3;

namespace Modstoke.Sons.Npc;

/// <summary>Which NPCs a policy or an action is about: every one, one family, or one NPC.</summary>
public readonly record struct NpcScope
{
    private readonly byte _kind;

    private NpcScope(byte kind, int id)
    {
        _kind = kind;
        Id = id;
    }

    /// <summary>The NPC's durable id or the family id; 0 for <see cref="Everyone"/>.</summary>
    public int Id { get; }
    public bool IsNpc => _kind == 1;
    public bool IsFamily => _kind == 2;

    public static NpcScope Everyone => default;
    /// <param name="id">The durable id (<see cref="NpcInfo.Id"/>).</param>
    public static NpcScope Npc(int id) => new(1, id);
    /// <param name="id">The family id (<see cref="NpcInfo.FamilyId"/>).</param>
    public static NpcScope Family(int id) => new(2, id);

    internal bool Matches(int npcId, int familyId) => _kind == 0 || (_kind == 1 ? Id == npcId : Id == familyId);

    public override string ToString() => _kind == 0 ? "everyone" : (_kind == 1 ? "npc " : "family ") + Id;
}

/// <summary>What a thought is about.</summary>
public enum NpcTargetKind : byte
{
    None,
    Player,
    /// <summary>Something else it perceives now: another NPC, a body, a fire, a place the game marked.</summary>
    Thing,
    /// <summary>Where it last saw something it has lost sight of.</summary>
    Memory
}

/// <summary>One native thought an NPC is about to act on: its own target and conditions have already passed.</summary>
/// <remarks>
/// Valid only inside the handler; the same object is reused for the next thought. Without a call the thought runs as
/// the game chose it.
/// </remarks>
public sealed class NpcThought
{
    internal VailActor Actor;
    internal IStimuli Stimulus;
    internal bool Open;
    private bool _targetRead;
    private NpcTargetKind _targetKind;
    private PlayerKey _player;
    private int _targetNpc;
    private Vector3 _targetPosition, _position;

    public int NpcId { get; internal set; }
    public int TypeId { get; internal set; }
    public int FamilyId { get; internal set; }
    /// <summary>The game's group name, such as "ThrowSpear".</summary>
    public string Group { get; internal set; }
    /// <summary>The thought's own message in the game's data, such as "Throw spear".</summary>
    public string Thought { get; internal set; }
    public bool IsDeferred { get; private set; }
    /// <summary>The group the NPC is sent to instead, or null.</summary>
    public string RedirectedTo { get; private set; }

    public NpcTargetKind TargetKind
    {
        get { ReadTarget(); return _targetKind; }
    }

    /// <summary>The player the thought is about, when <see cref="TargetKind"/> is Player and the player is known here.</summary>
    public PlayerKey Player
    {
        get { ReadTarget(); return _player; }
    }

    /// <summary>The durable id of the NPC the thought is about (an enemy, a friend to rescue, a body to eat), when its
    /// target belongs to one; 0 otherwise.</summary>
    public int TargetNpcId
    {
        get { ReadTarget(); return _targetNpc; }
    }

    public Vector3 TargetPosition
    {
        get { ReadTarget(); return _targetPosition; }
    }

    public Vector3 Position
    {
        get { ReadTarget(); return _position; }
    }

    /// <summary>Metres from the NPC to its target; 0 without one.</summary>
    public float Distance
    {
        get { ReadTarget(); return _targetKind == NpcTargetKind.None ? 0 : Vector3.Distance(_position, _targetPosition); }
    }

    /// <summary>Takes this thought out of the choice now being made; the game goes on to its next candidate.</summary>
    public void Defer()
    {
        if (Open) IsDeferred = true;
    }

    /// <summary>Defers the thought and, on the next frame, runs the named group for this NPC under the group's own
    /// conditions (<see cref="NpcActions.Run"/>). False when the name is empty or the request has closed.</summary>
    public bool Redirect(string group)
    {
        if (!Open || string.IsNullOrEmpty(group)) return false;
        IsDeferred = true;
        RedirectedTo = group;
        return true;
    }

    internal void Begin(VailActor actor, int familyId, IStimuli stimulus, string group, string thought)
    {
        Actor = actor;
        Stimulus = stimulus;
        NpcId = actor._worldSimUniqueId;
        TypeId = (int)actor._id;
        FamilyId = familyId;
        Group = group;
        Thought = thought;
        IsDeferred = false;
        RedirectedTo = null;
        _targetRead = false;
        Open = true;
    }

    internal void End()
    {
        Open = false;
        Actor = null;
        Stimulus = null;
    }

    // Read on first use: most handlers decide on the group and the family alone.
    private void ReadTarget()
    {
        if (_targetRead || !Open) return;
        _targetRead = true;
        _targetKind = NpcTargetKind.None;
        _player = PlayerKey.None;
        _targetNpc = 0;
        var at = Actor.transform.position;
        _position = _targetPosition = new Vector3(at.x, at.y, at.z);
        var stimulus = Stimulus;
        if (stimulus is null || stimulus.WasCollected) return;
        UnityEngine.Vector3 target;
        if (stimulus.TryCast<MonoBehaviourStimuli>() is { } source && source)
        {
            target = source.Position();
            _targetKind = NpcTargetKind.Thing;
            if (source._parentActor is { WasCollected: false } owner && owner && owner.Pointer != Actor.Pointer) _targetNpc = owner._worldSimUniqueId;
            else if (source.TryCast<PlayerStimuli>() is { } player)
            {
                _targetKind = NpcTargetKind.Player;
                _player = AiPlayers.FindByStimuli(player.Pointer)?.Key ?? PlayerKey.None;
            }
        }
        else if (stimulus.TryCast<LastSeenStimuli>() is { } memory)
        {
            target = memory.Position();
            _targetKind = NpcTargetKind.Memory;
        }
        else return;
        _targetPosition = new Vector3(target.x, target.y, target.z);
    }
}

/// <summary>What the policy did since the world loaded.</summary>
/// <param name="Tried">Thoughts of a watched group the game tried, whatever came of them.</param>
/// <param name="Seen">Those that passed the game's own checks and were shown to a handler.</param>
public readonly record struct NpcThoughtCounts(long Tried, long Seen, long Deferred, long Redirected);

/// <summary>Lets a mod allow, defer or redirect the thoughts the game's NPCs choose, by the game's own group names.</summary>
/// <remarks>
/// Authority only (single player, listen host, dedicated server), game thread. The game picks an NPC's next action from
/// data: groups of thoughts, each with a target query and conditions (<c>ai.groups</c> writes them all). A handler sees a
/// thought of a group it named after the game found its target and passed its conditions, and before the NPC acts. It
/// can let it run, defer it, or redirect the NPC to another group. Nothing here makes an NPC do what the game's own data
/// would not let it do; <see cref="NpcActions"/> is the way to start something.
/// The hooks go on with the first subscription: every thought an NPC weighs passes through them, some 25,000 a second
/// around a village, which cost about 0.08 ms a frame there even with nothing watched. Once on they stay on, with one
/// lookup by the group's address per thought, and the handlers run only for thoughts of their groups and their scope.
/// Keep handlers short and start nothing native inside them. Vanilla clients see only the result, through the game's
/// own replication.
/// </remarks>
public static class NpcThoughtPolicy
{
    private static readonly Dictionary<string, List<Subscription>> ByName = new(StringComparer.Ordinal);
    private static readonly Dictionary<IntPtr, List<Subscription>> ByGroup = new();
    private static readonly Dictionary<IntPtr, string> Names = new();
    private static readonly List<Subscription> None = new();
    private static readonly List<Subscription> Calling = new();
    private static readonly NpcThought Request = new();
    private static readonly HookCounter Tries = new("Group.TryRunThought");
    private static readonly HookCounter Checks = new("Thought.CanRun");
    private static int _subscriptions, _ownerThread;
    private static bool _installed, _hookTried, _dispatching;
    private static HarmonyLib.Harmony _harmony;
    private static Action<string> _warning;
    // The thought the game is trying now, when its group is watched; CanRun for it follows at once.
    private static List<Subscription> _armed;
    private static IntPtr _armedThought, _armedActor;
    private static long _tried, _seen, _deferred, _redirected;
    private static long _benchCalls, _benchTicks, _benchUntil;
    private static int _benchFrames, _benchFrame;

    private sealed class Subscription : IDisposable
    {
        internal string Group, Thought;
        internal NpcScope Scope;
        internal Action<NpcThought> Handler;
        // Time.time after which a hold lets go; infinity for a handler.
        internal float Until = float.PositiveInfinity;
        internal long Tried, Shown;
        internal bool Gone;

        public void Dispose() => Remove(this);
    }

    /// <summary>True once the hooks are in place; false leaves every thought native.</summary>
    public static bool Installed => _installed;

    public static int Subscriptions => _subscriptions;

    public static NpcThoughtCounts Counts => new(_tried, _seen, _deferred, _redirected);

    /// <summary>Watches one group. Dispose the handle to stop.</summary>
    /// <param name="group">The game's group name, exactly as <c>ai.groups</c> writes it.</param>
    /// <param name="thought">One thought of the group by its message, or null for all of them.</param>
    public static IDisposable Subscribe(string group, Action<NpcThought> handler, NpcScope scope = default, string thought = null)
    {
        if (string.IsNullOrWhiteSpace(group)) throw new ArgumentException("A policy needs a group name.", nameof(group));
        ArgumentNullException.ThrowIfNull(handler);
        return Add(new Subscription { Group = group, Thought = thought, Scope = scope, Handler = handler });
    }

    /// <summary>Defers every thought of a group for the scope until the handle is disposed or the seconds (of game time) pass.</summary>
    public static IDisposable Hold(string group, NpcScope scope, float seconds = float.PositiveInfinity)
    {
        if (string.IsNullOrWhiteSpace(group)) throw new ArgumentException("A hold needs a group name.", nameof(group));
        if (!(seconds > 0)) throw new ArgumentOutOfRangeException(nameof(seconds));
        return Add(new Subscription
        {
            Group = group, Scope = scope, Handler = static thought => thought.Defer(), Until = UnityEngine.Time.time + seconds
        });
    }

    internal static void Install(HarmonyLib.Harmony harmony, Action<string> warning)
    {
        if (_harmony != null || harmony == null) return;
        _harmony = harmony;
        _warning = warning;
        _ownerThread = Environment.CurrentManagedThreadId;
        GameRuntime.SceneChanged += _ => Forget();
        GameRuntime.WorldChanged += _ => Forget();
        if (_subscriptions != 0) Hook();
    }

    private static void Hook()
    {
        if (_hookTried || _harmony == null) return;
        _hookTried = true;
        try
        {
            var group = AccessTools.Method(typeof(Group), nameof(Group.TryRunThought),
                    new[] { typeof(Thought), typeof(VailActor), typeof(bool), typeof(bool) })
                ?? throw new MissingMethodException(nameof(Group), nameof(Group.TryRunThought));
            var thought = AccessTools.Method(typeof(Thought), nameof(Thought.CanRun),
                    new[] { typeof(VailActor), typeof(IStimuli).MakeByRefType(), typeof(ConditionSet), typeof(bool) })
                ?? throw new MissingMethodException(nameof(Thought), nameof(Thought.CanRun));
            _harmony.Patch(group, prefix: new HarmonyMethod(typeof(NpcThoughtPolicy), nameof(BeforeThought)));
            _harmony.Patch(thought, postfix: new HarmonyMethod(typeof(NpcThoughtPolicy), nameof(AfterCanRun)));
            _installed = true;
        }
        catch (Exception error)
        {
            _warning?.Invoke("NPC thought policies are off, so every thought stays native: " + error.Message);
        }
    }

    /// <summary>Times every hooked call for the next seconds, for <c>ai.policy bench</c>.</summary>
    internal static void StartBench(float seconds)
    {
        Hook();
        _benchCalls = _benchTicks = 0;
        _benchFrames = 0;
        _benchFrame = -1;
        _benchUntil = Stopwatch.GetTimestamp() + (long)(seconds * Stopwatch.Frequency);
    }

    internal static string DescribeBench()
    {
        if (_benchUntil == 0) return "no bench has run";
        var running = Stopwatch.GetTimestamp() < _benchUntil;
        var ns = _benchCalls == 0 ? 0 : _benchTicks * 1e9 / Stopwatch.Frequency / _benchCalls;
        var perFrame = _benchFrames == 0 ? 0 : (double)_benchCalls / _benchFrames;
        return (running ? "bench running: " : "bench: ") + _benchCalls + " thought(s) tried over " + _benchFrames + " frame(s) with any, "
            + perFrame.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + " a frame, "
            + ns.ToString("0", System.Globalization.CultureInfo.InvariantCulture) + " ns of ours each ("
            + (perFrame * ns / 1e6).ToString("0.####", System.Globalization.CultureInfo.InvariantCulture) + " ms a frame)";
    }

    internal static void Describe(List<string> lines)
    {
        var hooked = _installed ? "hooked" : _hookTried ? "not hooked" : "not hooked until the first subscription";
        lines.Add("thought policy: " + hooked + ", " + _subscriptions + " subscription(s); " + _tried
            + " thought(s) of watched groups tried, " + _seen + " shown, " + _deferred + " deferred, " + _redirected + " redirected; "
            + DescribeBench());
        foreach (var list in ByName.Values)
            foreach (var entry in list)
                lines.Add("  " + entry.Group + (entry.Thought == null ? "" : " \"" + entry.Thought + "\"") + " for " + entry.Scope + ": tried "
                    + entry.Tried + ", shown " + entry.Shown
                    + (float.IsPositiveInfinity(entry.Until) ? "" : ", held " + Math.Max(0, entry.Until - UnityEngine.Time.time).ToString("0",
                        System.Globalization.CultureInfo.InvariantCulture) + " s more"));
    }

    // Our own forced runs (NpcActions) are not judged: a mod must be able to start what its policy holds back.
    internal static bool Acting;

    private static void BeforeThought(Group __instance, Thought __0, VailActor __1, bool __3)
    {
        Tries.Hit();
        _armed = null;
        if (_subscriptions == 0 && _benchUntil == 0) return;
        var started = _benchUntil != 0 ? Stopwatch.GetTimestamp() : 0;
        if (_subscriptions != 0 && !__3 && !Acting && !_dispatching && __instance is not null && __0 is not null && __1 is not null)
        {
            var pointer = __instance.Pointer;
            if (!ByGroup.TryGetValue(pointer, out var list)) list = Resolve(__instance, pointer);
            if (list.Count != 0 && Environment.CurrentManagedThreadId == _ownerThread && GameplayAuthority.IsAuthority)
            {
                _armed = list;
                _tried++;
                foreach (var entry in list) entry.Tried++;
                _armedThought = __0.Pointer;
                _armedActor = __1.Pointer;
            }
        }
        if (started != 0) Bench(started);
    }

    private static void AfterCanRun(Thought __instance, VailActor __0, IStimuli __1, ref bool __result)
    {
        Checks.Hit();
        var list = _armed;
        if (list == null) return;
        if (__instance is null || __0 is null || __instance.Pointer != _armedThought || __0.Pointer != _armedActor) return;
        _armed = null;
        if (!__result) return;
        var started = _benchUntil != 0 ? Stopwatch.GetTimestamp() : 0;
        try
        {
            using (AiTelemetry.Measure(AiScope.Policy))
            using (Timings.MeasureCapture("Npc.Policy"))
                if (Judge(list, __instance, __0, __1)) __result = false;
        }
        catch (Exception error) { GameplayRuntime.ReportHandler("npc thought policy", error); }
        finally
        {
            Request.End();
            _dispatching = false;
        }
        if (started != 0) Bench(started);
    }

    private static bool Judge(List<Subscription> list, Thought thought, VailActor actor, IStimuli stimulus)
    {
        var npc = actor._worldSimUniqueId;
        // Fields, not the game's FamilyId and TypeId: a call into the game boxes what it returns, and some thousand
        // thoughts a second each allocating on its heap meet the game's collector slices often.
        var sim = actor._worldSimActor;
        var family = sim is null ? -1 : sim._FamilyId_k__BackingField;
        string message = null;
        var now = UnityEngine.Time.time;
        // Copied first: a handler may subscribe or dispose while it runs.
        Calling.Clear();
        foreach (var entry in list)
        {
            if (entry.Gone || !entry.Scope.Matches(npc, family)) continue;
            if (now > entry.Until) continue;
            if (entry.Thought != null && !string.Equals(entry.Thought, message ??= thought._thoughtMessage ?? "", StringComparison.Ordinal)) continue;
            Calling.Add(entry);
        }
        if (Calling.Count == 0) return false;
        _dispatching = true;
        Request.Begin(actor, family, stimulus, Calling[0].Group, message ?? thought._thoughtMessage ?? "");
        _seen++;
        foreach (var entry in Calling)
        {
            entry.Shown++;
            try { entry.Handler(Request); }
            catch (Exception error) { GameplayRuntime.ReportHandler("npc thought policy", error); }
            if (Request.IsDeferred) break;
        }
        Calling.Clear();
        if (!Request.IsDeferred) return false;
        _deferred++;
        if (Request.RedirectedTo != null)
        {
            _redirected++;
            NpcActions.Queue(npc, Request.RedirectedTo);
        }
        return true;
    }

    private static List<Subscription> Resolve(Group group, IntPtr pointer)
    {
        if (!Names.TryGetValue(pointer, out var name))
        {
            if (Names.Count > 4096) Names.Clear();
            Names[pointer] = name = group.name ?? "";
        }
        var list = ByName.TryGetValue(name, out var found) ? found : None;
        if (ByGroup.Count > 4096) ByGroup.Clear();
        ByGroup[pointer] = list;
        return list;
    }

    private static void Bench(long started)
    {
        var now = Stopwatch.GetTimestamp();
        if (now > _benchUntil) return;
        _benchCalls++;
        _benchTicks += now - started;
        var frame = UnityEngine.Time.frameCount;
        if (frame == _benchFrame) return;
        _benchFrame = frame;
        _benchFrames++;
    }

    private static Subscription Add(Subscription subscription)
    {
        if (!ByName.TryGetValue(subscription.Group, out var list)) ByName[subscription.Group] = list = new List<Subscription>();
        // A new list instance each change: one being walked by Judge is never edited under it.
        ByName[subscription.Group] = list = new List<Subscription>(list) { subscription };
        ByGroup.Clear();
        _subscriptions++;
        Hook();
        return subscription;
    }

    private static void Remove(Subscription subscription)
    {
        if (subscription.Gone) return;
        subscription.Gone = true;
        if (!ByName.TryGetValue(subscription.Group, out var list)) return;
        var rest = new List<Subscription>(list);
        rest.Remove(subscription);
        if (rest.Count == 0) ByName.Remove(subscription.Group);
        else ByName[subscription.Group] = rest;
        ByGroup.Clear();
        _subscriptions--;
    }

    // Holds that ran out are dropped here, off the hot path, so the count can fall back to zero.
    internal static void Sweep(float gameTime)
    {
        if (_subscriptions == 0) return;
        Calling.Clear();
        foreach (var list in ByName.Values)
            foreach (var entry in list)
                if (gameTime > entry.Until) Calling.Add(entry);
        foreach (var entry in Calling) Remove(entry);
        Calling.Clear();
    }

    // Groups are assets: a scene or world change can unload them and hand their addresses to others.
    private static void Forget()
    {
        ByGroup.Clear();
        Names.Clear();
        _armed = null;
        _tried = _seen = _deferred = _redirected = 0;
    }
}
