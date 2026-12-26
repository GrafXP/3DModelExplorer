using System.Numerics;
using Hexa.NET.ImGui;
using Hexa.NET.ImGuizmo;
using ModelExplorer.App.Render;
using ModelExplorer.Core.Models;
using ModelExplorer.Core.Viewing;
using ModelExplorer.Geometry;
using ModelExplorer.Geometry.Gcode;
using Windows.Win32;

namespace ModelExplorer.App;

// The panes: where they go, what is drawn in them, how the mouse moves their
// cameras, and the labels, axes and handles drawn over them.
internal sealed unsafe partial class MainWindow
{
    private enum MouseButton { Left, Middle, Right }

    private enum DragKind { None, Orbit, Pan, Zoom, Divider }

    private const uint ColorActive = 0xFFF59621;     // #2196F5, the accent blue (ABGR)
    private const uint ColorPaneBorder = 0xFF2E2E2E;
    private const uint ColorText = 0xFFE6E6E6;
    private const uint ColorTextDim = 0xFF9E9E9E;
    private const uint ColorPlate = 0xB0141414;
    private const uint ColorError = 0xFF5252E0;
    private const uint ColorDimension = 0xFFE1D04D;
    private const uint ColorPivot = 0xFF268CFF;
    private const uint ColorProgressTrack = 0xFF3A3A3A;
    private const uint ColorPlateSolid = 0xFF202020;
    private const uint ColorActiveText = 0xFFFFC27A;

    private PaneRect _viewRect;
    private PaneRect[] _panes = [];
    private DragKind _drag;
    private MouseButton _dragButton;
    private int _dragPane = -1;
    private int _mouseX, _mouseY, _downX, _downY;
    private bool _rightDown;
    private bool _gizmoActive;
    private bool _gizmoWasUsing;
    private readonly List<(int Pane, Vector2 Center, float Radius, Vector3 Direction)> _axisTargets = [];

    private bool IsDragging => _drag != DragKind.None || _rightDown;

    private float Scale => (float)_dpiScale;

    /// <summary>Divides the view into panes for this frame and lets the workspace frame new models in them.</summary>
    private void LayoutPanes(PaneRect view)
    {
        _viewRect = view;
        _panes = PaneLayout.Arrange(_workspace.PaneCount, view, (int)MathF.Round(3 * Scale));
        _workspace.Layout(_panes);
    }

    private int PaneAt(int x, int y)
    {
        for (var i = 0; i < _panes.Length; i++)
        {
            if (_panes[i].Contains(x, y))
            {
                return i;
            }
        }

        return -1;
    }

    // ------------------------------------------------------------------ rendering

    private void RenderPanes()
    {
        var renderer = _renderer!;
        var appearance = _workspace.Appearance;
        for (var p = 0; p < _panes.Length; p++)
        {
            ref var camera = ref _workspace.Camera(p);
            if (!camera.IsSet)
            {
                continue;
            }

            switch (_workspace.View)
            {
                case CompareMode.Overlay:
                    RenderOverlayPane(renderer, _panes[p], camera, appearance);
                    break;
                case CompareMode.Differences:
                    RenderDifferencesPane(renderer, _panes[p], camera, appearance);
                    break;
                case CompareMode.Swipe when _workspace.Pair is var (before, after):
                    RenderModel(renderer, before, _panes[p], camera, appearance, 0, _workspace.SwipePosition);
                    RenderModel(renderer, after, _panes[p], camera, appearance, _workspace.SwipePosition, 1);
                    break;
                case CompareMode.Blink:
                    RenderModel(renderer, _workspace.Active, _panes[p], camera, appearance);
                    break;
                default:
                    RenderModel(renderer, p, _panes[p], camera, appearance);
                    break;
            }
        }
    }

    /// <summary>Draws one model with everything that goes with it, in all of a pane or in part of its width.</summary>
    private void RenderModel(SceneRenderer renderer, int index, PaneRect pane, in OrbitCamera camera, Appearance appearance, float from = 0, float to = 1)
    {
        if (_workspace.Shown(index) is not { IsLoaded: true, Gpu: { } gpuModel, Mesh: { } mesh } model)
        {
            return;
        }

        var offset = _workspace.Offset(model);
        var cut = _workspace.CutResult(index);
        var drawnBounds = DrawnBounds(model, cut);
        var plateCenter = _workspace.PlateCenter(model, drawnBounds);
        renderer.BeginPane(pane, camera, appearance, SceneBounds(FullBounds(model, drawnBounds), plateCenter));
        renderer.LimitTo(from, to);

        Plane? clip = _workspace.CutEnabled ? _workspace.CutPlane(model) : null;
        if (gpuModel is GpuToolpath toolpath)
        {
            renderer.DrawToolpath(toolpath, _workspace.ToolpathView, offset, appearance, clip);
        }
        else if (cut is { Gpu: GpuMesh solid })
        {
            renderer.DrawModel(solid, offset, appearance);
        }
        else
        {
            renderer.DrawModel((GpuMesh)gpuModel, offset, appearance, clip);
        }

        if (_workspace.ShowBuildPlate)
        {
            renderer.DrawPlate(_workspace.Plate, plateCenter, _workspace.Plate.Fits(drawnBounds.Size));
        }

        if (_workspace.ShowBoundingBox)
        {
            renderer.DrawBox(drawnBounds);
        }

        if (_workspace.CutEnabled)
        {
            DrawSharedCutPlane(renderer, model, mesh);
        }
    }

