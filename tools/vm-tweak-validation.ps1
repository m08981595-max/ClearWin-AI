<#
    ClearWin — VM validation harness for the four locked tweaks.

    Run this INSIDE an isolated Windows VM (Windows Sandbox, Hyper-V, or
    VMware/VirtualBox). It must not be run on the production machine: two of
    the four tweaks change BCD boot data, and a bad value there can stop a
    machine from booting.

    What it does, per tweak:
      1. Captures the exact pre-state (BCD / TCP global / service start types).
      2. Applies the tweak with the VM-only opt-in variable set.
      3. Captures the post-state and reports every field that changed.
      4. Runs undo.ps1.
      5. Captures the post-undo state and asserts it is IDENTICAL to step 1.

    A tweak only passes if the post-undo state matches the pre-state exactly.
    "Undo ran without error" is not a pass.

    Usage (elevated PowerShell inside the VM):
      .\tools\vm-tweak-validation.ps1 -TweaksRoot C:\path\to\Resources\tweaks
      .\tools\vm-tweak-validation.ps1 -TweaksRoot ... -Tweak disable-hpet
#>

[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$TweaksRoot,

    [string]$Tweak = "",

    [string]$ReportPath = "vm-tweak-validation-report.json"
)

$ErrorActionPreference = 'Continue'
$script:Results = @()

