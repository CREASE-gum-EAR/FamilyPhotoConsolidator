# Downloads ExifTool and FFmpeg into \tools. Needed once before the first build, and after a version below changes.
# Each archive must have exactly the SHA-256 given here, whichever address it came from.
#
# To update a tool: change its Version, Urls, Archive and Sha256, run this script and then all tests.
param([switch]$Force)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
Add-Type -AssemblyName System.IO.Compression.FileSystem

$root = Split-Path -Parent $PSScriptRoot
$tools = Join-Path $root 'tools'
$downloads = Join-Path $root 'artifacts\downloads'
# Copies of both archives, attached to a release of this repository. FFmpeg's builder removes daily builds after about two weeks.
$mirror = 'https://github.com/CREASE-gum-EAR/FamilyPhotoConsolidator/releases/download/build-tools-1'

$wanted = @(
    @{
        Name = 'ffmpeg'; Version = 'n9.1-34-g0cad0744d7 (LGPL, shared)'
        Archive = 'ffmpeg-n9.1-34-g0cad0744d7-win64-lgpl-shared-9.1.zip'
        Sha256 = '508e7eeb8d723aab0d25f4a21d5c3a72f003acdd14540dcef8a90b4b7b9fa3de'
        Url = 'https://github.com/BtbN/FFmpeg-Builds/releases/download/autobuild-2026-12-10-15-30/ffmpeg-n9.1-34-g0cad0744d7-win64-lgpl-shared-9.1.zip'
    },
    @{
        Name = 'exiftool'; Version = '13.68'
        Archive = 'exiftool-13.68_64.zip'
        Sha256 = '5a8826d52ecbf52147ad97326b00b35e00168b83fa068931f11be3984295b7bf'
        Url = 'https://downloads.sourceforge.net/project/exiftool/exiftool-13.68_64.zip'
    }
)

function Test-Archive($path, $sha) { (Test-Path $path) -and (Get-FileHash $path -Algorithm SHA256).Hash -eq $sha }

function Get-Archive($tool) {
    $file = Join-Path $downloads $tool.Archive
    if (Test-Archive $file $tool.Sha256) { return $file }
    New-Item -ItemType Directory -Force $downloads | Out-Null
    foreach ($url in $tool.Url, "$mirror/$($tool.Archive)") {
        Write-Host "Downloading $url"
        try { Invoke-WebRequest $url -OutFile "$file.part" -UseBasicParsing -UserAgent 'build-script' }
        catch { Write-Host "  not available: $($_.Exception.Message)"; continue }
        if (Test-Archive "$file.part" $tool.Sha256) { Move-Item "$file.part" $file -Force; return $file }
        Write-Host '  refused: this is not the expected file (its SHA-256 differs)'
        Remove-Item "$file.part"
    }
    throw "$($tool.Name) could not be downloaded from any address."
}

foreach ($tool in $wanted) {
    $target = Join-Path $tools $tool.Name
    $stamp = Join-Path $target '.sha256'
    if (-not $Force -and (Test-Path $stamp) -and (Get-Content $stamp) -eq $tool.Sha256) { Write-Host "$($tool.Name) $($tool.Version) is already in place"; continue }

    $archive = Get-Archive $tool
    $temp = Join-Path $root "artifacts\unpack-$($tool.Name)"
    if (Test-Path $temp) { Remove-Item $temp -Recurse -Force }
    [IO.Compression.ZipFile]::ExtractToDirectory($archive, $temp)
    $inner = (Get-ChildItem $temp -Directory | Select-Object -First 1).FullName

    if (Test-Path $target) { Remove-Item $target -Recurse -Force }
    New-Item -ItemType Directory -Force $target | Out-Null
    if ($tool.Name -eq 'ffmpeg') {
        Copy-Item (Join-Path $inner 'bin\*.dll'), (Join-Path $inner 'bin\ffmpeg.exe'), (Join-Path $inner 'bin\ffprobe.exe'), (Join-Path $inner 'LICENSE.txt') $target
    } else {
        Copy-Item (Join-Path $inner '*') $target -Recurse
        # Under its original name ExifTool waits for a key press when it is done.
        Rename-Item -LiteralPath (Join-Path $target 'exiftool(-k).exe') 'exiftool.exe'
    }
    Set-Content $stamp $tool.Sha256 -Encoding ascii
    Remove-Item $temp -Recurse -Force
    Write-Host "$($tool.Name) $($tool.Version) is ready"
}
