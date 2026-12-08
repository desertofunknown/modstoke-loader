// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Globalization;
using HarmonyLib;
using Modstoke.Loader;
using Modstoke.Sons.Gameplay;
using global::Sons.Ai.Vail;
using global::Sons.Characters;

namespace Modstoke.Sons.Npc;

public enum VillageHold : byte
{
    /// <summary>The game decides, by the piece's scene fields.</summary>
    Native,
    /// <summary>Taken down now and kept down; the game's own tick takes it down again if anything shows it.</summary>
    Hidden,
    /// <summary>Stood up now (as soon as nobody stands within a few metres) and kept up.</summary>
    Shown
}

/// <summary>The game's own fields that decide when a village piece appears, read by its daily check.</summary>
/// <param name="StartDay">The game day from which it may appear.</param>
/// <param name="MinPopulation">How many must live in the village first.</param>
/// <param name="ChancePercent">The chance it appears on a daily check that allows it.</param>
/// <param name="LifetimeDays">Days it stands before it goes again (0: for good).</param>
/// <param name="CooldownDays">Days after it went before it may appear again.</param>
/// <remarks><c>new VillageGrowth()</c> is the shipped "day 0, anyone, always"; <c>default</c> is a 0 % chance.</remarks>
public readonly record struct VillageGrowth(int StartDay = 0, int MinPopulation = 0, float ChancePercent = 100, float LifetimeDays = 0, float CooldownDays = 0)
{
    public VillageGrowth() : this(0, 0, 100, 0, 0) { }
}

// Showing and hiding the pieces a village is built of, through the game's own growth fields, which every shipped piece
// has at "day 0, anyone, always". A hold is a change of those fields that the game's daily check agrees with, so the
// piece is shown or hidden by the game itself, networked and saved with the village. Holds are kept in the world save
// (modstoke / villages) with the mod that asked; a mod's holds apply only while it runs (NpcVillages.Own), and a save
// opened without the Loader gets the scene's fields back and the game's next daily check shows every piece again.
public static partial class NpcVillages
{
    private const string LoaderOwner = "modstoke";
    private const float HoldSeconds = 1f, ClearMetres = 8f, StoreWaitSeconds = 30f;
    private const int MaximumExtra = 4, MaximumPopulation = 12;
    private static readonly Dictionary<IntPtr, Held> Holds = new();
    private static readonly HashSet<string> Owners = new(StringComparer.Ordinal) { LoaderOwner };
    private static readonly Dictionary<int, (string Owner, int Scene)> Populations = new();
    private static readonly List<IntPtr> Dropped = new();
    private static readonly List<int> Zones = new();
    private static IWorldState<HoldRecord> _store;
    private static float _nextHold, _loadedAt = float.NaN;
    private static bool _settled;
    private static int _provisional;

    private sealed class Held
    {
        internal VillageObject Item;
        internal VillageGrowth Scene;
        internal string Owner;
        internal VillageHold Hold;
        internal VillageGrowth? Growth;
        internal IntPtr Key;
        internal int Zone, Index;
        internal bool Provisional, Waiting;
    }

    internal sealed class HoldRecord
    {
        public List<HoldRule> Rules { get; set; } = new();
    }

    // Index -1 is the village's population cap.
    internal sealed class HoldRule
    {
        public string Owner { get; set; }
        public int Zone { get; set; }
        public int Index { get; set; }
        public byte Hold { get; set; }
        public bool Grows { get; set; }
        public int StartDay { get; set; }
        public int MinPopulation { get; set; }
        public float Chance { get; set; }
        public float LifetimeDays { get; set; }
        public float CooldownDays { get; set; }
        public int MaxPopulation { get; set; }
    }

    /// <summary>A mod that keeps village holds says so once at start; holds a save keeps for a mod that is not running are left unapplied.</summary>
    public static void Own(string owner)
    {
        if (!string.IsNullOrWhiteSpace(owner)) Owners.Add(owner);
    }

