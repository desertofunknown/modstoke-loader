// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Modstoke.Loader;
using TheForest.Utils;
using UnityEngine;

namespace Modstoke.Sons.Gameplay;

/// <summary>Items that are a dive mask (definition kind <c>water.mask</c>): worn, the eye sees sharply under water.</summary>
public sealed record DiverMask(IReadOnlyList<int> Items);

/// <summary>Items that are fins (definition kind <c>water.fins</c>).</summary>
/// <param name="Swim">Times the swimming speed under water, at the same effort.</param>
/// <param name="Walk">Times the walking speed on land, where running and jumping are refused while they are worn.</param>
public sealed record DiverFins(IReadOnlyList<int> Items, float Swim, float Walk);

/// <summary>The dive gear a player wears, by item id; 0 where nothing is worn.</summary>
/// <param name="Suit">Neoprene from <c>water.suit</c> worn as dive gear; clothing the game puts on itself isn't here.</param>
public readonly record struct DiverGear(int Mask, int Fins, int Suit)
{
    public bool Any => Mask != 0 || Fins != 0 || Suit != 0;
}

/// <summary>A player wearing dive gear, with the network id of the entity other players see him as (0 offline).</summary>
public readonly record struct WornGear(PlayerKey Player, ulong Entity, DiverGear Gear);

// Dive gear is worn from the inventory, as clothing is, but through the Loader: a mod's own items can't be the game's
// clothing. The player's machine decides what it wears (it alone sees the inventory) and tells the authority, which
// checks the ids are gear for their place, keeps them in the world save, gives their warmth to the body and survival
// (ServerPlayerEnvironment.TryCopyWorn), widens the swim checks for fins and lists everyone's gear so other players see it.
public static partial class Diving
{
    /// <summary>The definition kind for dive masks (<c>defs</c>, schema 1).</summary>
    public const string MaskKind = "water.mask";
    /// <summary>The definition kind for fins (<c>defs</c>, schema 1).</summary>
    public const string FinsKind = "water.fins";
    /// <summary>The view a mask frame is drawn for unless its mod says otherwise: 70° high at 16:9.</summary>
    public const float MaskFrameFieldOfView = 70f, MaskFrameAspect = 16f / 9f;
    private const string GearIntent = "water.gear", GearSource = "modstoke.water:fins";
    private const int MostWorn = 64;
    // Gear kept in the save stays on for a few seconds before the inventory is checked, which may still be filling.
    private const float GearCheckSeconds = 1f, ResendSeconds = 3f, AdoptSeconds = 5f;
    private static readonly HashSet<int> Masks = new();
    private static readonly Dictionary<int, DiverFins> FinItems = new();
    private static readonly Dictionary<int, (Texture Frame, Vector2 View)> MaskFrames = new();
    private static readonly List<WornGear> Listing = new();
    private static IPlayerRecords<GearRecord> _gearRecords;
    private static NetStateKey<WornGear[]> _gearKey;
    private static WornGear[] _worn = Array.Empty<WornGear>();
    private static DiverGear _gear;
    // A mask put on under water fills, and the eye behind it sees as a bare eye does until it is cleared: head back, the
    // frame's top pressed, a breath blown out through the nose pushes the water out under the skirt. The clear is held on
    // the equalize keybind (both blow through the nose). A low-volume mask holds about 0.18 L, a full breath about 6 L
    // at the surface; held this long, a clear is done.
    private const string ClearIntent = "water.mask.clear";
    private const float ClearSeconds = .6f, DrainSeconds = 1f, MaskLitres = .18f, LungLitres = 6f;
    private static readonly Dictionary<PlayerKey, float> LastClear = new();
    private static IDisposable _finSwim, _finWalk, _finRun, _finSprint, _finJump;
    private static float _nextGearCheck, _sentAt = float.NegativeInfinity, _clearFrom = float.NaN, _outSince = float.NaN;
    private static bool _gearAdopted, _flooded, _floodHinted;
    private static int _clears;

    internal sealed class GearRecord
    {
        internal const int Version = 1;
        public int Mask, Fins, Suit;
    }

