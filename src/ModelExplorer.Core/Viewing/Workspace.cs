using System.Diagnostics;
using System.Numerics;
using ModelExplorer.Core.Models;
using ModelExplorer.Geometry;
using ModelExplorer.Geometry.Compare;

namespace ModelExplorer.Core.Viewing;

/// <summary>How the shown models are put on screen.</summary>
public enum CompareMode
{
    /// <summary>A pane per model, arranged in a grid.</summary>
    Separate,

    /// <summary>All models in one pane, each in its own colour, see-through.</summary>
    Overlay,

    /// <summary>Two models in one pane, showing only what one has and the other does not.</summary>
    Differences,

    /// <summary>Two models in one pane, one to each side of a line that can be moved.</summary>
    Swipe,

    /// <summary>One pane showing one model after the other in the same place.</summary>
    Blink,
}

/// <summary>Where models are drawn that are compared.</summary>
public enum ModelAlign
{
    /// <summary>Where their files put them.</summary>
    AsInFiles,

    /// <summary>With the centres of their bounding boxes on top of each other.</summary>
    Centers,

    /// <summary>Moved to where most of their surface lies on the first one's.</summary>
    BestMatch,
}

/// <summary>A cut result ready to draw in place of the model.</summary>
public sealed record CutView(MeshData Mesh, IDisposable? Gpu);

/// <summary>
/// What the viewer shows: which models, in which panes, seen how.
/// </summary>
/// <remarks>
/// <para>There is no layout to choose. Every model handed to <see cref="Show"/> —
/// the library selection, or files opened or dropped — gets a pane, and the panes
/// are arranged to show them as large as possible. A model that is still loading
/// leaves the previous one in its pane until it can be drawn, so stepping through
/// the library never flashes an empty view.</para>
/// <para>Lives on the UI thread, like <see cref="ModelCache"/>, whose results it
/// takes in through <see cref="ModelCache.Completed"/>.</para>
/// </remarks>
public sealed class Workspace : IDisposable
{
    /// <summary>More than this is a selection to act on, not something to look at side by side.</summary>
    public const int MaxModels = 16;

    /// <summary>
    /// How long the plane has to be still before the real cut is computed. While it
    /// moves, the renderer clips the original mesh on the GPU instead.
    /// </summary>
    private static readonly TimeSpan CutDebounce = TimeSpan.FromMilliseconds(180);

    private static readonly Vector3[] OverlayPalette =
    [
        new(0.20f, 0.64f, 1.00f),
        new(1.00f, 0.38f, 0.16f),
        new(0.30f, 0.85f, 0.45f),
        new(0.86f, 0.40f, 0.92f),
        new(0.96f, 0.84f, 0.24f),
        new(0.22f, 0.88f, 0.88f),
        new(0.95f, 0.30f, 0.40f),
        new(0.85f, 0.85f, 0.85f),
    ];

    private readonly ModelCache _cache;
    private readonly Func<MeshData, CancellationToken, IDisposable?>? _prepareMesh;
    private readonly ModelComparison _comparison;
    private readonly List<string> _paths = [];
    private LoadedModel[] _requested = [];
    private LoadedModel?[] _shown = [];
    private OrbitCamera[] _paneCameras = new OrbitCamera[MaxModels];
    private PaneRect[] _panes = [];
    private bool _fitPending;

    /// <summary>The models changed and none of the new ones could be drawn yet.</summary>
    private bool _newModels;

    /// <summary>A bit per pane whose model could be drawn only after the others were framed.</summary>
    private uint _late;

    /// <summary>The shared camera as it was last framed for these models. Still the same means the user has not moved it.</summary>
    private OrbitCamera _framed;
    private bool _syncCameras = true;
    private ModelAlign _align;
    private int _active;
    private CompareMode _mode;

    private int _before;
    private int _after = 1;
    private float _tolerance = 0.1f;

    private readonly Dictionary<MeshData, CutJob> _cuts = new(ReferenceEqualityComparer.Instance);
    private CancellationTokenSource? _cutDelay;
    private CutPlaneSettings _cut = CutPlaneSettings.Default;
    private bool _cutEnabled;
    private bool _cutDragging;
    private bool _disposed;

