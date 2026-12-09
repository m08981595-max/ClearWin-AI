$enginePath = Join-Path $PSScriptRoot "..\TweakBackupEngine.ps1"
if (-not (Test-Path $enginePath)) { $enginePath = Join-Path $PSScriptRoot "TweakBackupEngine.ps1" }
if (Test-Path $enginePath) { . $enginePath }

$isAdmin = ([Security.Principal.WindowsPrincipal] [Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) {
    Write-Error "Undo requires Administrator privileges."
    exit 1
}

if (Get-Command "Restore-BcdeditSettingState" -ErrorAction SilentlyContinue) {
    Restore-BcdeditSettingState -TweakName "disable-dynamic-ticking"
} else {
    # The previous fallback ran `bcdedit /set disabledynamictick no`, which is
    # not the pre-tweak state: if the setting did not exist before, "no" is a
    # different configuration from "absent". Restoring without the recorded
    # snapshot is not possible, so refuse instead of guessing.
    Write-Error "CRITICAL: TweakBackupEngine not found. The original BCD state was not recorded, so it cannot be restored. Restore it manually with: bcdedit /deletevalue disabledynamictick"
    exit 1
}
