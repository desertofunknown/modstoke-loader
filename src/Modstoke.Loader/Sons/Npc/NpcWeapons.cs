// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using HarmonyLib;
using Modstoke.Loader;
using Modstoke.Sons.Gameplay;
using RedLoader;
using global::Sons.Ai.Vail;
using UnityEngine;
using GameMelee = global::Sons.Gameplay.MeleeWeapon;

namespace Modstoke.Sons.Npc;

/// <summary>A weapon a mod gives NPCs to hold in place of the game's bone clubs.</summary>
/// <param name="ItemId">The game item whose model they hold, such as 477 for the crafted club; with a model of the mod's
/// own, the item shown where that model can't be (0 for none, which leaves the rig's own weapon in sight there).</param>
/// <param name="Damage">A hit's damage before the world's enemy damage setting; NaN keeps the rig's own (35 for a male's club).</param>
/// <param name="Weight">How hard a hit lands on a player: over 4 knocks him down unless he blocks, over 5 through a block
/// too; NaN keeps the rig's own. A holder who has knocked a player down hits with his own weight for the next 10 s.</param>
/// <param name="GripOffset">Moves the model in the hand, in metres, in the frame of the hand's weapon node, where the bone
/// clubs sit; zero leaves the item's model at its own pose there.</param>
/// <param name="GripEuler">Turns the model in the hand, in degrees, in the same frame.</param>
/// <param name="Model">A model of the mod's own to show instead of the item's.</param>
public readonly record struct NpcWeapon(int ItemId, float Damage = float.NaN, float Weight = float.NaN,
    System.Numerics.Vector3 GripOffset = default, System.Numerics.Vector3 GripEuler = default, NpcWeaponModel Model = null);

/// <summary>A model of a mod's own in an NPC's hand: art in an asset bundle beside the mod's assembly, drawn as
/// <see cref="ItemArt"/> draws it.</summary>
/// <param name="Code">The prefab's name in the bundle.</param>
/// <param name="Textures">The code of its texture set, when not its own.</param>
/// <param name="Scale">Its scale on the hand's weapon node, which is not the world's: about 0.83 draws a model of real size
/// at real size in a male's hand, about 0.735 in the heavy's.</param>
public sealed record NpcWeaponModel(System.Reflection.Assembly Owner, string Bundle, string Code, string Textures = null, float Scale = 1f);

/// <summary>A hit an NPC landed with a mod's weapon (authority).</summary>
/// <param name="Damage">What the hit carried, the world's enemy damage setting applied.</param>
/// <param name="Own">What his own club would have carried.</param>
/// <param name="Weight">The hit's weight; over 4 knocks a player down unless he blocks.</param>
/// <param name="Player">The player it landed on, when it was one.</param>
public readonly record struct NpcWeaponHit(int NpcId, string Weapon, float Damage, float Own, float Weight, PlayerKey Player);

/// <summary>Weapons mods give NPCs to hold in place of the game's bone clubs: how they look and how hard they hit.</summary>
/// <remarks>
/// A weapon is an entry of the game's own weapon chooser (the male rigs' left hand), added on each machine that
/// registered it and showing the item's model the way the game shows the torch it gives cannibals, or the mod's own model.
/// The heavy has no chooser: a weapon with a model of the mod's own goes in his right hand, drawn by his club's renderer
/// in place of the club, and his club's blows deal its numbers. The authority puts
/// an NPC on one (<see cref="TryHold"/>) by his durable id: while he is a full actor his club's collider deals the
/// weapon's damage and weight, and the game's own re-dressing (the night torch, a wake from the offscreen simulation)
/// keeps it. Modstoke clients are told who holds what by the NPC's network entity in one world value
/// (<c>modstoke/npc.weapons</c>), at join and within half a second of a change, and arm their copies the same way, since
/// a joined player's game works out the blows that land on him; a vanilla player takes the game's own. The outfit index
/// the game sends and saves stays its own, so a vanilla client, and a save loaded without the mod, show the game's bone
/// club. Register the same weapons on every side. Game thread.
/// </remarks>
public static class NpcWeapons
{
    private const float PublishSeconds = 0.5f, VictimMetres = 3f, KnockdownRestSeconds = 10f, SwingSeconds = 0.3f;
    private const int CopiesKept = 512;
    // A hit heavier than this knocks an unblocked player down (PlayerStats.Hit).
    private const float KnockdownWeight = 4f;
    private static readonly Dictionary<string, NpcWeapon> Registered = new(StringComparer.Ordinal);
    // The authority's holders by durable id, kept offscreen and back until they die or the world ends.
    private static readonly Dictionary<int, string> Held = new();
    // The actors armed here now (the authority's full actors, a client's copies), by actor, and their club colliders.
    private static readonly Dictionary<IntPtr, Armed> Actors = new();
    private static readonly Dictionary<IntPtr, (Armed Armed, int Index)> Clubs = new();
    // A client's: who the server says holds what, by entity, and each NPC copy's network behaviour by its entity.
    private static readonly Dictionary<ulong, string> Received = new();
    private static readonly Dictionary<ulong, VailActorNetworked> Copies = new();
    private static readonly List<Holder> Holders = new();
    private static readonly List<ulong> Stale = new();
    private static readonly HashSet<string> Refusals = new(StringComparer.Ordinal);
    private static NetStateKey<Holder[]> _key;
    private static Holder[] _sent = Array.Empty<Holder>();
    private static float _nextPublish;
    private static long _hits;
    private static bool _hooked, _modelsDue;
    // The male rig of the world's pools the first dressings are rehearsed on.
    private static VailActor _rehearsal;