    /// <summary>This machine's player's dive gear.</summary>
    public static DiverGear LocalGear => _gear;

    /// <summary>Whether a mod defines a mask, so there is one to find: under water without one the view blurs.</summary>
    public static bool HasMasks => Masks.Count > 0;

    /// <summary>Everyone wearing dive gear in the world: the authority's list, this machine's player included.</summary>
    public static IReadOnlyList<WornGear> WornGear => _worn;

    /// <summary>Raised on the game thread when a player's gear changes: this machine's player as he puts it on, others on
    /// the authority as they tell it and on a client as the authority's list arrives.</summary>
    public static event Action<PlayerKey, DiverGear> GearChanged;

    /// <summary>A player's dive gear: this machine's own, anyone's on the authority, others' from the authority's list.</summary>
    public static bool TryReadGear(PlayerKey player, out DiverGear gear)
    {
        gear = default;
        if (!player.IsValid) return false;
        if (GameplayAuthority.TryGetLocalKey(out var local) && local == player)
        {
            gear = _gear;
            return true;
        }
        if (GameplayAuthority.IsAuthority)
        {
            if (_gearRecords is not { IsReady: true } || !_gearRecords.TryRead(player, out var record)) return false;
            gear = new DiverGear(record.Mask, record.Fins, record.Suit);
            return true;
        }
        foreach (var worn in _worn)
            if (worn.Player == player)
            {
                gear = worn.Gear;
                return true;
            }
        return false;
    }

    /// <summary>Whether this machine's player wears the item as dive gear.</summary>
    public static bool Wears(int item) => item > 0 && (_gear.Mask == item || _gear.Fins == item || _gear.Suit == item);

    /// <summary>Whether the item is dive gear: a mask, fins or neoprene some mod defines.</summary>
    public static bool IsGear(int item) => Place(item) != GearPlace.None;

    /// <summary>Puts on or takes off one of this machine's player's dive gear, as the inventory does with clothing. Putting
    /// on needs the item carried and replaces what was worn in its place; the authority is told.</summary>
    /// <remarks>A mask and fins go on and off in the water too, a suit only out of it. A mask put on with the head under
    /// water goes on flooded (<see cref="MaskFlooded"/>).</remarks>
    /// <returns>False for an item that is no dive gear, one not carried, a suit in the water, or on a dedicated server.</returns>
    public static bool TryWear(int item, bool on)
    {
        var place = Place(item);
        if (place == GearPlace.None || GameRuntime.Environment.IsDedicatedServer) return false;
        if (on && !Carried(item)) return false;
        var worn = In(_gear, place);
        if (!on && worn != item) return true;
        if (place == GearPlace.Suit && InWaterLocal(out _)) return false;
        SetLocalGear(With(_gear, place, on ? item : 0));
        if (place == GearPlace.Mask) SetFlooded(on && InWaterLocal(out var headUnder) && headUnder);
        SendGear();
        return true;
    }

    /// <summary>Whether a suit can go on or come off now: out of the water.</summary>
    public static bool CanChangeSuit => !InWaterLocal(out _);

    /// <summary>The frame a mask draws over the view, alpha how much of it the mask hides; the look mod lays it out and draws it.</summary>
    /// <remarks>Drawn for a 70° high view at 16:9 (<see cref="MaskFrameFieldOfView"/>).</remarks>
    public static void SetMaskFrame(int item, Texture frame) => SetMaskFrame(item, frame, MaskFrameFieldOfView, MaskFrameAspect);

    /// <summary>The frame a mask draws over the view, drawn for a camera of this vertical field of view (degrees) and aspect.</summary>
    /// <remarks>The frame is in the eye's angles, the edges past the drawing carry on, so a frame drawn for a wide view suits
    /// any narrower one.</remarks>
    public static void SetMaskFrame(int item, Texture frame, float fieldOfView, float aspect)
    {
        if (frame == null || !frame || !(fieldOfView is > 1f and < 179f) || !(aspect is > .1f and < 10f)) MaskFrames.Remove(item);
        else MaskFrames[item] = (frame, new Vector2(fieldOfView, aspect));
    }

