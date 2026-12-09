$enginePath = Join-Path $PSScriptRoot "..\TweakBackupEngine.ps1"
if (-not (Test-Path $enginePath)) { $enginePath = Join-Path $PSScriptRoot "TweakBackupEngine.ps1" }
if (Test-Path $enginePath) { . $enginePath }

$isAdmin = ([Security.Principal.WindowsPrincipal] [Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) {
    Write-Error "Undo requires Administrator privileges."
    exit 1
}

if (Get-Command "Restore-NetworkGlobalState" -ErrorAction SilentlyContinue) {
    Restore-NetworkGlobalState -TweakName "optimize-network-settings"
} else {
    # The previous fallback ran `netsh int tcp reset`, which wipes EVERY TCP
    # global parameter to the Windows default — not just the five this tweak
    # touches. A user with their own tuning (common among gamers) would lose
    # all of it, while the recorded backup would have preserved it exactly.
    Write-Error "CRITICAL: TweakBackupEngine not found. The pre-tweak TCP state was not recorded, so it cannot be restored. A full 'netsh int tcp reset' would destroy unrelated custom tuning, so it is not run automatically."
    exit 1
}
