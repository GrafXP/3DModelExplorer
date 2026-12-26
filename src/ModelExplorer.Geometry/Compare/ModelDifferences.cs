using System.Numerics;
using System.Runtime.InteropServices;

namespace ModelExplorer.Geometry.Compare;

public enum ChangeKind
{
    /// <summary>There is material that was not there before.</summary>
    Added,

    /// <summary>Material that was there before is gone.</summary>
    Removed,

    /// <summary>Some of both, too close together to tell apart: something was moved or reshaped.</summary>
    Changed,
}

/// <summary>One place where two versions of a model differ, in the coordinates of the version before.</summary>
/// <param name="Depth">How far, in millimetres, the surface of one version is from the other's at most.</param>
/// <param name="Volume">Roughly how much material the change is, in cubic millimetres; null where that cannot be told.</param>
public sealed record ModelChange(ChangeKind Kind, BoundingBox Bounds, float Depth, double Area, double? Volume);

/// <summary>
/// What is known about a whole triangle to draw, so that the renderer need not find it out
/// for every pixel. The values are the shader's (differences.hlsl).
/// </summary>
public enum PatchState : byte
{
    /// <summary>Not drawn: it lies on the other version's surface, or inside its own material.</summary>
    Unchanged,

    /// <summary>All of it bounds something added.</summary>
    Added,

    /// <summary>All of it bounds something removed.</summary>
    Removed,

    /// <summary>What of it is not on the other surface bounds something added.</summary>
    PartlyAdded,

    /// <summary>What of it is not on the other surface bounds something removed.</summary>
    PartlyRemoved,

    /// <summary>Anything, in different places.</summary>
    Mixed,
}

/// <summary>
/// The part of one version's surface that differs or may differ from the other's: the
/// model's own triangles where that can be said of them as a whole, pieces of them where not.
/// </summary>
/// <param name="Mesh">In the model's own coordinates, with its normals.</param>
/// <param name="Patches">One per triangle.</param>
/// <param name="Nearby">
/// Triangles of the other version's <see cref="SurfaceIndex"/>, one run of them for each
/// patch that differs in part: all that can be near it.
/// </param>
public sealed record DifferencePatches(MeshData Mesh, Patch[] Patches, int[] Nearby)
{
    public static DifferencePatches None { get; } = new(MeshData.Empty, [], []);
}

/// <summary>Eight bytes, as the shader reads them: how many triangles are nearby times 256 plus the state, and the first of them.</summary>
[StructLayout(LayoutKind.Sequential)]
public readonly struct Patch(PatchState state, int first, int count)
{
    private readonly uint _stateAndCount = (uint)state | ((uint)count << 8);
    private readonly uint _first = (uint)first;

    public PatchState State => (PatchState)(_stateAndCount & 0xFF);

    public int Count => (int)(_stateAndCount >> 8);

    public int First => (int)_first;
}

/// <param name="Changes">Largest first.</param>
/// <param name="UnchangedShare">Share of both surfaces that lies on the other's, from 0 to 1.</param>
/// <param name="Before">What to draw of the version before.</param>
/// <param name="After">What to draw of the version after.</param>
public sealed record ModelDifferences(IReadOnlyList<ModelChange> Changes, double UnchangedShare, DifferencePatches Before, DifferencePatches After)
{
    /// <summary>Points on each surface; enough to find every change there is a triangle of its own for.</summary>
    private const double MaximumPoints = 1e6;

    /// <summary>How far beside the surface to look for solid, as a share of the tolerance.</summary>
    private const float OutlineStep = 0.25f;