    /// <summary>The plane where it cuts: with all models in one pane, the one they share.</summary>
    private void DrawSharedCutPlane(SceneRenderer renderer, LoadedModel model, MeshData mesh)
    {
        if (_workspace.IsSinglePane && _workspace.Shown(_workspace.CutReference) is { IsLoaded: true, Mesh: { } reference } first)
        {
            (model, mesh) = (first, reference);
        }

        renderer.DrawCutPlane(CutPlaneTransform(model), CutPlaneSide(mesh.Bounds));
    }

    /// <summary>What one of two models has and the other does not, in the faint outline of the rest.</summary>
    private void RenderDifferencesPane(SceneRenderer renderer, PaneRect pane, in OrbitCamera camera, Appearance appearance)
    {
        if (_workspace.Pair is not var (first, second) ||
            _workspace.Shown(first) is not { IsLoaded: true, Gpu: GpuMesh } before ||
            _workspace.Shown(second) is not { IsLoaded: true, Gpu: GpuMesh afterMesh } after)
        {
            // Nothing to compare: a print, or one is still loading.
            RenderOverlayPane(renderer, pane, camera, appearance);
            return;
        }

        var bounds = _workspace.Bounds(before).Union(_workspace.Bounds(after));
        var plateCenter = _workspace.PlateCenter(after, bounds);
        renderer.BeginPane(pane, camera, appearance, SceneBounds(bounds, plateCenter));
        if (_workspace.ShowBuildPlate)
        {
            renderer.DrawPlate(_workspace.Plate, plateCenter, _workspace.Plate.Fits(bounds.Size));
        }

        Plane? Clip(LoadedModel model) => _workspace.CutEnabled ? _workspace.CutPlane(model) : null;
        var (offsetBefore, offsetAfter) = (_workspace.Offset(before), _workspace.Offset(after));
        var view = _workspace.Differences;
        if (view?.Gpu is GpuDifferences differences)
        {
            renderer.DrawDifferences(differences, after: false, offsetBefore, offsetAfter, view.Tolerance,
                _workspace.ShowAdded, _workspace.ShowRemoved, appearance, Clip(before));
            renderer.DrawDifferences(differences, after: true, offsetAfter, offsetBefore, view.Tolerance,
                _workspace.ShowAdded, _workspace.ShowRemoved, appearance, Clip(after));
        }

        // While they are being compared, the model stands in for its differences.
        var opacity = view is null ? MathF.Max(_workspace.RestOpacity, 0.3f) : _workspace.RestOpacity;
        if (opacity > 0)
        {
            renderer.DrawOverlay([new ModelDraw(afterMesh, offsetAfter, SceneRenderer.RestColor, opacity, Clip(after))], appearance, _workspace.ToolpathView,
                most: opacity * 2.5f); // the inside of an assembly must not hide what is different in it
        }

        if (_workspace.SelectedChangeBounds is { } change)
        {
            var room = new Vector3(MathF.Max(change.Size.Length() * 0.02f, view!.Tolerance));
            renderer.DrawBox(new BoundingBox(change.Min - room, change.Max + room));
        }
        else if (_workspace.ShowBoundingBox)
        {
            renderer.DrawBox(_workspace.Bounds(after));
        }

        if (_workspace.CutEnabled)
        {
            DrawSharedCutPlane(renderer, before, before.Mesh!);
        }
    }

    private void RenderOverlayPane(SceneRenderer renderer, PaneRect pane, in OrbitCamera camera, Appearance appearance)
    {
        var draws = new List<ModelDraw>();
        var bounds = BoundingBox.Empty;
        var full = BoundingBox.Empty;
        LoadedModel? first = null;
        foreach (var (index, model) in _workspace.LoadedModels())
        {
            if (model.Gpu is { } gpuModel)
            {
                draws.Add(new ModelDraw(gpuModel, _workspace.Offset(model), Workspace.OverlayColor(index), _workspace.Opacity[index],
                    _workspace.CutEnabled ? _workspace.CutPlane(model) : null));
                bounds = bounds.Union(_workspace.Bounds(model));
                full = full.Union(FullBounds(model, _workspace.Bounds(model)));
                first ??= model;
            }
        }

        var plateCenter = first is null ? default : _workspace.PlateCenter(first, bounds);
        renderer.BeginPane(pane, camera, appearance, SceneBounds(full, plateCenter));
        if (_workspace.ShowBuildPlate && !bounds.IsEmpty)
        {
            renderer.DrawPlate(_workspace.Plate, plateCenter, _workspace.Plate.Fits(bounds.Size));
        }

        renderer.DrawOverlay([.. draws], appearance, _workspace.ToolpathView);
        if (_workspace.ShowBoundingBox)
        {
            renderer.DrawBox(bounds);
        }

        if (_workspace.CutEnabled && _workspace.Shown(_workspace.CutReference) is { IsLoaded: true, Mesh: { } reference } cutModel)
        {
            renderer.DrawCutPlane(CutPlaneTransform(cutModel), CutPlaneSide(reference.Bounds));
        }
    }