    public Workspace(
        ModelCache cache,
        Func<MeshData, CancellationToken, IDisposable?>? prepareMesh = null,
        Func<ComparedSurface, ComparedSurface, ModelDifferences, IDisposable?>? prepareDifferences = null)
    {
        _cache = cache;
        _prepareMesh = prepareMesh;
        _comparison = new ModelComparison(prepareDifferences);
        _comparison.Changed += moved =>
        {
            if (moved)
            {
                _late = uint.MaxValue; // it may have moved out of sight
                PlaceCuts();
            }
            else
            {
                SelectedChange = -1; // the list is a new one
            }

            Version++;
        };
        _cache.Completed += OnModelCompleted;
        Array.Fill(Opacity, 0.55f);
    }

    /// <summary>The paths shown, in pane order.</summary>
    public IReadOnlyList<string> Paths => _paths;

    public int Count => _paths.Count;

    /// <summary>How the models are shown now: as chosen, but a single model needs no comparison.</summary>
    public CompareMode View => Count < 2 && _mode != CompareMode.Overlay ? CompareMode.Separate : _mode;

    /// <summary>Whether all models share one pane, and with it one camera.</summary>
    public bool IsSinglePane => View != CompareMode.Separate;

    /// <summary>How many panes the current mode draws.</summary>
    public int PaneCount => IsSinglePane ? Math.Min(1, Count) : Count;

    /// <summary>
    /// The model the user is working with: the one the status bar describes, that a
    /// keyboard shortcut acts on, and that <see cref="CompareMode.Blink"/> shows.
    /// </summary>
    public int Active
    {
        get => _active;
        set => _active = Count == 0 ? 0 : Math.Clamp(value, 0, Count - 1);
    }

    public CompareMode Mode
    {
        get => _mode;
        set
        {
            if (_mode == value)
            {
                return;
            }

            // Between the views with one pane the camera stays: switching between them is
            // looking at the same thing in another way.
            var single = IsSinglePane;
            _mode = value;
            _fitPending |= single != IsSinglePane;
            PlaceCuts();
            if (value != CompareMode.Differences)
            {
                _comparison.Cancel();
            }
        }
    }

    /// <summary>
    /// Whether every pane is seen through one camera. Linked, a turn, pan or zoom in
    /// any pane moves them all, so the same side of each model is always compared.
    /// </summary>
    public bool SyncCameras
    {
        get => _syncCameras;
        set
        {
            if (_syncCameras == value)
            {
                return;
            }

            _syncCameras = value;
            if (value)
            {
                SharedCamera = _paneCameras[Math.Clamp(Active, 0, MaxModels - 1)];
            }
            else
            {
                Array.Fill(_paneCameras, SharedCamera);
            }
        }
    }

    /// <summary>Whether and how models are laid on top of each other. They are moved only, never turned or scaled.</summary>
    public ModelAlign Align
    {
        get => _align;
        set
        {
            if (_align != value)
            {
                _align = value;
                _fitPending = true;
                PlaceCuts();
            }
        }
    }

    /// <summary>
    /// Keep the camera when the models change, instead of framing the new ones, as long
    /// as it shows something of them.
    /// </summary>
    public bool KeepView { get; set; }

    public OrbitCamera SharedCamera;

    /// <summary>Per-model opacity in the overlay.</summary>
    public float[] Opacity { get; } = new float[MaxModels];

    public bool ShowBoundingBox { get; set; }

    public bool ShowBuildPlate { get; set; }

    public BuildPlate Plate { get; set; } = BuildPlates.Default;

    public Appearance Appearance { get; } = new();

    /// <summary>Which layers and line types of the shown G-code files are drawn.</summary>
    public ToolpathView ToolpathView { get; } = new();

    /// <summary>Paths that were asked for but did not fit, for the caller to mention.</summary>
    public int Overflow { get; private set; }

    /// <summary>Changes whenever something visible changes outside of a user action.</summary>
    public int Version { get; private set; }

    // ------------------------------------------------------------------ models