    /// <summary>
    /// Finds where <paramref name="after"/>, moved by <paramref name="shift"/>, differs from
    /// <paramref name="before"/> by more than <paramref name="tolerance"/>.
    /// </summary>
    /// <remarks>
    /// Takes points all over both surfaces, keeps those the other surface is not near, and
    /// collects neighbouring ones into one change each. What is shown on screen is not made
    /// from these but decided pixel by pixel; this is for counting, listing and finding.
    /// </remarks>
    public static ModelDifferences Find(ComparedSurface before, ComparedSurface after, Vector3 shift, float tolerance, CancellationToken cancellationToken = default)
    {
        var bounds = before.Index.Bounds;
        var spacing = MathF.Max(MathF.Max(bounds.Size.Length(), after.Index.Bounds.Size.Length()) / 200, tolerance / 2);
        var area = (before.Measures.Area ?? 0) + (after.Measures.Area ?? 0);
        spacing = MathF.Max(spacing, (float)Math.Sqrt(area / MaximumPoints));

        // Without an inside, a surface that is only in one version counts for that version.
        var solid = before.Measures.IsClosed && after.Measures.IsClosed;
        var points = new List<Point>();
        var ofBefore = new Side(before, after.Index, Vector3.Zero, -shift, tolerance, spacing, solid, IsAfter: false);
        var ofAfter = new Side(after, before.Index, shift, shift, tolerance, spacing, solid, IsAfter: true);
        var differing = Collect(ofBefore, points, cancellationToken) + Collect(ofAfter, points, cancellationToken);

        var marked = Mark(points, spacing + tolerance);
        var patches = (Before: Patches(ofBefore, marked, cancellationToken), After: Patches(ofAfter, marked, cancellationToken));

        var changes = Group(points, spacing * 2.5f, before.Index, after.Index, shift, tolerance, solid, cancellationToken);
        return new ModelDifferences(changes, area > 0 ? Math.Clamp(1 - (differing / area), 0, 1) : 1, patches.Before, patches.After);
    }

    /// <summary>A point of one surface that the other is not near.</summary>
    /// <param name="Position">In the coordinates of the version before.</param>
    /// <param name="Outward">Out of the material that was added or removed there.</param>
    private readonly record struct Point(Vector3 Position, Vector3 Outward, float Area, bool Added, bool OnAfter);

    /// <summary>One version against the other, and the questions to ask about its surface.</summary>
    private sealed record Side(ComparedSurface Own, SurfaceIndex Other, Vector3 ToCommon, Vector3 ToOther, float Tolerance, float Spacing, bool Solid, bool IsAfter)
    {
        public bool IsNear(Vector3 point, float distance) => Other.IsNear(point + ToOther, distance);

        /// <summary>
        /// What a point the other surface is not near bounds: something added, something
        /// removed, or nothing if it is inside this version's own material.
        /// </summary>
        public PatchState Classify(Vector3 point, Vector3 normal)
        {
            if (Solid && !Own.Index.IsOutline(point, normal, Tolerance * OutlineStep))
            {
                return PatchState.Unchanged;
            }

            // On the version after, a surface outside the other bounds something new; one
            // inside it is the wall of something taken out. On the version before it is the
            // other way round.
            return IsAfter != (Solid && Other.Contains(point + ToOther)) ? PatchState.Added : PatchState.Removed;
        }

        public (Vector3 A, Vector3 B, Vector3 C) Triangle(int t) => (Own.Index.Corners[t * 3], Own.Index.Corners[(t * 3) + 1], Own.Index.Corners[(t * 3) + 2]);
    }

