// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using HarmonyLib;
using Il2CppInterop.Runtime;
using Modstoke.Loader;
using Modstoke.Sons.Gameplay;
using global::Sons.Ai.Vail;
using global::Sons.Characters;
using global::Sons.Gameplay;
using global::Sons.Weapon;
using Vector3 = System.Numerics.Vector3;

namespace Modstoke.Sons.Npc;

/// <summary>What started a fire, as far as the game's own fire shows it.</summary>
public enum FireCause : byte
{
    /// <summary>Nothing known: the village lighting its own pit, an NPC's fire, a fire arrow, or a fire that started before anything watched.</summary>
    Unknown,
    /// <summary>A molotov a player threw.</summary>
    Molotov,
    /// <summary>A lit torch a player held against it.</summary>
    Torch,
    /// <summary>A player's lighter.</summary>
    Lighter
}

/// <summary>What caught fire.</summary>
public enum FireTarget : byte
{
    /// <summary>A dead NPC's body (<see cref="FireStart.NpcId"/>).</summary>
    Body,
    /// <summary>A living NPC set alight (<see cref="FireStart.NpcId"/>).</summary>
    Actor,
    /// <summary>A village object's fire (<see cref="FireStart.Index"/>): only objects with a fire pit burn.</summary>
    VillageObject,
    /// <summary>Anything else the game lets fire reach, such as a leaf pile; <see cref="FireStart.Name"/> says what.</summary>
    Other
}

/// <summary>Something caught fire on the authority, with who set the fire when the fire's own source names them.</summary>
/// <param name="FamilyId">The family of the NPC or village; 0 for none.</param>
/// <param name="Index">The village object's index in its village, for <see cref="FireTarget.VillageObject"/>.</param>
/// <param name="Player">Who set the fire; invalid when <see cref="Cause"/> is Unknown.</param>
/// <param name="Spread">The flames reached it from the first fire rather than from the throw or the torch itself.</param>
public readonly record struct FireStart(FireTarget Target, int NpcId, int FamilyId, int Index, string Name, Vector3 Position, FireCause Cause,
    PlayerKey Player, bool Spread);

/// <summary>Who set what burning: a body, a living NPC, a village's fire, read from the fire's own source.</summary>
/// <remarks>
/// Authority only, game thread. The game keeps no record of who started a fire, so each fire is followed from where it
/// begins: a player's molotov (its throw, matched to the bottle that breaks within seconds and some tens of metres of
/// them), a lit torch a player holds against something, a player's lighter, and every fire that spreads from one of
/// those. Whatever the game's fire then sets alight carries that origin. A fire nothing here saw begin (a village
/// lighting its own pit at dusk, an NPC's torch, a fire arrow) is <see cref="FireCause.Unknown"/> and names nobody:
/// treat it as no one's. Events are raised on the next NPC tick. <c>ai.fires</c> lists the last ones.
/// The molotov's throw shares its code with the flare's, the grenade's, the small rock's and the time bomb's (the
/// compiler folded the five into one body), so the hook on it sees all five and keeps only real molotovs.
/// </remarks>
public static class NpcFire
{
    private const float ThrowSeconds = 8f, ThrowMetres = 50f, BreakSeconds = 4f, BreakMetres = 6f, RepeatSeconds = 10f;
    private const int MaximumFires = 256, MaximumRecent = 32, MaximumQueued = 32;
    private static readonly Dictionary<IntPtr, Origin> Spheres = new();
    private static readonly List<(PlayerKey Player, UnityEngine.Vector3 At, float When)> Throws = new();
    private static readonly List<(Origin Origin, UnityEngine.Vector3 At, float Until)> Breaks = new();
    private static readonly List<Origin> Context = new();
    private static readonly Dictionary<IntPtr, float> Told = new();
    private static readonly List<(VailActor Actor, int Id)> Unlit = new();
    private static readonly List<FireStart> Queued = new();
    private static readonly FireStart[] Kept = new FireStart[MaximumRecent];
    private static int _recent;
    private static long _known, _unknown, _otherThrows;

