# Third-Party Notices

3D Model Explorer includes or depends on third-party software. Those components remain under their respective licenses.

| Component | License | Project |
|---|---|---|
| .NET runtime and Native AOT | MIT | [dotnet/runtime](https://github.com/dotnet/runtime) |
| Dear ImGui | MIT | [ocornut/imgui](https://github.com/ocornut/imgui) |
| cimgui | MIT | [cimgui/cimgui](https://github.com/cimgui/cimgui) |
| ImGuizmo | MIT | [CedricGuillemet/ImGuizmo](https://github.com/CedricGuillemet/ImGuizmo) |
| Hexa.NET.ImGui, Hexa.NET.ImGui.Backends, Hexa.NET.ImGuizmo and HexaGen.Runtime | MIT | [HexaEngine/Hexa.NET.ImGui](https://github.com/HexaEngine/Hexa.NET.ImGui) |
| Microsoft.Windows.CsWin32 (build time only) | MIT | [microsoft/CsWin32](https://github.com/microsoft/CsWin32) |
| Microsoft.Data.Sqlite and System.IO.Hashing | MIT | [dotnet/efcore](https://github.com/dotnet/efcore) and [dotnet/runtime](https://github.com/dotnet/runtime) |
| SQLite | Public domain | [sqlite.org](https://sqlite.org/copyright.html) |
| SQLitePCLRaw | Apache-2.0 | [ericsink/SQLitePCL.raw](https://github.com/ericsink/SQLitePCL.raw) |
| Open CASCADE Technology 8.0.2 (in `stepmesh.exe`) | LGPL-2.1 with the Open CASCADE exception | [Open-Cascade-SAS/OCCT](https://github.com/Open-Cascade-SAS/OCCT) |
| LibTessDotNet | MIT | [speps/LibTessDotNet](https://github.com/speps/LibTessDotNet) |

## Open CASCADE Technology

The STEP converter, `stepmesh.exe`, makes use of and is linked with Open CASCADE Technology, unmodified, version 8.0.2. It is a separate program: `ModelExplorer.exe` runs it but contains none of the library. Its license texts are in [licenses/OpenCASCADE](licenses/OpenCASCADE).

You may change the library and build the converter with your version. Everything that takes is public: the library's source ([V8_0_2](https://github.com/Open-Cascade-SAS/OCCT/releases/tag/V8_0_2), also attached to each release of this project), the converter's source in `native/stepmesh`, and the scripts that build both, `native/build-occt.ps1` and `native/build-stepmesh.ps1`. Replace `stepmesh.exe` beside `ModelExplorer.exe` with the result.

The release also carries the notices supplied by the .NET SDK and individual dependencies. This summary is provided for convenience and does not replace the license text shipped by each project.