    /// <summary>Gathers the points of a surface the other is not near.</summary>
    /// <returns>The area they stand for.</returns>
    private static double Collect(Side side, List<Point> points, CancellationToken cancellationToken)
    {
        const int Chunk = 512;
        var count = side.Own.Index.TriangleCount;
        double total = 0;
        Parallel.For(0, (count + Chunk - 1) / Chunk, new ParallelOptions { CancellationToken = cancellationToken }, chunk =>
        {
            var state = (Side: side, Found: new List<Point>());
            for (var t = chunk * Chunk; t < Math.Min(count, (chunk + 1) * Chunk); t++)
            {
                var (a, b, c) = side.Triangle(t);
                SurfaceSampling.Triangle(a, b, c, side.Spacing, ref state, static (ref (Side Side, List<Point> Found) s, Vector3 point, Vector3 normal, float area) =>
                {
                    if (!s.Side.IsNear(point, s.Side.Tolerance) && s.Side.Classify(point, normal) is var what and not PatchState.Unchanged)
                    {
                        // Out of the change: the version's own normal where it sticks out,
                        // against it where the change lies within the version.
                        var added = what == PatchState.Added;
                        s.Found.Add(new Point(point + s.Side.ToCommon, added == s.Side.IsAfter ? normal : -normal, area, added, s.Side.IsAfter));
                    }
                });
            }

            if (state.Found.Count > 0)
            {
                lock (points)
                {
                    points.AddRange(state.Found);
                    total += state.Found.Sum(point => (double)point.Area);
                }
            }
        });
        return total;
    }

    /// <summary>The cubes of a grid that differing points of either version lie in or next to.</summary>
    private static HashSet<(int X, int Y, int Z)> Mark(List<Point> points, float size)
    {
        var hit = new HashSet<(int X, int Y, int Z)>();
        foreach (var point in points)
        {
            hit.Add(Cube(point.Position, size));
        }

        var around = new HashSet<(int X, int Y, int Z)>(hit.Count * 4);
        foreach (var (x, y, z) in hit)
        {
            for (var i = 0; i < 27; i++)
            {
                around.Add((x + (i / 9) - 1, y + (i / 3 % 3) - 1, z + (i % 3) - 1));
            }
        }

        return around;
    }

    private static (int X, int Y, int Z) Cube(Vector3 position, float size) =>
        ((int)MathF.Floor(position.X / size), (int)MathF.Floor(position.Y / size), (int)MathF.Floor(position.Z / size));

    private static DifferencePatches Patches(Side side, HashSet<(int X, int Y, int Z)> marked, CancellationToken cancellationToken)
    {
        if (marked.Count == 0)
        {
            return DifferencePatches.None;
        }

        const int Chunk = 256;
        var count = side.Own.Index.TriangleCount;
        var builders = new PatchBuilder?[(count + Chunk - 1) / Chunk];
        Parallel.For(0, builders.Length, new ParallelOptions { CancellationToken = cancellationToken }, chunk =>
        {
            var builder = new PatchBuilder(side, marked);
            for (var t = chunk * Chunk; t < Math.Min(count, (chunk + 1) * Chunk); t++)
            {
                builder.Add(t);
            }

            builders[chunk] = builder.Patches.Count > 0 ? builder : null;
        });

        // The pieces of all threads in one go, their runs of nearby triangles moved to where they end up.
        var filled = builders.OfType<PatchBuilder>().ToList();
        var patches = new Patch[filled.Sum(builder => builder.Patches.Count)];
        var nearby = new int[filled.Sum(builder => builder.Nearby.Count)];
        var positions = new Vector3[patches.Length * 3];
        var normals = new Vector3[patches.Length * 3];
        var (at, run) = (0, 0);
        foreach (var builder in filled)
        {
            builder.Positions.CopyTo(positions, at * 3);
            builder.Normals.CopyTo(normals, at * 3);
            builder.Nearby.CopyTo(nearby, run);
            foreach (var patch in builder.Patches)
            {
                patches[at++] = new Patch(patch.State, patch.First + run, patch.Count);
            }

            run += builder.Nearby.Count;
        }

        var mesh = new MeshData
        {
            Positions = positions,
            Normals = normals,
            Indices = [.. Enumerable.Range(0, positions.Length)],
            Bounds = side.Own.Mesh.Bounds,
        };
        return new DifferencePatches(mesh, patches, nearby);
    }

    /// <summary>Decides what of a run of triangles is worth drawing.</summary>
    private sealed class PatchBuilder(Side side, HashSet<(int X, int Y, int Z)> marked)
    {
        private readonly record struct Corner(Vector3 Position, Vector3 Normal)
        {
            public static Corner Between(Corner a, Corner b) => new((a.Position + b.Position) / 2, (a.Normal + b.Normal) / 2);
        }

