param(
    [string] $CsvPath = (Join-Path $PSScriptRoot 'ClearWin_Performance.csv'),
    [int] $IntervalSeconds = 2
)

$ErrorActionPreference = 'Stop'

$cores = (Get-CimInstance Win32_ComputerSystem).NumberOfLogicalProcessors
if ($cores -lt 1) { $cores = 1 }

if (-not (Test-Path -LiteralPath $CsvPath)) {
    'Timestamp,ProcessId,CPU_Percent,RAM_MB' | Set-Content -LiteralPath $CsvPath -Encoding UTF8
    Write-Host "Created: $CsvPath"
}
Write-Host "Logging every $IntervalSeconds second(s) to: $CsvPath"
Write-Host 'Press Ctrl+C to stop.'

$previousCpu = $null
$previousTime = Get-Date

try {
    while ($true) {
        Start-Sleep -Seconds $IntervalSeconds
        $now = Get-Date

        try {
            $process = Get-Process -Name 'ClearWin' -ErrorAction SilentlyContinue | Select-Object -First 1
        } catch {
            $process = $null
        }

        if ($null -eq $process) {
            ("{0:yyyy-MM-dd HH:mm:ss},,," -f $now) | Add-Content -LiteralPath $CsvPath -Encoding UTF8
            continue
        }

        $cpuPercent = 0.0
        if ($null -ne $previousCpu) {
            $elapsed = ($now - $previousTime).TotalSeconds
            if ($elapsed -gt 0) {
                $cpuPercent = [math]::Round((($process.CPU - $previousCpu) / $elapsed / $cores) * 100, 2)
            }
        }

        if ($cpuPercent -lt 0) { $cpuPercent = 0 }
        $ramMb = [math]::Round($process.WorkingSet64 / 1MB, 2)

        ("{0:yyyy-MM-dd HH:mm:ss},{1},{2},{3}" -f $now, $process.Id, $cpuPercent, $ramMb) |
            Add-Content -LiteralPath $CsvPath -Encoding UTF8

        $previousCpu = $process.CPU
        $previousTime = $now
    }
}
finally {
    Write-Host 'Telemetry monitor stopped.'
}
