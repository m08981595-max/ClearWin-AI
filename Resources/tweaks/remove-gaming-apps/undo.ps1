$manifestPath = Join-Path $env:LOCALAPPDATA "ClearWin\tweak_backups\remove-gaming-apps.removed.json"
$appIds = @()

if (Test-Path $manifestPath) {
    try {
        $entries = Get-Content $manifestPath -Raw | ConvertFrom-Json
        $appIds = @($entries | ForEach-Object { $_.Name } | Where-Object { $_ } | Select-Object -Unique)
        Write-Host "Reinstalling the packages recorded by apply.ps1: $($appIds -join ', ')"
    }
    catch {
        Write-Warning "Removal manifest is unreadable: $($_.Exception.Message)"
    }
}

if ($appIds.Count -eq 0) {
    $appIds = @("Microsoft.GamingApp", "Microsoft.XboxGameOverlay", "Microsoft.XboxGamingOverlay")
    Write-Host "No manifest found. Reinstalling the default Xbox package set."
}

foreach ($id in $appIds) {
    try {
        winget install $id --silent --accept-source-agreements --accept-package-agreements
        if ($LASTEXITCODE -eq 0) { Write-Output "Installed $id" }
        else { Write-Warning "$id finished with exit code $LASTEXITCODE" }
    }
    catch {
        Write-Warning "$id failed: $_"
    }
}

Write-Host "Gaming apps reinstall attempted. A Store sign-in may be needed for the Xbox app."