        private readonly Stack<List<int>> _spare = new();
        private readonly FlatCover _cover = new();

        public List<Vector3> Positions { get; } = [];

        public List<Vector3> Normals { get; } = [];

        public List<Patch> Patches { get; } = [];

        public List<int> Nearby { get; } = [];

        public void Add(int triangle)
        {
            var (a, b, c) = side.Triangle(triangle);
            var normal = Vector3.Cross(b - a, c - a);
            var twice = normal.Length();
            if (!(twice > 1e-20f) || CannotDiffer(a, b, c, out _))
            {
                return;
            }

            var mesh = side.Own.Mesh;
            var first = side.Own.Index.Order[triangle] * 3;
            var found = Take();
            var room = new Vector3(side.Tolerance);
            side.Other.Gather(
                Vector3.Min(a, Vector3.Min(b, c)) + side.ToOther - room,
                Vector3.Max(a, Vector3.Max(b, c)) + side.ToOther + room,
                found);
            Cut(new Corner(a, mesh.Normals[mesh.Indices[first]]), new Corner(b, mesh.Normals[mesh.Indices[first + 1]]),
                new Corner(c, mesh.Normals[mesh.Indices[first + 2]]), normal / twice, found);
            _spare.Push(found);
        }

        /// <summary>Whether a piece is small and nothing that differs is anywhere around it.</summary>
        private bool CannotDiffer(Vector3 a, Vector3 b, Vector3 c, out bool small)
        {
            var middle = (a + b + c) / 3;
            var reach = MathF.Max((a - middle).LengthSquared(), MathF.Max((b - middle).LengthSquared(), (c - middle).LengthSquared()));
            small = reach < side.Spacing * side.Spacing;
            return small && !marked.Contains(Cube(middle + side.ToCommon, side.Spacing + side.Tolerance));
        }

        /// <param name="around">Triangles of the other version among which are all that are near this piece.</param>
        private void Cut(Corner a, Corner b, Corner c, Vector3 normal, List<int> around)
        {
            if (CannotDiffer(a.Position, b.Position, c.Position, out var small))
            {
                return;
            }

            var near = Take();
            var (pa, pb, pc) = (a.Position + side.ToOther, b.Position + side.ToOther, c.Position + side.ToOther);
            foreach (var other in around)
            {
                // What lies within a distance of a triangle has no dents. So if the corners
                // are all near one triangle, everything between them is too.
                if (side.Other.IsNear(pa, side.Tolerance, other) && side.Other.IsNear(pb, side.Tolerance, other) && side.Other.IsNear(pc, side.Tolerance, other))
                {
                    _spare.Push(near);
                    return;
                }

                if (CanBeNear(pa, pb, pc, normal, other))
                {
                    near.Add(other);
                }
            }

            if (near.Count == 0)
            {
                // Away from the other's surface everywhere, and so on one side of it.
                Emit(a, b, c, side.Classify((a.Position + b.Position + c.Position) / 3, normal), near);
            }
            else if (near.Count > 1 && _cover.IsCovered(pa, pb, pc, normal, side.Other.Corners, near, side.Tolerance))
            {
                // The same face, only divided into triangles in another way.
            }
            else if (small)
            {
                Emit(a, b, c, Partly(a.Position, b.Position, c.Position, normal, near), near);
            }
            else
            {
                // In two across the longest edge, which makes slivers into shapes one can work with.
                var (ab, bc, ca) = ((b.Position - a.Position).LengthSquared(), (c.Position - b.Position).LengthSquared(), (a.Position - c.Position).LengthSquared());
                if (bc >= ab && bc >= ca)
                {
                    (a, b, c) = (b, c, a);
                }
                else if (ca >= ab && ca >= bc)
                {
                    (a, b, c) = (c, a, b);
                }

                var middle = Corner.Between(a, b);
                Cut(a, middle, c, normal, near);
                Cut(middle, b, c, normal, near);
            }

            _spare.Push(near);
        }

