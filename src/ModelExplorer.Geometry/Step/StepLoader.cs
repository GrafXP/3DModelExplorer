using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace ModelExplorer.Geometry.Step;

/// <summary>
/// Opens STEP files: exact surfaces, which a CAD kernel has to read and turn into
/// triangles first.
/// </summary>
/// <remarks>
/// <para>That is OpenCASCADE, in a program of its own (stepmesh.exe). It takes from a
/// tenth of a second to half a minute; the result is kept on disk, so the next opening
/// takes milliseconds.</para>
/// <para>Several callers can want the same file at once, typically the thumbnail grid
/// and then the viewer when the tile is clicked. They share one conversion, which is
/// abandoned when the last of them loses interest.</para>
/// </remarks>
public sealed class StepLoader(string converterPath, StepMeshCache cache) : IGeometryLoader
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Conversion> _running = [];

    /// <summary>The converter beside the application, and the cache in the user's profile.</summary>
    public StepLoader()
        : this(Path.Combine(AppContext.BaseDirectory, "stepmesh.exe"), new StepMeshCache(StepMeshCache.DefaultDirectory))
    {
    }

    public IReadOnlyList<string> SupportedExtensions { get; } = [".step", ".stp"];

    public bool IsSlow => true;

    public bool CanLoad(string path)
    {
        var extension = Path.GetExtension(path.AsSpan());
        return extension.Equals(".step", StringComparison.OrdinalIgnoreCase) ||
            extension.Equals(".stp", StringComparison.OrdinalIgnoreCase);
    }

    public MeshData Load(string path, CancellationToken cancellationToken = default)
    {
        var key = StepMeshCache.KeyOf(path, cancellationToken);
        if (cache.TryRead(key, cancellationToken) is { } known)
        {
            return known;
        }

        // Thumbnail workers run below normal priority, and so does what they start.
        var background = Thread.CurrentThread.Priority < ThreadPriority.Normal;
        var conversion = Join(key, path, background);
        try
        {
            conversion.Task.Wait(cancellationToken);
        }
        catch (AggregateException ex)
        {
            // Whatever went wrong, it is this one file that cannot be shown. A new
            // exception for each caller: they are on different threads.
            var cause = ex.InnerException ?? ex;
            throw new GeometryFormatException(cause.Message, cause);
        }
        finally
        {
            Leave(key, conversion);
        }

        return cache.TryRead(key, cancellationToken) ??
            throw new GeometryFormatException($"'{Path.GetFileName(path)}' was converted, but the result could not be read.");
    }

    private Conversion Join(string key, string path, bool background)
    {
        lock (_gate)
        {
            if (!_running.TryGetValue(key, out var conversion))
            {
                conversion = new Conversion { Background = background };
                conversion.Task = Task.Run(() => ConvertAsync(key, path, conversion));
                _running[key] = conversion;
            }
            else if (!background)
            {
                conversion.Hurry();
            }

            conversion.Waiting++;
            return conversion;
        }
    }

    private void Leave(string key, Conversion conversion)
    {
        lock (_gate)
        {
            if (--conversion.Waiting > 0)
            {
                return;
            }

            // Forgotten at once: whoever asks from now on finds the result in the
            // cache, or starts over.
            conversion.Cancellation.Cancel();
            _running.Remove(key);
        }
    }

    private async Task ConvertAsync(string key, string path, Conversion conversion)
    {
        var token = conversion.Cancellation.Token;
        var temporary = cache.TemporaryPath();
        try
        {
            var (code, message) = await RunAsync([path, temporary], conversion, token).ConfigureAwait(false);
            if (code is not (0 or 1))
            {
                // It crashed. OpenCASCADE's own, slower way through the file has a
                // different set of things to stumble over.
                (code, message) = await RunAsync([path, temporary, "--careful"], conversion, token).ConfigureAwait(false);
            }

            if (code != 0)
            {
                throw new GeometryFormatException(code == 1 && message.Length > 0
                    ? message
                    : $"The STEP converter failed on this file (code {code:X8}).");
            }

            cache.Add(key, temporary);
        }
        finally
        {
            StepMeshCache.TryDelete(temporary);
        }
    }

    /// <summary>Runs the converter: its exit code (0: done, 1: failed for the reason in the message, anything else: crashed).</summary>
    private async Task<(int Code, string Message)> RunAsync(string[] arguments, Conversion conversion, CancellationToken token)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo(converterPath, arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                StandardErrorEncoding = Encoding.UTF8,

                // Never written to. It closes when this process ends, however that
                // happens, and the converter ends with it.
                RedirectStandardInput = true,
            },
        };

        try
        {
            process.Start();
        }
        catch (Win32Exception ex)
        {
            throw new GeometryFormatException(File.Exists(converterPath)
                ? $"The STEP converter could not be started: {ex.Message}"
                : "STEP files need the converter stepmesh.exe beside the application, and it is not there.", ex);
        }

        conversion.Started(process);
        try
        {
            var message = await process.StandardError.ReadToEndAsync(token).ConfigureAwait(false);
            await process.WaitForExitAsync(token).ConfigureAwait(false);
            return (process.ExitCode, message.Trim());
        }
        catch (OperationCanceledException)
        {
            process.Kill();
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        finally
        {
            conversion.Ended();
        }
    }

    /// <summary>One conversion and who waits for it. Counted under the loader's lock.</summary>
    private sealed class Conversion
    {
        private readonly Lock _gate = new();
        private Process? _process;

        public Task Task { get; set; } = Task.CompletedTask;

        public int Waiting { get; set; }

        public bool Background { get; set; }

        public CancellationTokenSource Cancellation { get; } = new();

        public void Started(Process process)
        {
            lock (_gate)
            {
                _process = process;
                SetPriority();
            }
        }

        public void Ended()
        {
            lock (_gate)
            {
                _process = null;
            }
        }

        /// <summary>The user is waiting for it now, not just a thumbnail.</summary>
        public void Hurry()
        {
            lock (_gate)
            {
                Background = false;
                SetPriority();
            }
        }

        private void SetPriority()
        {
            try
            {
                _process?.PriorityClass = Background ? ProcessPriorityClass.BelowNormal : ProcessPriorityClass.Normal;
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
            {
                // It has ended already.
            }
        }
    }
}
