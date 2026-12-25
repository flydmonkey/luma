#Requires -Version 7.0
# Run only on a disposable Windows runner. Do not replace a user's installation.
param(
    [Parameter(Mandatory)][string]$Setup,
    [Parameter(Mandatory)][string]$PreviousSetup,
    [Parameter(Mandatory)][string]$PublishDir
)
$ErrorActionPreference='Stop'
if ($env:RUNNER_ENVIRONMENT -ne 'github-hosted') { throw 'Requires a fresh hosted Windows runner.' }
if (Get-Process -Name 'Luma','Luma.ObsHost' -ErrorAction SilentlyContinue) { throw 'Luma is running.' }
$key='Software\Microsoft\Windows\CurrentVersion\Uninstall\{B7E2A1C4-9D35-4F68-A1E0-6C8B4D2F0A17}_is1'
if ((Test-Path "HKCU:\$key") -or (Test-Path "HKLM:\$key")) {throw 'Luma already installed'}
$target = Join-Path $env:RUNNER_TEMP ("LumaInstaller-" + [guid]::NewGuid().ToString('N'))
function Invoke-LumaInstaller([string]$File, [string[]]$Options) {
    $proc=Start-Process -FilePath (Resolve-Path -LiteralPath $File).Path -ArgumentList $Options -WindowStyle Hidden -Wait -PassThru
    if ($proc.ExitCode) { throw "$File exited $($proc.ExitCode)" }
}
$quiet=@('/VERYSILENT','/NORESTART','/SUPPRESSMSGBOXES')
$install=$quiet + @('/NOICONS',('/DIR="' + $target + '"'))
Invoke-LumaInstaller $PreviousSetup $install
if (!(Test-Path "$target\Luma.exe")) {throw 'Baseline install failed'}
$baseline = [version](Get-ItemPropertyValue -LiteralPath "HKCU:\$key" -Name DisplayVersion)
$expected = [version](Get-Item -LiteralPath $Setup).VersionInfo.ProductVersion.Trim()
if ($expected -le $baseline) {throw 'Candidate must be newer than baseline'}
# Give the baseline a distinguishable managed file even when both packages share the same binaries.
Set-Content -LiteralPath "$target\ThirdPartyNotices" -Value 'baseline'
Set-Content -LiteralPath "$target\keep.txt" -Value 'keep'
Invoke-LumaInstaller $Setup $install
if ([version](Get-ItemPropertyValue -LiteralPath "HKCU:\$key" -Name DisplayVersion) -ne $expected) {throw 'Upgrade version mismatch'}
foreach ($file in 'Luma.exe','Luma.dll','Luma.ObsHost.exe','obs.dll','ThirdPartyNotices') {
    if ((Get-FileHash "$target\$file").Hash -ne (Get-FileHash "$PublishDir\$file").Hash) {throw "Upgrade mismatch $file"}
}
Invoke-LumaInstaller "$target\unins000.exe" $quiet
if ((Test-Path "$target\Luma.exe") -or (Test-Path "$target\Luma.ObsHost.exe") -or (Test-Path "HKCU:\$key")) {throw 'Uninstall incomplete'}
if ((Get-Content -LiteralPath "$target\keep.txt" -Raw).Trim() -ne 'keep') {throw 'Unrelated file changed'}