        /// <summary>False if a triangle of the other version is surely too far from a piece, on the far side of one of their planes or boxes.</summary>
        private bool CanBeNear(Vector3 a, Vector3 b, Vector3 c, Vector3 normal, int other)
        {
            var corners = side.Other.Corners;
            var (oa, ob, oc) = (corners[other * 3], corners[(other * 3) + 1], corners[(other * 3) + 2]);
            var tolerance = side.Tolerance;
            if (OneSided(Vector3.Dot(oa - a, normal), Vector3.Dot(ob - a, normal), Vector3.Dot(oc - a, normal), tolerance))
            {
                return false;
            }

            var otherNormal = Vector3.Cross(ob - oa, oc - oa);
            var length = otherNormal.Length();
            if (length > 1e-20f && OneSided(Vector3.Dot(a - oa, otherNormal), Vector3.Dot(b - oa, otherNormal), Vector3.Dot(c - oa, otherNormal), tolerance * length))
            {
                return false;
            }

            var gap = Vector3.Max(
                Vector3.Min(a, Vector3.Min(b, c)) - Vector3.Max(oa, Vector3.Max(ob, oc)),
                Vector3.Min(oa, Vector3.Min(ob, oc)) - Vector3.Max(a, Vector3.Max(b, c)));
            return gap.X <= tolerance && gap.Y <= tolerance && gap.Z <= tolerance;
        }

        private static bool OneSided(float x, float y, float z, float distance) =>
            (x > distance && y > distance && z > distance) || (x < -distance && y < -distance && z < -distance);

        /// <summary>What the part of a piece bounds that is not near the other surface, judged by a few places on it.</summary>
        private PatchState Partly(Vector3 a, Vector3 b, Vector3 c, Vector3 normal, List<int> near)
        {
            var (added, removed) = (false, false);
            var middle = (a + b + c) / 3;
            foreach (var at in (ReadOnlySpan<Vector3>)[middle, a, b, c])
            {
                // A little inwards from the corners, which can lie on an edge of the model.
                var point = Vector3.Lerp(at, middle, 0.05f);
                var isNear = false;
                foreach (var other in near)
                {
                    isNear |= side.Other.IsNear(point + side.ToOther, side.Tolerance, other);
                }

                if (!isNear)
                {
                    var state = side.Classify(point, normal);
                    added |= state == PatchState.Added;
                    removed |= state == PatchState.Removed;
                    if (added && removed)
                    {
                        break;
                    }
                }
            }

            return added == removed ? PatchState.Mixed : added ? PatchState.PartlyAdded : PatchState.PartlyRemoved;
        }

        private void Emit(Corner a, Corner b, Corner c, PatchState state, List<int> near)
        {
            if (state == PatchState.Unchanged)
            {
                return;
            }

            Positions.AddRange([a.Position, b.Position, c.Position]);
            Normals.AddRange([a.Normal, b.Normal, c.Normal]);
            Patches.Add(new Patch(state, Nearby.Count, near.Count));
            Nearby.AddRange(near);
        }

        private List<int> Take()
        {
            var list = _spare.Count > 0 ? _spare.Pop() : [];
            list.Clear();
            return list;
        }
    }

    /// <summary>
    /// Tells whether several triangles together cover another that lies in their plane, by
    /// cutting them out of it one after the other until nothing is left.
    /// </summary>
    private sealed class FlatCover
    {
        /// <summary>When so many scraps are left, it is not going to be covered.</summary>
        private const int MostScraps = 24;

        private readonly List<Vector3> _points = [], _kept = [], _inside = [], _rest = [], _outside = [];
        private readonly List<int> _ends = [], _keptEnds = [], _outsideEnds = [];

