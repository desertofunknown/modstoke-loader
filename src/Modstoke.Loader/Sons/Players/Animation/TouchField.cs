// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Vec = System.Numerics.Vector3;

namespace Modstoke.Sons
{
    /// <summary>
    /// The signed distance from a mesh's surface, negative inside, for measuring hands against what they hold and baking
    /// their poses: built once from the mesh's triangles in its own space, then sampled for eight byte reads each.
    /// </summary>
    /// <remarks>
    /// <see cref="Build"/> welds the mesh, splits it into its connected shells and indexes each for nearest-triangle
    /// queries; it takes some tens of milliseconds for a long gun, so call it on a worker. Each shell is a solid of its
    /// own, signed by its angle-weighted pseudo-normals, and the field is their union, so a bolt handle that passes into
    /// a receiver measures as one solid. A mesh whose watertight shells face inward on the whole is inside out (a mirrored
    /// placement) and is turned right first; then a watertight shell that faces inward within another's box (a bore or a
    /// chamber modelled on its own) is a hollow and is left out, and one standing alone is turned right, as is a lone
    /// shell with a few holes whose faces close on an inward volume (a handle left open inside a head). A shell with
    /// many open edges is measured unsigned, as a thin skin. Nothing reads deeper in a shell than half its box's narrowest
    /// side, as no solid is: deeper is its far side seen through a hole, and reads as outside. Samples lie on a lattice
    /// <c>voxel</c> apart within <c>band</c> of the surface, in bricks of eight cells a side that a worker works out the
    /// first time a point in one is asked for: until a brick is there <see cref="Sample(float, float, float)"/> returns
    /// NaN and the caller keeps what it had. Nothing is kept for a brick wholly inside or outside the band.
    /// </remarks>
    public sealed class TouchField
    {
        private const int Side = 8, Corners = Side + 1, BrickBytes = Corners * Corners * Corners;
        private const float Steps = 127;
        // Lattice corners take the nearest triangle to within 3 % of its distance (the slack is on squares). A shell with
        // open edges is still solid while its holes are under this share of its area.
        private const float Slack = .94f, ClosedFacing = .15f;
        // Workers filling bricks at once, across every field: a weapon's dozen parts asked for together must not take
        // every core from the game's own jobs.
        private const int Workers = 2;
        // Bricks wholly outside or inside the band share one array each.
        private static readonly sbyte[] FarOut = Filled(127), FarIn = Filled(-127);
        private static readonly ConcurrentQueue<(TouchField Field, int Brick)> Asked = new();
        private static int _working;

        private sealed class Shell
        {
            internal int[] Corners;
            internal Vec[] Normals;
            // Per triangle edge (ab, bc, ca), the triangle across it, or -1 at an open edge.
            internal int[] Across;
            // The tree: each node's box (six floats), and its triangles (a leaf) or its two children side by side (count 0).
            internal float[] Boxes;
            internal int[] Start, Count;
            internal Vec Low, High;
            // Half the box's narrowest side: no point of the solid is deeper in it than that.
            internal float Deepest;
            internal bool Open, Watertight;
        }

        private readonly Vec[] _points, _pointNormals;
        private readonly Shell[] _shells;
        private readonly Vec _origin;
        private readonly int _cellsX, _cellsY, _cellsZ, _bricksX, _bricksY;
        private readonly float _inverse;
        private readonly sbyte[][] _bricks;
        private readonly int[] _asked;
        private int _made;

        private TouchField(Vec[] points, Vec[] pointNormals, Shell[] shells, Vec low, Vec high, float voxel, float band, int triangles)
        {
            _points = points;
            _pointNormals = pointNormals;
            _shells = shells;
            Voxel = voxel;
            Band = band;
            Triangles = triangles;
            Min = new UnityEngine.Vector3 { x = low.X, y = low.Y, z = low.Z };
            Max = new UnityEngine.Vector3 { x = high.X, y = high.Y, z = high.Z };
            _inverse = 1 / voxel;
            _origin = low - new Vec(band);
            var size = high - low + new Vec(band * 2);
            _cellsX = Math.Max(1, (int)Math.Ceiling(size.X / voxel));
            _cellsY = Math.Max(1, (int)Math.Ceiling(size.Y / voxel));
            _cellsZ = Math.Max(1, (int)Math.Ceiling(size.Z / voxel));
            _bricksX = (_cellsX + Side - 1) / Side;
            _bricksY = (_cellsY + Side - 1) / Side;
            var bricks = _bricksX * _bricksY * ((_cellsZ + Side - 1) / Side);
            _bricks = new sbyte[bricks][];
            _asked = new int[bricks];
            foreach (var shell in shells) OpenShells += shell.Open ? 1 : 0;
        }

