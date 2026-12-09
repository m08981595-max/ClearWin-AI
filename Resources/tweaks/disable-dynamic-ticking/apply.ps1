if ($env:CLEARWIN_ALLOW_DEFERRED_VM_TWEAKS -ne 'YES') {
    Write-Warning "BLOCKED (NOT TESTED): disable-dynamic-ticking modifies live BCD boot configuration and is deferred from production execution until verified in an isolated VM."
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
    Save-BcdeditSettingState -TweakName "disable-dynamic-ticking" -SettingName "disabledynamictick"
} else {
    # Applying without a backup leaves undo unable to restore the previous
    # state, so the tweak is refused rather than run blind.
    Write-Error "CRITICAL: TweakBackupEngine not found. Cannot capture the current BCD state, so this tweak could not be undone. Refusing to apply."
    exit 1
}

try {
    bcdedit /set disabledynamictick yes
    if ($LASTEXITCODE -ne 0) { throw "bcdedit returned exit code $LASTEXITCODE" }
    Write-Host "Dynamic Ticking disabled successfully. Pre-tweak BCD state captured."
    Write-Host "NOTE: this takes effect after the next restart."
} catch {
    Write-Error "Failed to apply Dynamic Ticking tweak: $($_.Exception.Message)"
    exit 1
}