    /// <summary>The model's bounds where it is drawn: the cut mesh's once there is one.</summary>
    private BoundingBox DrawnBounds(LoadedModel model, CutView? cut)
    {
        if (cut is null || cut.Mesh.Bounds.IsEmpty)
        {
            return _workspace.Bounds(model);
        }

        var offset = _workspace.Offset(model);
        return new BoundingBox(cut.Mesh.Bounds.Min + offset, cut.Mesh.Bounds.Max + offset);
    }

    /// <summary>A print with its skirt and purge lines, which <paramref name="bounds"/> leaves out; any other model as it is.</summary>
    private BoundingBox FullBounds(LoadedModel model, BoundingBox bounds)
    {
        if (model.Mesh?.Toolpath is not { FullBounds: { IsEmpty: false } full })
        {
            return bounds;
        }

        var offset = _workspace.Offset(model);
        return bounds.Union(new BoundingBox(full.Min + offset, full.Max + offset));
    }

    /// <summary>What the near plane has to make room for: the model, and the plate when shown.</summary>
    private BoundingBox SceneBounds(BoundingBox bounds, Vector3 plateCenter)
    {
        if (!_workspace.ShowBuildPlate || bounds.IsEmpty)
        {
            return bounds;
        }

        var plate = _workspace.Plate;
        var half = new Vector3(plate.Width * 0.5f, plate.Depth * 0.5f, 0);
        return bounds.Union(plateCenter - half).Union(plateCenter + half);
    }

    private Matrix4x4 CutPlaneTransform(LoadedModel model) =>
        _workspace.Cut.Transform(model.Mesh!.Bounds) * Matrix4x4.CreateTranslation(_workspace.Offset(model));

    private static float CutPlaneSide(BoundingBox bounds) => MathF.Max(bounds.Size.Length() * 1.15f, 0.1f);

    // ------------------------------------------------------------------ mouse

    private void OnMouseDown(MouseButton button, int x, int y, bool shift, bool control)
    {
        _mouseX = _downX = x;
        _mouseY = _downY = y;
        var pane = PaneAt(x, y);
        if (pane < 0 || IsDragging)
        {
            return;
        }

        if (!_workspace.IsSinglePane && pane != _workspace.Active)
        {
            _workspace.Active = pane;
            UpdateTitle();
        }

        if (button == MouseButton.Left && AxisTargetAt(pane, x, y) is { } direction)
        {
            ref var camera = ref _workspace.Camera(pane);
            camera.Pivot = null;
            camera.SetDirection(-direction);
            Invalidate();
            return;
        }

        _dragPane = pane;
        _dragButton = button;
        switch (button)
        {
            case MouseButton.Left:
                _drag = IsOnDivider(x, y) ? DragKind.Divider : control ? DragKind.Zoom : shift ? DragKind.Pan : DragKind.Orbit;
                break;
            case MouseButton.Middle:
                _drag = DragKind.Pan;
                break;
            default:
                _rightDown = true;
                break;
        }

        // ImGui's backend has usually taken the capture already, on the same
        // message; taking it again would only make Windows report a change.
        if (PInvoke.GetCapture() != _hwnd)
        {
            PInvoke.SetCapture(_hwnd);
        }

        Invalidate();
    }

    /// <param name="buttons">
    /// The MK_* flags of the message: which buttons are down now. A drag whose
    /// button was let go somewhere this window never heard of ends here. Null when
    /// not known (the test hook).
    /// </param>
    private void OnMouseMove(int x, int y, nuint? buttons = null)
    {
        var dx = x - _mouseX;
        var dy = y - _mouseY;
        _mouseX = x;
        _mouseY = y;
        if (_drag == DragKind.None || _dragPane < 0 || _dragPane >= _panes.Length)
        {
            return;
        }

        var held = _dragButton == MouseButton.Middle ? 0x0010u : 0x0001u; // MK_MBUTTON, MK_LBUTTON
        if (buttons is { } down && (down & held) == 0)
        {
            EndDrag();
            if (PInvoke.GetCapture() == _hwnd)
            {
                PInvoke.ReleaseCapture();
            }

            return;
        }

        var pane = _panes[_dragPane];
        ref var camera = ref _workspace.Camera(_dragPane);
        switch (_drag)
        {
            case DragKind.Orbit:
                camera.Orbit(dx, dy);
                break;
            case DragKind.Pan:
                camera.Pan(dx, dy, pane.Height);
                break;
            case DragKind.Zoom:
                // Towards the point the drag started on, as the wheel zooms at the cursor.
                var (ndcX, ndcY) = Ndc(pane, _downX, _downY);
                camera.Zoom(MathF.Exp(dy * 0.006f), ndcX, ndcY, pane.Aspect);
                break;
            case DragKind.Divider:
                _workspace.SwipePosition = Math.Clamp((x - pane.X) / (float)pane.Width, 0.01f, 0.99f);
                break;
        }

        Invalidate();
    }