        /// <summary>The lattice's spacing, in the mesh's units.</summary>
        public float Voxel { get; }

        /// <summary>How far from the surface distances are kept, in the mesh's units; farther reads as this far.</summary>
        public float Band { get; }

        /// <summary>The surface's box in the mesh's space.</summary>
        public UnityEngine.Vector3 Min { get; }

        /// <summary>The surface's box in the mesh's space.</summary>
        public UnityEngine.Vector3 Max { get; }

        public int Triangles { get; }

        public int Shells => _shells.Length;

        /// <summary>Shells measured unsigned, as a skin: too many of their edges are open to tell inside from out.</summary>
        public int OpenShells { get; }

        /// <summary>Closed shells left out as hollows: they face inward.</summary>
        public int Hollows { get; private init; }

        /// <summary>Bricks worked out so far.</summary>
        public int Bricks => Volatile.Read(ref _made);

        /// <summary>About how much memory the field holds.</summary>
        public long Bytes
        {
            get
            {
                long bytes = _points.Length * 24L + _bricks.Length * 12L;
                foreach (var shell in _shells)
                    bytes += shell.Corners.Length * 8L + shell.Normals.Length * 12L + shell.Boxes.Length * 4L + shell.Start.Length * 8L;
                return bytes + Bricks * (long)BrickBytes;
            }
        }

        /// <summary>The last fault of the worker that fills bricks, or null.</summary>
        public string Fault { get; private set; }

