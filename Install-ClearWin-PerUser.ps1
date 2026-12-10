<#
.SYNOPSIS
    ClearWin v2.7.7 - Per-User Installer (No Admin Required)
.DESCRIPTION
    Installs ClearWin to %LOCALAPPDATA%\ClearWin, creates user shortcuts,
    registers auto-start in HKCU. Run from PowerShell (no elevation needed).
.NOTES
    For system-wide install (Program Files, HKLM, All Users Desktop/Start Menu),
    run Install-ClearWin.bat as Administrator instead.
#>

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# Configuration
$AppName = "ClearWin"
$AppVersion = "2.7.7"
$InstallDir = "$env:LOCALAPPDATA\$AppName"
$StartMenuDir = "$env:APPDATA\Microsoft\Windows\Start Menu\Programs\$AppName"
$DesktopDir = [Environment]::GetFolderPath('Desktop')
$SourceDir = "$PSScriptRoot\bin"
$AppExe = "ClearWin.exe"
$AdminHelperExe = "ClearWin.AdminHelper.exe"
$UninstallExe = "Uninstall-ClearWin.ps1"
$IconFile = "clearwin_v21.ico"

function Write-Log {
    param([string]$Message, [string]$Level = 'INFO')
    $timestamp = Get-Date -Format 'yyyy-MM-dd HH:mm:ss'
    Write-Host "[$timestamp] [$Level] $Message"
}

function Check-Prerequisites {
    Write-Log "Checking prerequisites..."
    $os = [System.Environment]::OSVersion.Version
    if ($os.Major -lt 10) {
        throw "ClearWin requires Windows 10 or later. Current: $os"
    }
    Write-Log "OS: Windows $($os.Major).$($os.Minor) - OK"

    if (-not (Test-Path $SourceDir)) {
        throw "Source directory not found: $SourceDir. Run build first."
    }
    if (-not (Test-Path "$SourceDir\$AppExe")) {
        throw "Main executable not found: $SourceDir\$AppExe"
    }
    Write-Log "Source files found - OK"
}

function Create-InstallDirectory {
    Write-Log "Creating install directory: $InstallDir"
    if (-not (Test-Path $InstallDir)) {
        New-Item -ItemType Directory -Path $InstallDir -Force | Out-Null
    }
    Write-Log "Install directory ready"
}

function Copy-ApplicationFiles {
    Write-Log "Copying application files..."

    Copy-Item "$SourceDir\$AppExe" "$InstallDir\" -Force
    Copy-Item "$SourceDir\$AdminHelperExe" "$InstallDir\" -Force

    Copy-Item "$SourceDir\Microsoft.Web.WebView2.Core.dll" "$InstallDir\" -Force
    Copy-Item "$SourceDir\Microsoft.Web.WebView2.Wpf.dll" "$InstallDir\" -Force

    Copy-Item "$SourceDir\Wpf.Ui.dll" "$InstallDir\" -Force
    Copy-Item "$SourceDir\Wpf.Ui.Abstractions.dll" "$InstallDir\" -Force

    Copy-Item "$SourceDir\app.ico" "$InstallDir\" -Force
    Copy-Item "$SourceDir\clearwin_v21.ico" "$InstallDir\" -Force

    $resources = @("Resources\AI", "Resources\WebUI", "Resources\tweaks")
    foreach ($res in $resources) {
        $src = "$SourceDir\$res"
        $dst = "$InstallDir\$res"
        if (Test-Path $src) {
            Copy-Item $src $dst -Recurse -Force
            Write-Log "Copied $res"
        }
    }

    Copy-Item "$SourceDir\Views" "$InstallDir\" -Recurse -Force
    Write-Log "Copied Views"

    $collectorSrc = "$SourceDir\collector\Release"
    if (Test-Path $collectorSrc) {
        Copy-Item "$collectorSrc\ClearWin.Collector.exe" "$InstallDir\" -Force
        Copy-Item "$collectorSrc\ClearWin.Collector.exe.config" "$InstallDir\" -Force
        Write-Log "Copied Collector"
    }

    $runtimeSrc = "$SourceDir\runtimes\win-x64\native"
    if (Test-Path $runtimeSrc) {
        $runtimeDst = "$InstallDir\runtimes\win-x64\native"
        New-Item -ItemType Directory -Path $runtimeDst -Force | Out-Null
        Copy-Item "$runtimeSrc\*" "$runtimeDst\" -Recurse -Force
        Write-Log "Copied native runtimes"
    }

    Write-Log "All files copied successfully"
}

