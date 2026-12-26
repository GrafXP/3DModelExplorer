# Downloads OpenCASCADE and builds the part of it that reads STEP files and tessellates
# them, as static libraries (x64, static CRT). Output: native\occt\{inc,lib}.
# Then native\build-stepmesh.ps1 builds the converter the viewer runs.
#
# Run once; it takes a while (roughly ten minutes on six cores) and about 2 GB of disk.
# Needs the MSVC Build Tools ("Desktop development with C++") and CMake.
[CmdletBinding()]
param(
    # Compilers run at once. Two threads are left for whatever else the computer is doing.
    [int] $Jobs = [Math]::Max(1, [Environment]::ProcessorCount - 2)
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$version = 'V8_0_2'
$sha256 = '4B3ECAA559CD4F772A8A763668CA692BF79A36B05C41E8871139EB8D4625DE9C'
$name = 'OCCT-8_0_2'

$root = $PSScriptRoot
$sources = Join-Path $root '_src'
$source = Join-Path $sources $name
$build = Join-Path $root '_build\occt'
$prefix = Join-Path $root 'occt'
New-Item -ItemType Directory -Force $sources, $build | Out-Null

# ---------------------------------------------------------------- source, checked against its pinned hash
$archive = Join-Path $sources "$name.tar.gz"
if (-not (Test-Path $archive)) {
    $ProgressPreference = 'SilentlyContinue'
    Invoke-WebRequest "https://github.com/Open-Cascade-SAS/OCCT/archive/refs/tags/$version.tar.gz" -OutFile $archive
}
$hash = (Get-FileHash $archive -Algorithm SHA256).Hash
if ($hash -ne $sha256) { throw "$name.tar.gz: SHA256 $hash does not match the pinned $sha256" }
if (-not (Test-Path (Join-Path $source 'CMakeLists.txt'))) {
    # Windows' own tar: the one Git brings along takes C: for a host name. Documentation,
    # samples and tests are most of the files and none of the build.
    & "$env:SystemRoot\System32\tar.exe" -xzf $archive -C $sources `
        --exclude "$name/dox" --exclude "$name/samples" --exclude "$name/tests" --exclude "$name/data"
    if ($LASTEXITCODE) { throw 'unpacking OpenCASCADE failed' }
}

# ---------------------------------------------------------------- configure and build
# Every module off, two toolkits on: CMake adds the ones they depend on. The converter links
# what it uses out of these, so toolkits that come along unused cost build time only.
$modules = 'ApplicationFramework', 'DataExchange', 'Draw', 'FoundationClasses', 'ModelingAlgorithms', 'ModelingData',
    'Visualization', 'DETools' | ForEach-Object { "-DBUILD_MODULE_$_=OFF" }
$off = 'TK', 'FREETYPE', 'FREEIMAGE', 'FFMPEG', 'OPENVR', 'RAPIDJSON', 'DRACO', 'TBB', 'EIGEN', 'OPENGL', 'D3D', 'VTK' |
    ForEach-Object { "-DUSE_$_=OFF" }
cmake -S $source -B $build -G 'Visual Studio 17 2022' -A x64 -Wno-dev `
    -DCMAKE_POLICY_DEFAULT_CMP0091=NEW -DCMAKE_MSVC_RUNTIME_LIBRARY=MultiThreaded `
    -DBUILD_LIBRARY_TYPE=Static '-DBUILD_ADDITIONAL_TOOLKITS=TKDESTEP TKMesh' `
    -DBUILD_DOC_Overview=OFF -DBUILD_INCLUDE_SYMLINK=OFF "-DINSTALL_DIR=$prefix" "-DCMAKE_INSTALL_PREFIX=$prefix" `
    @modules @off
if ($LASTEXITCODE) { throw 'OpenCASCADE: cmake configure failed' }

# One project at a time, its files in parallel: that keeps to the number of compilers asked for.
$env:CL = "/MP$Jobs"
cmake --build $build --config Release -- /nologo /v:m /m:1
if ($LASTEXITCODE) { throw 'OpenCASCADE: build failed' }
cmake --install $build --config Release | Out-Null
if ($LASTEXITCODE) { throw 'OpenCASCADE: install failed' }

Get-ChildItem $prefix -Recurse -Filter 'TK*.lib' | Measure-Object Length -Sum |
    ForEach-Object { "OpenCASCADE: $($_.Count) libraries, $([Math]::Round($_.Sum / 1MB)) MB" }