        /// <summary>
        /// Builds the field of a mesh: its vertices and triangles (three indices each) in one space, with the lattice
        /// spacing and the band in that space's units. A band of seven voxels or more keeps every sample's sign exact.
        /// </summary>
        public static TouchField Build(UnityEngine.Vector3[] vertices, int[] triangles, float voxel, float band)
        {
            if (vertices == null || triangles == null) throw new ArgumentNullException(vertices == null ? nameof(vertices) : nameof(triangles));
            if (!(voxel > 0) || !(band > voxel)) throw new ArgumentOutOfRangeException(nameof(band), "the band has to be wider than a voxel");
            // Welded by position: art splits its vertices along UV seams and hard edges. Sized for the mesh at once, so a
            // long gun's part does not grow them through several large copies.
            var weld = new Dictionary<(long, long, long), int>(vertices.Length);
            var points = new List<Vec>(vertices.Length);
            var index = new int[vertices.Length];
            var grain = voxel * 1e-3;
            for (var i = 0; i < vertices.Length; i++)
            {
                var v = vertices[i];
                var key = ((long)Math.Round(v.x / grain), (long)Math.Round(v.y / grain), (long)Math.Round(v.z / grain));
                if (!weld.TryGetValue(key, out var at))
                {
                    weld[key] = at = points.Count;
                    points.Add(new Vec(v.x, v.y, v.z));
                }
                index[i] = at;
            }
            var corners = new List<int>(triangles.Length);
            var normals = new List<Vec>(triangles.Length / 3);
            var least = (float)(grain * grain);
            for (var t = 0; t + 2 < triangles.Length; t += 3)
            {
                int a = index[triangles[t]], b = index[triangles[t + 1]], c = index[triangles[t + 2]];
                if (a == b || b == c || c == a) continue;
                var cross = Vec.Cross(points[b] - points[a], points[c] - points[a]);
                var length = cross.Length();
                // No area: a bevel sliver.
                if (length < least) continue;
                corners.Add(a);
                corners.Add(b);
                corners.Add(c);
                normals.Add(cross / length);
            }
            var count = normals.Count;
            var pointNormals = new Vec[points.Count];
            var across = new int[count * 3];
            Array.Fill(across, -1);
            var edges = new Dictionary<long, int>(count * 2);
            var parent = new int[points.Count];
            for (var i = 0; i < parent.Length; i++) parent[i] = i;
            for (var t = 0; t < count; t++)
                for (var e = 0; e < 3; e++)
                {
                    int a = corners[t * 3 + e], b = corners[t * 3 + (e + 1) % 3], c = corners[t * 3 + (e + 2) % 3];
                    // Each corner's share of the vertex normal is its angle.
                    var u = Vec.Normalize(points[b] - points[a]);
                    var w = Vec.Normalize(points[c] - points[a]);
                    pointNormals[a] += normals[t] * MathF.Acos(Math.Clamp(Vec.Dot(u, w), -1f, 1f));
                    Join(parent, a, b);
                    var key = Math.Min(a, b) * (long)points.Count + Math.Max(a, b);
                    if (!edges.TryGetValue(key, out var other)) edges[key] = t * 3 + e;
                    else if (other >= 0 && across[other] < 0)
                    {
                        across[other] = t;
                        across[t * 3 + e] = other / 3;
                        // A third triangle on the edge is left open.
                        edges[key] = -1;
                    }
                }
            for (var i = 0; i < pointNormals.Length; i++)
                if (pointNormals[i].LengthSquared() > 0) pointNormals[i] = Vec.Normalize(pointNormals[i]);
            // A corner on an open edge has no inside to tell, nor has the edge: a point nearest either is measured unsigned.
            for (var i = 0; i < across.Length; i++)
                if (across[i] < 0) pointNormals[corners[i]] = pointNormals[corners[i - i % 3 + (i + 1) % 3]] = Vec.Zero;
            var byRoot = new Dictionary<int, List<int>>();
            for (var t = 0; t < count; t++)
            {
                var root = Find(parent, corners[t * 3]);
                if (!byRoot.TryGetValue(root, out var list)) byRoot[root] = list = new List<int>();
                list.Add(t);
            }
            // Only watertight shells' volumes are whole; one with a few holes is measured about its own middle, where the
            // holes count for little, and tells only which way its faces turn.
            var indexed = new List<(Shell Shell, double Volume)>(byRoot.Count);
            double whole = 0;
            foreach (var list in byRoot.Values)
            {
                var shell = Index(list, corners, normals, across, points);
                var volume = shell.Watertight ? Volume(shell, points, Vec.Zero) : shell.Open ? 0 : Volume(shell, points, (shell.Low + shell.High) * .5f);
                indexed.Add((shell, volume));
                if (shell.Watertight) whole += volume;
            }
            if (whole < 0)
            {
                for (var i = 0; i < indexed.Count; i++) indexed[i] = (Flip(indexed[i].Shell, pointNormals), -indexed[i].Volume);
            }
            var shells = new List<Shell>(indexed.Count);
            var hollows = 0;
            Vec low = new(float.MaxValue), high = new(float.MinValue);
            foreach (var (shell, volume) in indexed)
            {
                if (volume < 0)
                {
                    // Within another's box it is a hollow, a bore or a chamber modelled on its own: one that is watertight
                    // is left out, one with holes is read as its faces have it. Standing alone, its faces were turned the
                    // wrong way, as a handle left open inside its head and turned by the art's guess at its outside.
                    var within = indexed.Exists(other => other.Volume > 0 && (other.Shell.Watertight || !shell.Watertight) && Within(shell, other.Shell));
                    if (within && shell.Watertight)
                    {
                        hollows++;
                        continue;
                    }
                    if (!within) Flip(shell, pointNormals);
                }
                shells.Add(shell);
                low = Vec.Min(low, shell.Low);
                high = Vec.Max(high, shell.High);
            }
            if (shells.Count == 0) low = high = Vec.Zero;
            return new TouchField(points.ToArray(), pointNormals, shells.ToArray(), low, high, voxel, band, count) { Hollows = hollows };
        }

        // A shell turned inside out: its faces' and corners' normals the other way.
        private static Shell Flip(Shell shell, Vec[] pointNormals)
        {
            for (var t = 0; t < shell.Normals.Length; t++) shell.Normals[t] = -shell.Normals[t];
            var turned = new HashSet<int>();
            foreach (var corner in shell.Corners)
                if (turned.Add(corner)) pointNormals[corner] = -pointNormals[corner];
            return shell;
        }