        /// <param name="tolerance">How far from the surface still counts as covered.</param>
        public bool IsCovered(Vector3 a, Vector3 b, Vector3 c, Vector3 normal, Vector3[] corners, List<int> triangles, float tolerance)
        {
            _points.Clear();
            _ends.Clear();
            _points.AddRange([a, b, c]);
            _ends.Add(3);
            foreach (var triangle in triangles)
            {
                var (p, q, r) = (corners[triangle * 3], corners[(triangle * 3) + 1], corners[(triangle * 3) + 2]);

                // This far off the plane, and half the tolerance beyond its edges, is still
                // within the tolerance of the triangle. That closes the seams between them.
                var flat = tolerance * 0.8f;
                if (MathF.Abs(Vector3.Dot(p - a, normal)) > flat || MathF.Abs(Vector3.Dot(q - a, normal)) > flat || MathF.Abs(Vector3.Dot(r - a, normal)) > flat)
                {
                    continue;
                }

                CutOut(p, q, r, normal, tolerance * 0.5f);
                if (_ends.Count == 0)
                {
                    return true;
                }

                if (_ends.Count > MostScraps)
                {
                    return false;
                }
            }

            return false;
        }

        private void CutOut(Vector3 p, Vector3 q, Vector3 r, Vector3 normal, float margin)
        {
            var middle = (p + q + r) / 3;
            _kept.Clear();
            _keptEnds.Clear();
            var start = 0;
            foreach (var end in _ends)
            {
                _inside.Clear();
                _inside.AddRange(CollectionsMarshal.AsSpan(_points)[start..end]);
                _outside.Clear();
                _outsideEnds.Clear();
                foreach (var (from, to) in (ReadOnlySpan<(Vector3, Vector3)>)[(p, q), (q, r), (r, p)])
                {
                    // Out of the triangle, in its plane.
                    var away = Vector3.Cross(to - from, normal);
                    var length = away.Length();
                    if (length < 1e-12f)
                    {
                        continue;
                    }

                    away /= Vector3.Dot(middle - from, away) > 0 ? -length : length;
                    Split(from, away, margin);
                    if (_inside.Count == 0)
                    {
                        break;
                    }
                }

                if (_inside.Count == 0)
                {
                    // It does not reach this scrap, which stays in one piece.
                    _kept.AddRange(CollectionsMarshal.AsSpan(_points)[start..end]);
                    _keptEnds.Add(_kept.Count);
                }
                else
                {
                    var first = 0;
                    foreach (var outsideEnd in _outsideEnds)
                    {
                        _kept.AddRange(CollectionsMarshal.AsSpan(_outside)[first..outsideEnd]);
                        _keptEnds.Add(_kept.Count);
                        first = outsideEnd;
                    }
                }

                start = end;
            }

            _points.Clear();
            _points.AddRange(_kept);
            _ends.Clear();
            _ends.AddRange(_keptEnds);
        }

        /// <summary>Leaves in _inside what is not beyond a line, and adds the rest to _outside.</summary>
        private void Split(Vector3 from, Vector3 away, float margin)
        {
            _rest.Clear();
            var before = _outside.Count;
            var previous = _inside[^1];
            var last = Vector3.Dot(previous - from, away) - margin;
            foreach (var point in _inside)
            {
                var beyond = Vector3.Dot(point - from, away) - margin;
                if ((beyond > 0) != (last > 0))
                {
                    var crossing = Vector3.Lerp(previous, point, last / (last - beyond));
                    _rest.Add(crossing);
                    _outside.Add(crossing);
                }

                (beyond > 0 ? _outside : _rest).Add(point);
                (previous, last) = (point, beyond);
            }

            if (_outside.Count - before >= 3)
            {
                _outsideEnds.Add(_outside.Count);
            }
            else
            {
                _outside.RemoveRange(before, _outside.Count - before);
            }

            _inside.Clear();
            if (_rest.Count >= 3)
            {
                _inside.AddRange(_rest);
            }
        }
    }

