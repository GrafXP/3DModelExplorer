using System.Numerics;
using System.Text;
using ModelExplorer.Core.Models;
using ModelExplorer.Core.Viewing;
using ModelExplorer.Geometry;
using ModelExplorer.Geometry.Gcode;

namespace ModelExplorer.Tests;

/// <summary>How prints take part in everything that was made for meshes.</summary>
public class ToolpathViewingTests
{
    private static readonly PaneRect[] TwoPanes = [new(0, 0, 400, 300), new(404, 0, 400, 300)];

    /// <summary>Square layers of 10 mm, their lower left corner at (<paramref name="x"/>, <paramref name="y"/>).</summary>
    private static MeshData Print(int layers, float layerHeight = 0.2f, float x = 100, float y = 100)
    {
        var gcode = new StringBuilder("M83\n");
        for (var layer = 1; layer <= layers; layer++)
        {
            gcode.Append(FormattableString.Invariant(
                $";LAYER:{layer}\n;TYPE:WALL-OUTER\n;WIDTH:0.4\nG0 X{x} Y{y} Z{layer * layerHeight}\nG1 X{x + 10} E1\nG1 Y{y + 10} E1\n;TYPE:FILL\nG1 X{x} E1\n;TYPE:WALL-OUTER\nG1 Y{y} E1\n"));
        }

        var toolpath = GcodeReader.Read(new MemoryStream(Encoding.UTF8.GetBytes(gcode.ToString())), "print.gcode");
        return new MeshData { Positions = [], Normals = [], Indices = [], Bounds = toolpath.ModelBounds, Toolpath = toolpath };
    }

    private static (FakeLoader Loader, ModelCache Cache, Workspace Workspace) Create(Func<MeshData, CancellationToken, IDisposable?>? prepare = null)
    {
        var loader = new FakeLoader();
        var cache = new ModelCache(loader.Load, prepare, 1L << 30, 2);
        return (loader, cache, new Workspace(cache, prepare));
    }

    private static async Task ShowLoaded(Workspace workspace, params string[] paths)
    {
        workspace.Show(paths);
        await UiThread.Until(() => Enumerable.Range(0, workspace.Count).All(i => workspace.Requested(i)!.IsLoaded));
    }

    [Fact]
    public void APrintIsShownFramedAndPreparedLikeAnyModel() => UiThread.Run(async () =>
    {
        var prepared = 0;
        var (loader, cache, workspace) = Create((mesh, _) =>
        {
            Assert.NotNull(mesh.Toolpath);
            Interlocked.Increment(ref prepared);
            return null;
        });
        using var _ = cache;
        using var __ = workspace;
        loader.Add("a.gcode", Print(5));

        await ShowLoaded(workspace, "a.gcode");
        workspace.Layout([TwoPanes[0]]);

        Assert.Equal(1, prepared);
        Assert.Single(workspace.LoadedModels());
        Assert.Equal(105, workspace.SharedCamera.Target.X, 0.1f);
        Assert.True(cache.Bytes > 0);
    });

    [Fact]
    public void CutsAndDifferencesSkipPrintsAndSaySo() => UiThread.Run(async () =>
    {
        var (loader, cache, workspace) = Create();
        using var _ = cache;
        using var __ = workspace;
        loader.Add("a.gcode", Print(5));
        loader.Add("b.stl", TestMeshes.Cube(0, 10));
        await ShowLoaded(workspace, "a.gcode", "b.stl");

        workspace.CutEnabled = true;
        await UiThread.Until(() => workspace.CutResult(1) is not null);
        Assert.Null(workspace.CutResult(0));
        Assert.Equal(string.Empty, workspace.CutText(0));

        workspace.Mode = CompareMode.Differences;
        Assert.Null(workspace.Differences);
        Assert.Contains("no surface", workspace.DifferencesText());
    });

    [Fact]
    public void APrintIsPutOnTheSpotOfWhatItIsComparedWith() => UiThread.Run(async () =>
    {
        var (loader, cache, workspace) = Create();
        using var _ = cache;
        using var __ = workspace;
        loader.Add("a.gcode", Print(5));
        loader.Add("b.gcode", Print(10, x: 20, y: 30));
        await ShowLoaded(workspace, "a.gcode", "b.gcode");

        workspace.Align = ModelAlign.BestMatch;
        Assert.Equal(Vector3.Zero, workspace.Offset(workspace.Shown(0)!));
        Assert.True(Vector3.Distance(new(80, 70, 0), workspace.Offset(workspace.Shown(1)!)) < 0.01f);
        Assert.Equal(5 * 40 * 0.1, workspace.Shown(0)!.Measures!.PathLength!.Value / 10, 0.1);
    });

