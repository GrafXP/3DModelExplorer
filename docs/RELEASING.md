# Release process

Releases use semantic versions and ship as a portable Windows x64 ZIP: one native executable, the native libraries it loads, and the STEP converter.

## Prepare

1. Work from a clean, current `main` branch.
2. Update `Version`, `AssemblyVersion`, `FileVersion`, and `InformationalVersion` in `Directory.Build.props`.
3. Move the release notes into a dated section in `CHANGELOG.md`.
4. Run the full test suite.

```powershell
git fetch origin
git switch main
git pull --ff-only
dotnet test ModelExplorer.slnx --configuration Release
```

## Package

The release is compiled ahead of time to native code. Besides the .NET 10 SDK this needs the MSVC linker: Visual Studio or the Build Tools with the "Desktop development with C++" workload.

The STEP converter has to be built first, once per change to `native/`:

```powershell
./native/build-occt.ps1
./native/build-stepmesh.ps1
```

```powershell
./scripts/Publish-Release.ps1 -Version 1.0.0
```

This produces `artifacts/3DModelExplorer-1.0.0-win-x64.zip`. Extract the archive into a temporary folder and launch `ModelExplorer.exe` before publishing it.

## Publish

1. Commit and push the release preparation.
2. Create an annotated `v1.0.0` tag at that commit and push it.
3. Create a GitHub Release from the tag.
4. Use the matching CHANGELOG section as release notes.
5. Attach the generated ZIP as a binary asset, and `native/_src/OCCT-8_0_2.tar.gz` beside it: `stepmesh.exe` contains OpenCASCADE, and the LGPL wants its source offered in the same place.
6. Verify the asset can be downloaded and its SHA-256 hash matches the local artifact.

Do not include local model files, the SQLite index, thumbnail caches, PDB files, or signing credentials in an artifact.
