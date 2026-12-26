using System.Numerics;
using System.Text;
using ModelExplorer.Geometry;
using ModelExplorer.Geometry.Gcode;
using ModelExplorer.Geometry.Rendering;

namespace ModelExplorer.Tests;

public class GcodeReaderTests
{
    private static ToolpathData Read(string gcode) =>
        GcodeReader.Read(new MemoryStream(Encoding.UTF8.GetBytes(gcode)), "test.gcode");

    private static ToolpathPoint[] Beads(ToolpathData toolpath) => [.. toolpath.Points.Where(point => point.IsDrawn)];

    private static void AssertNear(Vector3 expected, Vector3 actual, float tolerance = 1e-3f) =>
        Assert.True(Vector3.Distance(expected, actual) <= tolerance, $"expected {expected}, got {actual}");

    [Fact]
    public void OnlyMovesThatPushFilamentAreBeads()
    {
        var toolpath = Read("""
            G1 X10 Y10 Z0.2 F3000
            G1 X20 E1
            G1 X20 Y20 E2
            G1 E1.2 ; retract
            G0 X50 Y50
            G1 E2
            G1 X60 E3
            G1 X70 E2.5 ; wiping while retracting
            """);

        Assert.Equal(3, toolpath.MoveCount);
        Assert.Equal([new(20, 10, 0.2f), new(20, 20, 0.2f), new(60, 50, 0.2f)], Beads(toolpath).Select(point => point.Position));

        // A point per bead, and one more where each unbroken line starts.
        Assert.Equal(5, toolpath.Points.Length);
        Assert.Equal(new Vector3(50, 50, 0.2f), toolpath.Points[3].Position);
        Assert.False(toolpath.Points[3].IsDrawn);
    }

    [Theory]
    [InlineData("M83\nG1 X10 E1\nG1 X20 E1\nG1 X30 E-1\nG1 X40 E1", 3)]                   // relative filament
    [InlineData("G1 X10 E1\nG92 E0\nG1 X20 E1\nG1 X30 E1", 2)]                             // filament position reset
    [InlineData("g1x10e1\ng1x20e2", 2)]                                                    // lower case, no blanks
    [InlineData("N1 G1 X10 E1*55\nN2 G1 X20 E2*13", 2)]                                    // line numbers and checksums
    [InlineData("G1 X10 E1 ; note E9\r\nG1 X20 (E5) E2\r\n", 1)]                           // comments end the line
    [InlineData("M117 G1 X5 E5\nSTART_PRINT E=5 X=1\nT0\nG1 X10 E1", 1)]                   // text and macros are not moves
    [InlineData("G91\nG1 X10 E1\nG1 X10 E1\nG90\nG1 X10 E3", 3)]                           // everything relative, then absolute
    public void DialectsOfTheSameMoves(string gcode, int beads) => Assert.Equal(beads, Read(gcode).MoveCount);

    [Fact]
    public void AnELetterAfterANumberIsTheExtruderNotAnExponent()
    {
        var bead = Assert.Single(Beads(Read("G1X1.5E3")));
        Assert.Equal(1.5f, bead.Position.X);
    }

    [Fact]
    public void RelativeMovesInchesAndRenamedPositionsAddUp()
    {
        var toolpath = Read("""
            G20
            G1 X1 Y1 E1
            G21
            G91
            G1 X-5.4 Y.6 E1
            G90
            G92 X0 Y0
            G1 X10 Y0 E30
            """);

        var beads = Beads(toolpath);
        AssertNear(new(25.4f, 25.4f, 0), beads[0].Position);
        AssertNear(new(20, 26, 0), beads[1].Position);
        AssertNear(new(30, 26, 0), beads[2].Position);
    }

