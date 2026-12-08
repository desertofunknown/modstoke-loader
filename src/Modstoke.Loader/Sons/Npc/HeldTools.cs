// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

namespace Modstoke.Sons.Npc;

/// <summary>What kind of tool or weapon an item is, as someone watching its owner would class it.</summary>
public enum HeldTool : byte
{
    None,
    /// <summary>Axes; they fell trees.</summary>
    Axe,
    /// <summary>Knives, the machete and the katana.</summary>
    Blade,
    /// <summary>Clubs and other things swung to strike, the putter and the guitar among them.</summary>
    Club,
    Spear,
    Bow,
    Crossbow,
    /// <summary>The slingshot.</summary>
    Sling,
    /// <summary>Guns of every kind.</summary>
    Firearm,
    /// <summary>A torch, a molotov or a flare: fire carried in the hand.</summary>
    Fire,
    /// <summary>Grenades.</summary>
    Explosive,
    /// <summary>The chainsaw.</summary>
    Saw,
    /// <summary>The stun gun and the taser stick.</summary>
    Stun,
    /// <summary>Digging and building tools: the pickaxe, the shovel, the repair tool.</summary>
    Work
}

/// <summary>Classes held items by what they are, for NPCs that learn from what they see a player use.</summary>
/// <remarks>
/// Any side. A weapon registered through the SDK is classed by the game item it was made from (its donor), so a mod's
/// new rifle counts as a firearm and its new axe as an axe. Items that are no tool, and unknown ids, are None.
/// </remarks>
public static class HeldTools
{
    /// <summary>The class of an item id; for a registered weapon, its donor's.</summary>
    public static HeldTool Of(int itemId)
    {
        if (WeaponItems.TryGetEntry(itemId, out var entry) && entry.DonorId > 0) itemId = entry.DonorId;
        return itemId switch
        {
            356 or 379 or 431 => HeldTool.Axe,
            380 or 359 or 367 => HeldTool.Blade,
            477 or 525 or 340 => HeldTool.Club,
            474 => HeldTool.Spear,
            443 or 360 => HeldTool.Bow,
            365 => HeldTool.Crossbow,
            459 => HeldTool.Sling,
            355 or 358 or 361 or 386 => HeldTool.Firearm,
            503 or 388 or 440 => HeldTool.Fire,
            381 => HeldTool.Explosive,
            394 => HeldTool.Saw,
            353 or 396 => HeldTool.Stun,
            663 or 485 or 422 => HeldTool.Work,
            _ => HeldTool.None
        };
    }

    /// <summary>True for a tool that cuts trees: an axe or the chainsaw.</summary>
    public static bool Fells(int itemId) => Of(itemId) is HeldTool.Axe or HeldTool.Saw;

    /// <summary>True for a weapon that strikes from range: a bow, crossbow, sling, gun or grenade. A spear and a molotov,
    /// which may also be thrown, are not counted.</summary>
    public static bool Ranged(int itemId) => Of(itemId) is HeldTool.Bow or HeldTool.Crossbow or HeldTool.Sling or HeldTool.Firearm or HeldTool.Explosive;
}
