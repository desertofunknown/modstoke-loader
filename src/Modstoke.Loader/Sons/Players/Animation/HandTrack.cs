// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using Modstoke.Sons.Gameplay;
using Quat = System.Numerics.Quaternion;
using Vec = System.Numerics.Vector3;
using Vec2 = System.Numerics.Vector2;

namespace Modstoke.Sons
{
    /// <summary>
    /// A held item's hand animation, baked offline against its own art: for each animator state the game plays with it (by
    /// its layer's name and full path hash), keys over the state's normalized time that turn each hand's arm and finger
    /// bones on top of the game's pose, and over up to two animator parameters where the state is a blend tree of them;
    /// and for a crossfade from one state to another, keys over how far it has gone put on top of the two states' blend.
    /// </summary>
    /// <remarks>
    /// Ship it as a <c>hand.track</c> definition in the mod's <c>defs</c> folder (docs/sdk.md has the format), read it with
    /// <see cref="TryGet"/> and play it with <see cref="HandAnimation.TryPlay"/>.
    /// </remarks>
    public sealed class HandTrack
    {
        public const string Kind = "hand.track";
        public const int Schema = 1;

        /// <summary>Bones a hand's key turns: upper arm, forearm, hand, then the fifteen finger bones, thumb to little finger, knuckle to last joint.</summary>
        public const int Bones = 18;

        private const float Degrees = MathF.PI / 180;

        // A turn under this many degrees in every key leaves the bone to the game.
        private const float Unturned = .005f;

        internal sealed class State
        {
            internal string Layer = "", Name = "";
            internal int Hash;
            internal bool Loop;
            // The animator parameters the keys also run over, none, one or two: each one's name, hash (as the animator
            // hashes names) and values, ascending. The keys go through time at the grid's first point, then at the next,
            // the first parameter's values counting fastest.
            internal string[] Parameters = Array.Empty<string>();
            internal int[] Hashes = Array.Empty<int>();
            internal float[][] Grid = Array.Empty<float[]>();
            internal int Points = 1;
            // Per hand (HandSide), the keys one after another, Bones turns each, or none where the state leaves the hand
            // to the game; how many over time at each point of the grid; which bones any key turns.
            internal readonly Quat[][] Keys = new Quat[2][];
            internal readonly int[] Count = new int[2];
            internal readonly uint[] Turned = new uint[2];
        }

        // By full path hash, which names the layer too.
        private readonly Dictionary<int, State> _states;
        // A crossfade's keys by the states it fades from and into: their keys run over the fade's progress, from 0 to 1 end
        // to end, as a state's over its time (the first and last turning nothing, so the fade starts and ends on the
        // states' own blend).
        private readonly Dictionary<(int From, int To), State> _fades;

        private HandTrack(State[] states, string[] layers, Dictionary<(int From, int To), State> fades, bool[] carried)
        {
            States = states;
            Layers = layers;
            _states = new Dictionary<int, State>(states.Length);
            foreach (var state in states) _states[state.Hash] = state;
            _fades = fades;
            Carried = carried;
        }

        internal State[] States { get; }

        // The names of the animator layers the states are on.
        internal string[] Layers { get; }

        // Per hand (HandSide), whether the bake carried it to art held well off the game's own grip ("carried").
        internal bool[] Carried { get; }

        // The most a key may turn a bone, in degrees, before it is a bake gone wrong. A track corrects the game's pose
        // rather than replacing it: an arm bone stays within 45, the hand within 60 (its own turn and what keeps it so as
        // the forearm swings) and a finger bone within 90. A hand carried to a stock's wrist well ahead of where the game's
        // closes turns its arm and hand as far as it takes: the game's shotgun aim rolls its right forearm a whole turn
        // between looking ahead and looking well down, and the carried hand's keys take that back.
        internal static float Most(int bone, bool carried) => bone > 2 ? 90 : carried ? 180 : bone < 2 ? 45 : 60;

        /// <summary>An animator parameter a state's keys run over, and the values they were baked at.</summary>
        public readonly record struct Parameter(string Name, IReadOnlyList<float> Values);