    private readonly record struct Holder(ulong Entity, string Weapon);

    // An actor holding one of ours, with what its club colliders dealt before it took it up; Npc is 0 on a client.
    private sealed class Armed
    {
        internal int Npc;
        internal string Weapon;
        internal VailActor Actor;
        internal GameMelee[] Colliders;
        internal float[] Damage, Weight;
        // When his last blow was counted, and when his weapon's weight comes back after a knockdown (0 while it is on).
        internal float SwingAt, HeavyAgain;
    }

    /// <summary>A hit with a mod's weapon landed (authority).</summary>
    public static event Action<NpcWeaponHit> Struck;

    /// <summary>Registers a weapon NPCs can hold, under a net id that starts with the mod's own name.</summary>
    /// <remarks>Call it while the mod starts, the same on the server and on clients.</remarks>
    public static bool TryRegister(string id, NpcWeapon weapon, out string problem)
    {
        if (!GameplayNet.ValidId(id))
        {
            problem = "a weapon id is 1-64 lowercase letters, digits, '.', '_' or '-', not " + id + ".";
            return false;
        }
        if (weapon.ItemId <= 0 && weapon.Model == null || weapon.ItemId < 0 || weapon.Damage < 0 || weapon.Weight < 0)
        {
            problem = "a weapon needs a game item or a model of the mod's own, and no negative damage or weight.";
            return false;
        }
        if (weapon.Model is { } model && (model.Owner == null || string.IsNullOrEmpty(model.Bundle) || string.IsNullOrEmpty(model.Code) || !(model.Scale > 0)))
        {
            problem = "a weapon's model needs the mod's assembly, a bundle file, a code and a scale above 0.";
            return false;
        }
        Registered[id] = weapon;
        Hook();
        problem = null;
        return true;
    }

    /// <summary>Puts a weapon in an NPC's hand, or gives him his own back with null (authority).</summary>
    /// <remarks>
    /// True when he holds it now, or offscreen will as his actor wakes. Kept by his durable id offscreen and back until he
    /// dies, the world ends or another call changes it. False off the authority, for a weapon no mod registered here, and
    /// for a rig that can't hold it (<see cref="CanHold(int, string)"/>), which keeps its own, holds nothing of ours and
    /// says so once in the log; one armed offscreen whose rig turns out unable is let go as he wakes.
    /// </remarks>
    public static bool TryHold(int npc, string weapon)
    {
        if (!GameplayAuthority.IsAuthority || npc == 0 || weapon != null && !Registered.ContainsKey(weapon)) return false;
        if (weapon == null) Held.Remove(npc);
        else Held[npc] = weapon;
        _nextPublish = 0;
        var actor = NpcDirectory.FindActor(npc);
        return actor == null || Arm(actor, npc);
    }

    /// <summary>Whether an NPC near a player (a full actor here) has the weapon chooser that holds a mod's weapon: the
    /// male rigs do; the women, the heavy and Frank don't.</summary>
    public static bool CanHold(int npc) => NpcDirectory.FindActor(npc) is { } actor && NpcOutfits.HasChooser(actor);

    /// <summary>Whether an NPC near a player (a full actor here) can hold this weapon: a male rig any, the heavy one with a
    /// model of the mod's own.</summary>
    public static bool CanHold(int npc, string weapon)
        => Registered.TryGetValue(weapon ?? "", out var registered) && NpcDirectory.FindActor(npc) is { } actor && NpcOutfits.CanDress(actor, registered);

    /// <summary>The weapon of ours an NPC holds, or null (authority).</summary>
    public static string HeldBy(int npc) => Held.GetValueOrDefault(npc);

    /// <summary>The weapon of ours held by the NPC nearest a place within <paramref name="metres"/>, or null (any side).</summary>
    /// <remarks>A client knows only the NPCs the server told it about and whose copies it runs.</remarks>
    public static string HeldNear(System.Numerics.Vector3 at, float metres)
    {
        var place = new Vector3(at.X, at.Y, at.Z);
        string found = null;
        var nearest = metres * metres;
        void Consider(VailActor actor, string weapon)
        {
            if (weapon == null || actor is null || actor.WasCollected || !actor) return;
            var distance = (actor.transform.position - place).sqrMagnitude;
            if (distance > nearest) return;
            nearest = distance;
            found = weapon;
        }
        if (GameplayAuthority.IsAuthority)
            foreach (var armed in Actors.Values) Consider(armed.Actor, armed.Weapon);
        else
            foreach (var (entity, copy) in Copies)
                if (Received.TryGetValue(entity, out var weapon) && Carries(copy, entity)) Consider(copy._vailActor, weapon);
        return found;
    }

