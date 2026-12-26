# 3D Model Explorer

A fast, local-first Windows application for indexing, searching, previewing, and inspecting STL, 3MF, STEP and G-code files.

> **AI-assisted development:** 3D Model Explorer was developed with substantial assistance from generative-AI coding tools. A human maintainer directed the work, reviewed the results, and owns the release decisions. See [AI-Assisted Development](AI_ASSISTED_DEVELOPMENT.md) for the full disclosure.

## Download

Download the latest `3DModelExplorer-*-win-x64.zip` from [GitHub Releases](https://github.com/GrafXP/3DModelExplorer/releases/latest).

1. Extract the entire ZIP into a folder.
2. Run `ModelExplorer.exe`.
3. Add one or more folders containing STL, 3MF, STEP or G-code files.

The release is a native executable with four small native libraries and the STEP converter beside it; no .NET installation is required. The executable is not currently code-signed; Windows SmartScreen may show an unrecognized-app warning on first launch.

## Requirements

- Windows 10 or Windows 11, x64
- A DirectX 11-capable graphics adapter (without one, Windows' software rasterizer is used, slowly)
- Enough memory for the models being viewed; very large meshes are loaded into memory

## Features

- Opens in a fraction of a second: a native executable with a Direct3D 11 and Dear ImGui interface, drawing only when something changes
- Fast recursive indexing of local folders and network shares
- Binary and ASCII STL support
- 3MF support, including build transforms, components, and unit conversion
- STEP support (`.step`, `.stp`) through OpenCASCADE, with smooth, exact surface normals; each file is converted once and then opens at once
- G-code preview (`.gcode`, `.gco`): every printed line in the colour of its type, with a layer slider, for files from PrusaSlicer, OrcaSlicer, Bambu Studio, Cura, Simplify3D and others
- Instant in-memory search with folder, file type, size, and sorting controls; file types can be combined
- Thumbnail grid and details list that draw only what is in view, with a persistent thumbnail cache
- Every selected model is shown at once, arranged automatically — no layout to pick
- Recently viewed models stay in memory and the next model in the list is loaded ahead, so stepping through a library is instant
- Linked rotation, pan, zoom and picked pivots across all panes, with optional bounding-box centre alignment
- Overlay mode: all selected models in one pane, each in its own colour, with per-model opacity
- Differences mode: only what was added (green) or removed (red) between two versions, exact to the pixel, with a list of changes to jump through
- Swipe and Blink: two versions in the same place, with a line to drag between them or one after the other
- Compare with the previous version by one key, found by its name (`Part v7` and `Part v6`)
- Size, volume, surface, and for prints plastic, weight and layers side by side, with the difference
- Model dimensions, a toggleable bounding box, and printer build-plate presets with a fit check
- One freely rotatable cutting plane, shared by all panes, that creates a real capped surface for closed meshes
- Configurable ambient, main, fill, and rim lighting with an animated rotating light
- Smooth, matte, flat, edge-overlay, and wireframe shading modes, and several model colours
- Dockable panels; window, panels and view settings are remembered
- Drag-and-drop, Open in Explorer, and Copy path workflows

All model parsing, indexing, thumbnails, and search data stay on the local computer. The index, thumbnail cache, settings and panel layout are stored under `%LOCALAPPDATA%\ModelExplorer`.

## Controls

| Action | Control |
|---|---|
| Show a model | Click it in the Models panel |
| Show several models side by side | Ctrl+click or Shift+click; Ctrl+A selects every model in the list |
| Step through the models | Arrow keys, Home, End (Shift extends the selection) |
| Orbit | Left drag |
| Pan | Middle drag or Shift + left drag |
| Zoom at the cursor | Mouse wheel or Ctrl + left drag |
| Set orbit pivot | Right-click a model surface |
| Clear orbit pivot | Right-click empty space |
| Fit | `F`, or double-click a pane |
| Look along an axis | Click an end of the axis triad in a pane's corner |
| Make a pane the active one | Click it, or `1`–`9` |
| Overlay / differences / swipe | `O` / `D` / `S` (press again for side by side) |
| Blink: the next model in the same place | `Space` |
| Compare with the previous version | `V` (again: one version further back) |
| Next / previous difference | `N` / `Shift+N` |
| Swap before and after | `X` |
| Numbers side by side | `M` |
| Toggle bounding box, build plate, cutting plane | `B`, `P`, `C` |
| Lighting and appearance | `A` |
| G-code layers and line types | `G` |
| One layer down / up | `,` / `.` (with Shift: ten) |
| Keep the view when models change | `L` |
| Hide or show the panels | `Tab` |
| Open models directly | `Ctrl+O`, or drop files on the window (with Ctrl: add them) |
| Copy path, show in Explorer | `Ctrl+C`, `Ctrl+E` (the active model) |
| Fullscreen | `F11` |
| All keys | `F1` |

## Viewing and comparing models

Whatever is selected in the Models panel is shown. One selected model fills the view. Two or more get a pane each, arranged in the grid that shows them largest: two models side by side in a wide window, four in a 2 × 2 grid, up to sixteen at once. Files opened with `Ctrl+O`, dropped on the window, or named on the command line are shown the same way; dropping a folder adds it to the library.

While the next model loads, the previous one stays on screen, so stepping through a library with the arrow keys never shows an empty view. A load that takes longer shows a progress bar. The models just before and after the selected one are loaded ahead in the background.

**Linked** cameras turn, pan and zoom every pane together, at a common scale, so the same side of each model is always compared. Uncheck it to navigate the panes independently. **Align** says where models are drawn: *as in the files*, with the *centers* of their bounding boxes on top of each other, or by *best match*, which moves each model to where most of its surface lies on the first one's. Best match is the one for versions of a part, whose exports often do not share an origin. Models are moved only, never turned or scaled. **Keep view** keeps the camera when the selection changes instead of framing the new models, unless nothing of them would be in sight. When models opened together finish loading one after the other, the later ones are taken into the view as they arrive; once you have moved the view yourself, only if they could not be seen at all.

**Overlay** draws every shown model in one pane, each in its own colour, see-through. The opacity sliders in the toolbar reveal overlaps and differences; the blending is order-independent, so no model hides another by being drawn last.

**Differences** shows two models in one pane and of them only what one has and the other does not: added material in green, removed material in red, the unchanged rest as a faint ghost. The *Rest* slider all the way to the left leaves nothing but the differences. What is closer together than the tolerance (default **0.1 mm**) counts as the same, however the two files divide it into triangles; every pixel is measured, so a small hole in a large face shows with its true outline.

The **Changes** window lists the differences, largest first, with their size, how far the surfaces are apart at most, and roughly how much material each one is. Clicking one, or `N`, flies to it. Added and removed need closed models; of open surfaces, what only the first has counts as removed and what only the second has as added. A change that is smaller than about half a percent of the model and has no triangles of its own can be missing from the list.

**Swipe** shows one model left and the other right of a line that can be dragged. **Blink** shows one model after the other in the same place, by key or by itself. Both work with prints too, which have no surface to take differences of.

`V` compares the model with its **previous version**: the file in the library with the same name and the next lower number, as in `Main Plate v38.stl` and `Main Plate v36.stl`. With more than two models selected, the toolbar chooses the two to compare.

The **cutting plane** applies to every pane, placed relative to each model's own centre, so it takes the same section through every variant being compared. Models that share a pane are cut by one plane. Turn it with the rings of the handle in the active pane and move it with its arrow, or use the Cut plane window's axis buttons and offset slider. While the plane moves, the GPU shows a preview; once it is still, each model is replaced by a real capped mesh.

## G-code

A print is shown as the lines the printer lays down, coloured by what the slicer says they are for: walls, infill, support and so on. The **Layers** window steps through it with a slider, shows a single layer, and hides line types. The slider sets a height, not a layer number, so two prints sliced differently are always shown up to the same point.

Layers, line types and widths come from the slicer's comments. Where they are missing, layers follow from the height of the moves and widths from the amount of filament. The dimensions are those of the printed object, without skirt, prime tower and purge lines; the build plate is drawn where the printer has it. A program that extrudes nothing, for a laser or a plotter, shows its working moves.

The cutting plane works on prints too and shows their inside. Differences need surfaces, which G-code does not have; use Swipe, Blink and the numbers for prints.

## STEP

STEP files hold exact surfaces, which have to be turned into triangles before they can be drawn. A separate program, `stepmesh.exe`, does that with [OpenCASCADE](https://github.com/Open-Cascade-SAS/OCCT) the first time a file is opened: most parts take around a second, large assemblies up to half a minute. The result is kept under `%LOCALAPPDATA%\ModelExplorer\meshes` (at most 1 GB, the least recently used go first), so the next opening takes milliseconds. *File > Clear thumbnails and converted STEP files* empties it.

The triangles stay within 0.02 % of the model's size of the exact surface. Units are converted to millimetres. Colours and part names are not read.

## Known limitations

- Windows x64 only; there are no macOS or Linux builds.
- Other CAD formats, such as IGES, are not supported. A STEP assembly whose parts are in files of their own shows nothing; open the parts.
- Binary G-code (`.bgcode`) and the G-code inside sliced 3MF files (`.gcode.3mf`) are not read.
- Folder changes require a manual rescan; live filesystem watching is not implemented yet.
- Cutting an open or non-manifold mesh may leave uncapped contours. The pane reports when this happens.
- The release is portable and unsigned; there is no installer or automatic updater.

## Building from source

Install the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) on Windows, then run:

```powershell
dotnet restore ModelExplorer.slnx
dotnet build ModelExplorer.slnx
dotnet test ModelExplorer.slnx
dotnet run --project src/ModelExplorer.App
```

The compiled shaders are checked in (`src/ModelExplorer.App/Render/Shaders.g.cs`). When the Windows SDK is installed, the build compiles them again whenever a file in `src/ModelExplorer.App/Shaders` changes.

### The STEP converter

`stepmesh.exe` is a small C++ program around OpenCASCADE. Everything else builds and runs without it; STEP files then report that it is missing. To build it, install the Visual Studio 2022 Build Tools with "Desktop development with C++" and CMake, then run once:

```powershell
./native/build-occt.ps1       # downloads and compiles OpenCASCADE: ten to twenty minutes, 2 GB
./native/build-stepmesh.ps1   # a few seconds
```

The next build of the application copies it to where it belongs.

### Release

The release is compiled ahead of time to native code, which additionally needs the MSVC linker (Visual Studio or Build Tools with "Desktop development with C++"). To create the same ZIP used for GitHub Releases:

```powershell
./scripts/Publish-Release.ps1 -Version 1.0.0
```

The artifact is written to `artifacts/`.

## Contributing and security

Contributions are welcome. Read [CONTRIBUTING.md](CONTRIBUTING.md) and the [Code of Conduct](CODE_OF_CONDUCT.md) before opening a pull request. Please report security problems according to [SECURITY.md](SECURITY.md), not in a public issue.

## License and acknowledgements

3D Model Explorer is available under the [MIT License](LICENSE). Third-party components retain their own licenses; see [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
