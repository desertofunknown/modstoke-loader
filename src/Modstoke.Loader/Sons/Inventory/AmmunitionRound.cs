// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using global::Sons.Gameplay;

namespace Modstoke.Sons
{
    /// <summary>
    /// What a round of registered ammunition does beyond its donor's. Null keeps the donor's value; a share of 1 changes
    /// nothing.
    /// </summary>
    /// <remarks>
    /// Damage, pellets, projectile, dismember, ricochet and effect are written into the round's own data when it
    /// registers, so they hold on every peer that registers it, a server judging hits included. The shares are read from
    /// the round in the local player's gun when it kicks, is heard, wears and is judged for faults
    /// (<see cref="WeaponRounds.RoundOf"/>).
    /// </remarks>
    public sealed record AmmunitionRound
    {
        /// <summary>A round with nothing of its own: the game's, and any that sets nothing.</summary>
        public static AmmunitionRound Game { get; } = new();

        /// <summary>Damage a hit does, in the game's units (its 9 mm 35, its slug 100); the gun's own multiplier still applies.</summary>
        public float? Damage { get; init; }

        /// <summary>How many projectiles a shot sends; above 1 they spread in <see cref="PelletCone"/>, each with the damage.</summary>
        public int? Pellets { get; init; }

        /// <summary>The full angle in degrees the pellets spread in.</summary>
        public float? PelletCone { get; init; }

        /// <summary>What a hit counts as where the game tells rounds apart (a creature's reaction, a structure's damage).</summary>
        public ImpactProjectileType? Projectile { get; init; }

        /// <summary>The chance from 0 to 1 that a hit on a limb takes it off.</summary>
        public float? Dismember { get; init; }

        /// <summary>Multiplies a surface's chance of throwing the round off.</summary>
        public float? Ricochet { get; init; }

        /// <summary>A status a hit leaves on a creature, for <see cref="EffectSeconds"/>.</summary>
        /// <remarks>KnockDown puts a creature down wherever the round lands; it falls and gets up with its own animations.</remarks>
        public StatusEffectType? Effect { get; init; }

        /// <summary>How long <see cref="Effect"/> lasts.</summary>
        public float EffectSeconds { get; init; }

        /// <summary>
        /// The share of a solid round's depth it reaches in a surface under <see cref="Combat.BallisticTuning"/>: below 1
        /// for a hollow point that opens up and stops sooner.
        /// </summary>
        /// <remarks>
        /// It also decides what a round does at a body while the round flies by its energy. Below 1 it stops in an armour
        /// plate, which takes the whole hit; above 1 it breaks the plate and goes on into the body, keeping more of its
        /// damage the harder it is; at 1 the plate is the game's. From 1 a bullet or slug that comes out of a body still
        /// fast goes on to the next body on its line.
        /// </remarks>
        public float Penetration { get; init; } = 1;

        /// <summary>The share of the gun's kick, as <see cref="WeaponAttachmentHandling.Kick"/> and <see cref="WeaponAttachmentHandling.Side"/> together.</summary>
        public float Kick { get; init; } = 1;

        /// <summary>
        /// How far a shot is heard, as a share of the game's gunshot. Above 1 carries it further; the game's own shot is
        /// always heard its own distance.
        /// </summary>
        public float Loudness { get; init; } = 1;

        /// <summary>
        /// How far a shot through a suppressor is heard, as a share of the game's gunshot. The game's suppressed pistol is
        /// heard nowhere, which is 0; a supersonic round still cracks past a suppressor, and only a subsonic one is near
        /// silent.
        /// </summary>
        public float SuppressedLoudness { get; init; }

        /// <summary>The share of a shot's wear on the gun.</summary>
        public float Wear { get; init; } = 1;

        /// <summary>The share of a worn gun's chance to misfire or jam on a pull.</summary>
        public float Faults { get; init; } = 1;

        /// <summary>
        /// The share of the local player's muzzle flash: its fireball grows by the square root, its lights by the fourth
        /// root (at most √2), so a bright round never whites out a night view.
        /// </summary>
        public float Flash { get; init; } = 1;

        /// <summary>Whether the round burns a trace along its own flight, lit from 13-140 m and out at 900-950 m.</summary>
        public bool Tracer { get; init; }

        /// <summary>
        /// Metres of wire a tethered round pays out (a TASER cartridge's probes); 0 for a free round. A probe that lands
        /// further than this from the muzzle does nothing there while the round flies by its energy.
        /// </summary>
        public float Reach { get; init; }
    }
}