    /// <summary>
    /// Shows <paramref name="paths"/>, one pane each (up to <see cref="MaxModels"/>).
    /// <paramref name="prefetch"/> names models likely to be asked for next; they are
    /// loaded in the background at lower priority.
    /// </summary>
    public void Show(IReadOnlyList<string> paths, IReadOnlyList<string>? prefetch = null)
    {
        var distinct = paths.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        Overflow = Math.Max(0, distinct.Count - MaxModels);
        var next = distinct.Take(MaxModels).ToList();
        var previousShown = _shown;
        var previousActive = Active < _paths.Count ? _paths[Active] : null;
        var previousPair = (Path(_before), Path(_after));

        if (!next.Intersect(_paths, StringComparer.OrdinalIgnoreCase).Any())
        {
            // Nothing stays on screen that the layer limit was set for, and a new
            // print must not come up cut off half way.
            ToolpathView.ShowAllLayers();
        }

        _paths.Clear();
        _paths.AddRange(next);

        // A model leaving the screen keeps its pane until its replacement can be
        // drawn — unless it is staying on screen in another pane anyway.
        var stale = new List<string>();
        _shown = new LoadedModel?[next.Count];
        var requested = _cache.SetWanted([.. next, .. previousShown.Where(m => m is not null).Select(m => m!.Path)], prefetch);
        _requested = requested[..next.Count];
        for (var i = 0; i < next.Count; i++)
        {
            var entry = _requested[i];
            if (entry.State != ModelState.Loading)
            {
                _shown[i] = entry;
            }
            else if (i < previousShown.Length && previousShown[i] is { } previous &&
                     !next.Contains(previous.Path, StringComparer.OrdinalIgnoreCase) &&
                     ReferenceEquals(_cache.Find(previous.Path), previous))
            {
                // Only the cache's own instance: a file that changed on disk has just
                // been replaced, and the old instance's GPU mesh released.
                _shown[i] = previous;
            }
        }

        var activeIndex = previousActive is null ? -1 : next.FindIndex(p => string.Equals(p, previousActive, StringComparison.OrdinalIgnoreCase));
        _active = activeIndex >= 0 ? activeIndex : 0;
        _newModels = true;
        _late = 0;
        _framed = default;
        SelectedChange = -1;
        KeepPair(previousPair);
        ClearPivots();
        PruneJobs();
        ScheduleCuts(TimeSpan.Zero);
        Version++;
    }

    /// <summary>Adds models to those shown.</summary>
    public void Add(IEnumerable<string> paths) => Show([.. _paths, .. paths]);

    /// <summary>The model asked for in a pane: loading, loaded or failed.</summary>
    public LoadedModel? Requested(int index) => index >= 0 && index < _requested.Length ? _requested[index] : null;

    /// <summary>
    /// The model drawn in a pane: the one asked for once it is ready, the previous
    /// one until then, or null when there is nothing to draw yet.
    /// </summary>
    public LoadedModel? Shown(int index) => index >= 0 && index < _shown.Length ? _shown[index] : null;

    /// <summary>Models of the panes that there is something to draw of, in pane order.</summary>
    public IEnumerable<(int Index, LoadedModel Model)> LoadedModels()
    {
        for (var i = 0; i < _shown.Length; i++)
        {
            if (_shown[i] is { IsLoaded: true, Mesh.IsEmpty: false } model)
            {
                yield return (i, model);
            }
        }
    }

    /// <summary>The models the current view draws, which for a comparison of two are only those.</summary>
    private IEnumerable<(int Index, LoadedModel Model)> ViewedModels() =>
        View is CompareMode.Differences or CompareMode.Swipe && Pair is var (before, after)
            ? LoadedModels().Where(entry => entry.Index == before || entry.Index == after)
            : LoadedModels();

    /// <summary>Where a model is moved to when drawn, as <see cref="Align"/> says.</summary>
    public Vector3 Offset(LoadedModel model)
    {
        if (_align == ModelAlign.AsInFiles || model.Mesh is not { } mesh)
        {
            return Vector3.Zero;
        }

        if (_align == ModelAlign.Centers)
        {
            return -mesh.Bounds.Center;
        }

        // The first of the pair stays where it is, and the others come to it.
        if (Shown(Math.Min(_before, Count - 1))?.Mesh is not { } reference || ReferenceEquals(reference, mesh))
        {
            return Vector3.Zero;
        }

        if (reference.TriangleCount > 0 && mesh.TriangleCount > 0)
        {
            return _comparison.BestShift(reference, mesh) ?? Vector3.Zero;
        }

        // A print has no surface to match, but it stands on the bed: middle on middle, foot on foot.
        var shift = reference.Bounds.Center - mesh.Bounds.Center;
        return shift with { Z = reference.Bounds.Min.Z - mesh.Bounds.Min.Z };
    }