    private readonly record struct Origin(FireCause Cause, PlayerKey Player, bool Spread);

    /// <summary>Something caught fire (authority).</summary>
    public static event Action<FireStart> Started;

    /// <summary>Fires told with a known origin, and with none, since the game started.</summary>
    public static (long Known, long Unknown) Counts => (_known, _unknown);

    /// <summary>The last fires told, oldest first.</summary>
    public static IReadOnlyList<FireStart> Recent
    {
        get
        {
            var count = Math.Min(_recent, MaximumRecent);
            var list = new FireStart[count];
            for (var i = 0; i < count; i++) list[i] = Kept[(_recent - count + i) % MaximumRecent];
            return list;
        }
    }

    internal static void Install(HarmonyLib.Harmony harmony, Action<string> warning)
    {
        var missed = new List<string>();
        void Patch(Type type, string method, Type[] arguments, string prefix = null, string postfix = null)
        {
            try
            {
                var target = (arguments == null ? AccessTools.Method(type, method) : AccessTools.Method(type, method, arguments))
                    ?? throw new MissingMethodException(type.Name, method);
                harmony.Patch(target, prefix: prefix == null ? null : new HarmonyMethod(typeof(NpcFire), prefix),
                    postfix: postfix == null ? null : new HarmonyMethod(typeof(NpcFire), postfix));
            }
            catch (Exception error) { missed.Add(type.Name + "." + method + " (" + error.Message + ")"); }
        }
        Patch(typeof(MolotovWeaponController), nameof(MolotovWeaponController.FireWeapon), Type.EmptyTypes, postfix: nameof(AfterThrow));
        Patch(typeof(Molotov), nameof(Molotov.BreakBottleReal), Type.EmptyTypes, prefix: nameof(BeforeBreak));
        Patch(typeof(FireSphere), nameof(FireSphere.OnEnable), Type.EmptyTypes, prefix: nameof(BeforeSphereEnabled), postfix: nameof(Leave));
        Patch(typeof(FireSphere), nameof(FireSphere.OnDisable), Type.EmptyTypes, postfix: nameof(AfterSphereDisabled));
        Patch(typeof(FireSphere), nameof(FireSphere.TrySpread), Type.EmptyTypes, prefix: nameof(BeforeSpread), postfix: nameof(Leave));
        Patch(typeof(FireSphere), nameof(FireSphere.OnTriggerEnter), null, prefix: nameof(BeforeSphereBurns), postfix: nameof(Leave));
        Patch(typeof(FireSphere), nameof(FireSphere.TriggerBurnRadius), Type.EmptyTypes, prefix: nameof(BeforeSphereBurns), postfix: nameof(Leave));
        Patch(typeof(TorchWeaponController), nameof(TorchWeaponController.OnTriggerBurnerLocator), Type.EmptyTypes, prefix: nameof(BeforeTorch),
            postfix: nameof(Leave));
        Patch(typeof(TheForest.Player.Actions.PlayerLightFireAction._LightFireRoutine_d__1),
            nameof(TheForest.Player.Actions.PlayerLightFireAction._LightFireRoutine_d__1.MoveNext), Type.EmptyTypes, prefix: nameof(BeforeLighter),
            postfix: nameof(Leave));
        Patch(typeof(BurnableBody), nameof(BurnableBody.Burn), Type.EmptyTypes, prefix: nameof(BeforeBody));
        Patch(typeof(VillageObject), nameof(VillageObject.OnBurningChanged), new[] { typeof(bool) }, prefix: nameof(BeforeVillageFire));
        Patch(typeof(VailActorManager), nameof(VailActorManager.IgniteActorsInRadius), null, prefix: nameof(BeforeIgnite), postfix: nameof(AfterIgnite));
        Patch(typeof(TheForest.World.Listeners.BurnListener), nameof(TheForest.World.Listeners.BurnListener.Burn), Type.EmptyTypes, prefix: nameof(BeforeOther));
        if (missed.Count > 0) warning?.Invoke("Fire attribution misses " + string.Join(", ", missed) + "; those fires name nobody.");
    }