    public static bool TryGetMaskFrame(int item, out Texture frame) => TryGetMaskFrame(item, out frame, out _);

    /// <summary>A mask's frame and the view it is drawn for: the vertical field of view (x, degrees) and the aspect (y).</summary>
    public static bool TryGetMaskFrame(int item, out Texture frame, out Vector2 drawnFor)
    {
        frame = null;
        drawnFor = default;
        if (!MaskFrames.TryGetValue(item, out var entry) || entry.Frame == null || !entry.Frame) return false;
        (frame, drawnFor) = entry;
        return true;
    }

    /// <summary>This machine's player's mask is full of water: under water the eye behind it sees as a bare eye does.</summary>
    public static bool MaskFlooded => _flooded && _gear.Mask != 0;

    /// <summary>Floods or clears this machine's player's worn mask without the lungs, as a test does; false with no mask on.</summary>
    public static bool TrySetMaskFlooded(bool flooded)
    {
        if (_gear.Mask == 0) return false;
        SetFlooded(flooded);
        return true;
    }

    // The share of a full breath a clear blows out: the mask's water pushed out by air at the depth's pressure.
    internal static float ClearShare(float depth) => MaskLitres * (1f + Math.Max(0f, depth) / 10f) / LungLitres;

    private static void SetFlooded(bool flooded)
    {
        _clearFrom = _outSince = float.NaN;
        _floodHinted = false;
        if (_flooded == flooded) return;
        _flooded = flooded;
        RuntimeEntryPoint.LogSource?.LogInfo("Diving: the mask is " + (flooded ? "flooded" : "clear") + ".");
    }

    // At 10 Hz while a flooded mask is worn: with the head out of the water a second the skirt is lifted and it drains;
    // under water it clears once the nose keybind has been held long enough, and the breath comes off the lungs.
    private static void TickMask(float now)
    {
        if (!_flooded) return;
        if (_gear.Mask == 0)
        {
            SetFlooded(false);
            return;
        }
        if (!InWaterLocal(out var headUnder) || !headUnder)
        {
            _clearFrom = float.NaN;
            if (float.IsNaN(_outSince)) _outSince = now;
            else if (now - _outSince >= DrainSeconds) SetFlooded(false);
            return;
        }
        _outSince = float.NaN;
        RegisterEqualize();
        if (!_keybind) return;
        if (!_floodHinted)
        {
            _floodHinted = true;
            Hud.Toast(new ToastSpec(LocalizationStartup.Text["water.diver.flooded"], HintSeconds, "water.mask") { Keybind = EqualizeKeybind });
        }
        if (!InputBindings.IsHeld(EqualizeKeybind))
        {
            _clearFrom = float.NaN;
            return;
        }
        if (float.IsNaN(_clearFrom)) _clearFrom = now;
        if (now - _clearFrom >= ClearSeconds) TryClearMask();
    }

    /// <summary>
    /// Blows a flooded mask clear through the nose under water, as holding the nose keybind does: the mask's water is
    /// pushed out by air at the depth's pressure, which comes off the lungs (on the server's clock for a joined diver).
    /// </summary>
    /// <returns>False when no flooded mask is worn with the head under water.</returns>
    public static bool TryClearMask()
    {
        if (!_flooded || _gear.Mask == 0 || !InWaterLocal(out var headUnder) || !headUnder) return false;
        var depth = PlayerWater.TryReadLocal(out var water) && float.IsFinite(water.Depth) ? water.Depth : 0f;
        Breathing.SpendAir(ClearShare(depth));
        if (Breathing.FollowsClock) NetIntents.TrySend(GameplayNet.LoaderModule, ClearIntent, ++_clears, out _);
        SetFlooded(false);
        Haptics.Play(Pop, 1, 0, "diver mask clear");
        return true;
    }

    private static bool InWaterLocal(out bool headUnder)
    {
        headUnder = false;
        if (!PlayerWater.TryReadLocal(out var water)) return false;
        headUnder = water.HeadUnder;
        return water.InWater || water.HeadUnder;
    }