    private static void Hook()
    {
        if (_hooked) return;
        _hooked = true;
        try
        {
            var harmony = new HarmonyLib.Harmony(RuntimeEntryPoint.PluginGuid + ".sons-npc-weapons");
            harmony.Patch(AccessTools.Method(typeof(GameMelee), nameof(GameMelee.OnTriggerEnter))
                    ?? throw new MissingMethodException(nameof(GameMelee), nameof(GameMelee.OnTriggerEnter)),
                prefix: new HarmonyMethod(typeof(NpcWeapons), nameof(BeforeTrigger)), postfix: new HarmonyMethod(typeof(NpcWeapons), nameof(AfterTrigger)));
            harmony.Patch(AccessTools.Method(typeof(VailActorNetworked), nameof(VailActorNetworked.Attached))
                    ?? throw new MissingMethodException(nameof(VailActorNetworked), nameof(VailActorNetworked.Attached)),
                postfix: new HarmonyMethod(typeof(NpcWeapons), nameof(AfterAttached)));
            harmony.Patch(AccessTools.Method(typeof(VailWorldSimulation), nameof(VailWorldSimulation.Start))
                    ?? throw new MissingMethodException(nameof(VailWorldSimulation), nameof(VailWorldSimulation.Start)),
                postfix: new HarmonyMethod(typeof(NpcWeapons), nameof(AfterWorldStart)));
        }
        catch (Exception error)
        {
            RuntimeEntryPoint.LogSource?.LogWarning("NPC weapons are not counted when they hit, nor shown on clients' NPCs: " + error.Message);
        }
        _key = NetState.Register(GameplayNet.LoaderModule, "npc.weapons", NetScope.World, new HoldersCodec());
        _key.Changed += OnReceived;
        NpcDirectory.Activated += OnActivated;
        NpcDirectory.Deactivated += OnDeactivated;
        NpcDirectory.Died += OnDied;
        // Only as the world closes: WorldChanged follows the player's view, which leaves the world whenever the inventory,
        // a book or the pause menu opens.
        GameRuntime.SceneChanged += scene =>
        {
            if (scene.Phase == "Loaded" && scene.SceneKind is SceneKind.Title or SceneKind.Loading) Reset();
        };
        GlobalEvents.OnUpdate.Subscribe(Tick);
        Warmup.Prepare(typeof(NpcWeapons), typeof(NpcOutfits), typeof(HoldersCodec));
        ServerHosting.RegisterCommand("ai.loadout", "ai.loadout [metres | hold <npc id|nearest> <weapon|own> | grip <weapon> <x y z> <pitch yaw roll> "
            + "| hand <npc id|nearest>]: the weapons mods give NPCs and the NPCs this machine runs within metres of its player (30 unless given, every "
            + "one on a dedicated server), each with what it holds here and should hold and its club's damage and weight against its own; hold puts a "
            + "weapon in an NPC's hand on the server, which tells Modstoke clients; grip moves the weapon's model in the hand on this machine, and hand "
            + "reads the hand a weapon goes in (the node's frame and scale, the bones above it, the meshes it draws, its blows), for fitting it.", Describe);
    }

    // While the world loads: each item's model found, the chooser hooked and a first arming rehearsed on a male rig of
    // the world's pools, which the first NPC armed in play would otherwise pay for in his own frame (25 ms, then 2.5 ms
    // with the model and hook ready). The mods' own models wait for the world's start (PrepareModels): a synchronous bundle
    // read while the world's scenes still load lets them all in at once (tribes M2e).
    private static void AfterWorldStart(VailWorldSimulation __instance)
    {
        if (Registered.Count == 0) return;
        try
        {
            using var timing = Timings.MeasureCapture("Npc.Weapons.Prepare");
            foreach (var weapon in Registered.Values) NpcOutfits.Prepare(weapon);
            _rehearsal = MaleRig(__instance);
            if (_rehearsal != null) Rehearse(false);
            else RuntimeEntryPoint.LogSource?.LogInfo("[Npc] weapons not rehearsed: no NPC type of this world's pools has the weapon chooser");
            foreach (var weapon in Registered.Values) _modelsDue |= weapon.Model != null && !GameBuild.IsDedicatedServer;
        }
        catch (Exception error) { GameplayRuntime.ReportHandler("npc weapons at load", error); }
    }

    // In the dark between the loading screen and the world's fade in: the mods' own models made and dressed once.
    private static void PrepareModels()
    {
        _modelsDue = false;
        try
        {
            using var timing = Timings.MeasureCapture("Npc.Weapons.Models");
            foreach (var weapon in Registered.Values) NpcOutfits.PrepareModel(weapon);
            if (_rehearsal is { WasCollected: false } male && male) Rehearse(true);
        }
        catch (Exception error) { GameplayRuntime.ReportHandler("npc weapon models", error); }
    }