    [Theory]
    [InlineData("G3 X-10 Y0 I-10 J0 E5", 0, 10)]     // half a circle, counter-clockwise over the top
    [InlineData("G2 X-10 Y0 I-10 J0 E5", 0, -10)]    // clockwise under the bottom
    [InlineData("G3 X-10 Y0 R10 E5", 0, 10)]         // the same by its radius
    [InlineData("G3 X10 Y0 I-10 J0 E5", -10, 0)]     // back to the start: a full circle
    public void ArcsAreFollowedClosely(string arc, float throughX, float throughY)
    {
        var toolpath = Read("G1 X10 Y0 Z0.2\n" + arc);

        Assert.All(toolpath.Points, point => Assert.InRange(new Vector2(point.Position.X, point.Position.Y).Length(), 9.999f, 10.001f));
        Assert.Contains(toolpath.Points, point => Vector2.Distance(new(point.Position.X, point.Position.Y), new(throughX, throughY)) < 0.5f);
        for (var i = 1; i < toolpath.Points.Length; i++)
        {
            // The middle of each chord is where it is furthest from the arc.
            var middle = (toolpath.Points[i - 1].Position + toolpath.Points[i].Position) / 2;
            Assert.InRange(new Vector2(middle.X, middle.Y).Length(), 9.98f, 10.001f);
        }
    }

    [Fact]
    public void AnArcByRadiusTurnsTheShortWayUnlessItIsNegative()
    {
        // A quarter of a circle about the origin, and the other three quarters about (10, 10).
        Assert.True(Read("G1 X10 Y0\nG3 X0 Y10 R10 E1").FullBounds.Max.X < 10.9f);
        Assert.True(Read("G1 X10 Y0\nG3 X0 Y10 R-10 E1").FullBounds.Max.X > 19);
    }

    [Theory]
    [InlineData(";LAYER_CHANGE\n;Z:0.2\n;HEIGHT:0.2\n;TYPE:External perimeter\n;WIDTH:0.45", ";LAYER_CHANGE\n;Z:0.4\n;HEIGHT:0.2")]   // PrusaSlicer, OrcaSlicer
    [InlineData("; CHANGE_LAYER\n; Z_HEIGHT: 0.2\n; LAYER_HEIGHT: 0.2\n; FEATURE: Outer wall\n; LINE_WIDTH: 0.45000", "; CHANGE_LAYER")] // Bambu Studio
    [InlineData("; layer 1, Z = 0.200\n; feature outer perimeter\n; tool H0.200 W0.450", "; layer 2, Z = 0.400")]                     // Simplify3D
    public void LayersRolesAndSizesComeFromTheSlicersComments(string first, string second)
    {
        var toolpath = Read($"""
            G1 X0 Y5 Z0.3
            G1 X100 E15 ; purge line
            {first}
            G1 X0 Y0 Z0.2
            G1 X10 E16
            G1 Z1 ; hop
            G1 X0 Z0.2
            G1 X5 E17
            {second}
            G1 X0 Y0 Z0.4
            G1 X10 E18
            """);

        Assert.Equal([0.2f, 0.4f], toolpath.LayerHeights);
        var beads = Beads(toolpath);
        Assert.Equal(ToolpathRole.Custom, beads[0].Role);
        Assert.All(beads[1..], bead => Assert.Equal(ToolpathRole.OuterWall, bead.Role));
        Assert.All(beads[1..], bead => Assert.Equal(0.45f, bead.Width, 0.002f));
        Assert.All(beads[1..], bead => Assert.Equal(0.2f, bead.Height, 0.002f));

        // The purge line is part of the print, but not of the model.
        AssertNear(new(10.45f, 0.45f, 0.4f), toolpath.ModelBounds.Size);
        Assert.True(toolpath.FullBounds.Max.X > 100);
    }

