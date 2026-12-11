<#
.SYNOPSIS
    Builds the release zips: the CUDA build and the DirectML build, each as a full zip and an app-only zip.

.DESCRIPTION
    Every release ships both builds (attach all four zips):

      CUDA (NVIDIA GPUs, CUDA 12 + cuDNN 9):
        Whales-v<version>-Debug-x64.zip
        Whales-v<version>-app-only-ort<onnxruntime version>.zip
      DirectML (any DirectX 12 GPU):
        Whales-v<version>-DirectML-Debug-x64.zip
        Whales-v<version>-DirectML-app-only-ort<onnxruntime version>.zip

    The app-only zips leave out the ONNX Runtime native files (and DirectML.dll), which are large and only change
    when the ONNX Runtime package does. The in-app updater (from v2.6.3) asks which build to install and downloads
    that build's app-only zip when it is the installed build with the same ONNX Runtime, otherwise its full zip.

    Updaters from v2.5.8 to v2.6.2 only know the CUDA names: they take the app-only zip whose ONNX Runtime version
    matches theirs, else the first full zip in GitHub's list. GitHub lists release files by name (ignoring case),
    so "-app-only-ort" and "-Debug-x64.zip" come before "-DirectML-". Before publishing, check the draft's order:
        gh api repos/DEORA2/Whales-ARDUINO-CUDA--AIMMY-FORK/releases --jq '.[0].assets[].name'
    The CUDA full zip must come before the DirectML full zip.

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File tools\Make-Release.ps1 -OutDir C:\temp\release
.EXAMPLE
    powershell -ExecutionPolicy Bypass -File tools\Make-Release.ps1 -OutDir C:\temp\release -Builds CUDA
#>
param(
    [Parameter(Mandatory)] [string]$OutDir,
    [ValidateSet('CUDA', 'DirectML')] [string[]]$Builds = @('CUDA', 'DirectML')
)
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
$project = Join-Path $repo 'Aimmy2\Aimmy2.csproj'

$version = ([xml](Get-Content $project)).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
if (-not $version) { throw "No <Version> in $project" }
New-Item -ItemType Directory -Force $OutDir | Out-Null
$OutDir = (Resolve-Path $OutDir).Path

function New-ReleaseBuild([string]$build) {
    $prefix = if ($build -eq 'DirectML') { "Whales-v$version-DirectML" } else { "Whales-v$version" }
    $fullName = "$prefix-Debug-x64"
    $fullDir = Join-Path $OutDir $fullName
    if (Test-Path $fullDir) { Remove-Item -Recurse -Force $fullDir }

    # Out-Host: the build's output must not become part of this function's result
    dotnet build $project -c Debug -p:Platform=x64 -p:WhalesBuild=$build --no-incremental -o $fullDir | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "$build build failed" }

    # Not needed by the x64 Windows app: ONNX Runtime for Linux and other CPUs (the DirectML package ships an ARM64
    # one), duplicate ONNX Runtime DLLs the build copies next to the exe, and DirectML's debug layer and symbols
    foreach ($rid in 'linux-x64', 'win-arm64', 'win-x86') {
        Remove-Item -Recurse -Force (Join-Path $fullDir "runtimes\$rid") -ErrorAction SilentlyContinue
    }
    Get-ChildItem $fullDir -Filter 'onnxruntime*.dll' | Remove-Item -Force
    Get-ChildItem $fullDir -Filter 'DirectML.Debug.*' | Remove-Item -Force
    Get-ChildItem $fullDir -Filter 'DirectML.pdb' | Remove-Item -Force

    $built = (Get-Item (Join-Path $fullDir 'WhaleCumOrganizer.dll')).VersionInfo.FileVersion
    if (-not $built.StartsWith($version)) { throw "Built version $built doesn't match project version $version" }

    # The right ONNX Runtime for the build (the updater checks the same files)
    $native = Join-Path $fullDir 'runtimes\win-x64\native'
    $hasCuda = Test-Path (Join-Path $native 'onnxruntime_providers_cuda.dll')
    $hasDml = Test-Path (Join-Path $fullDir 'DirectML.dll')
    if (($build -eq 'CUDA') -ne $hasCuda -or ($build -eq 'DirectML') -ne $hasDml) {
        throw "$fullDir doesn't look like the $build build (CUDA provider: $hasCuda, DirectML.dll: $hasDml)"
    }

    $ortDll = Join-Path $native 'onnxruntime.dll'
    # Four parts at most: the file version ends in a commit hash ("1.23.20250926.7.0b2c4ac") that can start with a digit
    $ort = [regex]::Match((Get-Item $ortDll).VersionInfo.FileVersion, '^\d+(?:\.\d+){0,3}').Value
    if (-not $ort) { throw "Couldn't read the ONNX Runtime version from $ortDll" }

    # App-only: the same files minus the ONNX Runtime native folder and DirectML.dll
    $appName = "$prefix-app-only"
    $appDir = Join-Path $OutDir $appName
    if (Test-Path $appDir) { Remove-Item -Recurse -Force $appDir }
    $directMlDll = Join-Path $fullDir 'DirectML.dll'
    Get-ChildItem $fullDir -Recurse -File |
        Where-Object { -not $_.FullName.StartsWith($native + '\') -and $_.FullName -ne $directMlDll } |
        ForEach-Object {
            $dest = Join-Path $appDir $_.FullName.Substring($fullDir.Length + 1)
            New-Item -ItemType Directory -Force (Split-Path $dest) | Out-Null
            Copy-Item $_.FullName $dest
        }

    $fullZip = Join-Path $OutDir "$fullName.zip"
    $appZip = Join-Path $OutDir "$appName-ort$ort.zip"
    Remove-Item $fullZip, $appZip -ErrorAction SilentlyContinue
    Compress-Archive -Path $fullDir -DestinationPath $fullZip -CompressionLevel Optimal
    Compress-Archive -Path $appDir -DestinationPath $appZip -CompressionLevel Optimal

    [pscustomobject]@{ Build = $build; Ort = $ort; FullZip = $fullZip; AppZip = $appZip }
}

# CUDA last, so the shared obj folder is left restored for the CUDA build used day to day
$results = foreach ($build in ($Builds | Sort-Object { $_ -eq 'CUDA' })) { New-ReleaseBuild $build }

# Updaters up to v2.6.2 pick an app-only zip by ONNX Runtime version alone, so the two builds must not share one
$ortVersions = $results | Group-Object Ort | Where-Object Count -gt 1
if ($ortVersions) {
    Write-Warning ("CUDA and DirectML have the same ONNX Runtime version ($($ortVersions.Name)). Updaters up to v2.6.2 " +
        "would then take whichever app-only zip GitHub lists first; check the draft's file order before publishing.")
}

""
"Whales v$version"
foreach ($r in $results) {
    "{0,-9} ONNX Runtime {1}" -f $r.Build, $r.Ort
    "          {0}  {1:0} MB" -f (Split-Path $r.FullZip -Leaf), ((Get-Item $r.FullZip).Length / 1MB)
    "          {0}  {1:0.0} MB" -f (Split-Path $r.AppZip -Leaf), ((Get-Item $r.AppZip).Length / 1MB)
}