    /// <summary>Whether a point is on the line between the two sides of the swipe view, or as good as.</summary>
    private bool IsOnDivider(int x, int y) =>
        _workspace.View == CompareMode.Swipe && _panes.Length > 0 && _panes[0].Contains(x, y) &&
        MathF.Abs(x - (_panes[0].X + (_panes[0].Width * _workspace.SwipePosition))) <= 9 * Scale;

    private void OnMouseUp(MouseButton button, int x, int y)
    {
        var wasRight = _rightDown && button == MouseButton.Right;
        var pane = _dragPane;
        if (button == MouseButton.Right)
        {
            _rightDown = false;
        }
        else
        {
            _drag = DragKind.None;
        }

        if (!IsDragging)
        {
            _dragPane = -1;
            PInvoke.ReleaseCapture();
        }

        // A right click that did not move picks the point to turn about.
        if (wasRight && pane >= 0 && Math.Abs(x - _downX) <= 4 && Math.Abs(y - _downY) <= 4)
        {
            PickPivot(pane, x, y);
        }

        Invalidate();
    }

    private void EndDrag()
    {
        _drag = DragKind.None;
        _rightDown = false;
        _dragPane = -1;
    }

    private void OnMouseWheel(int delta, int x, int y)
    {
        var p = PaneAt(x, y);
        if (p < 0)
        {
            return;
        }

        var pane = _panes[p];
        var (ndcX, ndcY) = Ndc(pane, x, y);
        _workspace.Camera(p).Zoom(MathF.Pow(1 / 1.2f, delta / (float)PInvoke.WHEEL_DELTA), ndcX, ndcY, pane.Aspect);
        Invalidate();
    }

    private void OnDoubleClick(int x, int y)
    {
        var pane = PaneAt(x, y);
        if (pane >= 0)
        {
            _workspace.FitPane(pane);
            Invalidate();
        }
    }

    private static (float X, float Y) Ndc(PaneRect pane, int x, int y) =>
        (((x - pane.X + 0.5f) / pane.Width * 2) - 1, 1 - ((y - pane.Y + 0.5f) / pane.Height * 2));

    /// <summary>
    /// Makes the surface point under the cursor the centre the view turns about;
    /// empty space clears it. Without it, orbiting a large print always swings
    /// around its middle, which is useless when inspecting one corner of it.
    /// </summary>
    private void PickPivot(int pane, int x, int y)
    {
        var rect = _panes[pane];
        ref var camera = ref _workspace.Camera(pane);
        var (ndcX, ndcY) = Ndc(rect, x, y);
        var (origin, direction) = camera.Ray(ndcX, ndcY, rect.Aspect);

        float? nearest = null;
        IEnumerable<int> visible = _workspace.View switch
        {
            CompareMode.Overlay => Enumerable.Range(0, _workspace.Count),
            CompareMode.Differences when _workspace.Pair is var (before, after) => [before, after],
            CompareMode.Swipe when _workspace.Pair is var (left, right) => [x < rect.X + (rect.Width * _workspace.SwipePosition) ? left : right],
            CompareMode.Blink => [_workspace.Active],
            _ => [pane],
        };
        var candidates = visible.Select(i => (Index: i, Model: _workspace.Shown(i))).Where(entry => entry.Model is { IsLoaded: true, Mesh: not null }).Select(entry => (entry.Index, Model: entry.Model!));
        foreach (var (index, model) in candidates)
        {
            // The ray in the model's own coordinates; what a cut removed is not hit.
            var local = origin - _workspace.Offset(model);
            var cut = _workspace.View is CompareMode.Overlay or CompareMode.Differences ? null : _workspace.CutResult(index);
            Plane? keep = _workspace.CutEnabled ? _workspace.CutPlane(model) : null;
            var hit = cut is not null ? MeshPicking.Raycast(cut.Mesh, local, direction)
                : model.Mesh!.Toolpath is { } toolpath ? MeshPicking.Raycast(toolpath, _workspace.ToolpathView, local, direction, keep)
                : MeshPicking.Raycast(model.Mesh!, local, direction, keep);
            if (hit is { } t && (nearest is null || t < nearest))
            {
                nearest = t;
            }
        }

        if (nearest is { } distance)
        {
            var point = origin + (direction * distance);
            _workspace.SetPivot(pane, point);
            Notice($"Rotation centre set to {point.X:N1}, {point.Y:N1}, {point.Z:N1} mm — right-click empty space to clear");
        }
        else if (camera.Pivot is not null)
        {
            _workspace.SetPivot(pane, null);
            Notice("Rotation centre reset to the view's centre");
        }
    }

    private Vector3? AxisTargetAt(int pane, int x, int y)
    {
        foreach (var target in _axisTargets)
        {
            if (target.Pane == pane && Vector2.Distance(target.Center, new Vector2(x, y)) <= target.Radius)
            {
                return target.Direction;
            }
        }

        return null;
    }