        private static bool Within(Shell inner, Shell outer)
            => !ReferenceEquals(inner, outer) && inner.Low.X >= outer.Low.X && inner.Low.Y >= outer.Low.Y && inner.Low.Z >= outer.Low.Z
               && inner.High.X <= outer.High.X && inner.High.Y <= outer.High.Y && inner.High.Z <= outer.High.Z;

        // A shell's signed volume measured about a point: negative when its faces point inward.
        private static double Volume(Shell shell, List<Vec> points, Vec about)
        {
            double volume = 0;
            for (var t = 0; t < shell.Normals.Length; t++)
            {
                Vec a = points[shell.Corners[t * 3]] - about, b = points[shell.Corners[t * 3 + 1]] - about, c = points[shell.Corners[t * 3 + 2]] - about;
                volume += Vec.Dot(a, Vec.Cross(b, c));
            }
            return volume / 6;
        }

        private static void Join(int[] parent, int a, int b)
        {
            a = Find(parent, a);
            b = Find(parent, b);
            if (a != b) parent[Math.Max(a, b)] = Math.Min(a, b);
        }

        private static int Find(int[] parent, int a)
        {
            while (parent[a] != a) a = parent[a] = parent[parent[a]];
            return a;
        }

        // One shell's triangles in the order of a bounding-volume tree over them, four or fewer to a leaf.
        private static Shell Index(List<int> triangles, List<int> corners, List<Vec> normals, int[] across, List<Vec> points)
        {
            var n = triangles.Count;
            var order = triangles.ToArray();
            var centres = new float[n * 3];
            var lows = new Vec[n];
            var highs = new Vec[n];
            for (var i = 0; i < n; i++)
            {
                var t = order[i];
                Vec a = points[corners[t * 3]], b = points[corners[t * 3 + 1]], c = points[corners[t * 3 + 2]];
                lows[i] = Vec.Min(a, Vec.Min(b, c));
                highs[i] = Vec.Max(a, Vec.Max(b, c));
                var centre = (a + b + c) / 3;
                centres[i * 3] = centre.X;
                centres[i * 3 + 1] = centre.Y;
                centres[i * 3 + 2] = centre.Z;
            }
            var slots = new int[n];
            for (var i = 0; i < n; i++) slots[i] = i;
            var boxes = new List<float>(n * 3);
            var start = new List<int>(n);
            var count = new List<int>(n);
            var keys = new float[n];
            Make(Reserve(1), 0, n);

            int Reserve(int nodes)
            {
                var at = start.Count;
                for (var i = 0; i < nodes; i++)
                {
                    start.Add(0);
                    count.Add(0);
                    for (var k = 0; k < 6; k++) boxes.Add(0);
                }
                return at;
            }

            void Make(int node, int from, int to)
            {
                Vec low = new(float.MaxValue), high = new(float.MinValue), centreLow = new(float.MaxValue), centreHigh = new(float.MinValue);
                for (var i = from; i < to; i++)
                {
                    var s = slots[i];
                    low = Vec.Min(low, lows[s]);
                    high = Vec.Max(high, highs[s]);
                    var centre = new Vec(centres[s * 3], centres[s * 3 + 1], centres[s * 3 + 2]);
                    centreLow = Vec.Min(centreLow, centre);
                    centreHigh = Vec.Max(centreHigh, centre);
                }
                boxes[node * 6] = low.X;
                boxes[node * 6 + 1] = low.Y;
                boxes[node * 6 + 2] = low.Z;
                boxes[node * 6 + 3] = high.X;
                boxes[node * 6 + 4] = high.Y;
                boxes[node * 6 + 5] = high.Z;
                if (to - from <= 4)
                {
                    start[node] = from;
                    count[node] = to - from;
                    return;
                }
                var spread = centreHigh - centreLow;
                var axis = spread.X >= spread.Y && spread.X >= spread.Z ? 0 : spread.Y >= spread.Z ? 1 : 2;
                for (var i = from; i < to; i++) keys[i] = centres[slots[i] * 3 + axis];
                Array.Sort(keys, slots, from, to - from);
                var middle = (from + to) / 2;
                var left = Reserve(2);
                start[node] = left;
                Make(left, from, middle);
                Make(left + 1, middle, to);
            }

            var shell = new Shell
            {
                Corners = new int[n * 3], Normals = new Vec[n], Across = new int[n * 3], Boxes = boxes.ToArray(), Start = start.ToArray(), Count = count.ToArray(),
            };
            var at = new Dictionary<int, int>(n);
            for (var i = 0; i < n; i++) at[order[slots[i]]] = i;
            var openEdges = 0;
            var area = 0f;
            var facing = Vec.Zero;
            for (var i = 0; i < n; i++)
            {
                var t = order[slots[i]];
                for (var k = 0; k < 3; k++)
                {
                    shell.Corners[i * 3 + k] = corners[t * 3 + k];
                    var other = across[t * 3 + k];
                    var mapped = other >= 0 && at.TryGetValue(other, out var found) ? found : -1;
                    shell.Across[i * 3 + k] = mapped;
                    if (mapped < 0) openEdges++;
                }
                shell.Normals[i] = normals[t];
                var cross = Vec.Cross(points[corners[t * 3 + 1]] - points[corners[t * 3]], points[corners[t * 3 + 2]] - points[corners[t * 3]]);
                area += cross.Length();
                facing += cross;
            }
            shell.Low = new Vec(shell.Boxes[0], shell.Boxes[1], shell.Boxes[2]);
            shell.High = new Vec(shell.Boxes[3], shell.Boxes[4], shell.Boxes[5]);
            var size = shell.High - shell.Low;
            shell.Deepest = MathF.Min(size.X, MathF.Min(size.Y, size.Z)) * .5f;
            // A few open edges (a hole in the art) leave the sign right nearly everywhere; a sheet has them all round. So
            // does a shell open where it meets another part (a stock at the receiver, a grip at the frame): its faces
            // together face hardly any way, as their summed vector area is its holes', small against its area, where a
            // sheet, a cup or a channel faces one way.
            shell.Open = openEdges > n * 3 / 50 && facing.Length() > area * ClosedFacing;
            shell.Watertight = openEdges == 0;
            return shell;
        }

