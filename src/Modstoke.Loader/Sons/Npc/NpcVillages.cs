// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using HarmonyLib;
using Modstoke.Loader;
using Modstoke.Sons.Gameplay;
using global::Sons.Ai.Vail;
using global::Sons.Characters;
using Vector3 = System.Numerics.Vector3;

namespace Modstoke.Sons.Npc;

/// <summary>One cannibal village as the game places it.</summary>
/// <param name="FamilyId">The family that lives there, as <see cref="NpcInfo.FamilyId"/> names it.</param>
/// <param name="Centre">The village's own centre.</param>
/// <param name="Radius">Metres from the centre to its furthest hut, effigy or rack, and ten more.</param>
/// <param name="Creepy">Mutants have taken it over.</param>
/// <param name="ZoneId">The game's own key for the village, which its save uses.</param>
/// <param name="Name">The village's name in the scene, such as <c>CannibalVillage-30</c>: the same on every machine.</param>
/// <param name="MaxPopulation">How many may live there now (the scene's own unless a mod set it).</param>
/// <param name="Population">How many do now, in the game's own count.</param>
public readonly record struct VillageInfo(int FamilyId, Vector3 Centre, float Radius, bool Creepy, int Objects, int ZoneId = 0, string Name = null,
    int MaxPopulation = 0, int Population = 0);

/// <summary>A hut, effigy, rack or other object a village is built of.</summary>
/// <param name="Burning">The object's fire pit is lit. Only objects with a camp fire burn; huts and effigies break.</param>
/// <param name="Shown">It stands in the village now (the game's own test).</param>
/// <param name="Hold">What a mod holds it to, if anything (<see cref="NpcVillages.Hold"/>).</param>
public readonly record struct VillageObjectInfo(int FamilyId, int Index, string Name, Vector3 Position, bool Burning, bool Broken, bool Shown = true,
    VillageHold Hold = VillageHold.Native);

/// <summary>
/// A village object's fire was lit or the object was broken, as the game recorded it. The village lights its own fires,
/// so a lit fire is not something the nearest player did unless a mod knows better.
/// </summary>
/// <param name="Nearest">The player who stood nearest then, within <see cref="NpcVillages.BlameMetres"/>; invalid when nobody did.</param>
public readonly record struct VillageObjectChange(VillageObjectInfo Object, bool Burned, PlayerKey Nearest, float Metres);

/// <summary>The island's cannibal villages and what happens to what they are built of, on the authority.</summary>
/// <remarks>
/// Read from the game's own zones when first asked in a world, then one village a second in turn. Game thread only. A
/// village no family lives in yet has family 0 and answers no lookup. A change
/// is raised when the game tells a village object it has caught fire or been broken in play, never for what a save brings.
/// Who did it is not something the game records: the change names the nearest player, which is a guess a mod should
/// treat as one.
/// </remarks>
public static partial class NpcVillages
{
    public const float BlameMetres = 35f;
    private const float RefreshSeconds = 1f, Margin = 10f, MinimumRadius = 25f;
    private const int MaximumVillages = 64;
    private const float RepeatSeconds = 60f;
    private static readonly Dictionary<(int Family, int Index, bool Burned), float> Told = new();
    private static readonly List<Entry> Villages = new();
    private static float _readAt = float.NegativeInfinity;
    private static IntPtr _simulation;
    private static long _changes;
    private static int _next, _families;

    private sealed class Entry
    {
        internal CannibalVillage Village;
        internal VillageInfo Info;
        internal string Name;
        internal bool Seen;
    }

    /// <summary>A hut or effigy of a village caught fire or was broken.</summary>
    public static event Action<VillageObjectChange> ObjectChanged;

    /// <summary>Copies the villages; returns how many were written.</summary>
    public static int Copy(Span<VillageInfo> into)
    {
        Refresh();
        var written = 0;
        foreach (var entry in Villages)
        {
            if (written == into.Length) break;
            if (entry.Info.FamilyId > 0) into[written++] = entry.Info;
        }
        return written;
    }

