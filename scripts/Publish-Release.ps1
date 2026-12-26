[CmdletBinding()]
param(
    [Parameter()]
    [ValidatePattern('^\d+\.\d+\.\d+$')]
    [string] $Version = '1.0.0',

    [Parameter()]
    [ValidateSet('win-x64')]
    [string] $Runtime = 'win-x64'
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$repositoryRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$artifactsRoot = [IO.Path]::GetFullPath((Join-Path $repositoryRoot 'artifacts'))
$packageName = "3DModelExplorer-$Version-$Runtime"
$packageDirectory = [IO.Path]::GetFullPath((Join-Path $artifactsRoot $packageName))
$archivePath = [IO.Path]::GetFullPath((Join-Path $artifactsRoot "$packageName.zip"))
$projectPath = Join-Path $repositoryRoot 'src\ModelExplorer.App\ModelExplorer.App.csproj'

# The application builds without the STEP converter; a release does not go out without it.
$converter = Join-Path $repositoryRoot 'native\stepmesh\bin\stepmesh.exe'
if (-not (Test-Path -LiteralPath $converter)) {
    throw 'The STEP converter is not built. Run native\build-occt.ps1 and native\build-stepmesh.ps1 once.'
}

$artifactsPrefix = $artifactsRoot.TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
if (-not $packageDirectory.StartsWith($artifactsPrefix, [StringComparison]::OrdinalIgnoreCase)) {
    throw "Refusing to package outside the artifacts directory: $packageDirectory"
}

New-Item -ItemType Directory -Path $artifactsRoot -Force | Out-Null
if (Test-Path -LiteralPath $packageDirectory) {
    Remove-Item -LiteralPath $packageDirectory -Recurse -Force
}
if (Test-Path -LiteralPath $archivePath) {
    Remove-Item -LiteralPath $archivePath -Force
}

# The Native AOT toolchain finds the MSVC linker through vswhere, which the
# Visual Studio installer puts here but not on PATH.
$installer = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer'
if ((Test-Path $installer) -and ($env:PATH -notlike "*$installer*")) {
    $env:PATH += ";$installer"
}

dotnet publish $projectPath `
    --configuration Release `
    --runtime $Runtime `
    --property:PublishProfile=win-x64 `
    --property:Version=$Version `
    --output $packageDirectory

if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE"
}

# Project-reference PDBs can still be copied even when the application profile
# disables its own symbols. Public release archives do not ship debug symbols.
# What remains is the executable, the native libraries it loads: cimgui,
# cimguizmo and ImGuiImpl (the UI), e_sqlite3 (the index); and stepmesh.exe,
# which converts STEP files.
Get-ChildItem -LiteralPath $packageDirectory -Filter '*.pdb' -File -Recurse |
    Remove-Item -Force

$documents = @(
    'README.md',
    'CHANGELOG.md',
    'LICENSE',
    'AI_ASSISTED_DEVELOPMENT.md',
    'THIRD-PARTY-NOTICES.md'
)

foreach ($document in $documents) {
    Copy-Item -LiteralPath (Join-Path $repositoryRoot $document) -Destination $packageDirectory
}

# stepmesh.exe contains OpenCASCADE, whose license has to go with it.
Copy-Item -LiteralPath (Join-Path $repositoryRoot 'licenses') -Destination $packageDirectory -Recurse

Compress-Archive -LiteralPath $packageDirectory -DestinationPath $archivePath -CompressionLevel Optimal

$archive = Get-Item -LiteralPath $archivePath
Write-Output "Created $($archive.FullName) ($([Math]::Round($archive.Length / 1MB, 1)) MB)"
