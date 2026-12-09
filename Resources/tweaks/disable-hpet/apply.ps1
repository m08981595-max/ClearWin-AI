if ($env:CLEARWIN_ALLOW_DEFERRED_VM_TWEAKS -ne 'YES') {
    Write-Warning "BLOCKED (NOT TESTED): disable-hpet modifies live BCD boot configuration and is deferred from production execution until verified in an isolated VM."
    exit 3
}

$enginePath = Join-Path $PSScriptRoot "..\TweakBackupEngine.ps1"
if (-not (Test-Path $enginePath)) { $enginePath = Join-Path $PSScriptRoot "TweakBackupEngine.ps1" }
if (Test-Path $enginePath) { . $enginePath }

$isAdmin = ([Security.Principal.WindowsPrincipal] [Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) {
    Write-Error "This tweak requires Administrator privileges."
    exit 1
}

if (Get-Command "Save-BcdeditSettingState" -ErrorAction SilentlyContinue) {
    Save-BcdeditSettingState -TweakName "disable-hpet" -SettingName "useplatformclock"
} else {
    # The original BCD value is the only thing that makes this reversible.
    # Applying without a backup leaves undo unable to restore the previous
    # state, so the tweak is refused rather than run blind.
    Write-Error "CRITICAL: TweakBackupEngine not found. Cannot capture the current BCD state, so this tweak could not be undone. Refusing to apply."
    exit 1
}

try {
    & bcdedit.exe /deletevalue useplatformclock 2>$null
    if ($LASTEXITCODE -ne 0) { throw "bcdedit returned exit code $LASTEXITCODE" }
    Write-Host "Platform clock override removed; Windows selects default clock. Pre-tweak BCD state captured."
    Write-Host "NOTE: this takes effect after the next restart."
} catch {
    Write-Error "Failed to remove the platform clock override: $($_.Exception.Message)"
    exit 1
}