    public static Vector3 OverlayColor(int index) => OverlayPalette[index % OverlayPalette.Length];

    private void OnModelCompleted(LoadedModel model)
    {
        var changed = false;
        var replaced = false;
        for (var i = 0; i < _requested.Length; i++)
        {
            if (ReferenceEquals(_requested[i], model) && !ReferenceEquals(_shown[i], model))
            {
                replaced |= _shown[i] is not null;
                _shown[i] = model;
                _late |= 1u << i;
                changed = true;
            }
        }

        if (!changed)
        {
            return;
        }

        if (replaced)
        {
            // Picked on the model that was there before. A model that only joins the
            // others leaves the pivot on them alone.
            ClearPivots();
        }

        ScheduleCuts(TimeSpan.Zero);
        Version++;
    }

    // ------------------------------------------------------------------ cameras

    /// <summary>The camera of a pane: the shared one while linked, its own otherwise.</summary>
    public ref OrbitCamera Camera(int pane)
    {
        if (_syncCameras || IsSinglePane || pane < 0 || pane >= MaxModels)
        {
            return ref SharedCamera;
        }

        return ref _paneCameras[pane];
    }

    /// <summary>
    /// Takes the pane rectangles of this frame, and frames the models if they changed.
    /// Called by the window before it draws.
    /// </summary>
    /// <remarks>
    /// Models chosen together rarely finish loading together. The first that can be
    /// drawn is framed at once; those that come later are taken into the view as long
    /// as the user has not moved it. After that they are left to be found, unless
    /// nothing of them can be seen: a pane that looks empty helps nobody.
    /// </remarks>
    public void Layout(PaneRect[] panes)
    {
        _panes = panes;
        if ((!_newModels && !_fitPending && _late == 0) || panes.Length == 0 || !LoadedModels().Any())
        {
            return;
        }

        if (_newModels && Enumerable.Range(0, Count).Any(IsReady))
        {
            _newModels = false;
            _fitPending = true;
        }

        if (_fitPending)
        {
            _fitPending = false;
            _late = 0;
            Frame(uint.MaxValue, KeepView, OrbitCamera.DefaultDirection);
        }
        else if (_late != 0 && !_newModels)
        {
            var late = _late;
            _late = 0;
            var linked = _syncCameras || IsSinglePane;
            Frame(late, linked ? !SharedCamera.SameView(_framed) : KeepView, SharedCamera.Forward);
        }
    }

    /// <summary>
    /// Frames the models of the panes in <paramref name="panes"/> (a bit each), which with
    /// a shared camera means all models, seen along <paramref name="direction"/>. With
    /// <paramref name="keep"/>, only if the camera is not set yet or shows nothing of
    /// them, and then from the direction it has.
    /// </summary>
    private void Frame(uint panes, bool keep, Vector3 direction)
    {
        if (_syncCameras || IsSinglePane)
        {
            if (!SharedCamera.IsSet)
            {
                FitAll();
            }
            else if (!keep)
            {
                FitShared(direction);
            }
            else if (Enumerable.Range(0, Count).Any(i => (panes >> i & 1) != 0 && IsOutOfView(i, SharedCamera)))
            {
                FitShared(SharedCamera.Forward);
            }

            return;
        }

        for (var i = 0; i < _panes.Length; i++)
        {
            if ((panes >> i & 1) == 0)
            {
                continue;
            }

            ref var camera = ref _paneCameras[i];
            if (!keep || !camera.IsSet)
            {
                FitPane(i);
            }
            else if (IsOutOfView(i, camera))
            {
                camera = OrbitCamera.Framing(Bounds(_shown[i]!), _panes[i].Aspect, camera.Forward);
            }
        }
    }

    /// <summary>Whether a pane shows the model asked for, not the one before it or nothing.</summary>
    private bool IsReady(int index) =>
        _shown[index] is { IsLoaded: true, Mesh.IsEmpty: false } model && ReferenceEquals(model, _requested[index]);

    private bool IsOutOfView(int index, in OrbitCamera camera)
    {
        var pane = _panes[Math.Min(index, _panes.Length - 1)];
        return IsReady(index) && !camera.Shows(Bounds(_shown[index]!), pane.Width, pane.Height);
    }