    // The pool's prefab is only read: its club colliders found as an arming finds them, its hand dressed in a copy.
    private static void Rehearse(bool models)
    {
        var clubs = ClubColliders(_rehearsal);
        var melee = clubs.Count > 0 ? clubs[0] : null;
        RuntimeEntryPoint.LogSource?.LogInfo("[Npc] " + (models ? "mods' models" : "weapons") + " rehearsed on " + _rehearsal.name + ": " + clubs.Count + " club collider(s)"
            + (melee != null ? ", damage " + F(melee._damage) + ", weight " + F(melee._meleeWeaponData?.Weight ?? float.NaN) : "") + "; "
            + NpcOutfits.Rehearse(_rehearsal, Registered, models));
    }

    // The first of the world's NPC types whose rig has the weapon chooser.
    private static VailActor MaleRig(VailWorldSimulation world)
    {
        var pools = world is { WasCollected: false } && world ? world._actorPools : null;
        var byType = pools is { WasCollected: false } && pools ? pools._poolsByType : null;
        for (var i = 0; byType is { WasCollected: false } && i < byType.Count; i++)
            if (byType[i]?.prefab is { WasCollected: false } prefab && prefab && NpcOutfits.HasChooser(prefab)) return prefab;
        return null;
    }

    // The actor now carries this NPC: whatever it held for another goes, and his weapon, if he has one, is put in its hand.
    // False when his rig can't hold it, and he is let go.
    private static bool Arm(VailActor actor, int npc)
    {
        if (Actors.TryGetValue(actor.Pointer, out var before))
        {
            if (before.Npc == npc && before.Weapon == Held.GetValueOrDefault(npc)) return true;
            Disarm(before, before.Npc != npc || !Held.ContainsKey(npc));
        }
        if (!Held.TryGetValue(npc, out var id) || Equip(actor, npc, id)) return true;
        Held.Remove(npc);
        return false;
    }

    // The weapon in the actor's hand: his club's colliders deal its numbers and his hand shows it. The authority's actors
    // and a Modstoke client's copies alike, since a joined player's game works out the hits on him from its own copy.
    // False when the rig holds nothing in the chooser's hand.
    private static bool Equip(VailActor actor, int npc, string id)
    {
        using var capture = Timings.MeasureCapture("Npc.Weapons.Arm");
        var weapon = Registered[id];
        if (!NpcOutfits.CanDress(actor, weapon))
        {
            Refuse(actor, id, NpcOutfits.HeavyClub(actor) == null ? "its rig has neither the game's weapon chooser nor the heavy's club"
                : "the heavy's club gives way only to a model of a mod's own");
            return false;
        }
        var colliders = ClubColliders(actor);
        if (colliders.Count == 0)
        {
            Refuse(actor, id, "its rig deals no blows with the hand it would hold it in");
            return false;
        }
        var armed = new Armed { Npc = npc, Weapon = id, Actor = actor, Colliders = colliders.ToArray(), Damage = new float[colliders.Count], Weight = new float[colliders.Count] };
        for (var i = 0; i < armed.Colliders.Length; i++)
        {
            var melee = armed.Colliders[i];
            armed.Damage[i] = melee._damage;
            armed.Weight[i] = melee._meleeWeaponData?.Weight ?? float.NaN;
            if (!float.IsNaN(weapon.Damage)) melee.SetDamage(weapon.Damage);
            if (!float.IsNaN(weapon.Weight)) melee.SetWeight(weapon.Weight);
            Clubs[melee.Pointer] = (armed, i);
        }
        Actors[actor.Pointer] = armed;
        if (NpcOutfits.Dress(actor, id, weapon) is { } unseen) Refuse(actor, id, unseen);
        return true;
    }

    // The club colliders of the hand a weapon of ours goes in: those whose held weapon is the chooser's node or holds it,
    // or the heavy's club blows, which hold no weapon.
    private static List<GameMelee> ClubColliders(VailActor actor)
    {
        var colliders = new List<GameMelee>();
        var chooser = actor._actorVariations is { WasCollected: false } variations && variations ? variations._weaponChooser : null;
        var hand = chooser is { WasCollected: false } && chooser;
        var heavy = !hand && NpcOutfits.HeavyClub(actor) != null;
        if (hand || heavy)
            foreach (var melee in actor.GetComponentsInChildren<GameMelee>(true))
                if (heavy ? melee.name == NpcOutfits.HeavyClubMelee
                    : melee._hasHeldWeapon && melee._heldWeapon is { WasCollected: false } held && held
                      && (held.transform.Pointer == chooser.transform.Pointer || chooser.transform.IsChildOf(held.transform)))
                    colliders.Add(melee);
        return colliders;
    }

    // Its colliders deal their own again, and its hand shows its own weapon when it is to.
    private static void Disarm(Armed armed, bool undress)
    {
        Actors.Remove(armed.Actor.Pointer);
        for (var i = 0; i < armed.Colliders.Length; i++)
        {
            var melee = armed.Colliders[i];
            Clubs.Remove(melee.Pointer);
            if (melee is null || melee.WasCollected || !melee) continue;
            melee.SetDamage(armed.Damage[i]);
            if (!float.IsNaN(armed.Weight[i])) melee.SetWeight(armed.Weight[i]);
        }
        if (undress && armed.Actor is { WasCollected: false } actor && actor) NpcOutfits.Undress(actor);
    }

