using System.Numerics;
using ModelExplorer.Geometry;
using ModelExplorer.Geometry.Compare;

namespace ModelExplorer.Core.Viewing;

/// <summary>The differences between two versions, ready to draw.</summary>
/// <param name="Shift">What was added to the version after to lay it over the one before.</param>
/// <param name="Tolerance">The tolerance they were found with, which can lag behind the setting.</param>
public sealed record DifferenceView(MeshData Before, MeshData After, Vector3 Shift, float Tolerance, ModelDifferences Result, IDisposable? Gpu);

/// <summary>
/// The background work of comparing models: preparing their surfaces, laying them on top of
/// each other, and finding their differences.
/// </summary>
/// <remarks>
/// Lives on the UI thread and does its work on others. What is asked for is started if it is
/// not there yet, and <see cref="Changed"/> says when to ask again. Surfaces are kept for as
/// long as their models are shown, since every tolerance and every pair needs them.
/// </remarks>
public sealed class ModelComparison : IDisposable
{
    /// <summary>How long the tolerance has to rest before the differences are found anew.</summary>
    private static readonly TimeSpan Debounce = TimeSpan.FromMilliseconds(150);

    private readonly Func<ComparedSurface, ComparedSurface, ModelDifferences, IDisposable?>? _prepare;
    private readonly Dictionary<MeshData, SurfaceJob> _surfaces = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<(MeshData Reference, MeshData Model), Vector3?> _shifts = [];
    private DifferenceJob? _running;
    private DifferenceView? _view;
    private bool _disposed;

    public ModelComparison(Func<ComparedSurface, ComparedSurface, ModelDifferences, IDisposable?>? prepare) => _prepare = prepare;

    /// <summary>
    /// Something asked for has been finished: true for where a model belongs, false for
    /// the differences. Raised on the UI thread.
    /// </summary>
    public event Action<bool>? Changed;

    /// <summary>What went wrong with the last comparison, in words.</summary>
    public string? Error { get; private set; }

    public bool IsRunning => _running is not null;

    /// <summary>What to add to <paramref name="model"/> to lay it over <paramref name="reference"/>; null while that is being found out.</summary>
    public Vector3? BestShift(MeshData reference, MeshData model)
    {
        if (!_shifts.TryGetValue((reference, model), out var shift) && !_disposed)
        {
            _shifts[(reference, model)] = null;
            _ = AlignAsync(reference, model);
        }

        return shift;
    }

    /// <summary>
    /// The differences between two models. Until those for exactly these arguments are
    /// there, the ones found before for the same two models, or null.
    /// </summary>
    public DifferenceView? Differences(MeshData before, MeshData after, Vector3 shift, float tolerance)
    {
        var same = _view is { } view && ReferenceEquals(view.Before, before) && ReferenceEquals(view.After, after);
        if (same && _view!.Shift == shift && _view.Tolerance == tolerance)
        {
            Cancel();
            return _view;
        }

        if (_running is not { } running || !running.Is(before, after, shift, tolerance))
        {
            Cancel();
            if (!_disposed)
            {
                _running = new DifferenceJob(before, after, shift, tolerance);
                _ = FindAsync(_running, delay: same);
            }
        }

        // Moved against each other, the old result would be drawn in the wrong place.
        return same && _view!.Shift == shift ? _view : null;
    }

    /// <summary>Stops looking for differences.</summary>
    public void Cancel()
    {
        _running?.Cancellation.Cancel();
        _running = null;
    }

    /// <summary>Forgets everything about models other than these.</summary>
    public void Keep(IReadOnlySet<MeshData> meshes)
    {
        foreach (var (mesh, job) in _surfaces.ToList())
        {
            if (!meshes.Contains(mesh))
            {
                job.Cancellation.Cancel();
                _surfaces.Remove(mesh);
            }
        }

        foreach (var pair in _shifts.Keys.Where(pair => !meshes.Contains(pair.Reference) || !meshes.Contains(pair.Model)).ToList())
        {
            _shifts.Remove(pair);
        }

        if (_running is { } running && (!meshes.Contains(running.Before) || !meshes.Contains(running.After)))
        {
            Cancel();
        }

        if (_view is { } view && (!meshes.Contains(view.Before) || !meshes.Contains(view.After)))
        {
            view.Gpu?.Dispose();
            _view = null;
        }
    }

    public void Dispose()
    {
        if (!_disposed)
        {
            _disposed = true;
            Keep(new HashSet<MeshData>());
        }
    }

    private Task<ComparedSurface> Surface(MeshData mesh)
    {
        if (!_surfaces.TryGetValue(mesh, out var job))
        {
            var cancellation = new CancellationTokenSource();
            _surfaces[mesh] = job = new SurfaceJob(Task.Run(() => ComparedSurface.Of(mesh, cancellation.Token), cancellation.Token), cancellation);
        }

        return job.Task;
    }

    private async Task AlignAsync(MeshData reference, MeshData model)
    {
        try
        {
            // Tight whatever the comparison allows for: it decides between places far apart.
            const float Tolerance = 0.05f;
            var (a, b) = (Surface(reference), Surface(model));
            var (surfaceA, surfaceB) = (await a, await b);
            var (shift, _) = await Task.Run(() => ModelAlignment.BestMatch(surfaceA.Index, surfaceB.Index, Tolerance));
            if (_shifts.ContainsKey((reference, model)))
            {
                _shifts[(reference, model)] = shift;
                Changed?.Invoke(true);
            }
        }
        catch (OperationCanceledException)
        {
            // One of the models is no longer shown.
        }
    }

    private async Task FindAsync(DifferenceJob job, bool delay)
    {
        var token = job.Cancellation.Token;
        try
        {
            if (delay)
            {
                await Task.Delay(Debounce, token);
            }

            var (a, b) = (Surface(job.Before), Surface(job.After));
            var (before, after) = (await a, await b);
            var prepare = _prepare;
            var (result, gpu) = await Task.Run(() =>
            {
                var found = ModelDifferences.Find(before, after, job.Shift, job.Tolerance, token);
                token.ThrowIfCancellationRequested();
                return (found, prepare?.Invoke(before, after, found));
            }, token);

            if (!ReferenceEquals(_running, job))
            {
                gpu?.Dispose();
                return;
            }

            _view?.Gpu?.Dispose();
            _view = new DifferenceView(job.Before, job.After, job.Shift, job.Tolerance, result, gpu);
            Error = null;
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex) when (ReferenceEquals(_running, job))
        {
            // Out of memory, or the graphics card refusing: the comparison fails, not the application.
            Error = ex.Message;
            _view?.Gpu?.Dispose();
            _view = new DifferenceView(job.Before, job.After, job.Shift, job.Tolerance, new ModelDifferences([], 0, DifferencePatches.None, DifferencePatches.None), null);
        }

        _running = null;
        Changed?.Invoke(false);
    }

    private sealed record SurfaceJob(Task<ComparedSurface> Task, CancellationTokenSource Cancellation);

    private sealed record DifferenceJob(MeshData Before, MeshData After, Vector3 Shift, float Tolerance)
    {
        public CancellationTokenSource Cancellation { get; } = new();

        public bool Is(MeshData before, MeshData after, Vector3 shift, float tolerance) =>
            ReferenceEquals(Before, before) && ReferenceEquals(After, after) && Shift == shift && Tolerance == tolerance;
    }
}
