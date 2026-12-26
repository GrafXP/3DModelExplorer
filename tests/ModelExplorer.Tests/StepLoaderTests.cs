using System.Numerics;
using System.Text;
using ModelExplorer.Core.Viewing;
using ModelExplorer.Geometry;
using ModelExplorer.Geometry.Step;

namespace ModelExplorer.Tests;

/// <summary>
/// The converter itself is a native program that has to be built first (native\*.ps1).
/// Where it is not, its own tests are skipped; how it is run is tested with a stand-in.
/// </summary>
public class StepLoaderTests
{
    private static readonly string? Converter = FindConverter();

    private static string? FindConverter()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var path = Path.Combine(directory.FullName, "native", "stepmesh", "bin", "stepmesh.exe");
            if (File.Exists(path))
            {
                return path;
            }
        }

        return null;
    }

    /// <summary>Runs with the real converter; without it, there is nothing to test.</summary>
    private sealed class ConverterFactAttribute : FactAttribute
    {
        public ConverterFactAttribute()
        {
            if (Converter is null)
            {
                Skip = "stepmesh.exe is not built (native\\build-occt.ps1, native\\build-stepmesh.ps1)";
            }
        }
    }

    /// <summary>
    /// A batch file in the converter's place. It adds a line to runs.txt each time;
    /// what it does then is up to the test. %2 is where the mesh goes.
    /// </summary>
    private static StepLoader StandIn(TempDirectory directory, string script)
    {
        directory.Write("good.mesh", StepFixtures.MeshFile());
        var path = directory.Write("converter.cmd", Encoding.ASCII.GetBytes(
            $"@echo off\r\necho %4>>\"{directory.Path}\\runs.txt\"\r\n{script}\r\n"));
        return new StepLoader(path, new StepMeshCache(Path.Combine(directory.Path, "cache")));
    }

    private static string[] Runs(TempDirectory directory) => File.ReadAllLines(Path.Combine(directory.Path, "runs.txt"));

    private static string Succeed(TempDirectory directory) => $"copy /y \"{directory.Path}\\good.mesh\" %2 >nul";

    [ConverterFact]
    public void ACylinderComesOutRoundWithItsExactNormals()
    {
        using var directory = new TempDirectory();
        var loader = new StepLoader(Converter!, new StepMeshCache(Path.Combine(directory.Path, "cache")));
        var mesh = loader.Load(directory.Write("cylinder.step", Encoding.ASCII.GetBytes(StepFixtures.Cylinders(10, 20))));

        Assert.True(Vector3.Distance(new(-10, -10, 0), mesh.Bounds.Min) < 0.1f, $"{mesh.Bounds}");
        Assert.True(Vector3.Distance(new(10, 10, 20), mesh.Bounds.Max) < 0.1f, $"{mesh.Bounds}");

        // The volume is only right if every triangle is wound outwards.
        var volume = 0f;
        for (var i = 0; i < mesh.Indices.Length; i += 3)
        {
            var (a, b, c) = (mesh.Indices[i], mesh.Indices[i + 1], mesh.Indices[i + 2]);
            volume += Vector3.Dot(mesh.Positions[a], Vector3.Cross(mesh.Positions[b], mesh.Positions[c])) / 6;
            var facet = Vector3.Cross(mesh.Positions[b] - mesh.Positions[a], mesh.Positions[c] - mesh.Positions[a]);
            Assert.True(Vector3.Dot(facet, mesh.Normals[a]) > 0, "a normal points into the solid");
        }

        Assert.InRange(volume, MathF.PI * 2000 * 0.98f, MathF.PI * 2000);
        for (var i = 0; i < mesh.VertexCount; i++)
        {
            var normal = mesh.Normals[i];
            var position = mesh.Positions[i];
            var expected = MathF.Abs(normal.Z) > 0.5f
                ? new Vector3(0, 0, position.Z > 10 ? 1 : -1)
                : Vector3.Normalize(position with { Z = 0 });
            Assert.True(Vector3.Distance(expected, normal) < 1e-3f, $"at {position}: {normal}, not {expected}");
        }
    }

    [ConverterFact]
    public void SeveralBodiesInMetresAllArriveInMillimetres()
    {
        using var directory = new TempDirectory();
        var loader = new StepLoader(Converter!, new StepMeshCache(Path.Combine(directory.Path, "cache")));
        var mesh = loader.Load(directory.Write("täst bodies.stp",
            Encoding.ASCII.GetBytes(StepFixtures.Cylinders(0.01, 0.02, count: 8, spacing: 0.05, unit: "SI_UNIT($,.METRE.)"))));

        Assert.True(Vector3.Distance(new(370, 20, 20), mesh.Bounds.Size) < 0.2f, $"{mesh.Bounds.Size}");
    }

    [ConverterFact]
    public void AConvertedCylinderCanBeCutAndCapped()
    {
        using var directory = new TempDirectory();
        var loader = new StepLoader(Converter!, new StepMeshCache(Path.Combine(directory.Path, "cache")));
        var mesh = loader.Load(directory.Write("cylinder.step", Encoding.ASCII.GetBytes(StepFixtures.Cylinders(10, 20))));

        // Faces are tessellated one by one; only if they share their edges' points do they close.
        var cut = MeshPlaneCutter.CutAndCap(mesh, CutPlaneSettings.Default.For(mesh.Bounds));
        Assert.Equal(1, cut.ClosedContourCount);
        Assert.Equal(0, cut.OpenContourCount);
    }

    [ConverterFact]
    public void AFileThatIsNotStepIsAFormatError()
    {
        using var directory = new TempDirectory();
        var loader = new StepLoader(Converter!, new StepMeshCache(Path.Combine(directory.Path, "cache")));
        Assert.Throws<GeometryFormatException>(() => loader.Load(directory.Write("text.step", "this is not a model"u8.ToArray())));
        Assert.Empty(Directory.GetFiles(Path.Combine(directory.Path, "cache")));
    }

    [Fact]
    public void ASecondOpeningComesFromTheCacheWhateverTheFileIsCalled()
    {
        using var directory = new TempDirectory();
        var loader = StandIn(directory, Succeed(directory));

        Assert.Equal(1, loader.Load(directory.Write("a.step", "content"u8.ToArray())).TriangleCount);
        Assert.Equal(1, loader.Load(directory.Write("copy.stp", "content"u8.ToArray())).TriangleCount);
        Assert.Single(Runs(directory));

        loader.Load(directory.Write("a.step", "changed"u8.ToArray()));
        Assert.Equal(2, Runs(directory).Length);
    }

    [Fact]
    public void ACrashIsTriedAgainTheCarefulWay()
    {
        using var directory = new TempDirectory();
        var loader = StandIn(directory, $"if not \"%4\"==\"--careful\" exit 5\r\n{Succeed(directory)}");

        Assert.Equal(1, loader.Load(directory.Write("a.step", "content"u8.ToArray())).TriangleCount);
        Assert.Equal(2, Runs(directory).Length);
    }

    [Theory]
    [InlineData("echo The file is damaged.>&2\r\nexit 1", "The file is damaged.", 1)]
    [InlineData("exit 5", "00000005", 2)]
    public void AFailureSaysWhy(string script, string message, int runs)
    {
        using var directory = new TempDirectory();
        var loader = StandIn(directory, script);

        var error = Assert.Throws<GeometryFormatException>(() => loader.Load(directory.Write("a.step", "content"u8.ToArray())));
        Assert.Contains(message, error.Message);
        Assert.Equal(runs, Runs(directory).Length);
    }

    [Fact]
    public void WithoutTheConverterTheMessageNamesIt()
    {
        using var directory = new TempDirectory();
        var loader = new StepLoader(Path.Combine(directory.Path, "stepmesh.exe"), new StepMeshCache(Path.Combine(directory.Path, "cache")));
        var error = Assert.Throws<GeometryFormatException>(() => loader.Load(directory.Write("a.step", "content"u8.ToArray())));
        Assert.Contains("stepmesh.exe", error.Message);
    }

    [Fact]
    public async Task CallersWantingTheSameFileShareOneConversion()
    {
        using var directory = new TempDirectory();
        var loader = StandIn(directory, $"ping -n 2 127.0.0.1 >nul\r\n{Succeed(directory)}");
        var path = directory.Write("a.step", "content"u8.ToArray());
        using var impatient = new CancellationTokenSource();

        var patient = Task.Run(() => loader.Load(path));
        var other = Task.Run(() => loader.Load(path, impatient.Token));
        var runs = Path.Combine(directory.Path, "runs.txt");
        Assert.True(SpinWait.SpinUntil(() => File.Exists(runs), TimeSpan.FromSeconds(10)));
        await impatient.CancelAsync();

        // One gives up; the other still gets its model, from the same run.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => other);
        Assert.Equal(1, (await patient).TriangleCount);
        Assert.Single(Runs(directory));
    }

    [Fact]
    public async Task GivingUpEndsTheConverterAndLeavesNothingBehind()
    {
        using var directory = new TempDirectory();
        var loader = StandIn(directory, "ping -n 30 127.0.0.1 >nul");
        var path = directory.Write("a.step", "content"u8.ToArray());
        using var cancellation = new CancellationTokenSource();

        var load = Task.Run(() => loader.Load(path, cancellation.Token));
        Assert.True(SpinWait.SpinUntil(() => File.Exists(Path.Combine(directory.Path, "runs.txt")), TimeSpan.FromSeconds(10)));
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => load.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.True(SpinWait.SpinUntil(() => Directory.GetFiles(Path.Combine(directory.Path, "cache")).Length == 0, TimeSpan.FromSeconds(10)));
    }
}

