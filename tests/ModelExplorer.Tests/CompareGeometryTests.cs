using System.Numerics;
using ModelExplorer.Geometry;
using ModelExplorer.Geometry.Compare;

namespace ModelExplorer.Tests;

public class CompareGeometryTests
{
    /// <summary>A box as a solid of its own.</summary>
    private static IEnumerable<(Vector3, Vector3, Vector3)> Box(Vector3 low, Vector3 high, bool inward = false)
    {
        var corners = StlFixtures.CubeCorners.Select(c => low + (new Vector3(c.X, c.Y, c.Z) / 10 * (high - low))).ToArray();
        return StlFixtures.CubeTriangles.Select(t => inward ? (corners[t[0]], corners[t[2]], corners[t[1]]) : (corners[t[0]], corners[t[1]], corners[t[2]]));
    }

    /// <summary>A plate of 100 × 100 × 10 mm, with a cavity or a block on top if asked for.</summary>
    private static MeshData Plate(bool cavity = false, bool block = false, Vector3 at = default) => TestMeshes.FromTriangles(
        Box(at, at + new Vector3(100, 100, 10))
            .Concat(cavity ? Box(at + new Vector3(20, 20, 3), at + new Vector3(30, 30, 7), inward: true) : [])
            .Concat(block ? Box(at + new Vector3(60, 60, 10), at + new Vector3(80, 70, 25)) : []));

    /// <summary>A bar 50 mm deep whose top has steps, each so wide and high: one body, unlike a block on a plate.</summary>
    private static MeshData Steps(params (float Width, float Height)[] steps)
    {
        var quads = new List<(Vector3, Vector3, Vector3, Vector3)>();
        var (x, last) = (0f, 0f);
        foreach (var (width, height) in steps.Append((0, 0)))
        {
            if (height != last)
            {
                var (low, high) = (new Vector3(x, 0, last), new Vector3(x, 0, height));
                quads.Add((low, high, high with { Y = 50 }, low with { Y = 50 })); // faces -x where it rises, +x where it falls
            }

            if (width > 0)
            {
                var to = x + width;
                quads.Add((new(x, 0, height), new(to, 0, height), new(to, 50, height), new(x, 50, height)));
                quads.Add((new(x, 0, 0), new(x, 50, 0), new(to, 50, 0), new(to, 0, 0)));
                quads.Add((new(x, 0, 0), new(to, 0, 0), new(to, 0, height), new(x, 0, height)));
                quads.Add((new(x, 50, 0), new(x, 50, height), new(to, 50, height), new(to, 50, 0)));
                x = to;
            }

            last = height;
        }

        return TestMeshes.FromTriangles(quads.SelectMany(q => new[] { (q.Item1, q.Item2, q.Item3), (q.Item1, q.Item3, q.Item4) }));
    }

    private static ModelDifferences Find(MeshData before, MeshData after, Vector3 shift = default, float tolerance = 0.1f) =>
        ModelDifferences.Find(ComparedSurface.Of(before), ComparedSurface.Of(after), shift, tolerance);

    /// <summary>The slow way, to check the index by.</summary>
    private static float BruteDistance(MeshData mesh, Vector3 point)
    {
        var best = float.PositiveInfinity;
        for (var i = 0; i < mesh.Indices.Length; i += 3)
        {
            var single = SurfaceIndex.Build(TestMeshes.FromTriangles([(mesh.Positions[mesh.Indices[i]], mesh.Positions[mesh.Indices[i + 1]], mesh.Positions[mesh.Indices[i + 2]])]));
            best = MathF.Min(best, single.Distance(point, 1));
        }

        return best;
    }

