using System.Numerics;
using ModelExplorer.Core.Models;
using ModelExplorer.Core.Viewing;
using ModelExplorer.Geometry;

namespace ModelExplorer.Tests;

/// <summary>What the view does when models chosen together finish loading one after the other.</summary>
public class LateModelTests
{
    private const string Near = "near.stl", Far = "far.step", Beside = "beside.step";
    private static readonly PaneRect[] TwoPanes = [new(0, 0, 400, 300), new(404, 0, 400, 300)];

    /// <summary>Shows a model at the origin; the one beside it keeps loading until it is released.</summary>
    private static async Task<(FakeLoader Loader, Workspace Workspace)> ShowNearWhile(string late, bool keepView, bool linked = true, Action<Workspace>? before = null)
    {
        var loader = new FakeLoader();
        loader.Add("first.stl", TestMeshes.Cube(0, 10));
        loader.Add(Near, TestMeshes.Cube(0, 10));
        loader.Add(Far, TestMeshes.Cube(1000, 1010));
        loader.Add(Beside, TestMeshes.Cube(8, 14));
        loader.Hold(late);
        var workspace = new Workspace(new ModelCache(loader.Load, null, 1L << 30, 2)) { KeepView = keepView, SyncCameras = linked };
        before?.Invoke(workspace);
        workspace.Show([Near, late]);
        await UiThread.Until(() => workspace.Requested(0)!.IsLoaded);
        workspace.Layout(TwoPanes);
        return (loader, workspace);
    }

    private static async Task Arrive(FakeLoader loader, Workspace workspace, string late)
    {
        loader.Release(late);
        await UiThread.Until(() => workspace.Requested(1)!.IsLoaded);
        workspace.Layout(TwoPanes);
    }

    private static bool Sees(Workspace workspace, int pane) =>
        workspace.Camera(pane).Shows(workspace.Bounds(workspace.Shown(pane)!), TwoPanes[pane].Width, TwoPanes[pane].Height);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AnUntouchedViewTakesALateModelIn(bool keepView) => UiThread.Run(async () =>
    {
        var (loader, workspace) = await ShowNearWhile(Far, keepView);
        using var _ = workspace;
        Assert.Equal(new Vector3(5), workspace.SharedCamera.Target);

        await Arrive(loader, workspace, Far);
        Assert.Equal(new Vector3(505), workspace.SharedCamera.Target);
        Assert.True(Sees(workspace, 1));
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AViewTheUserMovedIsLeftAloneIfItShowsTheLateModel(bool keepView) => UiThread.Run(async () =>
    {
        var (loader, workspace) = await ShowNearWhile(Beside, keepView);
        using var _ = workspace;
        workspace.SharedCamera.Orbit(200, 30);
        workspace.SetPivot(0, new Vector3(10, 5, 5));
        var moved = workspace.SharedCamera;

        await Arrive(loader, workspace, Beside);
        Assert.True(workspace.SharedCamera.SameView(moved));
        Assert.Equal(moved.Pivot, workspace.SharedCamera.Pivot);
    });

    [Fact]
    public void AViewTheUserMovedIsFittedFromItsDirectionIfTheLateModelIsOutOfSight() => UiThread.Run(async () =>
    {
        var (loader, workspace) = await ShowNearWhile(Far, keepView: true);
        using var _ = workspace;
        workspace.SharedCamera.Orbit(200, 30);
        var (yaw, pitch) = (workspace.SharedCamera.Yaw, workspace.SharedCamera.Pitch);

        await Arrive(loader, workspace, Far);
        Assert.Equal(new Vector3(505), workspace.SharedCamera.Target);
        Assert.True(Vector3.Distance(OrbitCamera.Looking(workspace.SharedCamera.Forward, default, 1).Forward,
            new OrbitCamera { Yaw = yaw, Pitch = pitch }.Forward) < 1e-4f, "the direction must stay");
    });

    [Fact]
    public void AKeptViewStaysWhileItShowsSomethingOfTheNewModels() => UiThread.Run(async () =>
    {
        var (loader, workspace) = await ShowNearWhile(Beside, keepView: true);
        using var _ = workspace;
        await Arrive(loader, workspace, Beside);
        workspace.SharedCamera.Zoom(0.8f, 0, 0, 1);
        var kept = workspace.SharedCamera;

        workspace.Show(["first.stl"]);
        await UiThread.Until(() => workspace.Requested(0)!.IsLoaded);
        workspace.Layout([TwoPanes[0]]);
        Assert.True(workspace.SharedCamera.SameView(kept));

        // Nothing of the next one is in sight: an empty pane is not a view worth keeping.
        workspace.Show([Far]);
        await UiThread.Until(() => workspace.Requested(0)!.IsLoaded);
        workspace.Layout([TwoPanes[0]]);
        Assert.Equal(new Vector3(1005), workspace.SharedCamera.Target);
    });

    [Fact]
    public void WithoutLinkedCamerasOnlyTheLateModelsPaneIsFramed() => UiThread.Run(async () =>
    {
        var (loader, workspace) = await ShowNearWhile(Far, keepView: false, linked: false);
        using var _ = workspace;
        workspace.Camera(0).Orbit(200, 30);
        var moved = workspace.Camera(0);

        await Arrive(loader, workspace, Far);
        Assert.True(workspace.Camera(0).SameView(moved));
        Assert.Equal(new Vector3(1005), workspace.Camera(1).Target);
    });

    [Fact]
    public void WhatACameraShows()
    {
        var box = new BoundingBox(new(0), new(10));
        var camera = OrbitCamera.Framing(box, 4 / 3f);

        Assert.True(camera.Shows(box, 400, 300));
        Assert.True(camera.Shows(new(new(4), new(5)), 400, 300), "small but in the middle");
        Assert.True(camera.Shows(new(new(-1000), new(1000)), 400, 300), "all around the camera");
        Assert.True(camera.Shows(new(new(5, 0, 0), new(5, 10, 10)), 400, 300), "flat");
        Assert.False(camera.Shows(new(new(100, 0, 0), new(110, 10, 10)), 400, 300), "beside the view");
        Assert.False(camera.Shows(new(camera.Position - (camera.Forward * 50) - new Vector3(1), camera.Position - (camera.Forward * 50) + new Vector3(1)), 400, 300), "behind the camera");
    }
}
