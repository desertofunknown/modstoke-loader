// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Globalization;

namespace Modstoke.Sons.Gameplay;

public static partial class PlayerConcealment
{
    internal static bool Hooked => _hooked;

    internal static string DescribeBounds() => Bounds.Describe();

    /// <summary>The lowest visibility the game's own formula can produce.</summary>
    /// <remarks>
    /// <c>PlayerVisibility.GetVisibilityMult</c> (read in GameAssembly): concealment
    /// S = (max(0.3 camo + 0.3 crouched + 0.3 trees, 0.09 crouched + 0.3 bush) - 0.5 light) x (0.5 + 0.5 bush), with camo,
    /// trees and bush cover each 0 to 1; running only lowers S. The result is max(minimum, 1 - S x stealth factor), or 0
    /// with the debug console's invisible flag. Camo is the player's stealth rating clamped to 0..1: the armour's, which the
    /// server reads from the armour the player wears, plus the StealthRating its effects grant (a perk such as Light step);
    /// trees and bush are taken at their best and light at none. The tuning is set in PlayerVisibility's
    /// constructor and isn't serialized (the player prefab's copy holds only its stimuli reference), so these are the
    /// values every player's game computes with.
    /// </remarks>
    private static class Bounds
    {
        // Bush cover is normalized against its maximum and clamped, so at best it is 1.
        private const float Minimum = 0.06f, StealthFactor = 2f, RiseSpeed = 0.4f, Bush = 1f;

        // Bolt sends the number in 10 bits, so this much under the floor is still an honest report.
        internal const float Tolerance = 0.02f;

        // How long the reported number takes to climb from the lowest to the highest at the game's rise speed, with a
        // margin: the time a stand-up or a piece of armour taken off has before the higher floor applies.
        internal static float RiseSeconds => 1f / RiseSpeed + 0.5f;

        internal static float Lowest(bool crouched, float camouflage)
        {
            var hidden = crouched ? Math.Max(0.3f * camouflage + 0.6f, 0.09f + 0.3f * Bush)
                : Math.Max(0.3f * camouflage + 0.3f, 0.3f * Bush);
            return Math.Max(Minimum, 1f - StealthFactor * hidden * (0.5f + 0.5f * Bush));
        }

        internal static string Describe() => "floor " + F(Lowest(false, 0)) + " standing and " + F(Lowest(true, 0)) + " crouched without "
            + "stealth armour, " + F(Lowest(false, 1)) + " in full stealth armour; game minimum " + F(Minimum) + ", stealth factor "
            + F(StealthFactor);

        private static string F(float value) => value.ToString("0.###", CultureInfo.InvariantCulture);
    }
}
