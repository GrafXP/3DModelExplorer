using ModelExplorer.Geometry;
using ModelExplorer.Core;
using ModelExplorer.Core.Library;

namespace ModelExplorer.Tests;

public class SettingsTests
{
    [Fact]
    public void WhatIsSavedIsLoadedBack()
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "nested", "settings.json");
        var settings = new Settings
        {
            WindowX = -1200,
            WindowWidth = 1600,
            Maximized = true,
            ShowLibrary = false,
            GridView = false,
            ThumbnailSize = 200,
            SyncCameras = false,
            CompareMode = "Overlay",
            Align = "BestMatch",
            RestOpacity = 0,
            ShowNumbers = true,
            Tolerance = 0.25f,
            BuildPlate = "Prusa MINI",
            ModelColor = "Coral",
            AmbientIntensity = 0.7f,
            RotateLight = true,
        };

        settings.Save(path);
        var loaded = Settings.Load(path);

        Assert.Equal(-1200, loaded.WindowX);
        Assert.Equal(1600, loaded.WindowWidth);
        Assert.True(loaded.Maximized);
        Assert.False(loaded.ShowLibrary);
        Assert.False(loaded.GridView);
        Assert.Equal(200, loaded.ThumbnailSize);
        Assert.False(loaded.SyncCameras);
        Assert.Equal("Overlay", loaded.CompareMode);
        Assert.Equal("BestMatch", loaded.Align);
        Assert.Equal(0, loaded.RestOpacity);
        Assert.True(loaded.ShowNumbers);
        Assert.Equal(0.25f, loaded.Tolerance);
        Assert.Equal("Prusa MINI", loaded.BuildPlate);
        Assert.Equal("Coral", loaded.ModelColor);
        Assert.Equal(0.7f, loaded.AmbientIntensity);
        Assert.True(loaded.RotateLight);
    }

    [Fact]
    public void AligningCentresFromBeforeThereWereOtherWaysIsKept()
    {
        using var directory = new TempDirectory();
        Assert.Equal("Centers", Settings.Load(directory.Write("on.json", """{ "AlignCenters": true }"""u8.ToArray())).Align);
        Assert.Equal("AsInFiles", Settings.Load(directory.Write("off.json", """{ "AlignCenters": false }"""u8.ToArray())).Align);
    }

    [Fact]
    public void AMissingOrDamagedFileGivesTheDefaults()
    {
        using var directory = new TempDirectory();
        Assert.True(Settings.Load(Path.Combine(directory.Path, "missing.json")).SyncCameras);

        // What was read before the damage stands; the rest keeps its defaults.
        var damaged = directory.Write("damaged.json", """{ "ThumbnailSize": 96, "GridView": "yes", "SyncCameras": fal""");
        var loaded = Settings.Load(damaged);
        Assert.Equal(96, loaded.ThumbnailSize);
        Assert.True(loaded.GridView);
        Assert.True(loaded.SyncCameras);
    }
}

public class ModelLibraryTests
{
    [Fact]
    public void AnAddedFolderIsScannedSearchedAndFiltered() => UiThread.Run(async () =>
    {
        using var data = new TempDirectory();
        using var models = new TempDirectory();
        IndexingFixtures.CreateSampleTree(models.Path);
        using var library = new ModelLibrary(IndexingFixtures.Extensions, Path.Combine(data.Path, "index.db"));

        await library.InitializeAsync();
        Assert.True(library.IsReady);
        Assert.False(library.HasRoots);

        await library.AddRootsAsync([models.Path]);
        await UiThread.Until(() => library.Models.Count == IndexingFixtures.SampleModelCount);
        Assert.Equal(IndexingFixtures.SampleModelCount, library.TotalModelCount);
        Assert.StartsWith("Indexed 4 files", library.ScanStatus);

        var version = library.ResultsVersion;
        library.SearchText = "pin";
        await UiThread.Until(() => library.ResultsVersion != version);
        Assert.Equal(["pin.stl"], library.Models.Select(m => m.Name));

        // The folder tree is the roots list; a subtree restricts the results.
        library.SearchText = string.Empty;
        var parts = Assert.Single(library.FolderTree).Children.Single(node => node.Name == "parts");
        library.SelectedFolder = parts;
        await UiThread.Until(() => library.Models.Count == 2);
        Assert.Equal(["bracket.stl", "pin.stl"], library.Models.Select(m => m.Name).Order());

        library.ClearFolderFilter();
        await UiThread.Until(() => library.Models.Count == IndexingFixtures.SampleModelCount);
    });