public class StepMeshCacheTests
{
    [Fact]
    public void AMeshFileIsReadBackWithItsNormals()
    {
        using var directory = new TempDirectory();
        var mesh = StepMeshFile.Read(directory.Write("a.mesh", StepFixtures.MeshFile()));

        Assert.Equal([new(0, 0, 0), new(10, 0, 0), new(0, 10, 0)], mesh.Positions);
        Assert.Equal([0, 1, 2], mesh.Indices);
        Assert.Equal(new Vector3(10, 10, 0), mesh.Bounds.Max);
        Assert.True(Vector3.Distance(Vector3.UnitZ, mesh.Normals[0]) < 1e-4f);
        Assert.True(Vector3.Distance(Vector3.UnitX, mesh.Normals[1]) < 1e-4f);
        Assert.True(Vector3.Distance(-Vector3.UnitZ, mesh.Normals[2]) < 1e-4f);
    }

    [Fact]
    public void ADamagedFileIsRefusedAndForgotten()
    {
        using var directory = new TempDirectory();
        var good = StepFixtures.MeshFile();
        var wrongIndex = good.ToArray();
        wrongIndex[^1] = 0x7F;
        Assert.Throws<InvalidDataException>(() => StepMeshFile.Read(directory.Write("short.mesh", good[..^4])));
        Assert.Throws<InvalidDataException>(() => StepMeshFile.Read(directory.Write("tiny.mesh", good[..10])));
        Assert.Throws<InvalidDataException>(() => StepMeshFile.Read(directory.Write("index.mesh", wrongIndex)));

        var cache = new StepMeshCache(directory.Path);
        var stored = directory.Write("key.mesh", wrongIndex);
        Assert.Null(cache.TryRead("key", CancellationToken.None));
        Assert.False(File.Exists(stored));
    }

    [Fact]
    public void WhenItIsFullTheLeastRecentlyUsedGoFirst()
    {
        using var directory = new TempDirectory();
        var size = StepFixtures.MeshFile().Length;
        var cache = new StepMeshCache(Path.Combine(directory.Path, "cache"), size * 5);
        for (var i = 0; i < 5; i++)
        {
            Add(cache, $"{i}");
            File.SetLastWriteTimeUtc(Path.Combine(cache.Directory, $"{i}.mesh"), DateTime.UtcNow.AddHours(i - 10));
        }

        Assert.NotNull(cache.TryRead("0", CancellationToken.None)); // now the most recently used
        Add(cache, "5");

        // Over the limit by one, and a fifth of it is freed: two of six go.
        Assert.Equal(["0", "3", "4", "5"], Directory.GetFiles(cache.Directory).Select(Path.GetFileNameWithoutExtension).Order());
        Assert.Equal(4, cache.Clear());
    }

    private static void Add(StepMeshCache cache, string key)
    {
        var temporary = cache.TemporaryPath();
        File.WriteAllBytes(temporary, StepFixtures.MeshFile());
        cache.Add(key, temporary);
    }
}
