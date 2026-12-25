#Requires -Version 5.1
param(
    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Release",
    [switch]$Synthetic
)

$ErrorActionPreference = "Stop"
$root = Split-Path $PSScriptRoot -Parent
Push-Location $root
try {
    # Device and screen tests require an interactive session. The synthetic suite uses OBS color input.
    foreach ($project in @("tests/Luma.Core.Tests", "tests/Luma.Obs.Tests")) {
        & dotnet test $project -c $Configuration --filter "Category!=DesktopCapture&Category!=LongRunning"
        if ($LASTEXITCODE -ne 0) { throw "$project failed" }
    }
    if ($Synthetic) {
        # Each managed client connects only to the unique pipe of its own staged host.
        if (!(Get-Command ffmpeg.exe -ErrorAction SilentlyContinue) -and !(Test-Path "third_party/ffmpeg/ffmpeg.exe")) {
            throw "Synthetic tests require FFmpeg on PATH or in third_party/ffmpeg."
        }
        $dest = "tests/Luma.Obs.Tests/bin/$Configuration/net8.0-windows10.0.19041.0"
        & ./tools/stage-obs-runtime.ps1 -Dest $dest
        & dotnet test tests/Luma.Obs.Tests -c $Configuration --no-build --settings Luma.long.runsettings --filter "Category=Synthetic"
        if ($LASTEXITCODE -ne 0) { throw "Synthetic recording tests failed" }
    }
}
finally { Pop-Location }
