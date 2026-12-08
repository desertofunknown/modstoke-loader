// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using Il2CppInterop.Runtime;
using Modstoke.Loader;
using Modstoke.Sons.Gameplay;
using global::Sons.Ai.Vail;
using global::Sons.Ai.Vail.StimuliTypes;
using Vector3 = System.Numerics.Vector3;

namespace Modstoke.Sons.Npc;

/// <summary>A village's own camp fire, the one its people sit and dance by.</summary>
/// <param name="Lit">Burning now. The village lights it itself, half-hourly whenever nobody stands within 30 m of it and
/// one of its people does, and it burns some game hours.</param>
/// <param name="Seats">The places round it the game hands out to those who sit by it.</param>
/// <param name="Taken">Those held by someone now.</param>
public readonly record struct VillageFire(int FamilyId, Vector3 Position, bool Lit, int Seats = 0, int Taken = 0);

/// <summary>The slap-fight ring by a village, one of the fifteen the island has.</summary>
/// <param name="Metres">From the village's centre.</param>
/// <param name="RestsHours">Game hours before the ring takes another fight (it rests three after each); 0 when it would.</param>
/// <param name="Fighting">A fight is on in it now.</param>
/// <param name="Waiting">One fighter stands in it waiting for a second.</param>
/// <param name="FirstNpc">The one who came in first (who waits, or fights), as <see cref="NpcInfo.Id"/>; 0 for nobody. The
/// ring is open to every family near it.</param>
/// <param name="SecondNpc">The one who came in second and fights him; 0 for nobody.</param>
/// <param name="Places">The fighters' places the game hands out.</param>
/// <param name="Taken">Those held by someone now.</param>
public readonly record struct VillageRing(int FamilyId, Vector3 Position, float Metres, float RestsHours, bool Fighting, bool Waiting,
    int FirstNpc = 0, int SecondNpc = 0, int Places = 0, int Taken = 0);

public static partial class NpcVillages
{
    /// <summary>How near the ring an NPC must stand for <see cref="TakeIntoRing"/>, in metres.</summary>
    public const float RingReachMetres = 4f;
    // The rings stand 4 to 24 m from their villages.
    private const float RingSearchMetres = 30f, RingRetrySeconds = 60f;
    private static readonly Dictionary<int, (FightClubStimuli Ring, float Until)> Rings = new();

    /// <summary>The AI's own night: its dance by the fire and its sleep in the huts wait for it.</summary>
    public static bool IsNight => GameplayAuthority.IsAuthority && GameRuntime.IsWorldLoaded && VailWorldSimulation.IsNight;

    /// <summary>The camp fire of the village a family lives in.</summary>
    public static bool TryReadFire(int familyId, out VillageFire fire)
    {
        fire = default;
        var stimulus = FireOf(familyId);
        if (stimulus == null) return false;
        var at = stimulus.transform.position;
        fire = new VillageFire(familyId, new Vector3(at.x, at.y, at.z), stimulus._lit, Count(stimulus, false), Count(stimulus, true));
        return true;
    }

    /// <summary>Where the seats round a family's camp fire lie, the places the game hands out to those who sit by it;
    /// returns how many were written.</summary>
    public static int CopyFireSeats(int familyId, Span<Vector3> into)
    {
        var places = FireOf(familyId)?._reservableLocations;
        if (places is null || places.WasCollected) return 0;
        var written = 0;
        for (var i = 0; i < places.Count && written < into.Length; i++)
            if (places[i]?._transform is { WasCollected: false } seat && seat)
            {
                var at = seat.position;
                into[written++] = new Vector3(at.x, at.y, at.z);
            }
        return written;
    }

    // Each seat of the family's fire and who holds it, for ai.villages.
    internal static void DescribeSeats(int familyId, List<string> lines)
    {
        var places = FireOf(familyId)?._reservableLocations;
        for (var i = 0; places is { WasCollected: false } && i < places.Count; i++)
            if (places[i] is { WasCollected: false } place && place._transform is { WasCollected: false } seat && seat)
            {
                var at = seat.position;
                lines.Add("    seat " + i + " at (" + at.x.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + ", "
                    + at.z.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + "), "
                    + (place._registered ? "held by npc " + IdOf(place._registeredTo) : "free"));
            }
    }

    /// <summary>The fight ring by the village a family lives in, if there is one within 30 m of its centre.</summary>
    public static bool TryReadRing(int familyId, out VillageRing ring)
    {
        ring = default;
        var club = RingOf(familyId, out var centre);
        if (club == null) return false;
        var at = club.transform.position;
        var position = new Vector3(at.x, at.y, at.z);
        var sim = VailWorldSimulation._instance;
        var since = sim is { WasCollected: false } && sim ? sim.TimeInHours - club._lastFightTimeHours : float.MaxValue;
        ring = new VillageRing(familyId, position, new System.Numerics.Vector2(position.X - centre.X, position.Z - centre.Z).Length(),
            club._cooldownHours > 0 && since < club._cooldownHours ? club._cooldownHours - since : 0, club._fightStarted, club.FighterIsWaiting(),
            IdOf(club._actor1), IdOf(club._actor2), Count(club, false), Count(club, true));
        return true;
    }