    // ------------------------------------------------------------------ overlays

    /// <summary>Everything drawn over the panes: frames, labels, measurements, the axes, the pivot and the plane's handle.</summary>
    private void DrawPaneOverlays()
    {
        var draw = ImGui.GetBackgroundDrawList();
        _axisTargets.Clear();
        if (_workspace.Count == 0)
        {
            CenteredText(draw, _viewRect, "Select models in the library to view them\n\nCtrl+click or Shift+click to compare several\nCtrl+O or drop STL, 3MF, STEP or G-code files to open them directly", ColorTextDim);
            return;
        }

        for (var p = 0; p < _panes.Length; p++)
        {
            var rect = _panes[p];
            var p0 = new Vector2(rect.X, rect.Y);
            var p1 = new Vector2(rect.Right, rect.Bottom);
            draw.PushClipRect(p0, p1, true);
            if (_panes.Length > 1)
            {
                draw.AddRect(p0, p1, p == _workspace.Active ? ColorActive : ColorPaneBorder, 0, ImDrawFlags.None, p == _workspace.Active ? 2 * Scale : Scale);
            }

            ref var camera = ref _workspace.Camera(p);
            switch (_workspace.View)
            {
                case CompareMode.Overlay:
                    DrawOverlayLegend(draw, rect);
                    break;
                case CompareMode.Differences:
                    DrawDifferencesLegend(draw, rect);
                    break;
                case CompareMode.Swipe when _workspace.Pair is var (before, after):
                    DrawSwipe(draw, rect, before, after);
                    break;
                default:
                    var shownHere = _workspace.View == CompareMode.Blink ? _workspace.Active : p;
                    DrawPaneLabel(draw, rect, shownHere);
                    if (_workspace.ShowBoundingBox && _workspace.Shown(shownHere) is { IsLoaded: true } model && camera.IsSet)
                    {
                        DrawDimensions(draw, rect, camera, DrawnBounds(model, _workspace.CutResult(shownHere)));
                    }

                    break;
            }

            if (camera.IsSet)
            {
                if (camera.Pivot is { } pivot && camera.Project(pivot, rect.Width, rect.Height) is { } at)
                {
                    var center = p0 + at;
                    draw.AddCircleFilled(center, 5 * Scale, 0xFF000000);
                    draw.AddCircleFilled(center, 3.5f * Scale, ColorPivot);
                }

                DrawAxes(draw, rect, p, camera);
            }

            draw.PopClipRect();
        }

        DrawCutGizmo();
        if (Enumerable.Range(0, _workspace.Count).Any(i => _workspace.Requested(i)?.State == ModelState.Loading))
        {
            // The loaders wake the window when they get on. This is for when they do
            // not for a while: the seconds beside the bar still count.
            PInvoke.SetTimer(_hwnd, LoadingTimerId, 250, null);
        }
    }

    private void DrawPaneLabel(ImDrawListPtr draw, PaneRect rect, int pane)
    {
        var requested = _workspace.Requested(pane);
        var shown = _workspace.Shown(pane);
        if (requested is null)
        {
            return;
        }

        var lines = new List<(string Text, uint Color)> { (requested.Name, ColorText) };
        if (shown is not null && !ReferenceEquals(shown, requested))
        {
            // Still showing the previous model while the next one loads.
            lines[0] = ($"Loading {requested.Name}…", ColorText);
            lines.Add((shown.Name, ColorTextDim));
        }

        var model = shown ?? requested;
        if (model.IsLoaded && model.Mesh is { } mesh)
        {
            var cut = _workspace.CutResult(pane);
            var size = (cut?.Mesh.Bounds ?? mesh.Bounds).Size;
            var triangles = cut?.Mesh.TriangleCount ?? mesh.TriangleCount;
            var content = mesh.Toolpath is { } toolpath
                ? $"{toolpath.LayerHeights.Length:N0} layers · {toolpath.MoveCount:N0} lines"
                : $"{triangles:N0} triangles{(cut is null ? string.Empty : " after cut")}";
            lines.Add(($"{size.X:N1} × {size.Y:N1} × {size.Z:N1} mm · {content}", ColorTextDim));
            if (mesh.Toolpath is { } limited && LayerText(limited) is { } layerText)
            {
                lines.Add((layerText, ColorText));
            }

            if (_workspace.ShowBuildPlate)
            {
                var plate = _workspace.Plate;
                lines.Add(plate.Fits(size)
                    ? ($"Fits {plate.Name}", ColorTextDim)
                    : ($"Too large for {plate.Name} — over on {string.Join(", ", plate.Overruns(size))}", ColorError));
            }

            if (_workspace.CutText(pane) is { Length: > 0 } cutText)
            {
                lines.Add((cutText, ColorTextDim));
            }

            if (_workspace.View == CompareMode.Blink)
            {
                lines.Add(($"{pane + 1} of {_workspace.Count}  ·  Space: next", ColorActiveText));
            }
        }

        var below = Plate(draw, new Vector2(rect.X, rect.Y) + new Vector2(8 * Scale), lines);
        if (shown is not null && !ReferenceEquals(shown, requested))
        {
            DrawProgress(draw, new Vector2(rect.X + (8 * Scale), below + (6 * Scale)), 220 * Scale, [requested]);
        }

        if (shown is null && requested.State == ModelState.Loading)
        {
            var hint = _loaders.IsSlow(requested.Path)
                ? "\n\nA STEP file is converted the first time it is opened.\nThat can take a while for large assemblies; after that it opens at once."
                : string.Empty;
            var width = MathF.Min(320 * Scale, rect.Width * 0.7f);
            var bottom = CenteredText(draw, rect, $"Loading {requested.Name}…{hint}", ColorTextDim);
            DrawProgress(draw, new Vector2(rect.X + ((rect.Width - width) / 2), bottom + (12 * Scale)), width, [requested]);
        }
        else if (model.State == ModelState.Failed)
        {
            CenteredText(draw, rect, $"Could not open {model.Name}\n\n{model.Error}\n\nCtrl+C copies its path, Ctrl+E shows it in Explorer", ColorError);
        }
        else if (model.IsLoaded && model.Mesh is { IsEmpty: true })
        {
            CenteredText(draw, rect, $"{model.Name} contains no geometry", ColorTextDim);
        }
        else if (model.IsLoaded && model.Gpu is null && _gpuError is null)
        {
            CenteredText(draw, rect, "Not enough video memory to display this model", ColorError);
        }
    }