    internal static void Raise()
    {
        // No fire call spans a frame: an origin still on the stack now is one whose call threw before it could leave.
        Context.Clear();
        if (Queued.Count == 0) return;
        var fires = Queued.ToArray();
        Queued.Clear();
        using var timing = Timings.MeasureCapture("Npc.Fire");
        foreach (var fire in fires)
        {
            var handlers = Started;
            if (handlers == null) return;
            foreach (var handler in handlers.GetInvocationList())
            {
                try { ((Action<FireStart>)handler)(fire); }
                catch (Exception error) { GameplayRuntime.ReportHandler("npc fire", error); }
            }
        }
    }

    internal static void Reset()
    {
        Spheres.Clear();
        Throws.Clear();
        Breaks.Clear();
        Context.Clear();
        Told.Clear();
        Unlit.Clear();
        Queued.Clear();
    }

    internal static void WarmListeners() => Warmup.Listeners(Started);

    internal static void Describe(List<string> lines, int count)
    {
        lines.Add("fire: " + _known + " fire(s) with a known origin, " + _unknown + " with none; " + Spheres.Count + " flame(s) followed, "
            + Throws.Count + " molotov throw(s) waiting for their bottle to break, " + _otherThrows + " throw(s) of a rock, flare, grenade or bomb passed over");
        var last = Recent;
        for (var i = Math.Max(0, last.Count - count); i < last.Count; i++)
        {
            var fire = last[i];
            lines.Add("  " + fire.Target + (fire.NpcId != 0 ? " npc " + fire.NpcId : "") + (fire.Name != null ? " " + fire.Name : "")
                + (fire.FamilyId != 0 ? " of family " + fire.FamilyId : "") + ": " + (fire.Cause == FireCause.Unknown ? "nobody's"
                    : fire.Cause.ToString().ToLowerInvariant() + " of player " + fire.Player + (fire.Spread ? ", spread" : "")));
        }
    }

    // A molotov thrown: kept until its bottle breaks. The game's copy of another player's weapon fires through the same call.
    // So do four other weapons, whose objects end before the molotov's fields: the object's own class is looked at first.
    private static void AfterThrow(MolotovWeaponController __instance)
    {
        if (!GameplayAuthority.IsAuthority || __instance is null || __instance.WasCollected) return;
        if (IL2CPP.il2cpp_object_get_class(__instance.Pointer) != Il2CppClassPointerStore<MolotovWeaponController>.NativeClassPtr)
        {
            _otherThrows++;
            return;
        }
        if (!__instance || !__instance.IsBurning) return;
        try
        {
            var at = __instance.transform.position;
            if (!AiPlayers.TryFindHolder(__instance.transform, out var player)) return;
            var now = UnityEngine.Time.time;
            Throws.RemoveAll(t => now - t.When > ThrowSeconds || now < t.When);
            if (Throws.Count < 16) Throws.Add((player, at, now));
        }
        catch (Exception error) { GameplayRuntime.ReportHandler("npc fire", error); }
    }

    // The bottle breaks where it lands: the latest throw from near enough is whose fire this is.
    private static void BeforeBreak(Molotov __instance)
    {
        if (!GameplayAuthority.IsAuthority || __instance is null || __instance.WasCollected || !__instance || __instance._isBroken) return;
        try
        {
            var at = __instance.transform.position;
            var now = UnityEngine.Time.time;
            var best = -1;
            for (var i = Throws.Count - 1; i >= 0; i--)
            {
                var thrown = Throws[i];
                if (now - thrown.When > ThrowSeconds || now < thrown.When || UnityEngine.Vector3.Distance(thrown.At, at) > ThrowMetres) continue;
                best = i;
                break;
            }
            if (best < 0) return;
            var player = Throws[best].Player;
            Throws.RemoveAt(best);
            Breaks.RemoveAll(b => now > b.Until);
            if (Breaks.Count < 16) Breaks.Add((new Origin(FireCause.Molotov, player, false), at, now + BreakSeconds));
        }
        catch (Exception error) { GameplayRuntime.ReportHandler("npc fire", error); }
    }

