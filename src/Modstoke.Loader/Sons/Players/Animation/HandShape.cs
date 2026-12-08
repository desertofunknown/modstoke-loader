// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

namespace Modstoke.Sons
{
    /// <summary>
    /// The player's hand as it is measured against what it holds, in metres, so a hand track's bake and a measure of it
    /// agree: half the hand's thickness at a finger's knuckle, less <see cref="Taper"/> at each joint toward the tip, the
    /// thumb's, the wrist's, and how far back from a fingertip the centre of its pad lies.
    /// </summary>
    public static class HandShape
    {
        public const float FingerRadius = .0095f, ThumbRadius = .0105f, Taper = .0008f, WristRadius = .02f, PadBack = .006f;
    }
}