    /// <summary>Which layers of a print are shown, or null when all are.</summary>
    private string? LayerText(ToolpathData toolpath)
    {
        var view = _workspace.ToolpathView;
        if (!view.OnlyTop && float.IsPositiveInfinity(view.Limit))
        {
            return null;
        }

        var top = view.TopLayer(toolpath);
        return top < 0
            ? "No layer this low"
            : $"{(view.OnlyTop ? "Only layer" : "Up to layer")} {top + 1:N0} · {toolpath.LayerHeights[top]:0.00} mm";
    }

    /// <summary>Both sides' labels, each in its half, and the line between them with its handle.</summary>
    private void DrawSwipe(ImDrawListPtr draw, PaneRect rect, int before, int after)
    {
        var line = rect.X + (int)MathF.Round(rect.Width * _workspace.SwipePosition);
        foreach (var (index, half) in new[] { (before, rect with { Width = line - rect.X }), (after, rect with { X = line, Width = rect.Right - line }) })
        {
            draw.PushClipRect(new Vector2(half.X, half.Y), new Vector2(half.Right, half.Bottom), true);
            DrawPaneLabel(draw, half, index);
            draw.PopClipRect();
        }

        var active = _drag == DragKind.Divider || (_drag == DragKind.None && IsOnDivider(_mouseX, _mouseY) && !ImGui.GetIO().WantCaptureMouse);
        var color = active ? ColorActive : ColorText;
        draw.AddLine(new Vector2(line, rect.Y), new Vector2(line, rect.Bottom), color, 2 * Scale);
        var middle = new Vector2(line, rect.Y + (rect.Height / 2f));
        draw.AddCircleFilled(middle, 13 * Scale, ColorPlateSolid);
        draw.AddCircle(middle, 13 * Scale, color, 0, 2 * Scale);
        foreach (var side in (ReadOnlySpan<float>)[-1, 1])
        {
            var tip = middle + new Vector2(side * 9 * Scale, 0);
            draw.AddTriangleFilled(tip, tip + new Vector2(-side * 5 * Scale, -5 * Scale), tip + new Vector2(-side * 5 * Scale, 5 * Scale), color);
        }

        if (active)
        {
            ImGui.SetMouseCursor(ImGuiMouseCursor.ResizeEw);
        }
    }

    /// <summary>Which two are compared, what the colours mean, and what came out.</summary>
    private void DrawDifferencesLegend(ImDrawListPtr draw, PaneRect rect)
    {
        if (_workspace.Pair is not var (first, second) || _workspace.Requested(first) is not { } before || _workspace.Requested(second) is not { } after)
        {
            return;
        }

        var lines = new List<(string, uint)>
        {
            ($"■ Removed from {before.Name}", ImGui.GetColorU32(new Vector4(SceneRenderer.RemovedColor, 1))),
            ($"■ Added in {after.Name}", ImGui.GetColorU32(new Vector4(SceneRenderer.AddedColor, 1))),
        };
        foreach (var model in new[] { before, after }.Where(model => model.State == ModelState.Failed))
        {
            lines.Add(($"Could not open {model.Name}: {model.Error}", ColorError));
        }

        if (_workspace.DifferencesText() is { Length: > 0 } text)
        {
            lines.Add((text, ColorText));
        }

        var below = Plate(draw, new Vector2(rect.X, rect.Y) + new Vector2(8 * Scale), lines);
        DrawProgress(draw, new Vector2(rect.X + (8 * Scale), below + (6 * Scale)), 220 * Scale,
            [.. new[] { before, after }.Where(model => model.State == ModelState.Loading)]);
    }