    /// <summary>Holds one piece of a village shown or hidden, or gives it back to the game (Native).</summary>
    /// <param name="index">The piece's index, as <see cref="VillageObjectInfo.Index"/> gives it.</param>
    /// <remarks>Only huts and lookout towers: a stake holds a captive, a fire pit is the village's fire and a prayer
    /// effigy takes offerings, and the game ties those to the piece. A mutants' village is refused.</remarks>
    public static NpcActionResult Hold(string owner, int zoneId, int index, VillageHold hold)
    {
        if (!TryPiece(owner, zoneId, index, out var item, out var early)) return early;
        try
        {
            using var capture = Timings.MeasureCapture("Npc.Villages.Hold");
            var held = Take(item, owner, zoneId, index);
            held.Provisional = false;
            if (hold == VillageHold.Native && held.Growth == null) Give(held);
            else Apply(held, hold, held.Growth);
            SaveRule(owner, zoneId, index, hold, held.Growth, false);
            return new NpcActionResult(NpcActionStatus.Done, 1, item.name + (hold == VillageHold.Native ? " given back to the game" : " held " + hold.ToString().ToLowerInvariant())
                + " by " + owner + (held.Waiting ? " (waiting for nobody to stand there)" : ""));
        }
        catch (Exception error) { return HoldFault(error); }
    }

    /// <summary>Sets the game's own growth fields of a piece, or puts the scene's back (null).</summary>
    /// <remarks>The game's daily check then shows and hides the piece itself and tells every client.</remarks>
    public static NpcActionResult SetGrowth(string owner, int zoneId, int index, VillageGrowth? growth)
    {
        if (!TryPiece(owner, zoneId, index, out var item, out var early)) return early;
        try
        {
            using var capture = Timings.MeasureCapture("Npc.Villages.Hold");
            var held = Take(item, owner, zoneId, index);
            held.Provisional = false;
            if (growth == null && held.Hold == VillageHold.Native) Give(held);
            else Apply(held, held.Hold, growth);
            SaveRule(owner, zoneId, index, held.Hold, growth, false);
            return new NpcActionResult(NpcActionStatus.Done, 1, item.name + (growth is { } g ? " appears from day " + g.StartDay + " at " + g.MinPopulation
                + " people, " + g.ChancePercent.ToString("0", CultureInfo.InvariantCulture) + " %" : " grows as the scene has it"));
        }
        catch (Exception error) { return HoldFault(error); }
    }

    /// <summary>How many may live in a village, at most four above the scene's and twelve in all; null puts the scene's back.</summary>
    public static NpcActionResult SetMaxPopulation(string owner, int zoneId, int? max)
    {
        if (!HoldReady(owner, out var early)) return early;
        var entry = Zone(zoneId);
        if (entry == null) return new NpcActionResult(NpcActionStatus.NoTarget, 0, "no village has zone " + zoneId);
        var village = entry.Village;
        if (!Populations.TryGetValue(zoneId, out var kept)) Populations[zoneId] = kept = (owner, village._maxPopulation);
        var value = max is { } wanted ? Math.Clamp(wanted, 0, Math.Min(MaximumPopulation, kept.Scene + MaximumExtra)) : kept.Scene;
        village._maxPopulation = value;
        if (max == null) Populations.Remove(zoneId);
        else Populations[zoneId] = (owner, kept.Scene);
        SaveRule(owner, zoneId, -1, VillageHold.Native, null, max == null, value);
        Read(entry);
        return new NpcActionResult(NpcActionStatus.Done, 1, entry.Info.Name + " holds " + value + " people (the scene's " + kept.Scene + ")");
    }

    /// <summary>A piece as it stands, with its growth fields now.</summary>
    public static bool TryReadObject(int zoneId, int index, out VillageObjectInfo info, out VillageGrowth growth)
    {
        info = default;
        growth = default;
        var entry = Zone(zoneId);
        if (entry == null || !TryItem(entry.Village, index, out var item)) return false;
        growth = Fields(item);
        return TryDescribe(item, entry.Info.FamilyId, out info);
    }

    /// <summary>A village by the game's zone key, family or not.</summary>
    public static bool TryGetZone(int zoneId, out VillageInfo village)
    {
        var entry = Zone(zoneId);
        village = entry?.Info ?? default;
        return entry != null;
    }

    /// <summary>Gives back every hold an owner keeps, in one village or (zone 0) everywhere: the pieces' scene fields and
    /// the village's own population cap, now and in the save.</summary>
    public static void Release(string owner, int zoneId = 0)
    {
        Dropped.Clear();
        foreach (var (key, held) in Holds)
            if (held.Owner == owner && (zoneId == 0 || held.Zone == zoneId)) Dropped.Add(key);
        foreach (var key in Dropped)
            if (Holds.TryGetValue(key, out var held)) Give(held);
        GivePopulations(owner, zoneId);
        if (_store is { IsReady: true, IsReadOnly: false } store && store.TryRead(out var record) && record != null)
        {
            record.Rules.RemoveAll(rule => rule.Owner == owner && (zoneId == 0 || rule.Zone == zoneId));
            store.Write(record);
        }
    }