    // A joined diver's clear, on the server's clock: the same share of the lungs, at the server's depth, at most once a
    // second and only from a diver it sees under water with a mask on.
    private static IntentVerdict OnClear(IntentContext<int> context)
    {
        if (context.IsLocal) return IntentVerdict.Accept();
        if (!TryReadGear(context.Sender, out var gear) || gear.Mask == 0) return IntentVerdict.Reject("No mask is worn.");
        if (!Breathing.TryReadDiver(context.Sender, out var body) || !body.Under) return IntentVerdict.Reject("The server isn't timing your dive.");
        var now = Time.unscaledTime;
        if (LastClear.TryGetValue(context.Sender, out var last) && now - last < 1f) return IntentVerdict.Reject("Too soon after the last clear.");
        LastClear[context.Sender] = now;
        body.Spend(ClearShare(body.Depth));
        return IntentVerdict.Accept();
    }

    // How much faster the fins a player wears let them swim on the authority; 1 without fins.
    internal static float FinsSwim(PlayerKey player)
        => TryReadGear(player, out var gear) && FinItems.TryGetValue(gear.Fins, out var fins) ? fins.Swim : 1f;

    // Fins move more water for the same effort (Zamparo et al. 2002): the body works as hard as it would at this speed
    // over the fins' gain.
    internal static float EffortSpeed(PlayerKey player, float speed) => speed / FinsSwim(player);

    // Worn dive gear counts as clothing for warmth and the suit's neoprene.
    internal static void AddWorn(PlayerKey player, List<int> clothing)
    {
        if (!TryReadGear(player, out var gear) || !gear.Any) return;
        foreach (var item in new[] { gear.Mask, gear.Fins, gear.Suit })
            if (item != 0 && !clothing.Contains(item)) clothing.Add(item);
    }

    private static void InstallGear()
    {
        Definitions.TryRegisterKind<DiverMask>(MaskKind, 1, TryParseMask, networked: true);
        Definitions.TryRegisterKind<DiverFins>(FinsKind, 1, TryParseFins, networked: true);
        _gearRecords = GameplayStore.RegisterPlayers<GearRecord>(GameplayNet.LoaderModule, GearIntent, GearRecord.Version, null, () => new GearRecord());
        _gearRecords.SetCompaction(record => record.Mask == 0 && record.Fins == 0 && record.Suit == 0 ? null : record);
        _gearKey = NetState.Register(GameplayNet.LoaderModule, GearIntent, NetScope.World, new WornCodec());
        _gearKey.Changed += ReceivedGear;
        NetIntents.Handle(GameplayNet.LoaderModule, GearIntent, new GearCodec(), OnGear);
        NetIntents.Handle(GameplayNet.LoaderModule, ClearIntent, NetCodecs.Int32, OnClear);
    }

    private static void RefreshGear()
    {
        Masks.Clear();
        foreach (var mask in Definitions.All<DiverMask>()) Masks.UnionWith(mask.Items);
        FinItems.Clear();
        foreach (var fins in Definitions.All<DiverFins>())
            foreach (var item in fins.Items)
                FinItems[item] = fins;
        // Put on again with the new numbers.
        ReleaseFins();
        // Fins change walking, running and jumping: hook them before play rather than at the first pair put on.
        if (FinItems.Count > 0 && !GameRuntime.Environment.IsDedicatedServer) PlayerModifiers.HookMovementAhead(acts: true);
    }

