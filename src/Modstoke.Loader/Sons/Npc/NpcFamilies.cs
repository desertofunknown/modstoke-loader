// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Globalization;
using global::Sons.Ai.Vail;

namespace Modstoke.Sons.Npc;

/// <summary>A family as the same people across world loads, launches and the save.</summary>
/// <param name="Family">The game's number for the family, which it saves with each of its people.</param>
/// <param name="Member">The durable id (<see cref="NpcInfo.Id"/>) of its newest member when it was keyed.</param>
public readonly record struct FamilyKey(int Family, int Member)
{
    public bool IsValid => Family > 0 && Member > 0;

    /// <summary><c>family 231 1762</c>, as <see cref="TryParse"/> reads it back.</summary>
    public override string ToString()
        => "family " + Family.ToString(CultureInfo.InvariantCulture) + " " + Member.ToString(CultureInfo.InvariantCulture);

    public static bool TryParse(string text, out FamilyKey key)
    {
        key = default;
        var words = text?.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words is not { Length: 3 } || words[0] != "family"
            || !int.TryParse(words[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var family)
            || !int.TryParse(words[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var member)) return false;
        key = new FamilyKey(family, member);
        return key.IsValid;
    }
}

/// <summary>Which family is which across world loads and in the save.</summary>
/// <remarks>
/// Authority, game thread, while a world is loaded. The game saves each NPC with its family's number and keeps that
/// number when the world loads again, in the same process or another launch, so the number is the family. A village is
/// only where a family lives: the game names as a village's family the last family whose people it adds to the village's
/// zone, so when the world simulation adds another family's people there the village is theirs, and the family that
/// lived there goes on beside it under its own number. A number whose people are all gone from the save can be given to
/// a new family, so what a mod keeps for a family it keeps under the family's <see cref="FamilyKey"/>, which names one of
/// its people, and binds back with <see cref="FamilyOf"/> whenever <see cref="Revision"/> changes.
/// </remarks>
public static class NpcFamilies
{
    private static readonly Dictionary<int, FamilyKey> Keys = new();

    /// <summary>Changes when a world loads, which is when to bind keys again; 0 while no world is loaded on this authority.</summary>
    public static int Revision => NpcVillages.FamiliesRevision();

    /// <summary>The key of the family with this number now (<see cref="NpcInfo.FamilyId"/>). False when no family has it.</summary>
    /// <remarks>Made once a world, from the newest member the game lists for the family then.</remarks>
    public static bool TryGetKey(int familyId, out FamilyKey key)
    {
        key = default;
        if (familyId <= 0 || Revision == 0) return false;
        if (Keys.TryGetValue(familyId, out key)) return true;
        var newest = 0;
        var members = Members(familyId);
        for (var i = 0; members != null && i < members.Count; i++)
            if (members[i] is { WasCollected: false } member) newest = Math.Max(newest, member._uniqueId);
        if (newest <= 0) return false;
        Keys[familyId] = key = new FamilyKey(familyId, newest);
        return true;
    }

    /// <summary>
    /// The key's family number in this world while the game still lists any of the people the key was made from; 0 when
    /// it lists none of them (the number is nobody's here, or a new family's).
    /// </summary>
    public static int FamilyOf(FamilyKey key)
    {
        if (!key.IsValid || Revision == 0) return 0;
        var members = Members(key.Family);
        // The game's durable ids only grow, so one no newer than the key's newest member was there when it was made.
        for (var i = 0; members != null && i < members.Count; i++)
            if (members[i] is { WasCollected: false } member && member._uniqueId > 0 && member._uniqueId <= key.Member) return key.Family;
        return 0;
    }

    internal static void Describe(List<string> lines, int familyId)
    {
        var revision = Revision;
        if (revision == 0)
        {
            lines.Add("families: no world is loaded on this authority");
            return;
        }
        if (familyId > 0)
        {
            lines.Add(TryGetKey(familyId, out var key)
                ? "family " + familyId + " is " + key + ", " + Count(familyId) + " member(s) as the game lists them; "
                    + (NpcVillages.TryGet(familyId, out var village) ? "the family of " + village.Name : "no village's family now")
                : "family " + familyId + ": no family has that number here");
            return;
        }
        var villages = new VillageInfo[64];
        var count = NpcVillages.Copy(villages);
        lines.Add("families: revision " + revision + "; " + count + " village(s) with a family, " + Keys.Count + " famil" + (Keys.Count == 1 ? "y" : "ies")
            + " keyed so far");
        for (var i = 0; i < count; i++)
            lines.Add("  " + villages[i].Name + " (zone " + villages[i].ZoneId + ") is family " + villages[i].FamilyId + "'s");
        foreach (var (family, key) in Keys)
            lines.Add("  family " + family + " is " + key + ", " + Count(family) + " member(s)");
    }

    // The world went: its families are keyed afresh when next asked.
    internal static void Forget() => Keys.Clear();

    private static int Count(int familyId) => Members(familyId)?.Count ?? 0;

    // The members the game lists for the family, the living and the dead it still keeps.
    private static Il2CppSystem.Collections.Generic.List<WorldSimActor> Members(int familyId)
    {
        var sim = VailWorldSimulation._instance;
        if (sim is null || sim.WasCollected || !sim) return null;
        var families = sim._families;
        if (families is null || families.WasCollected || !families.TryGetValue(familyId, out var family) || family is null || family.WasCollected) return null;
        var members = family.Members;
        return members is null || members.WasCollected ? null : members;
    }
}