    /// <summary>The village a family lives in.</summary>
    public static bool TryGet(int familyId, out VillageInfo village)
    {
        Refresh();
        foreach (var entry in Villages)
            if (entry.Info.FamilyId == familyId && familyId > 0)
            {
                village = entry.Info;
                return true;
            }
        village = default;
        return false;
    }

    /// <summary>The village whose ground a place lies on, within its radius and a margin, nearest centre first.</summary>
    public static bool TryFindAt(Vector3 place, float margin, out VillageInfo village, out float fromCentre)
    {
        Refresh();
        village = default;
        fromCentre = float.MaxValue;
        foreach (var entry in Villages)
        {
            var flat = new System.Numerics.Vector2(place.X - entry.Info.Centre.X, place.Z - entry.Info.Centre.Z).Length();
            if (entry.Info.FamilyId <= 0 || flat > entry.Info.Radius + margin || flat >= fromCentre) continue;
            village = entry.Info;
            fromCentre = flat;
        }
        return fromCentre < float.MaxValue;
    }

    /// <summary>Copies what a village is built of; returns how many were written.</summary>
    public static int CopyObjects(int familyId, Span<VillageObjectInfo> into)
    {
        Refresh();
        if (!GameplayAuthority.IsAuthority || !GameRuntime.IsWorldLoaded) return 0;
        try
        {
            foreach (var entry in Villages)
            {
                if (familyId <= 0 || entry.Info.FamilyId != familyId || !Live(entry.Village)) continue;
                var objects = entry.Village._villageObjects;
                if (objects is null || objects.WasCollected) return 0;
                var written = 0;
                for (var i = 0; i < objects.Count && written < into.Length; i++)
                    if (TryDescribe(objects[i], familyId, out var info)) into[written++] = info;
                return written;
            }
        }
        catch (Exception error) { GameplayRuntime.ReportHandler("village objects", error); }
        return 0;
    }

    internal static void Install(HarmonyLib.Harmony harmony, Action<string> warning)
    {
        try
        {
            var burning = AccessTools.Method(typeof(VillageObject), nameof(VillageObject.OnBurningChanged), new[] { typeof(bool) })
                ?? throw new MissingMethodException(nameof(VillageObject), nameof(VillageObject.OnBurningChanged));
            var broken = AccessTools.Method(typeof(VillageObject), nameof(VillageObject.OnBreakFlagSet),
                    new[] { typeof(VillageManager.ObjectFlags), typeof(bool) })
                ?? throw new MissingMethodException(nameof(VillageObject), nameof(VillageObject.OnBreakFlagSet));
            harmony.Patch(burning, postfix: new HarmonyMethod(typeof(NpcVillages), nameof(AfterBurning)));
            harmony.Patch(broken, postfix: new HarmonyMethod(typeof(NpcVillages), nameof(AfterBroken)));
        }
        catch (Exception error)
        {
            warning?.Invoke("Village objects are not watched, so a burned or broken hut is not told to mods: " + error.Message);
        }
        try
        {
            var named = AccessTools.Method(typeof(CannibalVillage), "InitializeStimuli", new[] { typeof(int) })
                ?? throw new MissingMethodException(nameof(CannibalVillage), "InitializeStimuli");
            harmony.Patch(named, postfix: new HarmonyMethod(typeof(NpcVillages), nameof(AfterFamilyNamed)));
        }
        catch (Exception error)
        {
            warning?.Invoke("A village's family is read in turn, so a new one is seen up to a minute late: " + error.Message);
        }
        InstallGrowth(harmony, warning);
    }

    // Changes on the first read of a world; 0 while no village is known here.
    internal static int FamiliesRevision()
    {
        Refresh();
        return Villages.Count > 0 ? _families : 0;
    }

    // A scene change: the world's objects, and with them any hold on them, are gone.
    internal static void Reset()
    {
        ResetGrowth();
        Forget();
    }

