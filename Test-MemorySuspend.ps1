param(
    [string] $ExePath = (Join-Path $PSScriptRoot 'bin\Release\net472\ClearWin.exe'),
    [int] $WaitSeconds = 5
)

$ErrorActionPreference = 'Stop'

if (-not (Test-Path -LiteralPath $ExePath)) {
    throw "ClearWin.exe not found: $ExePath"
}

Add-Type @"
using System;
using System.Runtime.InteropServices;
public static class ClearWinWindowApi
{
    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool ShowWindowAsync(IntPtr hWnd, int nCmdShow);
}
"@

$SW_MINIMIZE = 6
$proc = Start-Process -FilePath $ExePath -PassThru

try {
    $handle = [IntPtr]::Zero
    for ($i = 0; $i -lt 20 -and $handle -eq [IntPtr]::Zero; $i++) {
        Start-Sleep -Milliseconds 500
        $proc.Refresh()
        $handle = $proc.MainWindowHandle
    }

    Write-Host "Launching: $ExePath"
    Write-Host "PID: $($proc.Id)"

    Start-Sleep -Seconds $WaitSeconds
    $proc.Refresh()
    $workingSetBeforeMb = [math]::Round($proc.WorkingSet64 / 1MB, 2)
    Write-Host ("Working set before minimize: {0} MB" -f $workingSetBeforeMb)

    if ($handle -eq [IntPtr]::Zero) {
        Write-Warning 'MainWindowHandle was not available; minimize was skipped.'
        $minimized = $false
    } else {
        $minimized = [ClearWinWindowApi]::ShowWindowAsync($handle, $SW_MINIMIZE)
        Write-Host ("Minimize requested via ShowWindowAsync: {0}" -f $minimized)
    }

    Start-Sleep -Seconds $WaitSeconds
    $proc.Refresh()
    $workingSetAfterMb = [math]::Round($proc.WorkingSet64 / 1MB, 2)
    Write-Host ("Working set after minimize : {0} MB" -f $workingSetAfterMb)

    $freedMb = [math]::Round($workingSetBeforeMb - $workingSetAfterMb, 2)
    Write-Host ("Freed working set          : {0} MB" -f $freedMb)

    if ($freedMb -gt 0) {
        Write-Host 'RESULT: RAM was released after minimize.'
    } else {
        Write-Host 'RESULT: No RAM was released after minimize (or process already exited).'
    }
}
finally {
    if (-not $proc.HasExited) {
        Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue
        Write-Host 'Test process stopped.'
    }
}