    private static void Refuse(VailActor actor, string id, string why)
    {
        var key = actor._id + " " + id;
        if (Refusals.Add(key)) RuntimeEntryPoint.LogSource?.LogInfo("[Npc] a " + actor._id + " can't hold " + id + ": " + why);
    }

    private static void OnActivated(NpcInfo npc)
    {
        if (Held.Count == 0 && Actors.Count == 0) return;
        var actor = NpcDirectory.FindActor(npc.Id);
        if (actor != null) Arm(actor, npc.Id);
    }

    private static void OnDeactivated(NpcInfo npc) => Drop(npc.Id);

    // A body keeps nothing of ours: it shows the weapon the game gave the rig, as any dead cannibal does, and clients are
    // told at once.
    private static void OnDied(NpcDeath death)
    {
        Held.Remove(death.Id);
        _nextPublish = 0;
        Drop(death.Id);
    }

    // An actor that went offscreen or died, or went to another NPC since (whose own wake then armed it), carries nothing
    // of his now.
    private static void Drop(int npc)
    {
        foreach (var armed in Actors.Values)
            if (armed.Npc == npc)
            {
                Disarm(armed, true);
                return;
            }
    }

    // An actor still standing gets its own weapon back, the heavy his club's mesh and pose: forgotten, they would be
    // taken for his own at his next arming and kept by the pooled actor for good.
    private static void Reset()
    {
        foreach (var armed in new List<Armed>(Actors.Values)) Disarm(armed, true);
        Held.Clear();
        Received.Clear();
        Copies.Clear();
        _sent = Array.Empty<Holder>();
        _rehearsal = null;
        NpcOutfits.Reset();
    }

    // Not one of ours, and one of ours with no impact made yet in this swing.
    private static readonly Vector3 NotOurs = new(float.NaN, 0, 0), NoImpact = new(float.PositiveInfinity, 0, 0);

    private static void BeforeTrigger(GameMelee __instance, out Vector3 __state)
        => __state = Clubs.Count == 0 || !Clubs.ContainsKey(__instance.Pointer) ? NotOurs : __instance._cachedImpactData is { } data ? data._center : NoImpact;

    // The game sets the swing's impact centre just before it hands the impact to what was hit.
    private static void AfterTrigger(GameMelee __instance, Collider __0, Vector3 __state)
    {
        if (float.IsNaN(__state.x) || __instance._cachedImpactData is not { } data || Same(data._center, __state) || !Clubs.TryGetValue(__instance.Pointer, out var club)) return;
        // The swing's impact goes to each collider it meets, the player's several among them, in the same frame or the next:
        // it is one blow.
        var armed = club.Armed;
        var now = Time.unscaledTime;
        if (now - armed.SwingAt < SwingSeconds) return;
        armed.SwingAt = now;
        try
        {
            var multiplier = armed.Actor is { WasCollected: false } actor && actor ? actor._gameSettingsDamageMultiplier : 1f;
            var player = PlayerKey.None;
            if (__0 is { WasCollected: false } && __0) AiPlayers.TryFindNearest(__0.transform.position, VictimMetres, out player);
            _hits++;
            var weight = __instance._meleeWeaponData?.Weight ?? float.NaN;
            // A client's copies strike only its own player.
            if ((player.IsValid || !GameplayAuthority.IsAuthority) && weight > KnockdownWeight) Rest(armed);
            if (!GameplayAuthority.IsAuthority) return;
            var hit = new NpcWeaponHit(armed.Npc, armed.Weapon, data._originalRawDamage, armed.Damage[club.Index] * multiplier, weight, player);
            foreach (var handler in Struck?.GetInvocationList() ?? Array.Empty<Delegate>())
            {
                try { ((Action<NpcWeaponHit>)handler)(hit); }
                catch (Exception error) { GameplayRuntime.ReportHandler("npc weapon hit", error); }
            }
        }
        catch (Exception error) { GameplayRuntime.ReportHandler("npc weapon hit", error); }
    }

    private static bool Same(Vector3 a, Vector3 b) => a.x == b.x && a.y == b.y && a.z == b.z;

    // A knockdown is not followed by another from the same holder at once: his own weight until the rest is over.
    private static void Rest(Armed armed)
    {
        armed.HeavyAgain = Time.unscaledTime + KnockdownRestSeconds;
        for (var i = 0; i < armed.Colliders.Length; i++)
            if (!float.IsNaN(armed.Weight[i]) && armed.Colliders[i] is { WasCollected: false } melee && melee) melee.SetWeight(armed.Weight[i]);
    }

    private static void Rested()
    {
        foreach (var armed in Actors.Values)
        {
            if (armed.HeavyAgain == 0 || Time.unscaledTime < armed.HeavyAgain) continue;
            armed.HeavyAgain = 0;
            var weight = Registered[armed.Weapon].Weight;
            if (float.IsNaN(weight)) continue;
            foreach (var melee in armed.Colliders)
                if (melee is { WasCollected: false } && melee) melee.SetWeight(weight);
        }
    }

