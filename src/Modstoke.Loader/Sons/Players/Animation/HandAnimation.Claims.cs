// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using Modstoke.Loader;
using UnityEngine;

namespace Modstoke.Sons
{
    public static partial class HandAnimation
    {
        private sealed class HandClaim : IDisposable
        {
            internal HandClaim(string id, HandSide side, Func<float> weight)
            {
                Id = id;
                Side = side;
                Weight = weight;
            }

            internal string Id { get; }
            internal HandSide Side { get; }
            internal Func<float> Weight { get; }
            internal bool Faulted { get; set; }

            public void Dispose() => Claims.Remove(this);
        }

        private static readonly List<HandClaim> Claims = new();

        /// <summary>
        /// For a mod that poses a hand itself (a support hand on an optic's controls, a tablet in the hand): while the
        /// reader gives more than 0, the layer gives way by as much, and at 1 leaves that hand wholly to the mod. The reader
        /// is called every frame something is played; one that throws is left out from then on and logged once. Dispose the
        /// handle to give the hand back.
        /// </summary>
        public static bool TryClaim(string id, HandSide side, Func<float> weight, out IDisposable handle, out string status)
        {
            handle = null;
            if (string.IsNullOrWhiteSpace(id) || weight == null)
            {
                status = "A claim needs an id and a weight.";
                return false;
            }
            foreach (var existing in Claims)
                if (string.Equals(existing.Id, id, StringComparison.Ordinal))
                {
                    status = "A claim named '" + id + "' is already made.";
                    return false;
                }
            var claim = new HandClaim(id, side, weight);
            Claims.Add(claim);
            handle = claim;
            status = "";
            return true;
        }

        // The most any mod has of a hand this frame.
        private static float Claimed(HandSide side)
        {
            var most = 0f;
            for (var i = 0; i < Claims.Count; i++)
            {
                var claim = Claims[i];
                if (claim.Side != side || claim.Faulted) continue;
                float weight;
                try { weight = claim.Weight(); }
                catch (Exception error)
                {
                    claim.Faulted = true;
                    RuntimeEntryPoint.LogSource?.LogWarning("Hand claim '" + claim.Id + "' failed and is left out: " + error.Message);
                    continue;
                }
                if (weight > most) most = Math.Min(weight, 1);
            }
            return most;
        }

        private struct Led
        {
            internal HandSide Side;
            internal Vector3 Game, Drawn;
            internal Quaternion Turn;
            internal float Weight;
        }

        private static readonly Led[] Leads = new Led[8];
        private static int _leadCount, _leadFrame = -1;

        /// <summary>
        /// For a mod that draws a part the game's animation works by hand somewhere else than the game does (a bolt drawn
        /// the real weapon's length, a string pulled the real draw): each frame, from an after-animation layer ahead of
        /// <see cref="AfterAnimation.HandOrder"/>, where the game put a point of the part, where it is drawn and how it is
        /// turned there against the game's (in the world), and how far into its motion it is, 0 at rest to 1. A recording
        /// for a bake (a capture, or natural play with the track off) records it (<see cref="TryReadLead"/>), so the baked
        /// hand follows the part as if it held it; playing a track does not read it.
        /// </summary>
        public static void Lead(HandSide side, Vector3 game, Vector3 drawn, Quaternion turn, float weight)
        {
            if (!(weight > 0)) return;
            var frame = Time.frameCount;
            if (frame != _leadFrame)
            {
                _leadFrame = frame;
                _leadCount = 0;
            }
            if (_leadCount >= Leads.Length) return;
            Leads[_leadCount++] = new Led { Side = side, Game = game, Drawn = drawn, Turn = turn, Weight = Math.Min(weight, 1) };
        }

        /// <summary>The strongest lead a hand was given this frame, for a recording.</summary>
        public static bool TryReadLead(HandSide side, out Vector3 game, out Vector3 drawn, out Quaternion turn, out float weight)
        {
            game = drawn = default;
            turn = default;
            weight = 0;
            if (_leadFrame != Time.frameCount) return false;
            for (var i = 0; i < _leadCount; i++)
            {
                var lead = Leads[i];
                if (lead.Side != side || lead.Weight <= weight) continue;
                (game, drawn, turn, weight) = (lead.Game, lead.Drawn, lead.Turn, lead.Weight);
            }
            return weight > 0;
        }
    }
}