    // At 10 Hz: what is worn but no longer carried comes off, the fins' movement follows land and water, and the
    // authority lists everyone's gear.
    internal static void TickGear(float now)
    {
        if (!GameRuntime.IsWorldLoaded) return;
        if (!GameRuntime.Environment.IsDedicatedServer)
        {
            // The authority's own player wears again what the world save kept; a client takes it from the list.
            if (!_gearAdopted && GameplayAuthority.IsAuthority && _gearRecords is { IsReady: true } && GameplayAuthority.TryGetLocalKey(out var local))
            {
                _gearAdopted = true;
                _nextGearCheck = now + AdoptSeconds;
                if (_gearRecords.TryRead(local, out var record)) SetLocalGear(new DiverGear(record.Mask, record.Fins, record.Suit));
            }
            if (now >= _nextGearCheck && _gear.Any)
            {
                _nextGearCheck = now + GearCheckSeconds;
                var kept = _gear;
                foreach (var item in new[] { _gear.Mask, _gear.Fins, _gear.Suit })
                    if (item != 0 && (!IsGear(item) || Inventory.TryGetItemCount(item, out var count, out _) && count == 0))
                        kept = With(kept, Place(item), 0);
                if (kept != _gear)
                {
                    SetLocalGear(kept);
                    SendGear();
                }
                else if (!GameplayAuthority.IsAuthority && now - _sentAt > ResendSeconds && TryReadGearListed(out var listed) && listed != _gear)
                    SendGear();
            }
            TickMask(now);
            MoveInFins();
        }
        if (GameplayAuthority.IsAuthority) PublishGear();
    }

    private static void ResetGear()
    {
        _gear = default;
        _worn = Array.Empty<WornGear>();
        _gearAdopted = false;
        _flooded = false;
        LastClear.Clear();
        _sentAt = float.NegativeInfinity;
        _nextGearCheck = 0f;
        ReleaseFins();
    }

    private static void SetLocalGear(DiverGear gear)
    {
        if (gear == _gear) return;
        _gear = gear;
        if (GameplayAuthority.TryGetLocalKey(out var local)) RaiseGear(local, gear);
    }

    private static void SendGear()
    {
        _sentAt = Time.unscaledTime;
        NetIntents.TrySend(GameplayNet.LoaderModule, GearIntent, _gear, out _);
    }

    // Fins push the water under it and trip the feet on land: faster swimming, a slow shuffle and no running or jumping.
    private static void MoveInFins()
    {
        if (!FinItems.TryGetValue(_gear.Fins, out var fins))
        {
            ReleaseFins();
            return;
        }
        _finSwim ??= PlayerModifiers.Add(ModChannel.SwimSpeed, ModOp.Mul, fins.Swim, GearSource);
        _finWalk ??= PlayerModifiers.Add(ModChannel.WalkSpeed, ModOp.Mul, fins.Walk, GearSource);
        _finRun ??= PlayerModifiers.Add(ModChannel.RunSpeed, ModOp.Mul, fins.Walk, GearSource);
        _finJump ??= PlayerModifiers.Refuse(PlayerAct.Jump, GearSource);
        // The run button also sprints a swimmer, which fins don't stop.
        var fpc = LocalPlayer._FpCharacter_k__BackingField;
        var swimming = fpc is not null && !fpc.WasCollected && fpc && fpc._isAnimControllerSwimming;
        if (swimming) _finSprint = Release(_finSprint);
        else _finSprint ??= PlayerModifiers.Refuse(PlayerAct.Sprint, GearSource);
    }

    private static void ReleaseFins()
    {
        _finSwim = Release(_finSwim);
        _finWalk = Release(_finWalk);
        _finRun = Release(_finRun);
        _finSprint = Release(_finSprint);
        _finJump = Release(_finJump);
    }

    private static IDisposable Release(IDisposable hold)
    {
        hold?.Dispose();
        return null;
    }

    private static IntentVerdict OnGear(IntentContext<DiverGear> context)
    {
        var gear = context.Request;
        if (!Fits(gear.Mask, GearPlace.Mask) || !Fits(gear.Fins, GearPlace.Fins) || !Fits(gear.Suit, GearPlace.Suit))
            return IntentVerdict.Reject("That isn't dive gear for its place.");
        if (_gearRecords is not { IsReady: true, IsReadOnly: false }) return IntentVerdict.Reject("The world isn't ready.");
        var record = _gearRecords.GetOrCreate(context.Sender);
        if (record.Mask == gear.Mask && record.Fins == gear.Fins && record.Suit == gear.Suit) return IntentVerdict.Accept();
        // A suit goes on and off out of the water; the player's game asks again once he is out.
        if (!context.IsLocal && record.Suit != gear.Suit && PlayerWater.TryRead(context.Sender, out var water) && water.InWater)
            return IntentVerdict.Reject("A suit goes on and off out of the water.");
        record.Mask = gear.Mask;
        record.Fins = gear.Fins;
        record.Suit = gear.Suit;
        _gearRecords.Write(context.Sender, record);
        if (!context.IsLocal) RaiseGear(context.Sender, gear);
        return IntentVerdict.Accept();
    }