    private static void Forget()
    {
        Villages.Clear();
        NpcFamilies.Forget();
        ForgetRings();
        Told.Clear();
        _readAt = float.NegativeInfinity;
        _simulation = IntPtr.Zero;
    }

    internal static void Describe(List<string> lines)
    {
        Refresh();
        lines.Add("villages: " + Villages.Count + " known, " + _changes + " object change(s) told");
        foreach (var entry in Villages)
        {
            if (entry.Info.FamilyId <= 0 && entry.Info.Objects == 0) continue;
            lines.Add("  family " + entry.Info.FamilyId + ", zone " + entry.Info.ZoneId + " " + entry.Info.Name + " at (" + F(entry.Info.Centre.X) + ", "
                + F(entry.Info.Centre.Y) + ", " + F(entry.Info.Centre.Z) + "), radius " + F(entry.Info.Radius) + " m, " + entry.Info.Objects + " object(s), "
                + entry.Info.Population + "/" + entry.Info.MaxPopulation + " people" + (entry.Info.Creepy ? ", taken by mutants" : ""));
        }
    }

    private static void AfterBurning(VillageObject __instance, bool __0)
    {
        if (__0) Changed(__instance, true);
    }

    // A load sets the flags the save holds; that is the game restoring, not something being done now.
    private static void AfterBroken(VillageObject __instance, VillageManager.ObjectFlags __0, bool __1)
    {
        if (!__1 && (__0 & VillageManager.ObjectFlags.Broken) != 0) Changed(__instance, false);
    }

    // The game names a village's family again as each of its people is added to it: a change is known at once, not
    // when that village's turn to be read comes round.
    private static void AfterFamilyNamed(CannibalVillage __instance, int __0)
    {
        if (__0 <= 0 || Villages.Count == 0 || !GameplayAuthority.IsAuthority) return;
        try
        {
            foreach (var entry in Villages)
            {
                if (entry.Village is not { WasCollected: false } village || village.Pointer != __instance.Pointer) continue;
                if (entry.Info.FamilyId != __0) Renumbered(entry, entry.Info.FamilyId, __0);
                return;
            }
        }
        catch (Exception error) { GameplayRuntime.ReportHandler("village family", error); }
    }

    // The family that lived there before keeps its number and its people: only the village is another's.
    private static void Renumbered(Entry entry, int was, int family)
    {
        entry.Info = entry.Info with { FamilyId = family };
        RuntimeEntryPoint.LogSource?.LogInfo("[Families] " + entry.Name + " (zone " + entry.Info.ZoneId + ") is family " + family + "'s now (was family "
            + was + "'s)");
    }

    private static void Changed(VillageObject item, bool burned)
    {
        if (ObjectChanged == null) return;
        try
        {
            if (!GameplayAuthority.IsAuthority || GameplayFeeders.Restoring || !Live(item)) return;
            var village = item._village;
            if (!Live(village)) return;
            var family = village.GetFamilyId();
            if (family <= 0 || !TryDescribe(item, family, out var info)) return;
            // The fire spreads through an object's parts and tells each: one object is one change in a minute.
            var now = UnityEngine.Time.unscaledTime;
            var key = (family, info.Index, burned);
            if (Told.TryGetValue(key, out var at) && now - at < RepeatSeconds && now >= at) return;
            if (Told.Count > 256) Told.Clear();
            Told[key] = now;
            var nearest = default(PlayerKey);
            var metres = BlameMetres;
            if (now - AiPlayers.RefreshedAt > 1f || now < AiPlayers.RefreshedAt) AiPlayers.Refresh();
            foreach (var player in AiPlayers.All)
            {
                var distance = Vector3.Distance(new Vector3(player.Position.x, player.Position.y, player.Position.z), info.Position);
                if (distance > metres) continue;
                metres = distance;
                nearest = player.Key;
            }
            _changes++;
            var change = new VillageObjectChange(info, burned, nearest, nearest.IsValid ? metres : 0);
            foreach (var handler in ObjectChanged.GetInvocationList())
            {
                try { ((Action<VillageObjectChange>)handler)(change); }
                catch (Exception error) { GameplayRuntime.ReportHandler("village object", error); }
            }
        }
        catch (Exception error) { GameplayRuntime.ReportHandler("village object", error); }
    }