    /// <summary>Lets the ring by a family's village take a fight now, as if its last were long ago.</summary>
    /// <remarks>The game's own reset of the ring's rest. A fight under way goes on.</remarks>
    public static bool OpenRing(int familyId)
    {
        var club = RingOf(familyId, out _);
        if (club == null) return false;
        club.ResetCooldown();
        return true;
    }

    /// <summary>Counts an NPC standing at the ring by his family's village as come into it, as the game does when his
    /// fight's run tells it he arrived: the first in waits for a second, and the second starts the fight.</summary>
    /// <remarks>
    /// The game's own call. Its run tells it only now and then (once in three calls, 36 s late, and never for the man sent
    /// to join), so a caller that has seen him stand there at his part can say so. Refused while a fight is on, while the
    /// ring rests, and for one further than <see cref="RingReachMetres"/> from it; true for one already in.
    /// </remarks>
    public static bool TakeIntoRing(int npcId)
    {
        if (!GameplayAuthority.IsAuthority || !GameRuntime.IsWorldLoaded) return false;
        try
        {
            var actor = NpcDirectory.FindActor(npcId);
            if (actor == null || actor.IsDead() || actor.IsDying()) return false;
            var club = RingOf(actor.FamilyId, out _);
            if (club == null || club._fightStarted) return false;
            if (IdOf(club._actor1) == npcId || IdOf(club._actor2) == npcId) return true;
            var sim = VailWorldSimulation._instance;
            if (club._cooldownHours > 0 && sim is { WasCollected: false } && sim && sim.TimeInHours - club._lastFightTimeHours < club._cooldownHours) return false;
            if ((actor.transform.position - club.transform.position).sqrMagnitude > RingReachMetres * RingReachMetres) return false;
            club.OnActorReachedStimuli(actor._worldSimActor, actor);
            return IdOf(club._actor1) == npcId || IdOf(club._actor2) == npcId;
        }
        catch (Exception error)
        {
            GameplayRuntime.ReportHandler("village ring", error);
            return false;
        }
    }

    internal static CampFireStimuli FireOf(int familyId)
    {
        if (!GameplayAuthority.IsAuthority || !GameRuntime.IsWorldLoaded || familyId <= 0) return null;
        Refresh();
        try
        {
            foreach (var entry in Villages)
            {
                if (entry.Info.FamilyId != familyId || !Live(entry.Village)) continue;
                var fire = entry.Village._campFireStimuli;
                return Live(fire) ? fire : null;
            }
        }
        catch (Exception error) { GameplayRuntime.ReportHandler("village fire", error); }
        return null;
    }

    internal static FightClubStimuli RingOf(int familyId, out Vector3 centre)
    {
        centre = default;
        if (!GameplayAuthority.IsAuthority || !GameRuntime.IsWorldLoaded || familyId <= 0) return null;
        Refresh();
        try
        {
            foreach (var entry in Villages)
            {
                if (entry.Info.FamilyId != familyId || !Live(entry.Village)) continue;
                centre = entry.Info.Centre;
                return Ring(entry);
            }
        }
        catch (Exception error) { GameplayRuntime.ReportHandler("village ring", error); }
        return null;
    }

    // Every village's ring, looked for while the world comes up, so the first evening at one does not pay the search.
    internal static void WarmRings()
    {
        Refresh();
        try
        {
            using var capture = Timings.MeasureCapture("Npc.Villages.Rings");
            foreach (var entry in Villages)
                if (entry.Info.FamilyId > 0 && Live(entry.Village)) Ring(entry);
        }
        catch (Exception error) { GameplayRuntime.ReportHandler("village rings warm", error); }
    }

    private static FightClubStimuli Ring(Entry entry)
    {
        var zone = entry.Info.ZoneId;
        var now = UnityEngine.Time.unscaledTime;
        if (Rings.TryGetValue(zone, out var known) && (Live(known.Ring) || now < known.Until)) return Live(known.Ring) ? known.Ring : null;
        var centre = entry.Info.Centre;
        var found = Stimuli.GetClosestStimuli(new UnityEngine.Vector3(centre.X, centre.Y, centre.Z), RingSearchMetres, Il2CppType.Of<FightClubStimuli>())
            ?.TryCast<FightClubStimuli>();
        var ring = Live(found) ? found : null;
        // None found is asked again after a while: a ring that was not in the grid yet may be later.
        Rings[zone] = (ring, now + RingRetrySeconds);
        return ring;
    }

    // A stimulus's places, or those of them held by someone.
    private static int Count(MonoBehaviourStimuli stimulus, bool taken)
    {
        var places = stimulus._reservableLocations;
        if (places is null || places.WasCollected) return 0;
        var count = 0;
        for (var i = 0; i < places.Count; i++)
            if (!taken || places[i] is { WasCollected: false } place && place._registered) count++;
        return count;
    }

    private static int IdOf(VailActor actor) => actor is { WasCollected: false } && actor ? actor._worldSimUniqueId : 0;

    private static void ForgetRings() => Rings.Clear();
}