$isAdmin = ([Security.Principal.WindowsPrincipal] [Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) {
    Write-Error "This harness must run elevated."
    exit 1
}

$all = @('disable-hpet', 'disable-dynamic-ticking', 'optimize-network-settings', 'set-services-to-manual')
$targets = if ($Tweak) { @($Tweak) } else { $all }

# ---------------------------------------------------------------- state capture

function Get-BcdState {
    $out = & bcdedit.exe /enum '{current}' 2>&1 | Out-String
    $keys = @('useplatformclock', 'disabledynamictick')
    $state = @{}
    foreach ($k in $keys) {
        $m = [regex]::Match($out, "(?im)^\s*$k\s+(.+)$")
        $state[$k] = if ($m.Success) { $m.Groups[1].Value.Trim() } else { '<absent>' }
    }
    return $state
}

function Get-TcpState {
    $out = & netsh int tcp show global 2>&1 | Out-String
    $state = @{}
    foreach ($line in ($out -split "`r?`n")) {
        if ($line -match '^\s*([^:]+?)\s*:\s*(.+)$') {
            $state[$matches[1].Trim()] = $matches[2].Trim()
        }
    }
    return $state
}

function Get-ServiceState([string[]]$names) {
    $state = @{}
    foreach ($n in $names) {
        $svc = Get-Service -Name $n -ErrorAction SilentlyContinue
        if ($svc) {
            $state[$n] = [string]$svc.StartType
        } else {
            $state[$n] = '<absent>'
        }
    }
    return $state
}

function Get-StateFor([string]$tweak) {
    switch ($tweak) {
        'disable-hpet'             { return Get-BcdState }
        'disable-dynamic-ticking'  { return Get-BcdState }
        'optimize-network-settings' { return Get-TcpState }
        'set-services-to-manual' {
            $names = @('DiagTrack','dmwappushservice','WerSvc','RemoteRegistry','RetailDemo',
                       'MapsBroker','SharedAccess','Fax','XblAuthManager','XblGameSave',
                       'XboxNetApiSvc','AJRouter','AssignedAccessManagerSvc','shpamsvc')
            return Get-ServiceState $names
        }
        default { throw "Unknown tweak '$tweak'" }
    }
}

function Compare-State($before, $after) {
    $diff = @()
    foreach ($k in $before.Keys) {
        $b = [string]$before[$k]
        $a = if ($after.ContainsKey($k)) { [string]$after[$k] } else { '<missing>' }
        if ($b -ne $a) { $diff += "$k : '$b' -> '$a'" }
    }
    foreach ($k in $after.Keys) {
        if (-not $before.ContainsKey($k)) { $diff += "$k : '<absent>' -> '$($after[$k])'" }
    }
    return $diff
}

# ---------------------------------------------------------------- validation

foreach ($t in $targets) {
    Write-Host ""
    Write-Host "=========================================================="
    Write-Host "  $t"
    Write-Host "=========================================================="

    $dir = Join-Path $TweaksRoot $t
    $apply = Join-Path $dir 'apply.ps1'
    $undo = Join-Path $dir 'undo.ps1'

    if (-not (Test-Path $apply) -or -not (Test-Path $undo)) {
        Write-Error "Missing apply.ps1 or undo.ps1 in $dir"
        $script:Results += [pscustomobject]@{ Tweak = $t; Verdict = 'ERROR'; Detail = 'scripts missing' }
        continue
    }

    $rec = [ordered]@{ Tweak = $t }

    # 1. pre-state
    $pre = Get-StateFor $t
    $rec.PreState = $pre

    # 2. apply, with the VM-only opt-in
    $env:CLEARWIN_ALLOW_DEFERRED_VM_TWEAKS = 'YES'
    Write-Host "-- applying --"
    $applyOut = & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $apply 2>&1 | Out-String
    $applyExit = $LASTEXITCODE
    Write-Host $applyOut
    $rec.ApplyExit = $applyExit
    $rec.ApplyOutput = $applyOut

    # 3. post-state
    $post = Get-StateFor $t
    $rec.PostState = $post
    $rec.Changed = Compare-State $pre $post
    Write-Host "-- changes applied --"
    if ($rec.Changed.Count -eq 0) { Write-Host "  (nothing changed)" }
    else { $rec.Changed | ForEach-Object { Write-Host "  $_" } }

    # 4. undo
    Write-Host "-- undoing --"
    $undoOut = & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $undo 2>&1 | Out-String
    $undoExit = $LASTEXITCODE
    Write-Host $undoOut
    $rec.UndoExit = $undoExit
    $rec.UndoOutput = $undoOut

    # 5. post-undo state must equal pre-state exactly
    $restored = Get-StateFor $t
    $rec.RestoredState = $restored
    $rec.Residual = Compare-State $pre $restored

    if ($rec.Changed.Count -gt 0 -and $rec.Residual.Count -eq 0) {
        $rec.Verdict = 'PASS'
        Write-Host "  VERDICT: PASS - applied, then restored exactly"
    }
    elseif ($rec.Changed.Count -eq 0) {
        $rec.Verdict = 'FAIL-NO-EFFECT'
        Write-Host "  VERDICT: FAIL - apply changed nothing"
    }
    else {
        $rec.Verdict = 'FAIL-NOT-RESTORED'
        Write-Host "  VERDICT: FAIL - undo did not restore the pre-state:"
        $rec.Residual | ForEach-Object { Write-Host "    $_" }
    }

    $env:CLEARWIN_ALLOW_DEFERRED_VM_TWEAKS = $null
    $script:Results += [pscustomobject]$rec
}

# ---------------------------------------------------------------- report

$summary = [ordered]@{
    TimestampUtc = [DateTime]::UtcNow.ToString('o')
    Machine      = $env:COMPUTERNAME
    OsCaption    = (Get-CimInstance Win32_OperatingSystem).Caption
    OsBuild      = (Get-CimInstance Win32_OperatingSystem).BuildNumber
    Results      = $script:Results
}

$summary | ConvertTo-Json -Depth 8 | Set-Content -Path $ReportPath -Encoding UTF8
Write-Host ""
Write-Host "Report written to $ReportPath"
Write-Host ""
Write-Host "SUMMARY"
foreach ($r in $script:Results) { Write-Host ("  {0,-28} {1}" -f $r.Tweak, $r.Verdict) }

if ($script:Results | Where-Object { $_.Verdict -ne 'PASS' }) { exit 1 } else { exit 0 }