    private void FitShared(Vector3 direction)
    {
        SharedCamera = OrbitCamera.Framing(SceneBounds(), _panes.Min(pane => pane.Aspect), direction);
        Array.Fill(_paneCameras, SharedCamera);
        _framed = SharedCamera;
    }

    /// <summary>
    /// Frames every model. Linked, at one common scale so sizes compare directly;
    /// otherwise each pane frames its own.
    /// </summary>
    public void FitAll()
    {
        if (_panes.Length == 0)
        {
            return;
        }

        if (_syncCameras || IsSinglePane)
        {
            FitShared(OrbitCamera.DefaultDirection);
            return;
        }

        for (var i = 0; i < _panes.Length; i++)
        {
            FitPane(i);
        }
    }

    public void FitPane(int pane)
    {
        if (pane < 0 || pane >= _panes.Length)
        {
            return;
        }

        if (_syncCameras || IsSinglePane)
        {
            FitAll();
            return;
        }

        if (Shown(pane) is { IsLoaded: true } model)
        {
            _paneCameras[pane] = OrbitCamera.Framing(Bounds(model), _panes[pane].Aspect);
        }
    }

    /// <summary>A model's bounds where it is drawn.</summary>
    public BoundingBox Bounds(LoadedModel model)
    {
        return model.Mesh is not { } mesh || mesh.Bounds.IsEmpty ? BoundingBox.Empty : Moved(mesh.Bounds, Offset(model));
    }

    /// <summary>All drawn models together, where they are drawn.</summary>
    public BoundingBox SceneBounds()
    {
        var bounds = BoundingBox.Empty;
        foreach (var (_, model) in ViewedModels())
        {
            bounds = bounds.Union(Bounds(model));
        }

        return bounds;
    }

    /// <summary>Turns about a picked point, or about the camera target again when null.</summary>
    public void SetPivot(int pane, Vector3? point) => Camera(pane).Pivot = point;

    private void ClearPivots()
    {
        SharedCamera.Pivot = null;
        for (var i = 0; i < _paneCameras.Length; i++)
        {
            _paneCameras[i].Pivot = null;
        }
    }

    /// <summary>
    /// Where the middle of the build plate goes for a model with these bounds: under
    /// its centre, as a slicer places an imported model. G-code already says where on
    /// the bed it prints, so there the plate goes where the printer has it, provided
    /// the print lies on it: with the origin in the front left corner, or in the
    /// middle, as on delta printers.
    /// </summary>
    public Vector3 PlateCenter(LoadedModel model, BoundingBox bounds)
    {
        var under = new Vector3(bounds.Center.X, bounds.Center.Y, bounds.Min.Z);
        if (_align != ModelAlign.AsInFiles || model.Mesh?.Toolpath is null)
        {
            return under;
        }

        var half = new Vector2(Plate.Width, Plate.Depth) * 0.5f;
        foreach (var center in (ReadOnlySpan<Vector2>)[half, Vector2.Zero])
        {
            if (bounds.Min.X >= center.X - half.X && bounds.Max.X <= center.X + half.X &&
                bounds.Min.Y >= center.Y - half.Y && bounds.Max.Y <= center.Y + half.Y)
            {
                return new Vector3(center, 0);
            }
        }

        return under;
    }

    // ------------------------------------------------------------------ comparing two

    /// <summary>
    /// The two models the views for two compare, as indices of panes: the version before
    /// and the one after. Null with less than two models.
    /// </summary>
    public (int Before, int After)? Pair => Count < 2 ? null : (_before, _after);

    /// <summary>Chooses the two to compare. Choosing one that is already the other swaps them.</summary>
    public void SetPair(int before, int after)
    {
        if (Count < 2)
        {
            return;
        }

        before = Math.Clamp(before, 0, Count - 1);
        after = Math.Clamp(after, 0, Count - 1);
        if (before == after)
        {
            (before, after) = before == _before ? (_after, _before) : before == _after ? (_after, _before) : (before, before == 0 ? 1 : 0);
        }

        (_before, _after) = (before, after);
        SelectedChange = -1;
        _late = uint.MaxValue;
        PlaceCuts();
        Version++;
    }

    public void SwapPair() => SetPair(_after, _before);

    private string? Path(int index) => index >= 0 && index < _paths.Count ? _paths[index] : null;