        /// <summary>The signed distance at a point of the mesh's space, in its units, clamped to the band; NaN while the brick there is still being worked out.</summary>
        public float Sample(UnityEngine.Vector3 point) => Sample(point.x, point.y, point.z);

        /// <inheritdoc cref="Sample(UnityEngine.Vector3)"/>
        public float Sample(float x, float y, float z)
        {
            float fx = (x - _origin.X) * _inverse, fy = (y - _origin.Y) * _inverse, fz = (z - _origin.Z) * _inverse;
            // Outside the box is farther than the band from all of it.
            if (!(fx >= 0 && fy >= 0 && fz >= 0 && fx < _cellsX && fy < _cellsY && fz < _cellsZ)) return Band;
            int cx = (int)fx, cy = (int)fy, cz = (int)fz;
            var brick = (cx >> 3) + _bricksX * ((cy >> 3) + _bricksY * (cz >> 3));
            var data = Volatile.Read(ref _bricks[brick]);
            if (data == null)
            {
                Ask(brick);
                return float.NaN;
            }
            if (ReferenceEquals(data, FarOut)) return Band;
            if (ReferenceEquals(data, FarIn)) return -Band;
            float tx = fx - cx, ty = fy - cy, tz = fz - cz;
            const int Row = Corners, Layer = Corners * Corners;
            var k = (cx & 7) + Row * ((cy & 7) + Row * (cz & 7));
            float x00 = data[k] + (data[k + 1] - data[k]) * tx;
            float x10 = data[k + Row] + (data[k + Row + 1] - data[k + Row]) * tx;
            float x01 = data[k + Layer] + (data[k + Layer + 1] - data[k + Layer]) * tx;
            float x11 = data[k + Layer + Row] + (data[k + Layer + Row + 1] - data[k + Layer + Row]) * tx;
            var y0 = x00 + (x10 - x00) * ty;
            var y1 = x01 + (x11 - x01) * ty;
            return (y0 + (y1 - y0) * tz) * (Band / Steps);
        }