        /// <summary>
        /// One state it has keys for: its animator layer's name and full path hash, its name, whether it loops, its keys over
        /// time and the parameters they also run over.
        /// </summary>
        public readonly record struct Entry(string Layer, int State, string Name, bool Loop, int Keys, IReadOnlyList<Parameter> Parameters);

        /// <summary>How many states it has keys for.</summary>
        public int StateCount => States.Length;

        /// <summary>How many crossfades it has keys for.</summary>
        public int FadeCount => _fades.Count;

        /// <summary>The states it has keys for, as baked.</summary>
        public IEnumerable<Entry> Entries
        {
            get
            {
                foreach (var state in States)
                {
                    var parameters = new Parameter[state.Parameters.Length];
                    for (var i = 0; i < parameters.Length; i++) parameters[i] = new Parameter(state.Parameters[i], state.Grid[i]);
                    yield return new Entry(state.Layer, state.Hash, state.Name, state.Loop, Math.Max(state.Count[0], state.Count[1]), parameters);
                }
            }
        }

        /// <summary>A track a mod ships, by its definition id.</summary>
        public static bool TryGet(DefId id, out HandTrack track) => Definitions.TryGet(id, out track);

        // At the Loader's start with the other kinds, so the defs a mod ships are read, and checked, on a server too.
        internal static void Install() => Definitions.TryRegisterKind<HandTrack>(Kind, Schema, TryParse);

        internal State Find(int hash) => _states.TryGetValue(hash, out var state) ? state : null;

        internal State FindFade(int from, int to) => _fades.TryGetValue((from, to), out var fade) ? fade : null;

        /// <summary>
        /// One hand's turns in a state at a normalized time and the values of its parameters (<paramref name="at"/>: the
        /// first in X, the second in Y), into <paramref name="into"/> (<see cref="Bones"/> of them): the two keys either side
        /// in time blended, a looping state's time taken round, another's held at its ends, then along each parameter on
        /// the grid's monotone curve through the four points about its value (<see cref="MonotoneCurve"/>), held at the
        /// grid's ends. False where the state leaves the hand to the game.
        /// </summary>
        internal static bool Sample(State state, int side, float time, Vec2 at, Span<Quat> into)
        {
            var keys = state.Keys[side];
            if (keys == null) return false;
            var count = state.Count[side];
            int a = 0, b = 0;
            var f = 0f;
            if (count > 1 && state.Loop)
            {
                var u = (time - MathF.Floor(time)) * count;
                a = Math.Min((int)u, count - 1);
                f = u - a;
                b = a + 1 == count ? 0 : a + 1;
            }
            else if (count > 1)
            {
                var u = Math.Clamp(time, 0, 1) * (count - 1);
                a = Math.Min((int)u, count - 2);
                f = u - a;
                b = a + 1;
            }
            var grid = state.Grid;
            if (grid.Length == 0)
            {
                for (var i = 0; i < Bones; i++) into[i] = Key(keys, count, 0, a, b, f, i);
                return true;
            }
            Span<int> xs = stackalloc int[4];
            var tx = Points(grid[0], at.X, xs);
            Span<int> ys = stackalloc int[4];
            var ty = grid.Length > 1 ? Points(grid[1], at.Y, ys) : 0;
            var stride = grid[0].Length;
            Span<Quat> rows = stackalloc Quat[4];
            for (var i = 0; i < Bones; i++)
            {
                for (var r = 0; r < (grid.Length > 1 ? 4 : 1); r++)
                {
                    if (r > 0 && ys[r] == ys[r - 1])
                    {
                        rows[r] = rows[r - 1];
                        continue;
                    }
                    var row = ys[r] * stride;
                    // On a grid point (a weapon's clip blend mostly rests at an end of its range) one key is the answer.
                    rows[r] = tx <= 0 || xs[2] == xs[1] ? Key(keys, count, row + xs[1], a, b, f, i)
                        : tx >= 1 ? Key(keys, count, row + xs[2], a, b, f, i)
                        : MonotoneCurve.Along(grid[0][xs[0]], grid[0][xs[1]], grid[0][xs[2]], grid[0][xs[3]], Key(keys, count, row + xs[0], a, b, f, i),
                            Key(keys, count, row + xs[1], a, b, f, i), Key(keys, count, row + xs[2], a, b, f, i), Key(keys, count, row + xs[3], a, b, f, i), tx);
                }
                into[i] = grid.Length == 1 ? rows[0]
                    : ty <= 0 || ys[2] == ys[1] ? rows[1]
                    : ty >= 1 ? rows[2]
                    : MonotoneCurve.Along(grid[1][ys[0]], grid[1][ys[1]], grid[1][ys[2]], grid[1][ys[3]], rows[0], rows[1], rows[2], rows[3], ty);
            }
            return true;
        }