    private void DrawOverlayLegend(ImDrawListPtr draw, PaneRect rect)
    {
        var lines = new List<(string, uint)>();
        foreach (var (index, model) in _workspace.LoadedModels())
        {
            var color = Workspace.OverlayColor(index);
            lines.Add(($"■ {model.Name}", ImGui.GetColorU32(new Vector4(color, 1))));
        }

        for (var i = 0; i < _workspace.Count; i++)
        {
            if (_workspace.Requested(i) is { State: ModelState.Loading } loading)
            {
                lines.Add(($"Loading {loading.Name}…", ColorTextDim));
            }
            else if (_workspace.Requested(i) is { State: ModelState.Failed } failed)
            {
                lines.Add(($"Could not open {failed.Name}: {failed.Error}", ColorError));
            }
        }

        var below = Plate(draw, new Vector2(rect.X, rect.Y) + new Vector2(8 * Scale), lines);
        DrawProgress(draw, new Vector2(rect.X + (8 * Scale), below + (6 * Scale)), 220 * Scale,
            [.. Enumerable.Range(0, _workspace.Count).Select(i => _workspace.Requested(i)).OfType<LoadedModel>().Where(m => m.State == ModelState.Loading)]);
    }

    /// <summary>
    /// How far loading has got: a bar, the share in percent and the seconds so far. Several
    /// models together show their average. Nothing for loads that have only just begun.
    /// </summary>
    private void DrawProgress(ImDrawListPtr draw, Vector2 at, float width, IReadOnlyList<LoadedModel> loading)
    {
        if (loading.Count == 0 || loading.Max(model => model.LoadingFor) is var elapsed && elapsed < ModelCache.ProgressDelay)
        {
            return;
        }

        var share = loading.Average(model => model.Progress);
        var size = new Vector2(width, 6 * Scale);
        var rounding = size.Y / 2;
        draw.AddRectFilled(at, at + size, ColorProgressTrack, rounding);
        if (share > 0)
        {
            // Never narrower than its round ends, which would be drawn as a sliver.
            draw.AddRectFilled(at, at + size with { X = MathF.Max(size.X * share, size.Y) }, ColorActive, rounding);
        }

        var text = elapsed.TotalSeconds < 1 ? $"{share * 100:0} %" : $"{share * 100:0} %  ·  {elapsed.TotalSeconds:0} s";
        var textSize = ImGui.CalcTextSize(text);
        draw.AddText(at + new Vector2(MathF.Floor((width - textSize.X) / 2), size.Y + (4 * Scale)), ColorTextDim, text);
    }

    /// <summary>
    /// The model's three extents, at the edges meeting at the corner nearest the
    /// default view. Fixed size on screen, so they stay legible at any zoom.
    /// </summary>
    private void DrawDimensions(ImDrawListPtr draw, PaneRect rect, in OrbitCamera camera, BoundingBox bounds)
    {
        if (bounds.IsEmpty)
        {
            return;
        }

        var size = bounds.Size;
        var center = bounds.Center;
        var min = bounds.Min;
        var gap = MathF.Max(bounds.MaxExtent * 0.03f, 0.01f);
        Label(new Vector3(center.X, min.Y - gap, min.Z - gap), $"X {size.X:N1}", camera);
        Label(new Vector3(min.X - gap, center.Y, min.Z - gap), $"Y {size.Y:N1}", camera);
        Label(new Vector3(min.X - gap, min.Y - gap, center.Z), $"Z {size.Z:N1}", camera);

        void Label(Vector3 world, string text, in OrbitCamera view)
        {
            if (view.Project(world, rect.Width, rect.Height) is not { } at)
            {
                return;
            }

            var textSize = ImGui.CalcTextSize(text);
            var position = new Vector2(rect.X, rect.Y) + at - (textSize / 2);
            draw.AddRectFilled(position - new Vector2(3 * Scale, 1 * Scale), position + textSize + new Vector2(3 * Scale, 1 * Scale), ColorPlate, 3 * Scale);
            draw.AddText(position, ColorDimension, text);
        }
    }

    /// <summary>
    /// The world axes in the pane's lower left corner, turning with the view. A
    /// click on an axis end looks along it — the quick way to a front, side or top view.
    /// </summary>
    private void DrawAxes(ImDrawListPtr draw, PaneRect rect, int pane, in OrbitCamera camera)
    {
        var length = 26 * Scale;
        var origin = new Vector2(rect.X + (16 * Scale) + length, rect.Bottom - (16 * Scale) - length);
        (Vector3 Axis, uint Color, string Name)[] axes =
        [
            (Vector3.UnitX, 0xFF4F51F0, "X"),
            (Vector3.UnitY, 0xFF8FC936, "Y"),
            (Vector3.UnitZ, 0xFFF5A242, "Z"),
        ];

        // Far ends first, so the nearer axes are drawn over them.
        var right = camera.Right;
        var up = camera.Up;
        var forward = camera.Forward;
        foreach (var (axis, color, name) in axes.OrderByDescending(a => Vector3.Dot(a.Axis, forward)))
        {
            var end = origin + (new Vector2(Vector3.Dot(axis, right), -Vector3.Dot(axis, up)) * length);
            var back = origin - (new Vector2(Vector3.Dot(axis, right), -Vector3.Dot(axis, up)) * length * 0.55f);
            draw.AddLine(origin, end, color, 2 * Scale);
            draw.AddCircle(back, 4.5f * Scale, color, 0, 1.2f * Scale);
            draw.AddCircleFilled(end, 8 * Scale, color);
            var textSize = ImGui.CalcTextSize(name);
            draw.AddText(end - (textSize / 2), 0xFF101010, name);
            _axisTargets.Add((pane, end, 9 * Scale, axis));
            _axisTargets.Add((pane, back, 6 * Scale, -axis));
        }
    }