    // A client's NPC copy, new or taken from the pool for another NPC: it holds what the server says.
    private static void AfterAttached(VailActorNetworked __instance)
    {
        if (GameplayAuthority.IsAuthority || __instance is null || __instance.WasCollected) return;
        var entity = __instance.entity;
        if (entity is null || entity.WasCollected || !entity) return;
        var id = entity.networkId.PackedValue;
        if (Copies.Count >= CopiesKept) Prune();
        Copies[id] = __instance;
        Show(__instance, Received.GetValueOrDefault(id));
    }

    private static void Show(VailActorNetworked copy, string id)
    {
        var actor = copy._vailActor;
        if (actor is null || actor.WasCollected || !actor) return;
        if (id != null && !Registered.ContainsKey(id)) id = null;
        try
        {
            if (Actors.TryGetValue(actor.Pointer, out var armed))
            {
                if (armed.Weapon == id) return;
                Disarm(armed, id == null);
            }
            else if (id == null) NpcOutfits.Undress(actor);
            if (id != null) Equip(actor, 0, id);
        }
        catch (Exception error) { GameplayRuntime.ReportHandler("npc weapon on a copy", error); }
    }

    private static void OnReceived(Holder[] holders)
    {
        if (GameplayAuthority.IsAuthority) return;
        var before = new Dictionary<ulong, string>(Received);
        Received.Clear();
        foreach (var holder in holders) Received[holder.Entity] = holder.Weapon;
        foreach (var (entity, weapon) in Received)
            if (!before.Remove(entity, out var was) || was != weapon) ShowCopy(entity, weapon);
        foreach (var entity in before.Keys) ShowCopy(entity, null);
    }

    private static void ShowCopy(ulong entity, string weapon)
    {
        if (!Copies.TryGetValue(entity, out var copy)) return;
        if (Carries(copy, entity)) Show(copy, weapon);
        else Copies.Remove(entity);
    }

    private static bool Carries(VailActorNetworked copy, ulong entity)
    {
        if (copy is null || copy.WasCollected || !copy) return false;
        var attached = copy.entity;
        return attached is { WasCollected: false } && attached && attached.isAttached && attached.networkId.PackedValue == entity;
    }

    private static void Prune()
    {
        Stale.Clear();
        foreach (var (entity, copy) in Copies)
            if (!Carries(copy, entity)) Stale.Add(entity);
        foreach (var entity in Stale) Copies.Remove(entity);
    }

    private static void Tick()
    {
        if (_modelsDue && (GameRuntime.IsWorldStarting || GameRuntime.IsWorldLoaded)) PrepareModels();
        if (Actors.Count == 0 && _sent.Length == 0 || Time.unscaledTime < _nextPublish) return;
        _nextPublish = Time.unscaledTime + PublishSeconds;
        Rested();
        if (BoltNetwork.isRunning && BoltNetwork.isServer) Publish();
    }

    // On a server: the armed actors whose network copy exists, by entity, sent on when that list changes.
    private static void Publish()
    {
        using var timing = Timings.MeasureCapture("Npc.Weapons.Publish");
        try
        {
            Holders.Clear();
            foreach (var armed in Actors.Values)
            {
                var networked = armed.Actor is { WasCollected: false } actor && actor ? actor._actorNetworked : null;
                var entity = networked is { WasCollected: false } && networked ? networked.entity : null;
                if (entity is { WasCollected: false } && entity && entity.isAttached) Holders.Add(new Holder(entity.networkId.PackedValue, armed.Weapon));
            }
            Holders.Sort((a, b) => a.Weapon == b.Weapon ? a.Entity.CompareTo(b.Entity) : string.CompareOrdinal(a.Weapon, b.Weapon));
            if (Unchanged()) return;
            var sent = Holders.ToArray();
            if (_key.TrySet(sent)) _sent = sent;
        }
        catch (Exception error) { GameplayRuntime.ReportHandler("npc weapon holders", error); }
    }

    private static bool Unchanged()
    {
        if (Holders.Count != _sent.Length) return false;
        for (var i = 0; i < _sent.Length; i++)
            if (Holders[i] != _sent[i]) return false;
        return true;
    }

    // Grouped by weapon: its id once, then how many hold it and their entities, 8 bytes each.
    private sealed class HoldersCodec : INetCodec<Holder[]>
    {
        public void Write(BinaryWriter writer, in Holder[] value)
        {
            var groups = 0;
            for (var i = 0; i < value.Length; i++)
                if (i == 0 || value[i].Weapon != value[i - 1].Weapon) groups++;
            writer.Write((byte)groups);
            for (var i = 0; i < value.Length;)
            {
                var end = i;
                while (end < value.Length && value[end].Weapon == value[i].Weapon) end++;
                writer.Write(value[i].Weapon);
                writer.Write((ushort)(end - i));
                for (; i < end; i++) writer.Write(value[i].Entity);
            }
        }