        // The four points of a parameter's grid about a value (the two either side of it and the next one out each way,
        // an end one repeated where the grid ends) and how far the value is from the first of the middle two to the second.
        private static float Points(float[] values, float value, Span<int> points)
        {
            var i = Cell(values, value, out var t);
            var last = values.Length - 1;
            points[0] = Math.Max(i - 1, 0);
            points[1] = i;
            points[2] = Math.Min(i + 1, last);
            points[3] = Math.Min(i + 2, last);
            return t;
        }

        private static Quat Key(Quat[] keys, int count, int point, int a, int b, float f, int bone)
        {
            var first = point * count;
            return Blend(keys[(first + a) * Bones + bone], keys[(first + b) * Bones + bone], f);
        }

        // Where a value falls on a parameter's grid: the point below it and how far toward the next, held at the ends.
        private static int Cell(float[] values, float value, out float f)
        {
            var last = values.Length - 1;
            f = 0;
            if (last == 0 || !(value > values[0])) return 0;
            if (value >= values[last])
            {
                f = 1;
                return last - 1;
            }
            var i = 0;
            while (value >= values[i + 1]) i++;
            f = (value - values[i]) / (values[i + 1] - values[i]);
            return i;
        }

        // A blend the short way round at an even pace: a slerp. Keys a few degrees apart or less take the straight blend,
        // which is one there; further apart (the shotgun's fire turns the game's hand 158 degrees between two keys) the
        // straight blend's share is moved to sin(f a) / (sin(f a) + sin((1 - f) a)) of the half angle a, where it lands
        // exactly on the slerp, rather than lagging it by up to a twentieth of the angle.
        internal static Quat Blend(Quat a, Quat b, float f)
        {
            var d = Quat.Dot(a, b);
            if (d < 0)
            {
                b = -b;
                d = -d;
            }
            if (d < .9995f)
            {
                var half = MathF.Acos(d);
                var toward = MathF.Sin(f * half);
                f = toward / (toward + MathF.Sin((1 - f) * half));
            }
            return Quat.Normalize(new Quat(a.X + (b.X - a.X) * f, a.Y + (b.Y - a.Y) * f, a.Z + (b.Z - a.Z) * f, a.W + (b.W - a.W) * f));
        }

        // An animator parameter's hash as the animator makes it from the name (Animator.StringToHash): its CRC-32.
        internal static int ParameterHash(string name)
        {
            var crc = 0xFFFFFFFFu;
            foreach (var b in Encoding.UTF8.GetBytes(name))
            {
                crc ^= b;
                for (var k = 0; k < 8; k++) crc = (crc & 1) != 0 ? crc >> 1 ^ 0xEDB88320u : crc >> 1;
            }
            return unchecked((int)~crc);
        }