    [Fact]
    public void TheIndexAgreesWithLookingAtEveryTriangle()
    {
        var random = new Random(7);
        Vector3 Next(float size) => new Vector3(random.NextSingle(), random.NextSingle(), random.NextSingle()) * size;
        var mesh = TestMeshes.FromTriangles(Enumerable.Range(0, 300).Select(_ =>
        {
            var at = Next(100);
            return (at, at + Next(8), at + Next(8));
        }));
        var index = SurfaceIndex.Build(mesh);

        Assert.Equal(300, index.TriangleCount);
        for (var i = 0; i < 40; i++)
        {
            var point = Next(120);
            var distance = BruteDistance(mesh, point);
            Assert.Equal(distance, index.Distance(point, 0.5f), 1e-3f);
            Assert.True(index.IsNear(point, distance * 1.01f));
            Assert.False(index.IsNear(point, distance * 0.99f));
        }
    }

    [Fact]
    public void DistancesToFacesEdgesAndCornersAreExact()
    {
        var index = SurfaceIndex.Build(TestMeshes.Cube(0, 10));
        Assert.Equal(3, index.Distance(new(5, 5, 13), 1), 1e-4f);
        Assert.Equal(5, index.Distance(new(13, 14, 5), 1), 1e-4f);
        Assert.Equal(MathF.Sqrt(27), index.Distance(new(13, 13, 13), 1), 1e-4f);
        Assert.Equal(2, index.Distance(new(5, 5, 2), 100), 1e-4f);
    }

    [Fact]
    public void InsideIsInsideHoweverThePartsOverlapOrAreWound()
    {
        var overlapping = SurfaceIndex.Build(TestMeshes.FromTriangles(Box(new(0), new(10)).Concat(Box(new(5), new(15)))));
        Assert.True(overlapping.Contains(new(2)));
        Assert.True(overlapping.Contains(new(7)));
        Assert.True(overlapping.Contains(new(13)));
        Assert.False(overlapping.Contains(new(2, 2, 13)));

        Assert.True(SurfaceIndex.Build(TestMeshes.FromTriangles(Box(new(0), new(10), inward: true))).Contains(new(5)));

        var hollow = SurfaceIndex.Build(Plate(cavity: true));
        Assert.True(hollow.Contains(new(50, 50, 5)));
        Assert.False(hollow.Contains(new(25, 25, 5)));
    }

    [Fact]
    public void BrokenTrianglesAreLeftOutOfTheIndex()
    {
        var mesh = new MeshData
        {
            Positions = [new(0, 0, 0), new(1, 0, 0), new(0, 1, 0), new(float.NaN)],
            Normals = new Vector3[4],
            Indices = [0, 1, 2, 0, 1, 3],
            Bounds = new BoundingBox(new(0), new(1, 1, 0)),
        };
        Assert.Equal(1, SurfaceIndex.Build(mesh).TriangleCount);
        Assert.Empty(SurfaceIndex.Build(MeshData.Empty).Nodes);
        Assert.False(SurfaceIndex.Build(MeshData.Empty).IsNear(default, 1e6f));
    }

    [Fact]
    public void MeasuresOfASolidAndOfASurfaceWithAHole()
    {
        var plate = ModelMeasures.Of(Plate(cavity: true, at: new(1000, -500, 3)));
        Assert.Equal(100_000 - 400, plate.Volume!.Value, 1.0);
        Assert.Equal(20_000 + 4_000 + 200 + 160, plate.Area!.Value, 1.0);
        Assert.True(plate.IsClosed);

        var square = ModelMeasures.Of(TestMeshes.Square(10));
        Assert.Null(square.Volume);
        Assert.Equal(100, square.Area!.Value, 0.01);
    }

    [Fact]
    public void AChangeInsideALargeFaceIsFoundAndMeasured()
    {
        // What the old per-triangle colouring missed: the plate's own triangles do not change.
        var differences = Find(Plate(), Plate(cavity: true, block: true));

        Assert.Equal(2, differences.Changes.Count);
        var block = differences.Changes[0];
        Assert.Equal(ChangeKind.Added, block.Kind);
        Assert.Equal(15, block.Depth, 0.5f);
        Assert.True(Vector3.Distance(block.Bounds.Size, new(20, 10, 15)) < 1, $"{block.Bounds.Size}");
        Assert.Null(block.Volume); // it only stands on the plate, so its foot is no change

        var cavity = differences.Changes[1];
        Assert.Equal(ChangeKind.Removed, cavity.Kind);
        Assert.InRange(cavity.Volume!.Value, 380, 420);
        Assert.InRange(differences.UnchangedShare, 0.9, 0.99);
    }