        public Holder[] Read(BinaryReader reader)
        {
            var holders = new List<Holder>();
            for (int groups = reader.ReadByte(); groups > 0; groups--)
            {
                var weapon = reader.ReadString();
                if (!GameplayNet.ValidId(weapon)) throw new InvalidDataException();
                for (int count = reader.ReadUInt16(); count > 0; count--) holders.Add(new Holder(reader.ReadUInt64(), weapon));
            }
            return holders.ToArray();
        }
    }

    private static ServerHostReply Describe(ServerHostRequest request)
    {
        var args = request.Arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        try
        {
            switch (args.Length > 0 ? args[0] : "")
            {
                case "hold":
                    if (!GameplayAuthority.IsAuthority) return ServerHostReply.Ok(null, "NPCs are armed on the server, not here");
                    if (args.Length < 3) return ServerHostReply.Fail("invalid-arguments", "hold <npc id|nearest> <weapon|own>");
                    var npc = args[1] == "nearest" ? Nearest() : int.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out var given) ? given : 0;
                    var weapon = args[2] == "own" ? null : args[2];
                    return ServerHostReply.Ok(null, npc != 0 && TryHold(npc, weapon) ? "npc " + npc + " holds " + (weapon ?? "his own") + Read(NpcDirectory.FindActor(npc))
                        : "no NPC " + args[1] + " here, or no mod registered " + args[2]);
                case "grip":
                    return ServerHostReply.Ok(null, Grip(args));
                case "hand":
                    return ServerHostReply.Ok(null, Hand(args));
                default:
                    var metres = args.Length > 0 && float.TryParse(args[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var m) ? m : 30f;
                    return ServerHostReply.Ok(null, List(metres));
            }
        }
        catch (Exception error)
        {
            return ServerHostReply.Ok(null, "stopped: " + error.GetType().Name + " " + error.Message);
        }
    }

    private static string Grip(string[] args)
    {
        if (args.Length < 8 || !Registered.TryGetValue(args[1], out var weapon)) return "grip <weapon> <x y z> <pitch yaw roll>";
        var n = new float[6];
        for (var i = 0; i < 6; i++)
            if (!float.TryParse(args[i + 2], NumberStyles.Float, CultureInfo.InvariantCulture, out n[i])) return "grip <weapon> <x y z> <pitch yaw roll>";
        weapon = Registered[args[1]] = weapon with { GripOffset = new(n[0], n[1], n[2]), GripEuler = new(n[3], n[4], n[5]) };
        var moved = 0;
        foreach (var actor in Here())
            if (NpcOutfits.Regrip(actor, args[1], weapon)) moved++;
        return args[1] + " held at " + n[0] + " " + n[1] + " " + n[2] + ", turned " + n[3] + " " + n[4] + " " + n[5] + " in " + moved + " hand(s)";
    }