    /// <summary>Puts points in cells and joins the cells that touch.</summary>
    private static List<ModelChange> Group(List<Point> points, float cell, SurfaceIndex before, SurfaceIndex after, Vector3 shift,
        float tolerance, bool solid, CancellationToken cancellationToken)
    {
        if (points.Count == 0)
        {
            return [];
        }

        var origin = points[0].Position;
        var cells = new Dictionary<(int X, int Y, int Z), int>();
        var ofPoint = new int[points.Count];
        for (var i = 0; i < ofPoint.Length; i++)
        {
            var at = (points[i].Position - origin) / cell;
            var key = ((int)MathF.Floor(at.X), (int)MathF.Floor(at.Y), (int)MathF.Floor(at.Z));
            if (!cells.TryGetValue(key, out ofPoint[i]))
            {
                cells[key] = ofPoint[i] = cells.Count;
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        var parent = Enumerable.Range(0, cells.Count).ToArray();
        int Root(int i)
        {
            while (parent[i] != i)
            {
                i = parent[i] = parent[parent[i]];
            }

            return i;
        }

        foreach (var ((x, y, z), index) in cells)
        {
            for (var neighbour = 14; neighbour < 27; neighbour++)
            {
                // The later half of the 26 around it; the earlier half finds this one.
                if (cells.TryGetValue((x + (neighbour / 9) - 1, y + (neighbour / 3 % 3) - 1, z + (neighbour % 3) - 1), out var other))
                {
                    parent[Root(other)] = Root(index);
                }
            }
        }

        var groups = new Dictionary<int, List<Point>>();
        for (var i = 0; i < ofPoint.Length; i++)
        {
            var root = Root(ofPoint[i]);
            if (!groups.TryGetValue(root, out var group))
            {
                groups[root] = group = [];
            }

            group.Add(points[i]);
        }

        cancellationToken.ThrowIfCancellationRequested();
        return [.. groups.Values
            .Select(group => Describe(group, before, after, shift, tolerance, solid))
            .OrderByDescending(change => change.Area * change.Depth)];
    }

    private static ModelChange Describe(List<Point> points, SurfaceIndex before, SurfaceIndex after, Vector3 shift, float tolerance, bool solid)
    {
        var bounds = BoundingBox.Empty;
        double area = 0, added = 0;
        foreach (var point in points)
        {
            bounds = bounds.Union(point.Position);
            area += point.Area;
            added += point.Added ? point.Area : 0;
        }

        // The surface of a change is closed, whichever versions its parts are from, so the
        // divergence theorem gives its volume. Relative to its middle, where the strips
        // missing along its rim, within the tolerance of the other surface, matter least.
        double volume = 0;
        var middle = bounds.Center;
        var left = Vector3.Zero;
        foreach (var point in points)
        {
            volume += Vector3.Dot(point.Position - middle, point.Outward) * (double)point.Area / 3;
            left += point.Outward * point.Area;
        }

        // Unless a side is missing: where it touches a part that is in both versions.
        solid &= left.Length() < area * 0.05;

        // A few hundred points tell the depth well enough, and measuring is not free.
        var depth = tolerance;
        var stride = Math.Max(1, points.Count / 300);
        for (var i = 0; i < points.Count; i += stride)
        {
            var point = points[i];
            depth = MathF.Max(depth, point.OnAfter ? before.Distance(point.Position, depth) : after.Distance(point.Position - shift, depth));
        }

        var kind = added > area * 0.9 ? ChangeKind.Added : added < area * 0.1 ? ChangeKind.Removed : ChangeKind.Changed;
        return new ModelChange(kind, bounds, depth, area, solid && kind != ChangeKind.Changed && volume > 0 ? volume : null);
    }
}

/// <summary>A model prepared for being compared.</summary>
public sealed record ComparedSurface(MeshData Mesh, SurfaceIndex Index, ModelMeasures Measures)
{
    public static ComparedSurface Of(MeshData mesh, CancellationToken cancellationToken = default) =>
        new(mesh, SurfaceIndex.Build(mesh, cancellationToken), ModelMeasures.Of(mesh, cancellationToken));
}