    private static bool Fits(int item, GearPlace place) => item == 0 || Place(item) == place;

    // Every present player with gear, with the entity the others see; sent only when it changes.
    private static void PublishGear()
    {
        Listing.Clear();
        if (_gear.Any && GameplayAuthority.TryGetLocalKey(out var local)) Listing.Add(new WornGear(local, LocalEntity(), _gear));
        if (BoltNetwork.isRunning && BoltNetwork.isServer && _gearRecords is { IsReady: true })
            foreach (var joined in ServerSessions.Players)
            {
                if (Listing.Count >= MostWorn) break;
                if (!GameplayAuthority.TryGetKey(joined.Session, out var key) || !_gearRecords.TryRead(key, out var record)) continue;
                var gear = new DiverGear(record.Mask, record.Fins, record.Suit);
                if (gear.Any) Listing.Add(new WornGear(key, joined.Binding is { IsRetired: false } binding ? binding.NetworkId : 0, gear));
            }
        if (Same(Listing, _worn)) return;
        _worn = Listing.ToArray();
        _gearKey?.TrySet(_worn);
    }

    private static ulong LocalEntity()
    {
        if (!BoltNetwork.isRunning) return 0;
        var entity = LocalPlayer.Entity;
        return entity is not null && !entity.WasCollected && entity && entity.isAttached ? entity.networkId.PackedValue : 0;
    }

    private static bool Same(List<WornGear> a, WornGear[] b)
    {
        if (a.Count != b.Length) return false;
        for (var i = 0; i < b.Length; i++)
            if (a[i] != b[i]) return false;
        return true;
    }

    // A client takes its own gear from the list once, as it joins (the server kept it in the world save); after that its
    // own choice stands and is sent again until the list shows it.
    private static void ReceivedGear(WornGear[] list)
    {
        if (GameplayAuthority.IsAuthority) return;
        var earlier = _worn;
        _worn = list ?? Array.Empty<WornGear>();
        GameplayAuthority.TryGetLocalKey(out var local);
        foreach (var worn in _worn)
        {
            if (worn.Player == local) continue;
            if (Array.FindIndex(earlier, e => e.Player == worn.Player && e.Gear == worn.Gear) < 0) RaiseGear(worn.Player, worn.Gear);
        }
        foreach (var gone in earlier)
            if (gone.Player != local && Array.FindIndex(_worn, w => w.Player == gone.Player) < 0) RaiseGear(gone.Player, default);
        if (_gearAdopted || !local.IsValid) return;
        _gearAdopted = true;
        _nextGearCheck = Time.unscaledTime + AdoptSeconds;
        if (TryReadGearListed(out var kept)) SetLocalGear(kept);
    }

    private static bool TryReadGearListed(out DiverGear gear)
    {
        gear = default;
        if (!GameplayAuthority.TryGetLocalKey(out var local)) return false;
        foreach (var worn in _worn)
            if (worn.Player == local)
            {
                gear = worn.Gear;
                return true;
            }
        return _gearKey is { Version: > 0 };
    }

    private static void RaiseGear(PlayerKey player, DiverGear gear)
    {
        var handlers = GearChanged;
        if (handlers == null) return;
        foreach (var handler in Delegate.EnumerateInvocationList(handlers))
        {
            try { handler(player, gear); }
            catch (Exception error) { GameplayRuntime.ReportHandler("dive gear", error); }
        }
    }

    private static bool Carried(int item) => Inventory.TryGetItemCount(item, out var count, out _) && count > 0;

    private enum GearPlace : byte { None, Mask, Fins, Suit }

    private static GearPlace Place(int item) => item <= 0 ? GearPlace.None : Masks.Contains(item) ? GearPlace.Mask
        : FinItems.ContainsKey(item) ? GearPlace.Fins : Suits.ContainsKey(item) ? GearPlace.Suit : GearPlace.None;

