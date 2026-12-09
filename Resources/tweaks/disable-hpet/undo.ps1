$enginePath = Join-Path $PSScriptRoot "..\TweakBackupEngine.ps1"
if (-not (Test-Path $enginePath)) { $enginePath = Join-Path $PSScriptRoot "TweakBackupEngine.ps1" }
if (Test-Path $enginePath) { . $enginePath }

$isAdmin = ([Security.Principal.WindowsPrincipal] [Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) {
    Write-Error "Undo requires Administrator privileges."
    exit 1
}

if (Get-Command "Restore-BcdeditSettingState" -ErrorAction SilentlyContinue) {
    Restore-BcdeditSettingState -TweakName "disable-hpet"
} else {
    # The previous fallback ran `bcdedit /deletevalue useplatformclock` — the
    # exact same command apply uses. If the machine originally HAD the
    # override set, that "undo" silently left it removed. Restoring without
    # the recorded snapshot is not possible, so refuse instead of pretending.
    Write-Error "CRITICAL: TweakBackupEngine not found. The original BCD state was not recorded, so it cannot be restored. Restore it manually with: bcdedit /set useplatformclock <original value>"
    exit 1
}