        /// <summary>
        /// Asks for every brick not yet worked out that a box of the mesh's space touches (a centre and how far it reaches
        /// each way, in its units), so points sampled there soon find them rather than NaN.
        /// </summary>
        public void Prepare(float x, float y, float z, float reach)
        {
            var side = Side * Voxel;
            var bricksZ = _bricks.Length / (_bricksX * _bricksY);
            int x0 = Math.Max(0, (int)MathF.Floor((x - reach - _origin.X) / side)), x1 = Math.Min(_bricksX - 1, (int)MathF.Floor((x + reach - _origin.X) / side));
            int y0 = Math.Max(0, (int)MathF.Floor((y - reach - _origin.Y) / side)), y1 = Math.Min(_bricksY - 1, (int)MathF.Floor((y + reach - _origin.Y) / side));
            int z0 = Math.Max(0, (int)MathF.Floor((z - reach - _origin.Z) / side)), z1 = Math.Min(bricksZ - 1, (int)MathF.Floor((z + reach - _origin.Z) / side));
            for (var bz = z0; bz <= z1; bz++)
                for (var by = y0; by <= y1; by++)
                    for (var bx = x0; bx <= x1; bx++)
                    {
                        var brick = bx + _bricksX * (by + _bricksY * bz);
                        if (Volatile.Read(ref _bricks[brick]) == null) Ask(brick);
                    }
        }

        /// <summary>
        /// The signed distance at a point worked out from the triangles themselves, with the nearest point of the surface:
        /// some microseconds, for measuring and for placing a fingertip, never for a whole hand every frame.
        /// </summary>
        public float Exact(UnityEngine.Vector3 point, out UnityEngine.Vector3 nearest)
        {
            var p = new Vec(point.x, point.y, point.z);
            var best = float.MaxValue;
            var at = p;
            foreach (var shell in _shells)
            {
                var reach = float.MaxValue;
                var triangle = -1;
                if (!Nearest(shell, p, ref reach, ref triangle, out var closest, out var normal)) continue;
                var distance = Signed(shell, p, closest, normal, reach);
                if (distance < best)
                {
                    best = distance;
                    at = closest;
                }
            }
            nearest = new UnityEngine.Vector3 { x = at.X, y = at.Y, z = at.Z };
            return best;
        }

        private float Signed(Shell shell, Vec p, Vec closest, Vec normal, float distanceSquared)
        {
            var distance = MathF.Sqrt(distanceSquared);
            if (shell.Open || normal == Vec.Zero) return distance - Voxel * .5f;
            // Deeper than a solid can be (with a lattice step for the box's rounding) is its far side, seen through a hole or
            // past a face turned in: outside.
            return Vec.Dot(p - closest, normal) < 0 && distance <= shell.Deepest + Voxel ? -distance : distance;
        }

        private void Ask(int brick)
        {
            if (Interlocked.Exchange(ref _asked[brick], 1) != 0) return;
            Asked.Enqueue((this, brick));
            if (Join()) Task.Run(Work);
        }

        // One more worker, unless there are enough.
        private static bool Join()
        {
            while (true)
            {
                var working = Volatile.Read(ref _working);
                if (working >= Workers) return false;
                if (Interlocked.CompareExchange(ref _working, working + 1, working) == working) return true;
            }
        }

        private static void Work()
        {
            while (true)
            {
                while (Asked.TryDequeue(out var asked))
                {
                    var (field, brick) = asked;
                    try { Volatile.Write(ref field._bricks[brick], field.Make(brick)); }
                    catch (Exception error)
                    {
                        field.Fault = error.Message;
                        Volatile.Write(ref field._bricks[brick], FarOut);
                    }
                    Interlocked.Increment(ref field._made);
                }
                Interlocked.Decrement(ref _working);
                // A brick asked for while every worker was on its way out is still taken.
                if (Asked.IsEmpty || !Join()) return;
            }
        }

        // Each worker's list of the shells near its brick and their search hints, kept from brick to brick (the list
        // emptied after each, so no shell outlives its field through it).
        [ThreadStatic] private static List<(Shell Shell, float Sign, int Hint)> _near;
        [ThreadStatic] private static int[] _hints;

