#Requires -Version 5.1
param(
    [ValidateSet('Smoke','2h','8h')][string]$Duration = 'Smoke',
    [ValidateSet('Software','AMD','NVIDIA','Intel')][string]$Encoder = 'Software'
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
Push-Location $root
$old = @($env:LUMA_SOAK_SECONDS, $env:LUMA_SOAK_ENCODER, $env:LUMA_SOAK_REPORT)
try {
    if (!(Get-Command ffmpeg.exe -ErrorAction SilentlyContinue) -and !(Test-Path 'third_party/ffmpeg/ffmpeg.exe')) {
        throw "Recording validation requires FFmpeg."
    }
    $dest = Join-Path $root 'tests/Luma.Obs.Tests/bin/Soak'
    $logs = Join-Path $root 'tests/Luma.Obs.Tests/TestResults'
    New-Item -Path $logs -ItemType Directory -Force | Out-Null
    $env:LUMA_SOAK_SECONDS = @{Smoke='15';'2h'='7200';'8h'='28800'}[$Duration]
    $env:LUMA_SOAK_ENCODER = $Encoder
    $env:LUMA_SOAK_REPORT = Join-Path $logs "soak-$Duration-$Encoder-$(Get-Date -Format yyyyMMdd-HHmmss).jsonl"
    Write-Host "Report $env:LUMA_SOAK_REPORT"
    dotnet build tests/Luma.Obs.Tests -c Release -o $dest
    if ($LASTEXITCODE) {throw 'Test build failed'}
    & ./tools/stage-obs-runtime.ps1 -Dest $dest
    dotnet vstest "$dest/Luma.Obs.Tests.dll" --Settings:Luma.long.runsettings --TestCaseFilter:Category=Soak '--Logger:console;verbosity=detailed'
    if ($LASTEXITCODE) {throw 'Soak failed'}
    if (!(Test-Path $env:LUMA_SOAK_REPORT) -or !(Select-String -LiteralPath $env:LUMA_SOAK_REPORT -Pattern '"finished"' -Quiet)) {
        throw 'Missing final measurement'
    }
} finally {
    $env:LUMA_SOAK_SECONDS, $env:LUMA_SOAK_ENCODER, $env:LUMA_SOAK_REPORT = $old
    Pop-Location
}