    // The hand a weapon of ours goes in, in its pose now: the node, the bones above it and the meshes under it in the
    // node's frame (metres of the node, which the rig scales), and the blows it deals.
    private static string Hand(string[] args)
    {
        var npc = args.Length < 2 || args[1] == "nearest" ? Nearest() : int.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out var given) ? given : 0;
        VailActor actor = null;
        foreach (var candidate in Here())
            if (candidate._worldSimUniqueId == npc) actor = candidate;
        var node = actor == null ? null : NpcOutfits.Hand(actor);
        if (node == null) return "hand <npc id|nearest>: no NPC " + (args.Length < 2 ? "nearest" : args[1]) + " here with a hand a weapon of ours goes in";
        var root = actor._visualRoot;
        var lines = new List<string>
        {
            "npc " + npc + " " + actor._id + ": node " + Path(node, 6) + " at " + V(node.position) + ", lossy scale " + V(node.lossyScale) + "; visual root scale "
                + (root is { WasCollected: false } && root ? V(root.localScale) : "none") + ", actor scale " + F(actor._actorScaleMult)
        };
        var parent = node.parent;
        for (var i = 0; i < 4 && parent != null; i++, parent = parent.parent)
            lines.Add("  " + parent.name + " at " + V(node.InverseTransformPoint(parent.position)) + " in the node's frame");
        foreach (var filter in node.GetComponentsInChildren<MeshFilter>(true))
        {
            var mesh = filter.sharedMesh;
            var part = filter.transform;
            var renderer = filter.GetComponent<Renderer>();
            lines.Add("  " + part.name + (part.gameObject.activeInHierarchy ? "" : " (off)") + (renderer != null && renderer && !renderer.enabled ? " (not drawn)" : "")
                + ": mesh " + (mesh == null || !mesh ? "none" : mesh.name + " centre " + V(mesh.bounds.center) + " extents " + V(mesh.bounds.extents))
                + "; at " + V(node.InverseTransformPoint(part.position)) + ", turned " + V((Quaternion.Inverse(node.rotation) * part.rotation).eulerAngles)
                + ", scale " + F(part.lossyScale.x / node.lossyScale.x));
        }
        foreach (var melee in ClubColliders(actor))
            lines.Add("  blows: " + melee.name + ", damage " + F(melee._damage) + ", weight " + F(melee._meleeWeaponData?.Weight ?? float.NaN));
        return string.Join("\n", lines);
    }

    private static string Path(Transform part, int levels)
    {
        var path = part.name;
        for (var parent = part.parent; parent != null && levels-- > 0; parent = parent.parent) path = parent.name + "/" + path;
        return path;
    }

    private static string V(Vector3 value) => "(" + value.x.ToString("0.####", CultureInfo.InvariantCulture) + ", " + value.y.ToString("0.####", CultureInfo.InvariantCulture)
        + ", " + value.z.ToString("0.####", CultureInfo.InvariantCulture) + ")";

    // Every NPC actor this machine runs: the authority's full actors, a client's copies.
    private static List<VailActor> Here()
    {
        var found = new List<VailActor>();
        if (GameplayAuthority.IsAuthority)
        {
            var manager = VailActorManager._instance;
            var actors = manager is null || manager.WasCollected || !manager ? null : manager._activeActors;
            if (actors is not null && !actors.WasCollected)
                for (var i = 0; i < actors.Count; i++)
                    if (actors[i] is { WasCollected: false } actor && actor) found.Add(actor);
        }
        else
            foreach (var (entity, copy) in Copies)
                if (Carries(copy, entity) && copy._vailActor is { WasCollected: false } actor && actor) found.Add(actor);
        return found;
    }

    // The living NPC with a hand a weapon of ours goes in nearest this machine's player.
    private static int Nearest()
    {
        var from = LocalPlace();
        var best = 0;
        var nearest = float.MaxValue;
        foreach (var actor in Here())
        {
            var metres = (actor.transform.position - from).sqrMagnitude;
            if (actor._isDead || NpcOutfits.Hand(actor) == null || metres >= nearest) continue;
            nearest = metres;
            best = actor._worldSimUniqueId;
        }
        return best;
    }

    private static string List(float metres)
    {
        var lines = new List<string> { "npc weapons: " + Registered.Count + " registered, " + _hits + " hit(s) landed with them here" };
        foreach (var (id, weapon) in Registered)
            lines.Add("  " + id + ": item " + weapon.ItemId + (weapon.Model != null ? ", model " + weapon.Model.Code + NpcOutfits.ModelState(weapon.Model) : "") + ", damage " + F(weapon.Damage) + ", weight " + F(weapon.Weight) + ", grip " + weapon.GripOffset + " " + weapon.GripEuler);
        lines.Add(GameplayAuthority.IsAuthority ? "  " + Held.Count + " NPC(s) hold one, " + Actors.Count + " armed as full actors, " + _sent.Length + " sent to clients (version " + (_key?.Version ?? 0) + ")"
            : "  the server arms " + Received.Count + " NPC(s) (version " + (_key?.Version ?? 0) + "); " + Copies.Count + " copies known");
        var from = LocalPlace();
        var all = GameBuild.IsDedicatedServer || from == Vector3.zero;
        foreach (var actor in Here())
        {
            var place = actor.transform.position;
            if (!all && (place - from).sqrMagnitude > metres * metres) continue;
            var entity = actor._actorNetworked is { WasCollected: false } networked && networked && networked.entity is { WasCollected: false } e && e && e.isAttached
                ? e.networkId.PackedValue : 0;
            var should = GameplayAuthority.IsAuthority ? Held.GetValueOrDefault(actor._worldSimUniqueId) : Received.GetValueOrDefault(entity);
            lines.Add("  " + (GameplayAuthority.IsAuthority ? "npc " + actor._worldSimUniqueId + " " : "") + actor._id + " entity " + entity + " at "
                + F(Mathf.Sqrt((place - from).sqrMagnitude)) + " m: shows " + (NpcOutfits.Shown(actor) ?? (NpcOutfits.Hand(actor) != null ? "nothing" : "no hand for ours"))
                + ", should hold " + (should ?? "his own") + Read(actor));
        }
        return string.Join("\n", lines);
    }

    // On the authority, what an armed actor's club deals now against its own.
    private static string Read(VailActor actor)
    {
        if (actor == null || !Actors.TryGetValue(actor.Pointer, out var armed)) return "";
        var melee = armed.Colliders[0];
        return melee is null || melee.WasCollected || !melee ? "" : "; club damage " + F(melee.GetDamage()) + " (own " + F(armed.Damage[0] * actor._gameSettingsDamageMultiplier)
            + "), weight " + F(melee._meleeWeaponData?.Weight ?? float.NaN) + " (own " + F(armed.Weight[0]) + ") on " + armed.Colliders.Length + " collider(s)";
    }

    private static Vector3 LocalPlace()
    {
        var local = GameBuild.IsDedicatedServer ? null : global::TheForest.Utils.LocalPlayer._Transform_k__BackingField;
        return local is { WasCollected: false } && local ? local.position : Vector3.zero;
    }

    private static string F(float value) => value.ToString("0.##", CultureInfo.InvariantCulture);
}