    private static int In(DiverGear gear, GearPlace place) => place switch
    {
        GearPlace.Mask => gear.Mask,
        GearPlace.Fins => gear.Fins,
        GearPlace.Suit => gear.Suit,
        _ => 0
    };

    private static DiverGear With(DiverGear gear, GearPlace place, int item) => place switch
    {
        GearPlace.Mask => gear with { Mask = item },
        GearPlace.Fins => gear with { Fins = item },
        GearPlace.Suit => gear with { Suit = item },
        _ => gear
    };

    private static string GearLine()
    {
        var line = "gear: " + Masks.Count + " mask(s), " + FinItems.Count + " fin item(s)";
        if (!_gear.Any) return line + "; none worn";
        line += "; wearing";
        if (_gear.Mask != 0) line += " mask " + _gear.Mask + (MaskFlooded ? " (flooded)" : "");
        if (FinItems.TryGetValue(_gear.Fins, out var fins)) line += " fins " + _gear.Fins + " (swim x" + N(fins.Swim) + ", walk x" + N(fins.Walk) + ")";
        if (_gear.Suit != 0) line += " suit " + _gear.Suit + " (" + N(Suits.GetValueOrDefault(_gear.Suit)) + " mm)";
        return line + "; " + _worn.Length + " listed";
    }

    private static bool TryParseMask(DefId id, JsonElement json, out DiverMask mask, out string error)
    {
        mask = null;
        var items = ReadItems(json);
        error = items.Length == 0 ? "it needs \"items\", the item ids that are masks" : null;
        if (error == null) mask = new DiverMask(items);
        return error == null;
    }

    private static bool TryParseFins(DefId id, JsonElement json, out DiverFins fins, out string error)
    {
        fins = null;
        var items = ReadItems(json);
        if (items.Length == 0) error = "it needs \"items\", the item ids that are fins";
        else if (!json.TryGetProperty("swim", out var swim) || !swim.TryGetSingle(out var faster) || !(faster is >= 1f and <= 2f))
            error = "\"swim\" runs from 1 to 2";
        else if (!json.TryGetProperty("walk", out var walk) || !walk.TryGetSingle(out var slower) || !(slower is >= 0.1f and <= 1f))
            error = "\"walk\" runs from 0.1 to 1";
        else
        {
            error = null;
            fins = new DiverFins(items, faster, slower);
        }
        return error == null;
    }

    private static int[] ReadItems(JsonElement json)
    {
        var items = new List<int>();
        if (json.TryGetProperty("items", out var list) && list.ValueKind == JsonValueKind.Array)
            foreach (var item in list.EnumerateArray())
                if (item.TryGetInt32(out var number) && number > 0) items.Add(number);
        return items.ToArray();
    }

    private sealed class GearCodec : INetCodec<DiverGear>
    {
        public void Write(BinaryWriter writer, in DiverGear value)
        {
            writer.Write(value.Mask);
            writer.Write(value.Fins);
            writer.Write(value.Suit);
        }

        public DiverGear Read(BinaryReader reader) => new(reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32());
    }

    private sealed class WornCodec : INetCodec<WornGear[]>
    {
        public void Write(BinaryWriter writer, in WornGear[] value)
        {
            var count = Math.Min(value?.Length ?? 0, MostWorn);
            writer.Write((byte)count);
            for (var i = 0; i < count; i++)
            {
                var worn = value[i];
                writer.Write(worn.Player.SteamId);
                writer.Write(worn.Entity);
                writer.Write(worn.Gear.Mask);
                writer.Write(worn.Gear.Fins);
                writer.Write(worn.Gear.Suit);
            }
        }

        public WornGear[] Read(BinaryReader reader)
        {
            var count = reader.ReadByte();
            if (count > MostWorn) throw new InvalidDataException();
            var list = new WornGear[count];
            for (var i = 0; i < count; i++)
                list[i] = new WornGear(new PlayerKey(reader.ReadUInt64()), reader.ReadUInt64(),
                    new DiverGear(reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32()));
            return list;
        }
    }
}