    [Fact]
    public void TheLayerLimitLastsAsLongAsSomethingItWasSetForIsShown() => UiThread.Run(async () =>
    {
        var (loader, cache, workspace) = Create();
        using var _ = cache;
        using var __ = workspace;
        loader.Add("a.gcode", Print(10));
        loader.Add("b.gcode", Print(5, 0.4f));
        await ShowLoaded(workspace, "a.gcode");

        workspace.ToolpathView.SetTopLayer(workspace.Shown(0)!.Mesh!.Toolpath!, 3);
        workspace.ToolpathView.Show(ToolpathRole.Infill, false);
        await ShowLoaded(workspace, "a.gcode", "b.gcode");

        // The same height in both, whatever their layers: 0.8 mm is the fourth and the second.
        Assert.Equal(3, workspace.ToolpathView.TopLayer(workspace.Shown(0)!.Mesh!.Toolpath!));
        Assert.Equal(1, workspace.ToolpathView.TopLayer(workspace.Shown(1)!.Mesh!.Toolpath!));

        await ShowLoaded(workspace, "b.gcode");
        Assert.Equal(1, workspace.ToolpathView.TopLayer(workspace.Shown(0)!.Mesh!.Toolpath!));

        loader.Add("c.gcode", Print(10));
        await ShowLoaded(workspace, "c.gcode");
        Assert.Equal(9, workspace.ToolpathView.TopLayer(workspace.Shown(0)!.Mesh!.Toolpath!));
        Assert.False(workspace.ToolpathView.Shows(ToolpathRole.Infill)); // a preference, not about one print
    });

    [Fact]
    public void SteppingLayersStopsAtBothEnds()
    {
        var toolpath = Print(3).Toolpath!;
        var view = new ToolpathView();
        Assert.Equal(2, view.TopLayer(toolpath));

        view.SetTopLayer(toolpath, -5);
        Assert.Equal(0, view.TopLayer(toolpath));
        view.SetTopLayer(toolpath, 99);
        Assert.Equal(2, view.TopLayer(toolpath));
        Assert.True(float.IsPositiveInfinity(view.Limit), "the last layer is no limit for a taller print beside it");
    }

    [Fact]
    public void ThePlateLiesWhereThePrinterHasIt() => UiThread.Run(async () =>
    {
        var (loader, cache, workspace) = Create();
        using var _ = cache;
        using var __ = workspace;
        loader.Add("corner.gcode", Print(2, x: 20, y: 200));
        loader.Add("delta.gcode", Print(2, x: -40, y: -5));
        loader.Add("outside.gcode", Print(2, x: 1000, y: 0));
        loader.Add("model.stl", TestMeshes.Cube(20, 30));
        await ShowLoaded(workspace, "corner.gcode", "delta.gcode", "outside.gcode", "model.stl");

        Vector3 Center(int pane) => workspace.PlateCenter(workspace.Shown(pane)!, workspace.Bounds(workspace.Shown(pane)!));
        Assert.Equal(new Vector3(128, 128, 0), Center(0));
        Assert.Equal(Vector3.Zero, Center(1));
        Assert.Equal(1005, Center(2).X, 0.1f);
        Assert.Equal(new Vector3(25, 25, 20), Center(3));

        workspace.Align = ModelAlign.Centers;
        Assert.Equal(0, Center(0).X, 0.1f);
    });

    [Fact]
    public void APickHitsTheVisibleBeadNearestTheEye()
    {
        var toolpath = Print(10).Toolpath!;
        var view = new ToolpathView();
        var (origin, down) = (new Vector3(105, 100, 50), -Vector3.UnitZ);

        // Straight down onto the first wall: the top layer is at 2 mm, its bead's middle 0.1 below.
        Assert.Equal(48.1f, MeshPicking.Raycast(toolpath, view, origin, down)!.Value, 0.2f);
        view.SetTopLayer(toolpath, 0);
        Assert.Equal(49.9f, MeshPicking.Raycast(toolpath, view, origin, down)!.Value, 0.2f);
        view.Show(ToolpathRole.OuterWall, false);
        Assert.Null(MeshPicking.Raycast(toolpath, view, origin, down));

        // The far side is infill, which is still shown.
        Assert.NotNull(MeshPicking.Raycast(toolpath, view, origin with { Y = 110 }, down));
        Assert.Null(MeshPicking.Raycast(toolpath, view, origin with { Y = 105 }, down));
        Assert.Null(MeshPicking.Raycast(toolpath, view, origin with { Y = 110 }, down, new Plane(Vector3.UnitX, -106)));
    }

    [Fact]
    public void ACutKeepsTheNormalsOfASmoothSurface()
    {
        // A triangle bent like a piece of a cylinder about Z: one normal per corner.
        Vector3[] normals = [Vector3.UnitX, Vector3.Normalize(new(1, 1, 0)), Vector3.UnitX];
        var mesh = new MeshData
        {
            Positions = [new(10, 0, 0), new(8, 8, 0), new(10, 0, 10)],
            Normals = normals,
            Indices = [0, 1, 2],
            Bounds = new BoundingBox(new(8, 0, 0), new(10, 8, 10)),
        };

        var cut = MeshPlaneCutter.CutAndCap(mesh, new Plane(-Vector3.UnitZ, 5)).Mesh;

        Assert.Equal(2, cut.TriangleCount);
        for (var i = 0; i < cut.VertexCount; i++)
        {
            Assert.Equal(1, cut.Normals[i].Length(), 1e-4f);
            var share = cut.Positions[i].Y / 8;
            var expected = Vector3.Normalize(Vector3.Lerp(normals[0], normals[1], share));
            Assert.True(Vector3.Distance(expected, cut.Normals[i]) < 1e-3f, $"at {cut.Positions[i]}: {cut.Normals[i]}, not {expected}");
        }
    }
}