    // A new flame takes the origin of what made it: the fire it spread from, or a molotov that broke right there. It sets
    // the actors around it alight as it comes on, so that is inside its origin too.
    private static void BeforeSphereEnabled(FireSphere __instance, out int __state)
    {
        __state = -1;
        if (!GameplayAuthority.IsAuthority || __instance is null || __instance.WasCollected) return;
        try
        {
            var origin = Context.Count > 0 ? Context[^1] : default;
            if (Context.Count == 0 && Breaks.Count > 0)
            {
                var at = __instance.transform.position;
                var now = UnityEngine.Time.time;
                foreach (var broke in Breaks)
                {
                    if (now > broke.Until || UnityEngine.Vector3.Distance(broke.At, at) > BreakMetres) continue;
                    origin = broke.Origin;
                    break;
                }
            }
            if (origin.Cause != FireCause.Unknown) Keep(__instance, origin);
            else Spheres.Remove(__instance.Pointer);
            __state = Enter(origin);
        }
        catch (Exception error) { GameplayRuntime.ReportHandler("npc fire", error); }
    }

    private static void Keep(FireSphere sphere, Origin origin)
    {
        if (Spheres.Count >= MaximumFires) Spheres.Clear();
        Spheres[sphere.Pointer] = origin;
    }

    private static void AfterSphereDisabled(FireSphere __instance)
    {
        if (__instance is not null) Spheres.Remove(__instance.Pointer);
    }

    private static void BeforeSpread(FireSphere __instance, out int __state)
    {
        __state = -1;
        if (__instance is null || !Spheres.TryGetValue(__instance.Pointer, out var origin)) return;
        __state = Enter(origin with { Spread = true });
    }

    // What a flame sets alight is the flame's; a flame nothing here saw begin enters as no one's, so a fire inside it
    // never takes an origin from an outer call.
    private static void BeforeSphereBurns(FireSphere __instance, out int __state)
    {
        __state = -1;
        if (__instance is null || !GameplayAuthority.IsAuthority) return;
        __state = Enter(Spheres.TryGetValue(__instance.Pointer, out var origin) ? origin : default);
    }

    private static void BeforeTorch(TorchWeaponController __instance, out int __state)
    {
        __state = -1;
        if (!GameplayAuthority.IsAuthority || __instance is null || __instance.WasCollected || !__instance) return;
        try { __state = Enter(AiPlayers.TryFindHolder(__instance.transform, out var player) ? new Origin(FireCause.Torch, player, false) : default); }
        catch (Exception error) { GameplayRuntime.ReportHandler("npc fire", error); }
    }

    // The lighting routine is this machine's own player's.
    private static void BeforeLighter(out int __state)
    {
        __state = -1;
        if (!GameplayAuthority.IsAuthority || !GameplayAuthority.TryGetLocalKey(out var player)) return;
        __state = Enter(new Origin(FireCause.Lighter, player, false));
    }

    // How deep the stack stood before this call: leaving cuts it back to there, so an inner call that threw before its
    // own leave takes nothing past this one.
    private static int Enter(Origin origin)
    {
        var depth = Context.Count;
        Context.Add(origin);
        return depth;
    }

    private static void Leave(int __state)
    {
        if (__state >= 0 && Context.Count > __state) Context.RemoveRange(__state, Context.Count - __state);
    }