    [Fact]
    public void SomethingGrownOutOfAPartHasAVolume()
    {
        var plain = Steps((100, 10));
        var stepped = Steps((40, 10), (20, 25), (40, 10));
        Assert.Equal(100 * 50 * 10, ModelMeasures.Of(plain).Volume!.Value, 1.0);
        Assert.Equal((100 * 50 * 10) + (20 * 50 * 15), ModelMeasures.Of(stepped).Volume!.Value, 1.0);

        var grown = Assert.Single(Find(plain, stepped).Changes);
        Assert.Equal(ChangeKind.Added, grown.Kind);
        Assert.InRange(grown.Volume!.Value, 14_400, 15_300);

        var cut = Assert.Single(Find(stepped, plain).Changes);
        Assert.Equal(ChangeKind.Removed, cut.Kind);
        Assert.InRange(cut.Volume!.Value, 14_400, 15_300);
    }

    [Fact]
    public void SurfaceInsideTheMaterialIsNoChange()
    {
        // The same outline, once in one piece and once of two bodies that overlap in the middle.
        var whole = TestMeshes.FromTriangles(Box(new(0), new(100, 50, 10)));
        var pieces = TestMeshes.FromTriangles(Box(new(0), new(60, 50, 10)).Concat(Box(new(40, 0, 0), new(100, 50, 10))));
        Assert.Empty(Find(whole, pieces).Changes);
        Assert.Empty(Find(pieces, whole).Changes);
    }

    [Fact]
    public void EveryTriangleSaysWhatTheRendererHasToCheck()
    {
        var plate = Plate();
        var changed = Plate(cavity: true, block: true);
        var differences = Find(plate, changed);

        // The plate's own faces are the same triangles in both, the one the block stands on
        // included: proven as a whole, without a pixel to check.
        Assert.Empty(differences.Before.Patches);

        // The cavity's walls are removed and the block's sides added, all over but at the rims.
        Assert.Contains(differences.After.Patches, patch => patch.State == PatchState.Added);
        Assert.Contains(differences.After.Patches, patch => patch.State == PatchState.PartlyAdded);
        Assert.Contains(differences.After.Patches, patch => patch.State == PatchState.Removed);
        var area = ModelMeasures.Of(differences.After.Mesh).Area!.Value;
        Assert.InRange(area, 360 + 1100, 360 + 1100 + 1500);
        Assert.All(differences.After.Mesh.Normals, normal => Assert.Equal(1, normal.Length(), 1e-3f));

        // Where nothing coincides every triangle is settled as a whole, uncut.
        var cube = TestMeshes.Cube(0, 1);
        var apart = ModelDifferences.Find(ComparedSurface.Of(plate), ComparedSurface.Of(cube), new Vector3(500, 0, 0), 0.1f);
        Assert.Equal(Enumerable.Repeat(PatchState.Added, 12), apart.After.Patches.Select(patch => patch.State));
        Assert.Equal(Enumerable.Repeat(PatchState.Removed, 12), apart.Before.Patches.Select(patch => patch.State));

        // And without a difference there is nothing to draw.
        Assert.Empty(Find(plate, plate).Before.Patches);
    }

