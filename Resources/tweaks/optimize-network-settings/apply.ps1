if ($env:CLEARWIN_ALLOW_DEFERRED_VM_TWEAKS -ne 'YES') {
    Write-Warning "BLOCKED (NOT TESTED): optimize-network-settings modifies global TCP/IP stack parameters and is deferred from production execution until verified in an isolated VM."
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

if (Get-Command "Save-NetworkGlobalState" -ErrorAction SilentlyContinue) {
    Save-NetworkGlobalState -TweakName "optimize-network-settings"
} else {
    # Applying without a backup leaves undo unable to restore the previous
    # TCP stack, so the tweak is refused rather than run blind.
    Write-Error "CRITICAL: TweakBackupEngine not found. Cannot capture the current TCP global state, so this tweak could not be undone. Refusing to apply."
    exit 1
}

Write-Host "Applying low-latency TCP network tweaks..."
netsh int tcp set global rss=enabled 2>$null
netsh int tcp set global ecncapability=enabled 2>$null
netsh int tcp set global timestamps=disabled 2>$null
netsh int tcp set global initialRto=2000 2>$null
netsh int tcp set global autotuninglevel=normal 2>$null
Write-Host "Network optimization applied. Pre-tweak TCP stack parameters captured."