    // Once a second from the NPC runtime: the save's holds once the world and its document are both there, and holds
    // waiting for a player to step away.
    internal static void TickGrowth(float now)
    {
        if (!GameplayAuthority.IsAuthority || !GameRuntime.IsWorldLoaded || now < _nextHold) return;
        _nextHold = now + HoldSeconds;
        try
        {
            using var capture = Timings.MeasureCapture("Npc.Villages.Hold");
            if (!_settled) Settle(now);
            foreach (var held in Holds.Values)
                if (held.Waiting && Live(held.Item) && !Near(held.Item)) Show(held);
        }
        catch (Exception error) { GameplayRuntime.ReportHandler("village holds", error); }
    }

    internal static void DescribeHolds(List<string> lines)
    {
        lines.Add("village holds: " + Holds.Count + " held (" + _provisional + " from the load, " + (_settled ? "settled" : "waiting for the save") + "), owners "
            + string.Join(", ", Owners));
        foreach (var held in Holds.Values)
            lines.Add("  zone " + held.Zone + " #" + held.Index + " " + (Live(held.Item) ? held.Item.name : "gone") + ": " + held.Hold.ToString().ToLowerInvariant()
                + (held.Growth is { } g ? ", grows from day " + g.StartDay : "") + " by " + held.Owner + (held.Provisional ? " (from the load)" : "")
                + (held.Waiting ? " (waiting)" : ""));
    }

    private static void InstallGrowth(HarmonyLib.Harmony harmony, Action<string> warning)
    {
        _store ??= GameplayStore.RegisterWorld<HoldRecord>(LoaderOwner, "villages", 1, null, () => new HoldRecord());
        try
        {
            var loaded = AccessTools.Method(typeof(VillageObject), nameof(VillageObject.OnDeserialized), new[] { typeof(VillageManager.ObjectFlags) })
                ?? throw new MissingMethodException(nameof(VillageObject), nameof(VillageObject.OnDeserialized));
            harmony.Patch(loaded, postfix: new HarmonyMethod(typeof(NpcVillages), nameof(AfterDeserialized)));
        }
        catch (Exception error)
        {
            warning?.Invoke("Village holds are not kept across a load (a hidden hut comes back at the game's next daily check): " + error.Message);
        }
    }

    // A piece saved hidden would be shown again by the first daily check after a load: it is held hidden at once, and
    // let go once the save's own holds are known if none of them keeps it. A vanilla save never hits this.
    private static void AfterDeserialized(VillageObject __instance, VillageManager.ObjectFlags __0)
    {
        if ((__0 & VillageManager.ObjectFlags.Show) != 0 || !Live(__instance)) return;
        try
        {
            var village = __instance._village;
            var held = Take(__instance, LoaderOwner, Live(village) ? village._uniqueId : 0, __instance._villageObjectIdx);
            held.Provisional = true;
            held.Hold = VillageHold.Hidden;
            __instance._startDay = int.MaxValue;
            _provisional++;
            _settled = false;
        }
        catch (Exception error) { GameplayRuntime.ReportHandler("village load", error); }
    }

