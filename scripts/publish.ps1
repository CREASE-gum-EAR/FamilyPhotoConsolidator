# Makes the finished app: tests it, builds it with everything it needs, and packs it into a zip.
# The result is in \artifacts\release. GitHub runs this same script for a release.
#   -SkipTests     for a quick local build
#   -ExpectedTag   stops unless the version in Directory.Build.props belongs to this Git tag
param([switch]$SkipTests, [string]$ExpectedTag)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$release = Join-Path $root 'artifacts\release'
$app = Join-Path $release 'Family Photo Consolidator'

$version = ([xml](Get-Content (Join-Path $root 'Directory.Build.props') -Raw)).SelectSingleNode('//Version').InnerText
if ($ExpectedTag -and $ExpectedTag -ne "v$version") { throw "The tag is $ExpectedTag, but Directory.Build.props says $version. Make them agree." }

$running = Get-Process FamilyPhotoConsolidator -ErrorAction SilentlyContinue | Where-Object { $_.Path -like "$app\*" }
if ($running) { throw 'The app is running from the release folder. Close it first.' }

& (Join-Path $PSScriptRoot 'get-tools.ps1')
& (Join-Path $PSScriptRoot 'build-guide.ps1')

if (-not $SkipTests) {
    dotnet test (Join-Path $root 'FamilyPhotoConsolidator.slnx') -c Release --nologo
    if ($LASTEXITCODE) { throw 'Tests failed, so nothing was published.' }
}

if (Test-Path $release) { Remove-Item $release -Recurse -Force }
dotnet publish (Join-Path $root 'src\App\App.csproj') -c Release -r win-x64 --self-contained -o $app --nologo -v q
if ($LASTEXITCODE) { throw 'The build failed.' }

$zip = Join-Path $release "FamilyPhotoConsolidator-$version-win-x64.zip"
Add-Type -AssemblyName System.IO.Compression.FileSystem
[IO.Compression.ZipFile]::CreateFromDirectory($app, $zip, 'Optimal', $true)
Write-Host "Version $version"
Write-Host "App: $app\FamilyPhotoConsolidator.exe"
Write-Host "Zip: $zip ($([int]((Get-Item $zip).Length / 1MB)) MB)"