    /// <summary>
    /// The manipulator for the cutting plane, in the active pane: rings turn the
    /// plane, the arrow moves it along its normal. While it is dragged, the panes
    /// show the GPU preview; the real cut follows once it is let go.
    /// </summary>
    private void DrawCutGizmo()
    {
        var pane = _workspace.IsSinglePane ? 0 : _workspace.Active;
        if (!_workspace.CutEnabled || pane < 0 || pane >= _panes.Length || _workspace.Shown(_workspace.IsSinglePane ? _workspace.CutReference : _workspace.Active) is not { IsLoaded: true, Mesh: { } mesh } model)
        {
            if (_gizmoWasUsing)
            {
                _workspace.EndCutDrag();
            }

            _gizmoActive = _gizmoWasUsing = false;
            return;
        }

        var rect = _panes[pane];
        ref var camera = ref _workspace.Camera(pane);
        if (!camera.IsSet)
        {
            return;
        }

        ImGuizmo.SetDrawlist(ImGui.GetBackgroundDrawList());
        ImGuizmo.SetRect(rect.X, rect.Y, rect.Width, rect.Height);
        ImGuizmo.SetOrthographic(false);
        ImGuizmo.SetGizmoSizeClipSpace(0.16f);
        var view = camera.View;
        var radius = MathF.Max(mesh.Bounds.Size.Length() * 0.5f, 1e-3f);
        var near = camera.NearPlane(_workspace.Bounds(model).Center, radius);

        // ImGuizmo expects a conventional projection, not the renderer's reversed one.
        var projection = Matrix4x4.CreatePerspectiveFieldOfView(OrbitCamera.FieldOfView, rect.Aspect, near, near * 1e5f);
        var transform = CutPlaneTransform(model);
        ImGuizmo.Manipulate((float*)&view, (float*)&projection, ImGuizmoOperation.Rotate | ImGuizmoOperation.TranslateZ, ImGuizmoMode.Local, (float*)&transform);

        var using_ = ImGuizmo.IsUsing();
        if (using_)
        {
            if (!_gizmoWasUsing)
            {
                _workspace.BeginCutDrag();
            }

            _workspace.Cut = _workspace.Cut.WithTransform(transform * Matrix4x4.CreateTranslation(-_workspace.Offset(model)), mesh.Bounds);
        }
        else if (_gizmoWasUsing)
        {
            _workspace.EndCutDrag();
        }

        _gizmoWasUsing = using_;
        _gizmoActive = using_ || ImGuizmo.IsOver();
    }

    /// <summary>Lines of text on a dark plate, one colour per line. Returns where it ends.</summary>
    private float Plate(ImDrawListPtr draw, Vector2 at, IReadOnlyList<(string Text, uint Color)> lines)
    {
        if (lines.Count == 0)
        {
            return at.Y;
        }

        var lineHeight = ImGui.GetTextLineHeight();
        var width = lines.Max(line => ImGui.CalcTextSize(line.Text).X);
        var padding = new Vector2(6 * Scale, 3 * Scale);
        draw.AddRectFilled(at, at + new Vector2(width, lines.Count * lineHeight) + (padding * 2), ColorPlate, 3 * Scale);
        for (var i = 0; i < lines.Count; i++)
        {
            draw.AddText(at + padding + new Vector2(0, i * lineHeight), lines[i].Color, lines[i].Text);
        }

        return at.Y + (lines.Count * lineHeight) + (padding.Y * 2);
    }

    /// <summary>Lines of text in the middle of a pane. Returns where they end.</summary>
    private float CenteredText(ImDrawListPtr draw, PaneRect rect, string text, uint color)
    {
        var lines = text.Split('\n');
        var lineHeight = ImGui.GetTextLineHeight();
        var top = rect.Y + ((rect.Height - (lines.Length * lineHeight)) / 2);
        for (var i = 0; i < lines.Length; i++)
        {
            var size = ImGui.CalcTextSize(lines[i]);
            draw.AddText(new Vector2(MathF.Floor(rect.X + ((rect.Width - size.X) / 2)), MathF.Floor(top + (i * lineHeight))), color, lines[i]);
        }

        return top + (lines.Length * lineHeight);
    }
}