    private static bool TryDescribe(VillageObject item, int family, out VillageObjectInfo info)
    {
        info = default;
        if (!Live(item)) return false;
        var position = item.transform.position;
        info = new VillageObjectInfo(family, item._villageObjectIdx, item.name, new Vector3(position.x, position.y, position.z),
            item.HasFlags(VillageManager.ObjectFlags.Burning), item.HasFlags(VillageManager.ObjectFlags.Broken), item.gameObject.activeSelf,
            HoldOf(item));
        return true;
    }

    // The first ask in a world reads every village, which happens as the world comes up; after that one village a
    // second is read again in turn, so a family that moved in or a takeover is seen without a long frame.
    private static void Refresh()
    {
        if (!GameplayAuthority.IsAuthority || !GameRuntime.IsWorldLoaded)
        {
            if (Villages.Count > 0 || _simulation != IntPtr.Zero) Forget();
            return;
        }
        var now = UnityEngine.Time.unscaledTime;
        var sim = VailWorldSimulation._instance;
        var pointer = sim is null || sim.WasCollected || !sim ? IntPtr.Zero : sim.Pointer;
        if (pointer == IntPtr.Zero)
        {
            if (Villages.Count > 0) Forget();
            return;
        }
        try
        {
            if (pointer != _simulation)
            {
                Forget();
                _simulation = pointer;
                _readAt = now;
                using var capture = Timings.MeasureCapture("Npc.Villages");
                var zones = sim.GetVailZones();
                if (zones is null || zones.WasCollected) return;
                for (var i = 0; i < zones.Count && Villages.Count < MaximumVillages; i++)
                {
                    var village = zones[i]?.TryCast<CannibalVillage>();
                    if (!Live(village)) continue;
                    var entry = new Entry { Village = village };
                    Read(entry);
                    Villages.Add(entry);
                }
                _families++;
                return;
            }
            if (Villages.Count == 0 || now - _readAt < RefreshSeconds && now >= _readAt) return;
            _readAt = now;
            using var one = Timings.MeasureCapture("Npc.Villages");
            Read(Villages[_next++ % Villages.Count]);
        }
        catch (Exception error) { GameplayRuntime.ReportHandler("villages", error); }
    }

    private static void Read(Entry entry)
    {
        var village = entry.Village;
        var was = entry.Info.FamilyId;
        if (!Live(village))
        {
            entry.Info = default;
            return;
        }
        var centre = village._villageCenterPos;
        // A village placed without a centre of its own stands where its object does.
        if (centre == default) centre = village.transform.position;
        var radius = MinimumRadius - Margin;
        var objects = village._villageObjects;
        var count = 0;
        if (objects is not null && !objects.WasCollected)
            for (var o = 0; o < objects.Count; o++)
            {
                var item = objects[o];
                if (!Live(item)) continue;
                count++;
                var offset = item.transform.position - centre;
                offset.y = 0;
                radius = Math.Max(radius, offset.magnitude);
            }
        if (village.IsCreepy) Overrun(village._uniqueId, village);
        entry.Info = new VillageInfo(village.GetFamilyId(), new Vector3(centre.x, centre.y, centre.z), radius + Margin, village.IsCreepy, count,
            village._uniqueId, entry.Name ??= village.name, village._maxPopulation, village._actorCount);
        if (entry.Seen && entry.Info.FamilyId != was) Renumbered(entry, was, entry.Info.FamilyId);
        entry.Seen = true;
    }

    private static bool Live(UnityEngine.Object value) => value is not null && !value.WasCollected && value;

    private static string F(float value) => value.ToString("0", System.Globalization.CultureInfo.InvariantCulture);
}