    [Fact]
    public void AFaceDividedInAnotherWayNeedsNoCheckingUnlessSomethingIsMissing()
    {
        // The plate's top once as two large triangles and once as a fan around a point
        // off its middle, with a block far from it so that there is something to find.
        IEnumerable<(Vector3, Vector3, Vector3)> Plate(bool fan, int leaveOut = -1)
        {
            foreach (var (triangle, i) in Box(new(0), new(100, 100, 10)).Select((t, i) => (t, i)))
            {
                var top = triangle.Item1.Z == 10 && triangle.Item2.Z == 10 && triangle.Item3.Z == 10;
                if (!top || !fan)
                {
                    yield return triangle;
                }
            }

            Vector3[] rim = [new(0, 0, 10), new(100, 0, 10), new(100, 100, 10), new(0, 100, 10)];
            for (var i = 0; fan && i < 4; i++)
            {
                if (i != leaveOut)
                {
                    yield return (new(30, 60, 10), rim[i], rim[(i + 1) % 4]);
                }
            }
        }

        var block = Box(new(0, 0, 11), new(100, 100, 12)); // a lid above all of it, so nothing is far from a change
        var whole = TestMeshes.FromTriangles(Plate(fan: false));
        bool OnTop(Vector3 p) => p.Z is > 9.99f and < 10.01f;

        var same = Find(whole, TestMeshes.FromTriangles(Plate(fan: true).Concat(block)));
        Assert.DoesNotContain(same.Before.Mesh.Positions.Chunk(3), t => t.All(OnTop));
        Assert.DoesNotContain(same.After.Mesh.Positions.Chunk(3), t => t.All(OnTop));

        // With a quarter of the fan missing, that much of the face is left, and no more.
        var missing = Find(whole, TestMeshes.FromTriangles(Plate(fan: true, leaveOut: 0).Concat(block)));
        var left = missing.Before.Mesh.Positions.Chunk(3).Where(t => t.All(OnTop)).ToList();
        Assert.NotEmpty(left);
        Assert.All(left, t => Assert.True(t.Min(p => p.Y) < 61, $"{t[0]} is under a triangle that is there"));
        Assert.InRange(left.Sum(t => Vector3.Cross(t[1] - t[0], t[2] - t[0]).Length() / 2), 100 * 60 / 2, (100 * 60 / 2) + 700);
    }

    [Fact]
    public void AChangeSmallerThanAnyCellIsStillDrawn()
    {
        // A hole of a millimetre in a face that is looked at every 3.5: no point looked at
        // is over it, but its walls have triangles of their own.
        var whole = TestMeshes.FromTriangles(Box(new(0), new(500, 500, 10)));
        var pierced = Pierced(500, 10, new(250.3f, 120.7f), 1);
        var differences = Find(whole, pierced);

        var hole = Assert.Single(differences.Changes);
        Assert.Equal(ChangeKind.Removed, hole.Kind);
        Assert.InRange(hole.Bounds.Size.X, 0.9f, 1.1f);

        // Over the hole the whole face is there to be checked pixel by pixel, elsewhere not.
        var lid = SurfaceIndex.Build(differences.Before.Mesh);
        Assert.True(lid.IsNear(new(250.8f, 121.2f, 10), 1e-3f));
        Assert.False(lid.IsNear(new(270, 121.2f, 10), 1));
        Assert.All(differences.Before.Patches, patch => Assert.InRange(patch.Count, 1, 40));
    }

    /// <summary>A square plate with a square hole through it, as one body.</summary>
    private static MeshData Pierced(float size, float height, Vector2 at, float width)
    {
        Vector2[] outer = [new(0, 0), new(size, 0), new(size, size), new(0, size)];
        Vector2[] inner = [at, at + new Vector2(width, 0), at + new Vector2(width), at + new Vector2(0, width)];
        var quads = new List<(Vector3, Vector3, Vector3, Vector3)>();
        for (var i = 0; i < 4; i++)
        {
            var (o0, o1, i0, i1) = (outer[i], outer[(i + 1) % 4], inner[i], inner[(i + 1) % 4]);
            quads.Add((new(o0, height), new(o1, height), new(i1, height), new(i0, height)));
            quads.Add((new(o0, 0), new(i0, 0), new(i1, 0), new(o1, 0)));
            quads.Add((new(o0, 0), new(o1, 0), new(o1, height), new(o0, height)));
            quads.Add((new(i0, 0), new(i0, height), new(i1, height), new(i1, 0)));
        }

        return TestMeshes.FromTriangles(quads.SelectMany(q => new[] { (q.Item1, q.Item2, q.Item3), (q.Item1, q.Item3, q.Item4) }));
    }