        private sbyte[] Make(int brick)
        {
            var near = _near ??= new List<(Shell Shell, float Sign, int Hint)>();
            try { return Make(brick, near); }
            finally { near.Clear(); }
        }

        // A brick's corners: each the least signed distance over the shells near it, so overlapping shells are one solid.
        private sbyte[] Make(int brick, List<(Shell Shell, float Sign, int Hint)> near)
        {
            var bx = brick % _bricksX;
            var by = brick / _bricksX % _bricksY;
            var bz = brick / (_bricksX * _bricksY);
            var corner = _origin + new Vec(bx, by, bz) * (Side * Voxel);
            var half = Side * .5f * Voxel;
            var centre = corner + new Vec(half);
            var spread = half * MathF.Sqrt(3);
            foreach (var shell in _shells)
            {
                // Shells whose band reaches the brick.
                var gap = Vec.Max(Vec.Max(shell.Low - centre, centre - shell.High) - new Vec(half), Vec.Zero);
                if (gap.LengthSquared() > Band * Band) continue;
                var reach = float.MaxValue;
                var triangle = -1;
                if (!Nearest(shell, centre, ref reach, ref triangle, out var closest, out var normal)) continue;
                var distance = Signed(shell, centre, closest, normal, reach);
                if (distance < -(Band + spread))
                {
                    // That deep in a shell with holes is far more likely its inside seen through one than solid.
                    if (shell.Watertight) return FarIn;
                    continue;
                }
                if (distance <= Band + spread) near.Add((shell, Math.Sign(distance), triangle));
            }
            if (near.Count == 0) return FarOut;
            var data = new sbyte[BrickBytes];
            // A corner with no surface of a shell within the band is on the same side of that shell as the brick's
            // centre: the surface would be nearer than the band to it otherwise.
            var sure = Band > spread;
            var hints = _hints is { } kept && kept.Length >= near.Count ? kept : _hints = new int[Math.Max(16, near.Count)];
            for (var i = 0; i < near.Count; i++) hints[i] = near[i].Hint;
            for (var z = 0; z < Corners; z++)
                for (var y = 0; y < Corners; y++)
                    for (var x = 0; x < Corners; x++)
                    {
                        var p = corner + new Vec(x, y, z) * Voxel;
                        var value = Band;
                        for (var i = 0; i < near.Count; i++)
                        {
                            var shell = near[i].Shell;
                            // The last corner's nearest triangle is where this one's search starts.
                            var reach = sure ? Band * Band : float.MaxValue;
                            var triangle = hints[i];
                            float distance;
                            if (Nearest(shell, p, ref reach, ref triangle, out var closest, out var normal, Slack))
                            {
                                hints[i] = triangle;
                                distance = Signed(shell, p, closest, normal, reach);
                            }
                            else distance = near[i].Sign < 0 && !shell.Open && shell.Deepest + Voxel >= Band ? -Band : Band;
                            if (distance < value) value = distance;
                        }
                        data[x + Corners * (y + Corners * z)] = (sbyte)Math.Clamp((int)MathF.Round(value / Band * Steps), -127, 127);
                    }
            return data;
        }