    private static void Settle(float now)
    {
        if (float.IsNaN(_loadedAt)) _loadedAt = now;
        var ready = _store is { IsReady: true } store && store.TryRead(out _);
        if (!ready && now - _loadedAt < StoreWaitSeconds) return;
        _settled = true;
        var applied = 0;
        if (ready && _store.TryRead(out var record) && record != null)
            foreach (var rule in record.Rules)
            {
                if (!Owners.Contains(rule.Owner ?? ""))
                {
                    RuntimeEntryPoint.LogSource?.LogInfo("[Villages] a hold on zone " + rule.Zone + " #" + rule.Index + " is not applied: owner " + rule.Owner + " is not running");
                    continue;
                }
                var entry = Zone(rule.Zone);
                if (entry == null) continue;
                if (rule.Index < 0)
                {
                    if (!Populations.ContainsKey(rule.Zone)) Populations[rule.Zone] = (rule.Owner, entry.Village._maxPopulation);
                    entry.Village._maxPopulation = rule.MaxPopulation;
                    applied++;
                    continue;
                }
                if (!TryItem(entry.Village, rule.Index, out var item)) continue;
                var held = Take(item, rule.Owner, rule.Zone, rule.Index);
                held.Provisional = false;
                Apply(held, (VillageHold)rule.Hold, rule.Grows ? new VillageGrowth(rule.StartDay, rule.MinPopulation, rule.Chance, rule.LifetimeDays, rule.CooldownDays) : null);
                applied++;
            }
        var released = 0;
        Dropped.Clear();
        foreach (var (key, held) in Holds)
            if (held.Provisional) Dropped.Add(key);
        foreach (var key in Dropped)
            if (Holds.TryGetValue(key, out var held))
            {
                Give(held);
                released++;
            }
        RuntimeEntryPoint.LogSource?.LogInfo("[Villages] " + applied + " hold(s) read from the save" + (ready ? "" : " (the save's document never came)")
            + (released > 0 ? "; " + released + " piece(s) from the load given back to the game" : ""));
    }

    private static void Apply(Held held, VillageHold hold, VillageGrowth? growth)
    {
        var item = held.Item;
        held.Hold = hold;
        held.Growth = growth;
        held.Waiting = false;
        var fields = growth ?? held.Scene;
        if (hold == VillageHold.Shown) fields = new VillageGrowth();
        if (hold == VillageHold.Hidden) fields = fields with { StartDay = int.MaxValue };
        Write(item, fields);
        if (hold == VillageHold.Hidden) item.ShowObject(false, true);
        else if (hold == VillageHold.Shown)
        {
            if (Near(item)) held.Waiting = true;
            else Show(held);
        }
    }

    private static void Show(Held held)
    {
        held.Waiting = false;
        if (!held.Item.gameObject.activeSelf) held.Item.ShowObject(true, true);
    }

    // Back to the game: the scene's own fields, and nothing shown or hidden by hand.
    private static void Give(Held held)
    {
        if (Live(held.Item)) Write(held.Item, held.Scene);
        Holds.Remove(held.Key);
    }

    // The scene's population cap back in every village an owner changed it in.
    private static void GivePopulations(string owner, int zoneId)
    {
        if (Populations.Count == 0) return;
        Zones.Clear();
        foreach (var (zone, kept) in Populations)
            if (kept.Owner == owner && (zoneId == 0 || zone == zoneId)) Zones.Add(zone);
        foreach (var zone in Zones)
        {
            Populations.Remove(zone, out var kept);
            if (Zone(zone) is not { } entry) continue;
            entry.Village._maxPopulation = kept.Scene;
            Read(entry);
        }
    }

    // A village the mutants took over loses every hold on it, its population cap with them: it is the mutants' now.
    private static void Overrun(int zoneId, CannibalVillage village)
    {
        if (Holds.Count == 0 && Populations.Count == 0) return;
        Dropped.Clear();
        foreach (var (key, held) in Holds)
            if (held.Zone == zoneId) Dropped.Add(key);
        var capped = Populations.Remove(zoneId, out var kept);
        if (Dropped.Count == 0 && !capped) return;
        foreach (var key in Dropped)
            if (Holds.TryGetValue(key, out var held)) Give(held);
        if (capped) village._maxPopulation = kept.Scene;
        RuntimeEntryPoint.LogSource?.LogInfo("[Villages] zone " + zoneId + " was taken by mutants; its holds are given back");
    }

    private static Held Take(VillageObject item, string owner, int zone, int index)
    {
        if (!Holds.TryGetValue(item.Pointer, out var held))
            Holds[item.Pointer] = held = new Held { Item = item, Key = item.Pointer, Scene = Fields(item), Zone = zone, Index = index };
        held.Owner = owner;
        return held;
    }