    [Fact]
    public void CuraLeavesWidthsToBeWorkedOut()
    {
        // 0.4 mm wide, 0.2 mm high: a rectangle with round sides of 0.0714 mm².
        var filament = 10 * ((0.2 * 0.2) + (Math.PI * 0.01)) / (Math.PI * 1.75 * 1.75 / 4);
        var toolpath = Read(FormattableString.Invariant($"""
            ;FLAVOR:Marlin
            ;Layer height: 0.2
            ;LAYER_COUNT:2
            ;LAYER:0
            ;TYPE:WALL-INNER
            G0 X0 Y0 Z0.3
            G1 X10 E{filament * 1.5:0.00000}
            ;LAYER:1
            ;TYPE:FILL
            G92 E0
            G0 X0 Z0.5
            G1 X10 E{filament:0.00000}
            """));

        var beads = Beads(toolpath);
        Assert.Equal([ToolpathRole.InnerWall, ToolpathRole.Infill], beads.Select(bead => bead.Role));
        Assert.Equal(0.3f, beads[0].Height, 0.002f);
        Assert.Equal(0.2f, beads[1].Height, 0.002f);
        Assert.Equal(0.4f, beads[1].Width, 0.004f);
        Assert.Equal([0.3f, 0.5f], toolpath.LayerHeights);
    }

    [Theory]
    [InlineData("External perimeter", ToolpathRole.OuterWall)]
    [InlineData("Overhang perimeter", ToolpathRole.Overhang)]
    [InlineData("Internal infill", ToolpathRole.Infill)]
    [InlineData("Sparse infill", ToolpathRole.Infill)]
    [InlineData("Internal solid infill", ToolpathRole.SolidInfill)]
    [InlineData("Top solid infill", ToolpathRole.TopSurface)]
    [InlineData("Bottom surface", ToolpathRole.SolidInfill)]
    [InlineData("Bridge infill", ToolpathRole.Bridge)]
    [InlineData("Gap infill", ToolpathRole.GapFill)]
    [InlineData("Skirt/Brim", ToolpathRole.SkirtBrim)]
    [InlineData("SKIN", ToolpathRole.SolidInfill)]
    [InlineData("SUPPORT-INTERFACE", ToolpathRole.SupportInterface)]
    [InlineData("Support material", ToolpathRole.Support)]
    [InlineData("PRIME-TOWER", ToolpathRole.PrimeTower)]
    [InlineData("Something new", ToolpathRole.Unknown)]
    public void SlicersCallTheSameThingByManyNames(string name, ToolpathRole role) =>
        Assert.Equal(role, Assert.Single(Beads(Read($";LAYER:0\n;TYPE:{name}\nG1 X10 Z0.2 E1"))).Role);

    [Fact]
    public void WithoutCommentsLayersFollowTheHeightOfTheBeads()
    {
        var toolpath = Read("""
            G1 X0 Y0 Z0.2
            G1 X10 E1
            G0 Z5
            G0 X0 Z0.2
            G1 X10 Y1 E2
            G0 X0 Z0.45
            G1 X10 E3
            """);

        Assert.Equal(2, toolpath.Layers.Length);
        Assert.Equal([0.2f, 0.45f], toolpath.LayerHeights);
        Assert.Equal(0.25f, Beads(toolpath)[2].Height, 0.002f);
        Assert.All(Beads(toolpath), bead => Assert.Equal(ToolpathRole.Unknown, bead.Role));
    }

    [Fact]
    public void ObjectsPrintedOneAfterAnotherAreCutAtTheSameHeight()
    {
        var gcode = new StringBuilder();
        for (var part = 0; part < 2; part++)
        {
            for (var layer = 1; layer <= 3; layer++)
            {
                gcode.Append(FormattableString.Invariant($";LAYER:{layer - 1}\nG0 X{part * 50} Y0 Z{layer * 0.2}\nG1 X{(part * 50) + 10} E{(part * 3) + layer}\n"));
            }
        }

        var toolpath = Read(gcode.ToString());

        Assert.Equal(6, toolpath.Layers.Length);
        Assert.Equal(3, toolpath.LayerHeights.Length);
        Assert.Equal([(0, 12)], toolpath.VisibleRuns());
        Assert.Equal([(0, 4), (6, 4)], toolpath.VisibleRuns(0.4f));
        Assert.Equal([(2, 2), (8, 2)], toolpath.VisibleRuns(0.5f, onlyTop: true));
        Assert.Equal([(4, 2), (10, 2)], toolpath.VisibleRuns(onlyTop: true));
        Assert.Empty(toolpath.VisibleRuns(0.1f));
    }