    [Fact]
    public void ReopeningTheIndexShowsTheLibraryWithoutAScan() => UiThread.Run(async () =>
    {
        using var data = new TempDirectory();
        using var models = new TempDirectory();
        IndexingFixtures.CreateSampleTree(models.Path);
        var index = Path.Combine(data.Path, "index.db");
        using (var first = new ModelLibrary(IndexingFixtures.Extensions, index))
        {
            await first.InitializeAsync();
            await first.AddRootsAsync([models.Path]);
        }

        using var second = new ModelLibrary(IndexingFixtures.Extensions, index);
        await second.InitializeAsync();
        await UiThread.Until(() => second.Models.Count == IndexingFixtures.SampleModelCount);
        Assert.Equal(string.Empty, second.ScanStatus);
        Assert.True(Assert.Single(second.FolderTree).IsExpanded);
    });

    [Fact]
    public void FileTypesAreFilteredOneOrSeveralAtATime() => UiThread.Run(async () =>
    {
        using var data = new TempDirectory();
        using var models = new TempDirectory();
        foreach (var name in (string[])["a.stl", "b.stl", "c.3mf", "d.step", "e.STP", "f.gcode"])
        {
            IndexingFixtures.CreateFile(models.Path, name);
        }

        using var library = new ModelLibrary(GeometryLoaderRegistry.CreateDefault().Formats, Path.Combine(data.Path, "index.db"));
        await library.InitializeAsync();
        await library.AddRootsAsync([models.Path]);
        await UiThread.Until(() => library.Models.Count == 6);

        Assert.Equal(["STL", "3MF", "STEP", "G-code"], library.Formats.Select(format => format.Name));
        Assert.Equal([2, 1, 2, 1], library.Formats.Select(library.CountOf));
        var (stl, step) = (library.Formats[0], library.Formats[2]);

        library.PickFormat(step, true);
        await UiThread.Until(() => library.Models.Count == 2);
        Assert.Equal(["d.step", "e.STP"], library.Models.Select(m => m.Name));
        Assert.True(library.IsFormatPicked(step));
        Assert.False(library.IsFormatPicked(stl));

        library.PickFormat(stl, true);
        await UiThread.Until(() => library.Models.Count == 4);

        library.PickFormat(step, false);
        await UiThread.Until(() => library.Models.Count == 2);
        Assert.Equal(["a.stl", "b.stl"], library.Models.Select(m => m.Name));

        library.PickFormat(stl, false);
        await UiThread.Until(() => library.Models.Count == 6);
    });

    [Fact]
    public void AVersionThatOpensMoreFileTypesFindsThemByItself() => UiThread.Run(async () =>
    {
        using var data = new TempDirectory();
        using var models = new TempDirectory();
        IndexingFixtures.CreateSampleTree(models.Path);
        IndexingFixtures.CreateFile(models.Path, "part.step", 500);
        var index = Path.Combine(data.Path, "index.db");
        using (var old = new ModelLibrary(IndexingFixtures.Extensions, index))
        {
            await old.InitializeAsync();
            await old.AddRootsAsync([models.Path]);
            Assert.Equal(IndexingFixtures.SampleModelCount, old.TotalModelCount);
        }

        string[] more = [".step", .. IndexingFixtures.Extensions];
        using (var updated = new ModelLibrary(more, index))
        {
            await updated.InitializeAsync();
            Assert.Equal(IndexingFixtures.SampleModelCount + 1, updated.TotalModelCount);
        }

        // Once is enough.
        IndexingFixtures.CreateFile(models.Path, "later.step", 600);
        using var again = new ModelLibrary(more, index);
        await again.InitializeAsync();
        Assert.Equal(IndexingFixtures.SampleModelCount + 1, again.TotalModelCount);
        Assert.Equal(string.Empty, again.ScanStatus);
    });

    [Fact]
    public void AFolderThatCannotBeReachedKeepsWhatIsKnownAboutIt() => UiThread.Run(async () =>
    {
        using var data = new TempDirectory();
        var index = Path.Combine(data.Path, "index.db");
        using (var models = new TempDirectory())
        {
            IndexingFixtures.CreateSampleTree(models.Path);
            using var old = new ModelLibrary(IndexingFixtures.Extensions, index);
            await old.InitializeAsync();
            await old.AddRootsAsync([models.Path]);
        }

        using var updated = new ModelLibrary([".step", .. IndexingFixtures.Extensions], index);
        await updated.InitializeAsync();
        Assert.Equal(IndexingFixtures.SampleModelCount, updated.TotalModelCount);
    });
}