function New-TweakManifestCatalog {
    # SECURITY-FIX N-04 (REVIEW_V2_SECURITY.md): generate tweak_manifest.sha256 so the
    # elevated AdminHelper verifies tweak script integrity before execution instead of
    # skipping the check (missing manifest = fail-open). Per-user installs are the most
    # exposed because Resources\tweaks lives under %LOCALAPPDATA% (user-writable).
    Write-Log "Generating tweak integrity manifest (N-04)..."
    $tweaksRoot = "$InstallDir\Resources\tweaks"
    $generator = "$PSScriptRoot\tools\Generate-TweakManifest.ps1"
    if (-not (Test-Path $tweaksRoot)) {
        Write-Log "Resources\tweaks not present in source - skipping manifest generation" 'WARN'
        return
    }
    if (-not (Test-Path $generator)) {
        Write-Log "Manifest generator not found: $generator - install continues WITHOUT tweak integrity catalog (SECURITY WARNING)" 'WARN'
        return
    }
    try {
        & powershell -NoProfile -ExecutionPolicy Bypass -File $generator -TweaksRoot $tweaksRoot
        if ($LASTEXITCODE -ne 0) { throw "generator exit code $LASTEXITCODE" }
        Write-Log "Tweak integrity manifest generated: $tweaksRoot\tweak_manifest.sha256"
    }
    catch {
        Write-Log "Manifest generation FAILED: $($_.Exception.Message) - install continues WITHOUT tweak integrity catalog (SECURITY WARNING)" 'WARN'
    }
}

function Create-Shortcuts {
    Write-Log "Creating user shortcuts..."
    $shell = New-Object -ComObject WScript.Shell

    if (-not (Test-Path $StartMenuDir)) {
        New-Item -ItemType Directory -Path $StartMenuDir -Force | Out-Null
    }
    $smShortcut = $shell.CreateShortcut("$StartMenuDir\$AppName.lnk")
    $smShortcut.TargetPath = "$InstallDir\$AppExe"
    $smShortcut.WorkingDirectory = $InstallDir
    $smShortcut.Description = "Windows Optimization & AI Execution Center"
    $smShortcut.IconLocation = "$InstallDir\$IconFile"
    $smShortcut.Save()

    $dtShortcut = $shell.CreateShortcut("$DesktopDir\$AppName.lnk")
    $dtShortcut.TargetPath = "$InstallDir\$AppExe"
    $dtShortcut.WorkingDirectory = $InstallDir
    $dtShortcut.Description = "Windows Optimization & AI Execution Center"
    $dtShortcut.IconLocation = "$InstallDir\$IconFile"
    $dtShortcut.Save()

    $unShortcut = $shell.CreateShortcut("$StartMenuDir\Uninstall $AppName.lnk")
    $unShortcut.TargetPath = "$InstallDir\$UninstallExe"
    $unShortcut.WorkingDirectory = $InstallDir
    $unShortcut.IconLocation = "$InstallDir\$IconFile"
    $unShortcut.Save()

    Write-Log "Shortcuts created"
}