        // One track definition: the hands it carried, if any, and its states, each with keys for one hand or both.
        internal static bool TryParse(DefId id, JsonElement json, out HandTrack track, out string error)
        {
            track = null;
            if (json.ValueKind != JsonValueKind.Object || !json.TryGetProperty("states", out var list) || list.ValueKind != JsonValueKind.Array || list.GetArrayLength() == 0)
            {
                error = "a track lists its states";
                return false;
            }
            var carried = new bool[2];
            if (json.TryGetProperty("carried", out var hands) && !CarriedHands(hands, carried, out error)) return false;
            var states = new State[list.GetArrayLength()];
            var layers = new List<string>();
            var seen = new HashSet<int>();
            var i = 0;
            foreach (var item in list.EnumerateArray())
            {
                var at = "state " + i;
                var state = new State
                {
                    Name = item.TryGetProperty("name", out var name) ? name.GetString() ?? "" : "",
                    Loop = item.TryGetProperty("loop", out var loop) && loop.ValueKind == JsonValueKind.True,
                };
                if (!item.TryGetProperty("layer", out var layer) || layer.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(state.Layer = layer.GetString())
                    || !item.TryGetProperty("state", out var hash) || !hash.TryGetInt32(out state.Hash))
                {
                    error = at + " names its animator \"layer\" (by name) and \"state\" (the full path hash)";
                    return false;
                }
                if (!seen.Add(state.Hash))
                {
                    error = at + " is listed twice";
                    return false;
                }
                if (item.TryGetProperty("params", out var parameters) && !Parameters(parameters, state, out error))
                {
                    error = at + ": " + error;
                    return false;
                }
                for (var side = 0; side < 2; side++)
                {
                    if (!item.TryGetProperty(side == 0 ? "right" : "left", out var keys)) continue;
                    if (!Keys(keys, state, side, carried[side], out error))
                    {
                        error = at + " (" + (side == 0 ? "right" : "left") + "): " + error;
                        return false;
                    }
                }
                if (state.Keys[0] == null && state.Keys[1] == null)
                {
                    error = at + " has keys for neither hand";
                    return false;
                }
                if (!layers.Contains(state.Layer)) layers.Add(state.Layer);
                states[i++] = state;
            }
            var fades = new Dictionary<(int From, int To), State>();
            if (json.TryGetProperty("fades", out var fadeList) && !Fades(fadeList, fades, carried, out error)) return false;
            track = new HandTrack(states, layers.ToArray(), fades, carried);
            error = null;
            return true;
        }

        // The hands a bake carried to art held well off the game's own grip: "right", "left" or both.
        private static bool CarriedHands(JsonElement list, bool[] carried, out string error)
        {
            error = "\"carried\" lists hands, \"right\" or \"left\"";
            if (list.ValueKind != JsonValueKind.Array || list.GetArrayLength() == 0) return false;
            foreach (var hand in list.EnumerateArray())
            {
                var side = hand.ValueKind == JsonValueKind.String ? hand.GetString() : null;
                if (side is not ("right" or "left")) return false;
                carried[side == "right" ? 0 : 1] = true;
            }
            error = null;
            return true;
        }

        // The crossfades a track has keys for: each with its animator layer by name, the full path hashes of the states it
        // fades "from" and "to", and the keys of each hand it turns over the fade's progress.
        private static bool Fades(JsonElement list, Dictionary<(int From, int To), State> fades, bool[] carried, out string error)
        {
            error = null;
            if (list.ValueKind != JsonValueKind.Array)
            {
                error = "\"fades\" is a list";
                return false;
            }
            var i = 0;
            foreach (var item in list.EnumerateArray())
            {
                var at = "fade " + i++;
                var fade = new State { Name = item.TryGetProperty("name", out var name) ? name.GetString() ?? "" : "" };
                if (!item.TryGetProperty("layer", out var layer) || layer.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(fade.Layer = layer.GetString())
                    || !item.TryGetProperty("from", out var from) || !from.TryGetInt32(out var fromHash) || !item.TryGetProperty("to", out var to) || !to.TryGetInt32(out var toHash))
                {
                    error = at + " names its animator \"layer\" and the states it fades \"from\" and \"to\" (full path hashes)";
                    return false;
                }
                if (!fades.TryAdd((fromHash, toHash), fade))
                {
                    error = at + " is listed twice";
                    return false;
                }
                for (var side = 0; side < 2; side++)
                {
                    if (!item.TryGetProperty(side == 0 ? "right" : "left", out var keys)) continue;
                    if (!Keys(keys, fade, side, carried[side], out error))
                    {
                        error = at + " (" + (side == 0 ? "right" : "left") + "): " + error;
                        return false;
                    }
                    // A fade's keys come on as the crossfade starts and go off as it ends: what its ends turned would step.
                    var count = fade.Count[side];
                    if (count < 2 || Turns(fade, side, 0) || Turns(fade, side, count - 1))
                    {
                        error = at + " (" + (side == 0 ? "right" : "left") + "): a fade has two keys or more, the first and last turning nothing";
                        return false;
                    }
                }
                if (fade.Keys[0] == null && fade.Keys[1] == null)
                {
                    error = at + " has keys for neither hand";
                    return false;
                }
            }
            return true;
        }

