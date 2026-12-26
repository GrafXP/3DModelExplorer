# Builds the STEP converter (native\stepmesh\stepmesh.cpp) as native\stepmesh\bin\stepmesh.exe.
# The application's build copies it beside ModelExplorer.exe when it is there; without it
# everything works except opening STEP files. Run native\build-occt.ps1 first.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = $PSScriptRoot
$build = Join-Path $root '_build\stepmesh'

cmake -S (Join-Path $root 'stepmesh') -B $build -G 'Visual Studio 17 2022' -A x64 "-DCMAKE_INSTALL_PREFIX=$(Join-Path $root 'stepmesh')" | Out-Null
if ($LASTEXITCODE) { throw 'cmake configure failed' }
cmake --build $build --config Release -- /nologo /v:m
if ($LASTEXITCODE) { throw 'build failed' }
cmake --install $build --config Release | Out-Null
if ($LASTEXITCODE) { throw 'install failed' }
Get-ChildItem (Join-Path $root 'stepmesh\bin') | Select-Object Name, Length