    [Fact]
    public void ALongFileIsReadAcrossItsBufferBoundaries()
    {
        // Four megabytes, and no line break at the end.
        const int Moves = 200_000;
        var gcode = new StringBuilder("M83\n");
        for (var i = 1; i <= Moves; i++)
        {
            gcode.Append(FormattableString.Invariant($"G1 X{i % 200}.125 Y{i / 1000} E.02{(i == Moves ? string.Empty : "\r\n")}"));
        }

        var toolpath = Read(gcode.ToString());

        Assert.Equal(Moves, toolpath.MoveCount);
        AssertNear(new(0.125f, 200, 0), toolpath.Points[^1].Position);
        Assert.All(toolpath.Points, point => Assert.InRange(point.Position.X, 0, 199.125f));
    }

    [Fact]
    public void AProgramThatNeverExtrudesShowsItsWorkingMoves()
    {
        var toolpath = Read("G21\nG0 X10 Y10\nG1 X60 Y10 F500\nG1 X60 Y40\nG0 X0 Y0");

        Assert.Equal(2, toolpath.MoveCount);
        Assert.InRange(toolpath.ModelBounds.Size.X, 50, 51);
    }

    [Theory]
    [InlineData("")]
    [InlineData("; just a comment\nM104 S200\nG28")]
    [InlineData("solid cube\nfacet normal 0 0 1\nvertex 0 0 0")]
    public void AFileWithNothingToShowIsAFormatError(string text) =>
        Assert.Throws<GeometryFormatException>(() => Read(text));

    [Fact]
    public void ABinaryFileIsAFormatErrorAndNotACrash()
    {
        var noise = new byte[3 << 20];
        new Random(1).NextBytes(noise);
        noise.AsSpan().Replace((byte)'\n', (byte)'x');
        Assert.Throws<GeometryFormatException>(() => GcodeReader.Read(new MemoryStream(noise), "noise.gcode"));
    }

    [Fact]
    public void ReadingCanBeCancelled()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() =>
            GcodeReader.Read(new MemoryStream("G1 X1 E1"u8.ToArray()), "test.gcode", cancellation.Token));
    }

    [Fact]
    public void TheRegistryOpensItAndTheThumbnailShowsIt()
    {
        using var directory = new TempDirectory();
        var gcode = new StringBuilder("M83\n");
        for (var layer = 1; layer <= 25; layer++)
        {
            gcode.Append(FormattableString.Invariant($";LAYER:{layer}\n;TYPE:WALL-OUTER\nG0 X0 Y0 Z{layer * 0.4}\nG1 X10 E.6\nG1 Y10 E.6\nG1 X0 E.6\nG1 Y0 E.6\n"));
        }

        var path = directory.Write("box.GCODE", Encoding.UTF8.GetBytes(gcode.ToString()));
        var mesh = GeometryLoaderRegistry.CreateDefault().Load(path);

        Assert.False(mesh.IsEmpty);
        Assert.Equal(0, mesh.TriangleCount);
        Assert.Equal(10, mesh.Bounds.Size.Z, 0.01f);
        Assert.True(mesh.ApproximateBytes >= 100 * 16);

        // The walls face the camera without gaps, in the colour of an outer wall.
        var image = MeshRasterizer.Render(mesh, 64);
        var centre = ((40 * 64) + 24) * 4;
        Assert.Equal(255, image.Pixels[centre + 3]);
        Assert.True(image.Pixels[centre] > image.Pixels[centre + 2] * 2, "orange has much more red than blue");
    }
}
