using System.Collections.Concurrent;
using System.Text;
using ModelExplorer.Core.Models;
using ModelExplorer.Geometry;
using ModelExplorer.Geometry.Step;

namespace ModelExplorer.Tests;

public class LoadProgressTests
{
    /// <summary>Unlike <see cref="Progress{T}"/>, on the thread that reports and in order.</summary>
    private sealed class Recorder : IProgress<float>
    {
        public ConcurrentQueue<float> Values { get; } = [];

        public void Report(float value) => Values.Enqueue(value);
    }

    private static void AssertRunsTo(Recorder progress, float end)
    {
        Assert.NotEmpty(progress.Values);
        Assert.All(progress.Values, value => Assert.InRange(value, 0, 1));
        Assert.True(progress.Values.Max() >= end, $"got no further than {progress.Values.Max()}");
        Assert.True(progress.Values.Min() < 0.5f, $"began at {progress.Values.Min()}");
    }

    [Fact]
    public void EveryFormatSaysHowFarItIs()
    {
        using var directory = new TempDirectory();
        var registry = GeometryLoaderRegistry.CreateDefault();

        // Large enough each to be read in several goes.
        const int Triangles = 200_000;
        var binary = new byte[84 + (Triangles * 50)];
        BitConverter.TryWriteBytes(binary.AsSpan(80), Triangles);
        var ascii = new StringBuilder("solid x\n");
        var gcode = new StringBuilder("M83\n");
        var vertices = new StringBuilder();
        for (var i = 0; i < 60_000; i++)
        {
            ascii.Append("facet normal 0 0 1\nouter loop\nvertex 0 0 0\nvertex 1 0 0\nvertex 0 1 0\nendloop\nendfacet\n");
            gcode.Append($"G1 X{i % 100} Y{i / 100} E1 ; {new string('x', 40)}\n");
            vertices.Append($"<vertex x=\"{i}\" y=\"0\" z=\"0\"/>");
        }

        var threeMf = ThreeMfFixtures.Package(ThreeMfFixtures.Model(
            $"<object id=\"1\" type=\"model\"><mesh><vertices>{vertices}<vertex x=\"0\" y=\"1\" z=\"0\"/></vertices><triangles><triangle v1=\"0\" v2=\"1\" v3=\"60000\"/></triangles></mesh></object>",
            ThreeMfFixtures.Item(1)));
        foreach (var (name, content) in new[]
        {
            ("binary.stl", binary),
            ("ascii.stl", Encoding.ASCII.GetBytes(ascii.ToString())),
            ("print.gcode", Encoding.ASCII.GetBytes(gcode.ToString())),
            ("package.3mf", threeMf),
        })
        {
            var progress = new Recorder();
            registry.Load(directory.Write(name, content), CancellationToken.None, progress);
            AssertRunsTo(progress, 0.8f);
        }
    }

    [Fact]
    public void WhoeverJoinsAConversionHearsHowFarItAlreadyIs() => UiThread.Run(async () =>
    {
        using var directory = new TempDirectory();
        directory.Write("good.mesh", StepFixtures.MeshFile());
        var go = Path.Combine(directory.Path, "go");
        var converter = directory.Write("converter.cmd", Encoding.ASCII.GetBytes(
            "@echo off\r\necho progress 400\r\necho something else\r\necho progress nonsense\r\n" +
            $":wait\r\nif not exist \"{go}\" (ping -n 2 127.0.0.1 >nul & goto wait)\r\n" +
            $"echo progress 900\r\ncopy /y \"{directory.Path}\\good.mesh\" %2 >nul\r\n"));
        var loader = new StepLoader(converter, new StepMeshCache(Path.Combine(directory.Path, "cache")));
        var path = directory.Write("a.step", "content"u8.ToArray());

        var (first, second) = (new Recorder(), new Recorder());
        var one = Task.Run(() => loader.Load(path, default, first));
        await UiThread.Until(() => first.Values.Contains(0.4f));
        var two = Task.Run(() => loader.Load(path, default, second));
        await UiThread.Until(() => second.Values.Contains(0.4f));
        File.WriteAllText(go, string.Empty);
        await Task.WhenAll(one, two);

        Assert.Equal([0f, 0.4f, 0.9f], first.Values);
        Assert.Equal([0.4f, 0.9f], second.Values);
    });

    [Fact]
    public void AModelsProgressOnlyGoesForwardAndIsAnnouncedOnceItTakesLonger() => UiThread.Run(async () =>
    {
        IProgress<float>? reporter = null;
        using var step = new SemaphoreSlim(0);
        using var cache = new ModelCache((_, token, progress) =>
        {
            reporter = progress;
            step.Wait(token);
            return TestMeshes.Cube(0, 1);
        }, null, 1L << 30, 1);
        var announced = 0;
        cache.Progressed += _ => Interlocked.Increment(ref announced);

        var models = cache.SetWanted(["a.step", "b.step"]);
        await UiThread.Until(() => reporter is not null);
        Assert.Equal(TimeSpan.Zero, models[1].LoadingFor); // waits for its turn

        reporter!.Report(0.3f);
        reporter.Report(0.2f);
        reporter.Report(float.NaN);
        Assert.Equal(0.3f, models[0].Progress);
        if (models[0].LoadingFor < ModelCache.ProgressDelay)
        {
            Assert.Equal(0, announced); // unless the computer was too busy to get here in time
        }

        await UiThread.Until(() => models[0].LoadingFor > ModelCache.ProgressDelay + TimeSpan.FromMilliseconds(50));
        var before = announced;
        reporter.Report(0.4f);
        Assert.Equal(before + 1, announced);
        for (var i = 1; i <= 1000; i++)
        {
            reporter.Report(0.4f + (i / 10_000f)); // far more often than is worth a frame each
        }

        Assert.InRange(announced, before + 1, before + 100);
        reporter.Report(7);
        Assert.Equal(1, models[0].Progress);

        step.Release(2);
        await UiThread.Until(() => models.All(model => model.IsLoaded));
        Assert.Equal(TimeSpan.Zero, models[0].LoadingFor);
    });
}