    [Fact]
    public void SwappedVersionsSwapAddedAndRemoved()
    {
        var differences = Find(Plate(block: true), Plate());
        Assert.Equal(ChangeKind.Removed, Assert.Single(differences.Changes).Kind);
    }

    [Fact]
    public void DifferentTrianglesOfTheSameSurfaceAreNoDifference()
    {
        var plate = Plate();
        var fine = TestMeshes.FromTriangles(Enumerable.Range(0, plate.TriangleCount).SelectMany(t =>
        {
            var (a, b, c) = (plate.Positions[t * 3], plate.Positions[(t * 3) + 1], plate.Positions[(t * 3) + 2]);
            var middle = (a + b + c) / 3;
            return new[] { (a, b, middle), (b, c, middle), (c, a, middle) };
        }));

        var differences = Find(plate, fine);
        Assert.Empty(differences.Changes);
        Assert.Equal(1, differences.UnchangedShare);
    }

    [Fact]
    public void TheToleranceDecidesWhatCounts()
    {
        var taller = TestMeshes.FromTriangles(Box(new(0), new(100, 100, 10.3f)));
        Assert.Empty(Find(Plate(), taller, tolerance: 0.5f).Changes);
        var change = Assert.Single(Find(Plate(), taller, tolerance: 0.1f).Changes);
        Assert.Equal(ChangeKind.Added, change.Kind);
        Assert.Equal(0.3f, change.Depth, 0.01f);
    }

    [Fact]
    public void OpenSurfacesAreComparedWithoutAnInside()
    {
        var change = Assert.Single(Find(TestMeshes.Square(10), TestMeshes.Square(20)).Changes);
        Assert.Equal(ChangeKind.Added, change.Kind);
        Assert.Null(change.Volume);
    }

    [Theory]
    [InlineData(0, 0, 0)]        // where it was: nothing is moved for no reason
    [InlineData(-50, -50, 0)]    // centred on the bed
    [InlineData(300, 40, -7)]    // anywhere else
    public void VersionsAreLaidOnTopOfEachOther(float x, float y, float z)
    {
        // The block makes it taller, so neither the centres nor the tops line up.
        var before = SurfaceIndex.Build(Plate());
        var after = SurfaceIndex.Build(Plate(block: true, at: new(x, y, z)));
        var (shift, match) = ModelAlignment.BestMatch(before, after, 0.1f);

        Assert.True(Vector3.Distance(new(-x, -y, -z), shift) < 1e-3f, $"{shift}");
        Assert.InRange(match, 0.9f, 1);
    }

    [Fact]
    public void ModelsWithNothingInCommonAreAtLeastPutInTheSamePlace()
    {
        var (shift, match) = ModelAlignment.BestMatch(SurfaceIndex.Build(Plate()), SurfaceIndex.Build(TestMeshes.FromTriangles(
            [(new(500, 0, 0), new(507, 3, 1), new(503, 9, 6))])), 0.1f);
        Assert.InRange(match, 0, 0.02f);
        Assert.Equal(50 - 503.5f, shift.X, 0.1f);
    }

    [Fact]
    public void ComparingCanBeCancelled()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => ComparedSurface.Of(Plate(), cancellation.Token));
        var plate = ComparedSurface.Of(Plate());
        Assert.ThrowsAny<OperationCanceledException>(() => ModelDifferences.Find(plate, plate, default, 0.1f, cancellation.Token));
    }
}