        // The nearest point of a shell to p nearer than reach (squared, which becomes the distance found), the triangle it
        // lies on, and the pseudo-normal there: the face's, an edge's (its two faces') or a corner's (angle-weighted). A
        // triangle given is tried first, a neighbour's nearest, which bounds the search from the start. With slack under 1
        // a branch is passed over unless it could be nearer by that share of the distance, which keeps a lattice corner far
        // from the surface from looking over every triangle at much the same distance.
        private bool Nearest(Shell shell, Vec p, ref float reach, ref int triangle, out Vec closest, out Vec normal, float slack = 1)
        {
            Span<int> stack = stackalloc int[64];
            var top = 0;
            stack[top++] = 0;
            var region = -1;
            var found = -1;
            closest = default;
            if (triangle >= 0)
            {
                var point = Closest(shell, triangle, p, out var where);
                var d = (point - p).LengthSquared();
                if (d < reach)
                {
                    reach = d;
                    found = triangle;
                    region = where;
                    closest = point;
                }
            }
            while (top > 0)
            {
                var node = stack[--top];
                if (BoxDistance(shell.Boxes, node, p) >= reach * slack) continue;
                var count = shell.Count[node];
                if (count > 0)
                {
                    for (var t = shell.Start[node]; t < shell.Start[node] + count; t++)
                    {
                        var point = Closest(shell, t, p, out var where);
                        var d = (point - p).LengthSquared();
                        if (d >= reach) continue;
                        reach = d;
                        found = t;
                        region = where;
                        closest = point;
                    }
                    continue;
                }
                if (top > stack.Length - 2) continue;
                var first = shell.Start[node];
                float a = BoxDistance(shell.Boxes, first, p), b = BoxDistance(shell.Boxes, first + 1, p);
                // The nearer child is looked into first.
                var bound = reach * slack;
                if (a <= b)
                {
                    if (b < bound) stack[top++] = first + 1;
                    if (a < bound) stack[top++] = first;
                }
                else
                {
                    if (a < bound) stack[top++] = first;
                    if (b < bound) stack[top++] = first + 1;
                }
            }
            normal = default;
            if (found < 0) return false;
            triangle = found;
            normal = region switch
            {
                0 => shell.Normals[found],
                1 or 2 or 3 => _pointNormals[shell.Corners[found * 3 + region - 1]],
                _ => EdgeNormal(shell, found, region - 4),
            };
            return true;
        }

        private static Vec EdgeNormal(Shell shell, int triangle, int edge)
        {
            var other = shell.Across[triangle * 3 + edge];
            return other >= 0 ? shell.Normals[triangle] + shell.Normals[other] : Vec.Zero;
        }

        private static float BoxDistance(float[] boxes, int node, Vec p)
        {
            var i = node * 6;
            float dx = Math.Max(Math.Max(boxes[i] - p.X, p.X - boxes[i + 3]), 0);
            float dy = Math.Max(Math.Max(boxes[i + 1] - p.Y, p.Y - boxes[i + 4]), 0);
            float dz = Math.Max(Math.Max(boxes[i + 2] - p.Z, p.Z - boxes[i + 5]), 0);
            return dx * dx + dy * dy + dz * dz;
        }

        // The nearest point of a triangle (Ericson's regions) and the feature it is on: 0 the face, 1 to 3 a corner, 4 to
        // 6 the edges ab, bc and ca.
        private Vec Closest(Shell shell, int triangle, Vec p, out int region)
        {
            Vec a = _points[shell.Corners[triangle * 3]], b = _points[shell.Corners[triangle * 3 + 1]], c = _points[shell.Corners[triangle * 3 + 2]];
            Vec ab = b - a, ac = c - a, ap = p - a;
            float d1 = Vec.Dot(ab, ap), d2 = Vec.Dot(ac, ap);
            if (d1 <= 0 && d2 <= 0)
            {
                region = 1;
                return a;
            }
            var bp = p - b;
            float d3 = Vec.Dot(ab, bp), d4 = Vec.Dot(ac, bp);
            if (d3 >= 0 && d4 <= d3)
            {
                region = 2;
                return b;
            }
            var vc = d1 * d4 - d3 * d2;
            if (vc <= 0 && d1 >= 0 && d3 <= 0)
            {
                region = 4;
                return a + ab * (d1 / (d1 - d3));
            }
            var cp = p - c;
            float d5 = Vec.Dot(ab, cp), d6 = Vec.Dot(ac, cp);
            if (d6 >= 0 && d5 <= d6)
            {
                region = 3;
                return c;
            }
            var vb = d5 * d2 - d1 * d6;
            if (vb <= 0 && d2 >= 0 && d6 <= 0)
            {
                region = 6;
                return a + ac * (d2 / (d2 - d6));
            }
            var va = d3 * d6 - d5 * d4;
            if (va <= 0 && d4 - d3 >= 0 && d5 - d6 >= 0)
            {
                region = 5;
                return b + (c - b) * ((d4 - d3) / (d4 - d3 + (d5 - d6)));
            }
            var scale = 1 / (va + vb + vc);
            region = 0;
            return a + ab * (vb * scale) + ac * (vc * scale);
        }

        private static sbyte[] Filled(sbyte value)
        {
            var data = new sbyte[BrickBytes];
            Array.Fill(data, value);
            return data;
        }
    }
}