    private static bool TryPiece(string owner, int zoneId, int index, out VillageObject item, out NpcActionResult early)
    {
        item = null;
        if (!HoldReady(owner, out early)) return false;
        var entry = Zone(zoneId);
        if (entry == null) { early = new NpcActionResult(NpcActionStatus.NoTarget, 0, "no village has zone " + zoneId); return false; }
        if (entry.Village.IsCreepy) { early = new NpcActionResult(NpcActionStatus.Refused, 0, "mutants have taken that village"); return false; }
        if (!TryItem(entry.Village, index, out item)) { early = new NpcActionResult(NpcActionStatus.NoTarget, 0, "no piece #" + index + " in zone " + zoneId); return false; }
        var name = item.name;
        if (!name.StartsWith("Hut", StringComparison.Ordinal) && !name.StartsWith("LookOutTower", StringComparison.Ordinal))
        {
            early = new NpcActionResult(NpcActionStatus.Refused, 0, name.StartsWith("VillageCreepyStake", StringComparison.Ordinal)
                || name.StartsWith("CannibalCampFire", StringComparison.Ordinal) || name.StartsWith("EffigyPray", StringComparison.Ordinal)
                ? name + ": the game ties an actor, a fire or an offering to it" : name + ": only huts and lookout towers can be held");
            return false;
        }
        return true;
    }

    private static bool HoldReady(string owner, out NpcActionResult early)
    {
        early = default;
        if (!GameplayAuthority.IsAuthority) early = new NpcActionResult(NpcActionStatus.NotAuthority, 0, "only the host or server holds village pieces");
        else if (!GameRuntime.IsWorldLoaded) early = new NpcActionResult(NpcActionStatus.NoWorld, 0, null);
        else if (string.IsNullOrWhiteSpace(owner)) early = new NpcActionResult(NpcActionStatus.NoScope, 0, "a hold needs its owner's mod id");
        else return true;
        return false;
    }

    private static Entry Zone(int zoneId)
    {
        Refresh();
        foreach (var entry in Villages)
            if (Live(entry.Village) && entry.Info.ZoneId == zoneId) return entry;
        return null;
    }

    private static bool TryItem(CannibalVillage village, int index, out VillageObject item)
    {
        item = null;
        var objects = village._villageObjects;
        if (objects is null || objects.WasCollected) return false;
        for (var i = 0; i < objects.Count; i++)
            if (Live(objects[i]) && objects[i]._villageObjectIdx == index)
            {
                item = objects[i];
                return true;
            }
        return false;
    }

    private static VillageHold HoldOf(VillageObject item) => Holds.TryGetValue(item.Pointer, out var held) ? held.Hold : VillageHold.Native;

    private static VillageGrowth Fields(VillageObject item)
        => new(item._startDay, item._minPopulation, item._randomChance, item._lifetimeDays, item._respawnCooldownDays);

    private static void Write(VillageObject item, VillageGrowth fields)
    {
        item._startDay = fields.StartDay;
        item._minPopulation = fields.MinPopulation;
        item._randomChance = fields.ChancePercent;
        item._lifetimeDays = fields.LifetimeDays;
        item._respawnCooldownDays = fields.CooldownDays;
    }

    // A hut is never raised around someone standing in it.
    private static bool Near(VillageObject item)
    {
        var at = item.transform.position;
        var now = UnityEngine.Time.unscaledTime;
        if (now - AiPlayers.RefreshedAt > 1f || now < AiPlayers.RefreshedAt) AiPlayers.Refresh();
        foreach (var player in AiPlayers.All)
            if ((player.Position - at).sqrMagnitude <= ClearMetres * ClearMetres) return true;
        return false;
    }

    private static void SaveRule(string owner, int zone, int index, VillageHold hold, VillageGrowth? growth, bool remove, int population = 0)
    {
        if (_store is not { IsReady: true, IsReadOnly: false } store || !store.TryRead(out var record) || record == null) return;
        record.Rules.RemoveAll(rule => rule.Zone == zone && rule.Index == index);
        if (!remove && (hold != VillageHold.Native || growth != null || index < 0))
        {
            var g = growth ?? default;
            record.Rules.Add(new HoldRule
            {
                Owner = owner, Zone = zone, Index = index, Hold = (byte)hold, Grows = growth != null, StartDay = g.StartDay, MinPopulation = g.MinPopulation,
                Chance = g.ChancePercent, LifetimeDays = g.LifetimeDays, CooldownDays = g.CooldownDays, MaxPopulation = population
            });
        }
        store.Write(record);
    }

    private static NpcActionResult HoldFault(Exception error)
    {
        GameplayRuntime.ReportHandler("village hold", error);
        return new NpcActionResult(NpcActionStatus.Failed, 0, error.GetType().Name + ": " + error.Message);
    }

    private static void ResetGrowth()
    {
        Holds.Clear();
        Populations.Clear();
        _settled = false;
        _provisional = 0;
        _loadedAt = float.NaN;
    }
}
