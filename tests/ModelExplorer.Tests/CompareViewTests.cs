using System.Numerics;
using ModelExplorer.Core.Library;
using ModelExplorer.Core.Models;
using ModelExplorer.Core.Viewing;
using ModelExplorer.Geometry;
using ModelExplorer.Geometry.Compare;
using ModelExplorer.Indexing;

namespace ModelExplorer.Tests;

/// <summary>Differences, swipe and blink: which models they show, where, and the work behind them.</summary>
public class CompareViewTests
{
    private static readonly PaneRect[] OnePane = [new(0, 0, 800, 600)];

    private sealed class Gpu : IDisposable
    {
        public int Disposed;

        public void Dispose() => Disposed++;
    }

    private static async Task<(FakeLoader Loader, Workspace Workspace, List<Gpu> Prepared)> Show(params (string Name, MeshData Mesh)[] models)
    {
        var loader = new FakeLoader();
        foreach (var (name, mesh) in models)
        {
            loader.Add(name, mesh);
        }

        var prepared = new List<Gpu>();
        var workspace = new Workspace(new ModelCache(loader.Load, null, 1L << 30, 2), prepareDifferences: (_, _, _) =>
        {
            var gpu = new Gpu();
            lock (prepared)
            {
                prepared.Add(gpu);
            }

            return gpu;
        });
        await Show(workspace, [.. models.Select(model => model.Name)]);
        return (loader, workspace, prepared);
    }

    private static async Task Show(Workspace workspace, params string[] paths)
    {
        workspace.Show(paths);
        await UiThread.Until(() => Enumerable.Range(0, workspace.Count).All(i => workspace.Requested(i)!.IsLoaded));
        workspace.Layout(OnePane);
    }

    private static async Task<DifferenceView> Differences(Workspace workspace)
    {
        await UiThread.Until(() => workspace.Differences is not null && !workspace.DifferencesText().StartsWith("Comparing"));
        return workspace.Differences!;
    }

    [Fact]
    public void DifferencesAreFoundNamedAndVisited() => UiThread.Run(async () =>
    {
        var (_, workspace, prepared) = await Show(("a v1.stl", TestMeshes.Cube(0, 10)), ("a v2.stl", TestMeshes.Cube(0, 12)));
        using var __ = workspace;
        workspace.Mode = CompareMode.Differences;
        Assert.Equal(1, workspace.PaneCount);
        Assert.Equal((0, 1), workspace.Pair);
        Assert.Equal("Comparing…", workspace.DifferencesText());

        var view = await Differences(workspace);
        Assert.Equal(ChangeKind.Added, Assert.Single(view.Result.Changes).Kind);
        Assert.StartsWith("1 difference", workspace.DifferencesText());
        Assert.Single(prepared);

        workspace.Layout(OnePane);
        Assert.Null(workspace.SelectedChangeBounds);
        workspace.SharedCamera.Orbit(100, 0);
        var direction = workspace.SharedCamera.Forward;
        workspace.StepChange(1);
        Assert.Equal(0, workspace.SelectedChange);
        Assert.True(Vector3.Distance(direction, workspace.SharedCamera.Forward) < 1e-4f);
        Assert.True(workspace.SharedCamera.Shows(workspace.SelectedChangeBounds!.Value, 800, 600));
    });

    [Fact]
    public void SwappingAndTheToleranceLookAgain() => UiThread.Run(async () =>
    {
        var (_, workspace, prepared) = await Show(("a.stl", TestMeshes.Cube(0, 10)), ("b.stl", TestMeshes.Cube(0, 12)));
        using var __ = workspace;
        workspace.Mode = CompareMode.Differences;
        await Differences(workspace);

        workspace.SwapPair();
        Assert.Null(workspace.Differences); // what was added is now removed: the old result would be wrong
        Assert.Equal(ChangeKind.Removed, Assert.Single((await Differences(workspace)).Result.Changes).Kind);
        Assert.Equal(1, prepared[0].Disposed);

        // The old result stays on screen until the new one is there.
        workspace.Tolerance = 5;
        Assert.NotNull(workspace.Differences);
        await UiThread.Until(() => workspace.Differences!.Tolerance == 5);
        Assert.StartsWith("No differences above 5 mm", workspace.DifferencesText());
    });

    [Fact]
    public void LeavingTheViewOrTheModelsStopsTheWork() => UiThread.Run(async () =>
    {
        var (_, workspace, prepared) = await Show(("a.stl", TestMeshes.Cube(0, 10)), ("b.stl", TestMeshes.Cube(0, 12)));
        using var __ = workspace;
        workspace.Mode = CompareMode.Differences;
        _ = workspace.Differences;
        workspace.Mode = CompareMode.Separate;
        await Task.Delay(150);
        Assert.Null(workspace.Differences);
        Assert.All(prepared, gpu => Assert.Equal(1, gpu.Disposed));

        workspace.Mode = CompareMode.Differences;
        await Differences(workspace);
        await Show(workspace, "a.stl");
        Assert.All(prepared, gpu => Assert.Equal(1, gpu.Disposed));
        Assert.Equal(CompareMode.Separate, workspace.View); // one model needs no comparison
        Assert.Equal(CompareMode.Differences, workspace.Mode); // but the next two get it again
    });