function Register-AutoStart {
    Write-Log "Registering auto-start (HKCU)..."
    $runKey = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run"
    if (-not (Test-Path $runKey)) {
        New-Item -Path $runKey -Force | Out-Null
    }
    Set-ItemProperty -Path $runKey -Name $AppName -Value "`"$InstallDir\$AppExe`" --autostart" -Type String -Force
    Write-Log "Auto-start registered"
}

function Register-AppPathsUser {
    Write-Log "Registering App Paths (HKCU)..."
    $appPathsKey = "HKCU:\Software\Microsoft\Windows\CurrentVersion\App Paths\$AppExe"
    if (-not (Test-Path $appPathsKey)) {
        New-Item -Path $appPathsKey -Force | Out-Null
    }
    # Default value (empty name) - use Set-ItemProperty with PSPath
    New-ItemProperty -Path $appPathsKey -Name "(Default)" -Value "$InstallDir\$AppExe" -PropertyType String -Force | Out-Null
    Set-ItemProperty -Path $appPathsKey -Name "Path" -Value $InstallDir -Type String -Force
    Write-Log "App Paths registered (HKCU)"
}

function Create-Uninstaller {
    Write-Log "Creating uninstaller..."
    $uninstallScript = @"
<#
.SYNOPSIS
    ClearWin Per-User Uninstaller
.DESCRIPTION
    Removes ClearWin from user profile: files, shortcuts, registry.
#>

Set-StrictMode -Version Latest
`$ErrorActionPreference = 'Stop'

`$AppName = "$AppName"
`$InstallDir = "$InstallDir"
`$StartMenuDir = "$StartMenuDir"
`$DesktopDir = "$DesktopDir"

function Write-Log {
    param([string]`$Message, [string]`$Level = 'INFO')
    `$timestamp = Get-Date -Format 'yyyy-MM-dd HH:mm:ss'
    Write-Host "`$[`$timestamp] [`$Level] `$Message"
}

Write-Log "Starting ClearWin per-user uninstall..."

# Remove auto-start
`$runKey = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run"
if (Test-Path `$runKey) {
    Remove-ItemProperty -Path `$runKey -Name `$AppName -ErrorAction SilentlyContinue
    Write-Log "Removed auto-start entry"
}

# Remove App Paths (HKCU)
`$appPathsKey = "HKCU:\Software\Microsoft\Windows\CurrentVersion\App Paths\$AppExe"
if (Test-Path `$appPathsKey) {
    Remove-Item -Path `$appPathsKey -Recurse -Force -ErrorAction SilentlyContinue
    Write-Log "Removed App Paths (HKCU)"
}

# Remove shortcuts
`$shortcuts = @(
    "`$StartMenuDir\$AppName.lnk",
    "`$DesktopDir\$AppName.lnk",
    "`$StartMenuDir\Uninstall `$AppName.lnk"
)
foreach (`$sc in `$shortcuts) {
    if (Test-Path `$sc) {
        Remove-Item `$sc -Force -ErrorAction SilentlyContinue
    }
}

# Remove Start Menu directory
if (Test-Path `$StartMenuDir) {
    Remove-Item `$StartMenuDir -Recurse -Force -ErrorAction SilentlyContinue
}

# Remove installation directory
if (Test-Path `$InstallDir) {
    Remove-Item `$InstallDir -Recurse -Force -ErrorAction SilentlyContinue
    Write-Log "Removed installation directory"
}

Write-Log "ClearWin uninstalled successfully"
Read-Host "Press Enter to exit"
"@
    $uninstallScript | Out-File -FilePath "$InstallDir\$UninstallExe" -Encoding UTF8
    Write-Log "Uninstaller created: $InstallDir\$UninstallExe"
}

function Launch-Application {
    Write-Log "Launching ClearWin..."
    $proc = Start-Process -FilePath "$InstallDir\$AppExe" -WorkingDirectory $InstallDir -PassThru
    Write-Log "ClearWin launched (PID: $($proc.Id))"
}

# Main
try {
    Write-Log "=== ClearWin v$AppVersion Per-User Installer Started ==="
    Check-Prerequisites
    Create-InstallDirectory
    Copy-ApplicationFiles
    New-TweakManifestCatalog
    Create-Shortcuts
    Register-AutoStart
    Register-AppPathsUser
    Create-Uninstaller
    Write-Log "=== Installation Completed Successfully ==="
    Write-Log ""
    Write-Log "Installed to: $InstallDir"
    Write-Log "Start Menu: $StartMenuDir"
    Write-Log "Desktop shortcut created"
    Write-Log "Auto-start enabled (HKCU\Run)"
    Write-Log "App Paths registered (HKCU - run 'clearwin' from Win+R)"
    Write-Log "Uninstaller: $InstallDir\$UninstallExe"
    Write-Log ""
    Write-Log "NOTE: This is a per-user install. For system-wide install (Program Files,"
    Write-Log "All Users shortcuts, HKLM App Paths, AdminHelper elevation), run:"
    Write-Log "  Install-ClearWin.bat  (as Administrator)"
    Write-Log ""
    Write-Log "ClearWin will start automatically on next login."
    Write-Log "Launch now? (Y/N)"
    $choice = Read-Host
    if ($choice -match '^[Yy]') {
        Launch-Application
    }
}
catch {
    Write-Log "INSTALLATION FAILED: $($_.Exception.Message)" 'ERROR'
    exit 1
}