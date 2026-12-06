# Builds the TV package and copies it to dist/tizen/Vibelight.tpk.
# The Tizen.NET SDK comes from NuGet, so neither Tizen Studio nor the Tizen CLI is needed; Apps2Samsung signs the
# package again for each TV when it installs it.
[CmdletBinding()]
param(
    [string]$Configuration = 'Release',
    [string]$DistributionDirectory
)

$ErrorActionPreference = 'Stop'

$repositoryRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
if ([string]::IsNullOrWhiteSpace($DistributionDirectory)) {
    $DistributionDirectory = Join-Path $repositoryRoot 'dist'
}
$DistributionDirectory = [System.IO.Path]::GetFullPath($DistributionDirectory)

$projectDirectory = Join-Path $repositoryRoot 'Moonlight.Tpk'
[xml]$manifest = Get-Content -LiteralPath (Join-Path $projectDirectory 'tizen-manifest.xml') -Raw
$package = $manifest.manifest.package
$version = $manifest.manifest.version

& dotnet build (Join-Path $projectDirectory 'Moonlight.Tpk.csproj') -c $Configuration --nologo
if ($LASTEXITCODE -ne 0) {
    throw "dotnet build failed with exit code $LASTEXITCODE."
}

$built = Join-Path $projectDirectory "bin\$Configuration\net6.0\$package-$version.tpk"
if (-not (Test-Path -LiteralPath $built -PathType Leaf)) {
    throw "The package was not built: $built"
}

$target = Join-Path $DistributionDirectory 'tizen'
New-Item -ItemType Directory -Force -Path $target | Out-Null
$output = Join-Path $target 'Vibelight.tpk'
Copy-Item -LiteralPath $built -Destination $output -Force
Write-Host "Vibelight ${version}: $output"