    /// <summary>The same two as before if they are still shown, otherwise the first two.</summary>
    private void KeepPair((string? Before, string? After) previous)
    {
        int Find(string? path) => path is null ? -1 : _paths.FindIndex(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
        var (before, after) = (Find(previous.Before), Find(previous.After));
        (_before, _after) = before >= 0 && after >= 0 ? (before, after) : (0, 1);
    }

    /// <summary>Distances up to this many millimetres are no difference.</summary>
    public float Tolerance
    {
        get => _tolerance;
        set => _tolerance = float.IsFinite(value) ? Math.Clamp(value, 0.001f, 1000) : _tolerance;
    }

    /// <summary>Whether the differences view draws what was added.</summary>
    public bool ShowAdded { get; set; } = true;

    /// <summary>Whether the differences view draws what was removed.</summary>
    public bool ShowRemoved { get; set; } = true;

    /// <summary>How solid the unchanged rest is drawn in the differences view; 0 leaves only the differences.</summary>
    public float RestOpacity { get; set; } = 0.12f;

    /// <summary>Where the line of the swipe view is, from 0 at the left to 1.</summary>
    public float SwipePosition { get; set; } = 0.5f;

    /// <summary>The differences of the pair, or null while there are none to show.</summary>
    public DifferenceView? Differences
    {
        get
        {
            if (View != CompareMode.Differences || ComparedMeshes() is not var (before, after))
            {
                return null;
            }

            var shift = Offset(after.Model) - Offset(before.Model);
            if (_align == ModelAlign.BestMatch && _comparison.BestShift(before.Mesh, after.Mesh) is null)
            {
                return null; // not worth comparing where it will not stay
            }

            return _comparison.Differences(before.Mesh, after.Mesh, shift, _tolerance);
        }
    }

    /// <summary>What there is to say about the differences: how many, or why there are none.</summary>
    public string DifferencesText()
    {
        if (Pair is not var (first, second))
        {
            return string.Empty;
        }

        if (Shown(first)?.Mesh?.Toolpath is not null || Shown(second)?.Mesh?.Toolpath is not null)
        {
            return "G-code has no surface to compare. Swipe and Blink work for prints.";
        }

        if (ComparedMeshes() is null)
        {
            return string.Empty;
        }

        if (Differences is not { } view)
        {
            return "Comparing…";
        }

        if (_comparison.Error is { } error)
        {
            return $"Could not compare: {error}";
        }

        var changes = view.Result.Changes.Count;
        var count = changes switch
        {
            0 => $"No differences above {view.Tolerance:0.###} mm",
            1 => "1 difference",
            _ => $"{changes:N0} differences",
        };
        return view.Result.UnchangedShare < 0.2 && _align != ModelAlign.BestMatch
            ? $"{count}. Hardly any surface coincides: try Align, Best match."
            : $"{count} · {view.Result.UnchangedShare:P1} of the surface unchanged";
    }

    /// <summary>The change being looked at, as an index into the list; -1 for none.</summary>
    public int SelectedChange { get; private set; } = -1;

    /// <summary>The place of the change being looked at, where it is drawn.</summary>
    public BoundingBox? SelectedChangeBounds =>
        Differences is { } view && SelectedChange >= 0 && SelectedChange < view.Result.Changes.Count && ComparedMeshes() is var (before, _)
            ? Moved(view.Result.Changes[SelectedChange].Bounds, Offset(before.Model))
            : null;

    /// <summary>Goes to a change: the camera comes close to it, from the direction it looks in.</summary>
    public void SelectChange(int index)
    {
        if (Differences is not { } view || index < 0 || index >= view.Result.Changes.Count)
        {
            SelectedChange = -1;
            return;
        }

        SelectedChange = index;
        if (SelectedChangeBounds is { } bounds && _panes.Length > 0)
        {
            // Not so close that nothing around it says where on the model it is.
            var whole = SceneBounds().Size.Length();
            var room = new Vector3(MathF.Max(bounds.Size.Length() * 0.25f, whole * 0.02f));
            SharedCamera = OrbitCamera.Framing(new BoundingBox(bounds.Min - room, bounds.Max + room), _panes[0].Aspect, SharedCamera.Forward);
        }
    }

    /// <summary>Goes to the next change or the one before, around the end of the list.</summary>
    public void StepChange(int delta)
    {
        if (Differences is { Result.Changes.Count: > 0 and var count })
        {
            SelectChange(SelectedChange < 0 ? (delta > 0 ? 0 : count - 1) : (((SelectedChange + delta) % count) + count) % count);
        }
    }

    private ((LoadedModel Model, MeshData Mesh) Before, (LoadedModel Model, MeshData Mesh) After)? ComparedMeshes() =>
        Pair is var (first, second) &&
        Shown(first) is { IsLoaded: true, Mesh: { TriangleCount: > 0 } a } before &&
        Shown(second) is { IsLoaded: true, Mesh: { TriangleCount: > 0 } b } after &&
        !ReferenceEquals(a, b)
            ? ((before, a), (after, b))
            : null;

    private static BoundingBox Moved(BoundingBox bounds, Vector3 offset) => new(bounds.Min + offset, bounds.Max + offset);

    // ------------------------------------------------------------------ cut plane

    public bool CutEnabled
    {
        get => _cutEnabled;
        set
        {
            if (_cutEnabled == value)
            {
                return;
            }

            _cutEnabled = value;
            if (value)
            {
                ScheduleCuts(TimeSpan.Zero);
            }
            else
            {
                CancelCuts(dispose: true);
            }
        }
    }

    /// <summary>The plane. Setting it shows the GPU preview at once and recomputes the real cut once it is still.</summary>
    public CutPlaneSettings Cut
    {
        get => _cut;
        set
        {
            if (_cut == value)
            {
                return;
            }

            _cut = value;
            ScheduleCuts(CutDebounce);
        }
    }

    /// <summary>A manipulator started dragging the plane: no real cut until it lets go.</summary>
    public void BeginCutDrag()
    {
        _cutDragging = true;
        _cutDelay?.Cancel();
    }

    /// <summary>The manipulator let go: cut now.</summary>
    public void EndCutDrag()
    {
        _cutDragging = false;
        ScheduleCuts(TimeSpan.Zero);
    }

    /// <summary>The finished cut of a pane's model for the current plane, or null while there is none.</summary>
    public CutView? CutResult(int index)
    {
        if (!_cutEnabled || Shown(index) is not { IsLoaded: true, Mesh: { } mesh } ||
            !_cuts.TryGetValue(mesh, out var job) || job.Plane != CutPlane(Shown(index)!) || job.Result is null)
        {
            return null;
        }

        return new CutView(job.Result.Mesh, job.Gpu);
    }

    /// <summary>What the cut of a pane's model came to, in words.</summary>
    public string CutText(int index)
    {
        if (!_cutEnabled || Shown(index) is not { IsLoaded: true, Mesh: { TriangleCount: > 0 } mesh })
        {
            return string.Empty;
        }

        if (!_cuts.TryGetValue(mesh, out var job) || job.Plane != CutPlane(Shown(index)!))
        {
            return "Previewing cut…";
        }

        return job.Text;
    }

    /// <summary>
    /// The model whose size and middle the cutting plane goes by when all share a pane:
    /// the first of the pair compared, otherwise the active one.
    /// </summary>
    public int CutReference => View is CompareMode.Differences or CompareMode.Swipe ? _before : Active;

    /// <summary>
    /// The plane for a model, in the model's own coordinates, with the kept half positive.
    /// In panes of their own every model is cut in the same place relative to its own
    /// middle; on top of each other all are cut by one plane.
    /// </summary>
    public Plane CutPlane(LoadedModel model)
    {
        if (!IsSinglePane || Shown(CutReference) is not { Mesh: { } reference } first || ReferenceEquals(first, model))
        {
            return _cut.For(model.Mesh?.Bounds ?? BoundingBox.Empty);
        }

        var plane = _cut.For(reference.Bounds);
        return plane with { D = plane.D + Vector3.Dot(plane.Normal, Offset(model) - Offset(first)) };
    }

    /// <summary>The models or their places changed, and with them where they are cut.</summary>
    private void PlaceCuts() => ScheduleCuts(TimeSpan.Zero);

    private void ScheduleCuts(TimeSpan delay)
    {
        _cutDelay?.Cancel();
        _cutDelay = null;
        if (!_cutEnabled || _cutDragging || _disposed)
        {
            return;
        }

        var cancellation = new CancellationTokenSource();
        _cutDelay = cancellation;
        _ = StartCutsAfterAsync(delay, cancellation);
    }

    private async Task StartCutsAfterAsync(TimeSpan delay, CancellationTokenSource cancellation)
    {
        if (delay > TimeSpan.Zero)
        {
            try
            {
                await Task.Delay(delay, cancellation.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }

        if (cancellation.IsCancellationRequested || !_cutEnabled)
        {
            return;
        }

        foreach (var (_, model) in LoadedModels())
        {
            var mesh = model.Mesh!;
            var plane = CutPlane(model);
            if (mesh.TriangleCount == 0)
            {
                continue; // a toolpath: the renderer's clipping is the cut
            }

            if (_cuts.TryGetValue(mesh, out var existing))
            {
                if (existing.Plane == plane)
                {
                    continue;
                }

                existing.Cancellation.Cancel();
                existing.Gpu?.Dispose();
            }

            var job = new CutJob(plane, new CancellationTokenSource());
            _cuts[mesh] = job;
            _ = RunCutAsync(mesh, job);
        }
    }

    private async Task RunCutAsync(MeshData mesh, CutJob job)
    {
        var token = job.Cancellation.Token;
        var prepare = _prepareMesh;
        try
        {
            var stopwatch = Stopwatch.StartNew();
            var (result, gpu) = await Task.Run(() =>
            {
                var cut = MeshPlaneCutter.CutAndCap(mesh, job.Plane, token);
                token.ThrowIfCancellationRequested();
                return (cut, cut.Mesh.TriangleCount > 0 ? prepare?.Invoke(cut.Mesh, token) : null);
            }, token);

            if (!_cuts.TryGetValue(mesh, out var current) || !ReferenceEquals(current, job) || !_cutEnabled)
            {
                gpu?.Dispose();
                return;
            }

            job.Result = result;
            job.Gpu = gpu;
            job.Text = Describe(result, stopwatch.Elapsed);
            Version++;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or OutOfMemoryException)
        {
            if (_cuts.TryGetValue(mesh, out var current) && ReferenceEquals(current, job))
            {
                job.Text = $"Could not create a solid cut — {ex.Message}";
                Version++;
            }
        }
    }

    private static string Describe(MeshPlaneCutResult result, TimeSpan elapsed)
    {
        var timing = $" · {elapsed.TotalMilliseconds:N0} ms";
        if (result.Mesh.TriangleCount == 0)
        {
            return "The kept side contains no geometry";
        }

        if (result.OpenContourCount > 0)
        {
            return result.OpenContourCount == 1
                ? "Cut is open — 1 contour could not be capped" + timing
                : $"Cut is open — {result.OpenContourCount:N0} contours could not be capped" + timing;
        }

        if (result.ClosedContourCount == 0)
        {
            return "The plane does not intersect the model";
        }

        return (result.ClosedContourCount == 1 ? "Solid cut · 1 section capped" : $"Solid cut · {result.ClosedContourCount:N0} sections capped") + timing;
    }

    private void CancelCuts(bool dispose)
    {
        _cutDelay?.Cancel();
        _cutDelay = null;
        foreach (var job in _cuts.Values)
        {
            job.Cancellation.Cancel();
            if (dispose)
            {
                job.Gpu?.Dispose();
            }
        }

        if (dispose)
        {
            _cuts.Clear();
        }
    }

    /// <summary>Forgets cuts and comparisons of models that are no longer shown.</summary>
    private void PruneJobs()
    {
        var shown = new HashSet<MeshData>(_shown.Concat(_requested).Where(m => m?.Mesh is not null).Select(m => m!.Mesh!), ReferenceEqualityComparer.Instance);
        foreach (var (mesh, job) in _cuts.ToList())
        {
            if (!shown.Contains(mesh))
            {
                job.Cancellation.Cancel();
                job.Gpu?.Dispose();
                _cuts.Remove(mesh);
            }
        }

        _comparison.Keep(shown);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _cache.Completed -= OnModelCompleted;
        CancelCuts(dispose: true);
        _comparison.Dispose();
    }

    private sealed class CutJob(Plane plane, CancellationTokenSource cancellation)
    {
        public Plane Plane { get; } = plane;

        public CancellationTokenSource Cancellation { get; } = cancellation;

        public MeshPlaneCutResult? Result { get; set; }

        public IDisposable? Gpu { get; set; }

        public string Text { get; set; } = "Building solid cut…";
    }
}