        // The parameters a state's keys run over: one or two, each a name and two or more values, ascending.
        private static bool Parameters(JsonElement list, State state, out string error)
        {
            error = null;
            var count = list.ValueKind == JsonValueKind.Array ? list.GetArrayLength() : 0;
            if (count is < 1 or > 2)
            {
                error = "\"params\" lists one or two animator parameters";
                return false;
            }
            state.Parameters = new string[count];
            state.Hashes = new int[count];
            state.Grid = new float[count][];
            var p = 0;
            foreach (var item in list.EnumerateArray())
            {
                if (!item.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(name.GetString())
                    || !item.TryGetProperty("values", out var values) || values.ValueKind != JsonValueKind.Array || values.GetArrayLength() < 2)
                {
                    error = "parameter " + p + " has a \"name\" and two or more \"values\"";
                    return false;
                }
                var grid = new float[values.GetArrayLength()];
                var v = 0;
                foreach (var number in values.EnumerateArray())
                {
                    if (number.ValueKind != JsonValueKind.Number || !float.IsFinite(grid[v] = number.GetSingle()) || v > 0 && grid[v] <= grid[v - 1])
                    {
                        error = "parameter " + p + "'s values are not numbers in rising order";
                        return false;
                    }
                    v++;
                }
                state.Parameters[p] = name.GetString();
                state.Hashes[p] = ParameterHash(state.Parameters[p]);
                state.Grid[p++] = grid;
                state.Points *= grid.Length;
            }
            return true;
        }

        // A hand's keys: each a row of Bones rotation vectors (x y z, degrees, in the bone's own space), as many at each
        // point of the parameters' grid, none turning a bone past Most.
        private static bool Keys(JsonElement keys, State state, int side, bool carried, out string error)
        {
            error = null;
            if (keys.ValueKind != JsonValueKind.Array || keys.GetArrayLength() == 0)
            {
                error = "the keys are a list of rows";
                return false;
            }
            var count = keys.GetArrayLength();
            if (count % state.Points != 0)
            {
                error = count + " keys do not go evenly over the " + state.Points + " points of the parameters' grid";
                return false;
            }
            var turns = new Quat[count * Bones];
            var v = new float[3];
            var k = 0;
            foreach (var row in keys.EnumerateArray())
            {
                if (row.ValueKind != JsonValueKind.Array || row.GetArrayLength() != Bones * 3)
                {
                    error = "key " + k + " is not " + Bones * 3 + " numbers";
                    return false;
                }
                var b = 0;
                var c = 0;
                foreach (var number in row.EnumerateArray())
                {
                    if (number.ValueKind != JsonValueKind.Number || !float.IsFinite(v[c] = number.GetSingle()))
                    {
                        error = "key " + k + " has a number that is not one";
                        return false;
                    }
                    if (++c < 3) continue;
                    c = 0;
                    var turn = new Vec(v[0], v[1], v[2]);
                    var angle = turn.Length();
                    if (angle > Most(b, carried))
                    {
                        error = "key " + k + " turns bone " + b + " by " + angle.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + " degrees, past " + Most(b, carried);
                        return false;
                    }
                    if (angle > Unturned) state.Turned[side] |= 1u << b;
                    turns[k * Bones + b++] = angle < 1e-6f ? Quat.Identity : Quat.CreateFromAxisAngle(turn / angle, angle * Degrees);
                }
                k++;
            }
            state.Keys[side] = turns;
            state.Count[side] = count / state.Points;
            return true;
        }

        // Whether a key turns any bone past Unturned, the angle read from the turn's axis part, exact for small turns.
        private static bool Turns(State state, int side, int key)
        {
            var keys = state.Keys[side];
            for (var b = 0; b < Bones; b++)
            {
                var q = keys[key * Bones + b];
                if (2 * MathF.Asin(Math.Min(1, MathF.Sqrt(q.X * q.X + q.Y * q.Y + q.Z * q.Z))) > Unturned * Degrees) return true;
            }
            return false;
        }
    }
}