    private static void BeforeBody(BurnableBody __instance)
    {
        if (!GameplayAuthority.IsAuthority || __instance is null || __instance.WasCollected || !__instance || __instance.IsBurning) return;
        try
        {
            var actor = __instance._vailActor;
            var live = actor is not null && !actor.WasCollected && actor;
            Note(__instance.Pointer, FireTarget.Body, live ? actor._worldSimUniqueId : 0, live ? actor.FamilyId : 0, 0, null, __instance.transform.position);
        }
        catch (Exception error) { GameplayRuntime.ReportHandler("npc fire", error); }
    }

    private static void BeforeVillageFire(VillageObject __instance, bool __0)
    {
        if (!__0 || !GameplayAuthority.IsAuthority || __instance is null || __instance.WasCollected || !__instance
            || __instance.HasFlags(VillageManager.ObjectFlags.Burning)) return;
        try
        {
            var village = __instance._village;
            var family = village is not null && !village.WasCollected && village ? village.GetFamilyId() : 0;
            Note(__instance.Pointer, FireTarget.VillageObject, 0, Math.Max(0, family), __instance._villageObjectIdx, __instance.name,
                __instance.transform.position);
        }
        catch (Exception error) { GameplayRuntime.ReportHandler("npc fire", error); }
    }

    // The game sets every actor in reach burning in one call: those near enough that were not burning before are the ones it lit.
    private static void BeforeIgnite(UnityEngine.Vector3 __0, float __1, bool __3)
    {
        Unlit.Clear();
        if (__3 || !GameplayAuthority.IsAuthority) return;
        try
        {
            var reach = (__1 + 1.5f) * (__1 + 1.5f);
            // Every collider entering every flame calls this: the place last sampled rules most out before the game is asked.
            foreach (var npc in NpcDirectory.Followed)
            {
                if (npc.Dead || (npc.Position - __0).sqrMagnitude > reach) continue;
                var actor = npc.Actor;
                if (actor is null || actor.WasCollected || !actor || actor.IsOnFire()) continue;
                Unlit.Add((actor, npc.Id));
            }
        }
        catch (Exception error) { GameplayRuntime.ReportHandler("npc fire", error); }
    }

    private static void AfterIgnite()
    {
        if (Unlit.Count == 0) return;
        try
        {
            foreach (var (actor, id) in Unlit)
                if (!actor.WasCollected && actor && actor._worldSimUniqueId == id && actor.IsOnFire())
                    Note(actor.Pointer, FireTarget.Actor, id, actor.FamilyId, 0, null, actor.transform.position);
        }
        catch (Exception error) { GameplayRuntime.ReportHandler("npc fire", error); }
        finally { Unlit.Clear(); }
    }

    private static void BeforeOther(UnityEngine.Component __instance)
    {
        if (!GameplayAuthority.IsAuthority || __instance is null || __instance.WasCollected || !__instance) return;
        try { Note(__instance.Pointer, FireTarget.Other, 0, 0, 0, __instance.gameObject.name, __instance.transform.position); }
        catch (Exception error) { GameplayRuntime.ReportHandler("npc fire", error); }
    }

    private static void Note(IntPtr what, FireTarget target, int npc, int family, int index, string name, UnityEngine.Vector3 at)
    {
        var now = UnityEngine.Time.time;
        if (Told.TryGetValue(what, out var last) && now - last < RepeatSeconds && now >= last) return;
        if (Told.Count > 128) Told.Clear();
        Told[what] = now;
        var origin = Context.Count > 0 ? Context[^1] : default;
        var fire = new FireStart(target, npc, family, index, name, new Vector3(at.x, at.y, at.z), origin.Cause, origin.Player, origin.Spread);
        if (origin.Cause == FireCause.Unknown) _unknown++;
        else _known++;
        if (target == FireTarget.Body) NpcBodies.Lit(npc, origin.Player);
        Kept[_recent++ % MaximumRecent] = fire;
        if (Started != null && Queued.Count < MaximumQueued) Queued.Add(fire);
    }
}