    [Fact]
    public void BestMatchLaysVersionsOnTopOfEachOther() => UiThread.Run(async () =>
    {
        var (_, workspace, _) = await Show(("a.stl", TestMeshes.Cube(0, 10)), ("b.stl", TestMeshes.Cube(200, 210)));
        using var __ = workspace;
        workspace.Mode = CompareMode.Differences;
        await Differences(workspace);
        Assert.Contains("Best match", workspace.DifferencesText());

        workspace.Align = ModelAlign.BestMatch;
        var view = await Differences(workspace);
        await UiThread.Until(() => workspace.Differences is { Shift.X: < -199 });
        Assert.StartsWith("No differences", workspace.DifferencesText());
        Assert.Equal(Vector3.Zero, workspace.Offset(workspace.Shown(0)!));
        Assert.True(Vector3.Distance(new(-200), workspace.Offset(workspace.Shown(1)!)) < 1e-3f);
        workspace.Layout(OnePane);
        Assert.True(Vector3.Distance(new(5), workspace.SharedCamera.Target) < 0.1f);
    });

    [Fact]
    public void ThePairIsKeptWhileBothAreShownAndCanBeChosen() => UiThread.Run(async () =>
    {
        var (_, workspace, _) = await Show(("a.stl", TestMeshes.Cube(0, 1)), ("b.stl", TestMeshes.Cube(0, 2)), ("c.stl", TestMeshes.Cube(0, 3)));
        using var __ = workspace;
        workspace.SetPair(2, 0);
        Assert.Equal((2, 0), workspace.Pair);
        workspace.SetPair(0, 0); // choosing the one on the other side swaps them
        Assert.Equal((0, 2), workspace.Pair);

        await Show(workspace, "b.stl", "c.stl", "a.stl");
        Assert.Equal((2, 1), workspace.Pair);
        await Show(workspace, "b.stl", "c.stl");
        Assert.Equal((0, 1), workspace.Pair);
        await Show(workspace, "b.stl");
        Assert.Null(workspace.Pair);
    });

    [Fact]
    public void ViewsWithOnePaneShareTheCamera() => UiThread.Run(async () =>
    {
        var (_, workspace, _) = await Show(("a.stl", TestMeshes.Cube(0, 10)), ("b.stl", TestMeshes.Cube(0, 12)));
        using var __ = workspace;
        workspace.SyncCameras = false;
        workspace.Mode = CompareMode.Swipe;
        workspace.Layout(OnePane);
        workspace.Camera(0).Orbit(300, 10);
        var turned = workspace.Camera(0);

        workspace.Mode = CompareMode.Blink;
        workspace.Layout(OnePane);
        Assert.True(workspace.Camera(0).SameView(turned));
        workspace.Active = 1;
        workspace.Layout(OnePane);
        Assert.True(workspace.Camera(0).SameView(turned));
    });

    [Fact]
    public void InOnePaneAllAreCutInTheSamePlace() => UiThread.Run(async () =>
    {
        var (_, workspace, _) = await Show(("a.stl", TestMeshes.Cube(0, 10)), ("b.stl", TestMeshes.Cube(0, 20)));
        using var __ = workspace;
        workspace.CutEnabled = true;
        float Height(int i) => -workspace.CutPlane(workspace.Shown(i)!).D * MathF.Sign(workspace.CutPlane(workspace.Shown(i)!).Normal.Z);

        // Side by side each in its middle; on top of each other both where the first is.
        Assert.Equal((5, 10), (Height(0), Height(1)));
        await UiThread.Until(() => workspace.CutResult(1) is not null);
        workspace.Mode = CompareMode.Swipe;
        Assert.Equal((5, 5), (Height(0), Height(1)));
        Assert.Null(workspace.CutResult(1)); // the cut there was is not the one shown any more
        await UiThread.Until(() => workspace.CutResult(1) is not null);
        Assert.Equal(5, workspace.CutResult(1)!.Mesh.Bounds.Max.Z == 20 ? workspace.CutResult(1)!.Mesh.Bounds.Min.Z : workspace.CutResult(1)!.Mesh.Bounds.Max.Z, 0.01f);
    });
}

public class ModelVersionsTests
{
    private static ModelFile File(string path) => new()
    {
        Id = path.GetHashCode(), RootId = 1, RootPath = @"C:\models", RelativePath = path, Size = 1, ModifiedTicks = 0,
    };

    [Theory]
    [InlineData(@"C:\models\rc\Main Plate v30.stl", @"rc\Main Plate v29.stl")]    // the next lower one
    [InlineData(@"C:\models\rc\Main Plate v29.stl", @"rc\Main Plate v4.stl")]     // numbers are left out
    [InlineData(@"C:\models\rc\main plate V31.3mf", @"rc\Main Plate v30.3mf")]    // same type first
    [InlineData(@"D:\elsewhere\Main Plate v5.stl", @"rc\Main Plate v4.stl")]      // need not be in the library itself
    [InlineData(@"C:\models\rc\Main Plate v4.stl", null)]                         // the first
    [InlineData(@"C:\models\rc\Main Plate.stl", null)]                            // no number
    [InlineData(@"C:\models\rc\Rev30.stl", null)]                                 // not a version number
    [InlineData(@"C:\models\old\Arm_v2.stl", @"old\Arm_v1.stl")]                  // same folder first
    [InlineData(@"C:\models\old\Print v3.gcode", @"old\Print v1.gcode")]          // prints only with prints
    public void ThePreviousVersionIsFoundByName(string path, string? expected)
    {
        var files = new[]
        {
            @"rc\Main Plate v4.stl", @"rc\Main Plate v29.stl", @"rc\Main Plate v30.stl", @"rc\Main Plate v30.3mf", @"rc\Main Plate v31.3mf",
            @"rc\Side Plate v28.stl", @"rc\Rev29.stl", @"new\Arm_v1.stl", @"old\Arm_v1.stl", @"old\Arm_v2.stl",
            @"old\Print v1.gcode", @"old\Print v2.stl", @"old\Print v3.gcode",
        }.Select(File).ToList();

        Assert.Equal(expected, ModelVersions.Previous(path, files)?.RelativePath);
    }
}
