$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Write-Warning "BLOCKED: remove-gaming-apps needs administrator rights to remove provisioned packages."
    exit 1
}

$appsList = @('Microsoft.GamingApp', 'Microsoft.XboxGameOverlay', 'Microsoft.XboxGamingOverlay')

# Record what is about to be removed. undo.ps1 reads this list, so a later
# reinstall matches the exact packages that were present before the tweak.
$stateDir = Join-Path $env:LOCALAPPDATA "ClearWin\tweak_backups"
if (-not (Test-Path $stateDir)) { New-Item -ItemType Directory -Path $stateDir -Force | Out-Null }
$manifestPath = Join-Path $stateDir "remove-gaming-apps.removed.json"
$removed = @()

foreach ($app in $appsList) {
    try {
        $packages = Get-AppxPackage -Name $app -AllUsers -ErrorAction Stop
        foreach ($pkg in $packages) {
            $removed += @{ Name = $pkg.Name; PackageFullName = $pkg.PackageFullName; Version = $pkg.Version.ToString() }
            Remove-AppxPackage -Package $pkg.PackageFullName -AllUsers -ErrorAction Stop
            Write-Host "Removed $($pkg.PackageFullName)"
        }
        $provisioned = Get-AppxProvisionedPackage -Online | Where-Object DisplayName -EQ $app
        foreach ($prov in $provisioned) {
            $removed += @{ Name = $prov.DisplayName; PackageFullName = "provisioned"; Version = $prov.Version.ToString() }
            Remove-AppxProvisionedPackage -Online -PackageName $prov.PackageName -ErrorAction Stop | Out-Null
            Write-Host "Removed provisioned package $($prov.PackageName)"
        }
    }
    catch {
        Write-Warning "Could not remove ${app}: $($_.Exception.Message)"
    }
}

try {
    $removed | ConvertTo-Json -Depth 4 | Set-Content -Path $manifestPath -Encoding UTF8
    Write-Host "Saved removal manifest: $manifestPath ($($removed.Count) package entries)"
}
catch {
    Write-Warning "Could not write removal manifest: $($_.Exception.Message)"
}

if ($removed.Count -eq 0) {
    Write-Host "No Xbox / Game Bar packages were installed. Nothing to remove."
}
