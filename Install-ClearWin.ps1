<#
.SYNOPSIS
    ClearWin v2.7.7 - Windows Optimization & AI Execution Center Installer
.DESCRIPTION
    Installs ClearWin to Program Files, creates shortcuts, registers auto-start,
    and provides a proper uninstaller. Run as Administrator.
.NOTES
    Author: ClearWin Team
    Version: 2.7.7
#>

#Requires -RunAsAdministrator

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# Configuration
$AppName = "ClearWin"
$AppVersion = "2.7.7"
$Publisher = "ClearWin Team"
$InstallDir = "${env:ProgramFiles}\$AppName"
$StartMenuDir = "${env:ProgramData}\Microsoft\Windows\Start Menu\Programs\$AppName"
$DesktopDir = [Environment]::GetFolderPath('CommonDesktopDirectory')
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
    # Windows 10+
    $os = [System.Environment]::OSVersion.Version
    if ($os.Major -lt 10) {
        throw "ClearWin requires Windows 10 or later. Current: $os"
    }
    Write-Log "OS: Windows $($os.Major).$($os.Minor) - OK"

    # Source files exist
    if (-not (Test-Path $SourceDir)) {
        throw "Source directory not found: $SourceDir. Run build first."
    }
    if (-not (Test-Path "$SourceDir\$AppExe")) {
        throw "Main executable not found: $SourceDir\$AppExe"
    }
    Write-Log "Source files found - OK"

    # Admin rights
    $principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
    if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw "This installer must run as Administrator. Right-click PowerShell -> Run as Administrator."
    }
    Write-Log "Administrator privileges - OK"
}

function Create-InstallDirectory {
    Write-Log "Creating install directory: $InstallDir"
    if (-not (Test-Path $InstallDir)) {
        New-Item -ItemType Directory -Path $InstallDir -Force | Out-Null
    }
    # Set permissions: Users Read+Execute, Admins Full
    $acl = Get-Acl $InstallDir
    $rule = New-Object System.Security.AccessControl.FileSystemAccessRule(
        "Users", "ReadAndExecute,Synchronize", "ContainerInherit,ObjectInherit", "None", "Allow")
    $acl.AddAccessRule($rule)
    Set-Acl $InstallDir $acl
    Write-Log "Install directory ready"
}

function Copy-ApplicationFiles {
    Write-Log "Copying application files..."

    # Main executables
    Copy-Item "$SourceDir\$AppExe" "$InstallDir\" -Force
    Copy-Item "$SourceDir\$AdminHelperExe" "$InstallDir\" -Force

    # WebView2
    Copy-Item "$SourceDir\Microsoft.Web.WebView2.Core.dll" "$InstallDir\" -Force
    Copy-Item "$SourceDir\Microsoft.Web.WebView2.Wpf.dll" "$InstallDir\" -Force

    # WPF-UI
    Copy-Item "$SourceDir\Wpf.Ui.dll" "$InstallDir\" -Force
    Copy-Item "$SourceDir\Wpf.Ui.Abstractions.dll" "$InstallDir\" -Force

    # Icons
    Copy-Item "$SourceDir\app.ico" "$InstallDir\" -Force
    Copy-Item "$SourceDir\clearwin_v21.ico" "$InstallDir\" -Force

    # Resources (recursive)
    $resources = @(
        "Resources\AI",
        "Resources\WebUI",
        "Resources\tweaks"
    )
    foreach ($res in $resources) {
        $src = "$SourceDir\$res"
        $dst = "$InstallDir\$res"
        if (Test-Path $src) {
            Copy-Item $src $dst -Recurse -Force
            Write-Log "Copied $res"
        }
    }

    # Views
    Copy-Item "$SourceDir\Views" "$InstallDir\" -Recurse -Force
    Write-Log "Copied Views"

    # Collector
    $collectorSrc = "$SourceDir\collector\Release"
    if (Test-Path $collectorSrc) {
        Copy-Item "$collectorSrc\ClearWin.Collector.exe" "$InstallDir\" -Force
        Copy-Item "$collectorSrc\ClearWin.Collector.exe.config" "$InstallDir\" -Force
        Write-Log "Copied Collector"
    }

    # Runtimes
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
    # skipping the check (missing manifest = fail-open). Runs elevated; the manifest
    # lands next to the copied Resources\tweaks under Program Files.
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

function Register-AdminHelper {
    Write-Log "Registering AdminHelper for elevated execution..."
    $regPath = "HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options\$AdminHelperExe"
    if (-not (Test-Path $regPath)) {
        New-Item -Path $regPath -Force | Out-Null
    }
    Set-ItemProperty -Path $regPath -Name "RunAs" -Value "HighestAvailable" -Type String -Force
    Write-Log "AdminHelper registered for auto-elevation"
}

function Create-Shortcuts {
    Write-Log "Creating shortcuts..."

    $shell = New-Object -ComObject WScript.Shell

    # Start Menu shortcut
    if (-not (Test-Path $StartMenuDir)) {
        New-Item -ItemType Directory -Path $StartMenuDir -Force | Out-Null
    }
    $smShortcut = $shell.CreateShortcut("$StartMenuDir\$AppName.lnk")
    $smShortcut.TargetPath = "$InstallDir\$AppExe"
    $smShortcut.WorkingDirectory = $InstallDir
    $smShortcut.Description = "Windows Optimization & AI Execution Center"
    $smShortcut.IconLocation = "$InstallDir\$IconFile"
    $smShortcut.Save()

    # Desktop shortcut (all users)
    $dtShortcut = $shell.CreateShortcut("$DesktopDir\$AppName.lnk")
    $dtShortcut.TargetPath = "$InstallDir\$AppExe"
    $dtShortcut.WorkingDirectory = $InstallDir
    $dtShortcut.Description = "Windows Optimization & AI Execution Center"
    $dtShortcut.IconLocation = "$InstallDir\$IconFile"
    $dtShortcut.Save()

    # Uninstall shortcut in Start Menu
    $unShortcut = $shell.CreateShortcut("$StartMenuDir\Uninstall $AppName.lnk")
    $unShortcut.TargetPath = "$InstallDir\$UninstallExe"
    $unShortcut.WorkingDirectory = $InstallDir
    $unShortcut.IconLocation = "$InstallDir\$IconFile"
    $unShortcut.Save()

    Write-Log "Shortcuts created"
}

function Register-AutoStart {
    Write-Log "Registering auto-start..."
    $runKey = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run"
    if (-not (Test-Path $runKey)) {
        New-Item -Path $runKey -Force | Out-Null
    }
    Set-ItemProperty -Path $runKey -Name $AppName -Value "`"$InstallDir\$AppExe`" --autostart" -Type String -Force
    Write-Log "Auto-start registered (HKCU)"
}

function Register-AppPaths {
    Write-Log "Registering App Paths..."
    $appPathsKey = "HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\$AppExe"
    if (-not (Test-Path $appPathsKey)) {
        New-Item -Path $appPathsKey -Force | Out-Null
    }
    Set-ItemProperty -Path $appPathsKey -Name "" -Value "$InstallDir\$AppExe" -Type String -Force
    Set-ItemProperty -Path $appPathsKey -Name "Path" -Value $InstallDir -Type String -Force
    Write-Log "App Paths registered (HKLM)"
}

function Create-Uninstaller {
    Write-Log "Creating uninstaller..."
    $uninstallScript = @"
<#
.SYNOPSIS
    ClearWin Uninstaller
.DESCRIPTION
    Removes ClearWin completely: files, shortcuts, registry entries.
.NOTES
    Run as Administrator.
#>

#Requires -RunAsAdministrator

Set-StrictMode -Version Latest
\$ErrorActionPreference = 'Stop'

\$AppName = "$AppName"
\$InstallDir = "$InstallDir"
\$StartMenuDir = "$StartMenuDir"
\$DesktopDir = "$DesktopDir"

function Write-Log {
    param([string]\$Message, [string]\$Level = 'INFO')
    \$timestamp = Get-Date -Format 'yyyy-MM-dd HH:mm:ss'
    Write-Host "[\$timestamp] [\$Level] \$Message"
}

Write-Log "Starting ClearWin uninstall..."

# Remove auto-start
\$runKey = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run"
if (Test-Path \$runKey) {
    Remove-ItemProperty -Path \$runKey -Name \$AppName -ErrorAction SilentlyContinue
    Write-Log "Removed auto-start entry"
}

# Remove App Paths
\$appPathsKey = "HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\$AppExe"
if (Test-Path \$appPathsKey) {
    Remove-Item -Path \$appPathsKey -Recurse -Force -ErrorAction SilentlyContinue
    Write-Log "Removed App Paths"
}

# Remove AdminHelper registration
\$adminReg = "HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options\$AdminHelperExe"
if (Test-Path \$adminReg) {
    Remove-Item -Path \$adminReg -Recurse -Force -ErrorAction SilentlyContinue
    Write-Log "Removed AdminHelper registration"
}

# Remove shortcuts
\$shortcuts = @(
    "\$StartMenuDir\$AppName.lnk",
    "\$DesktopDir\$AppName.lnk",
    "\$StartMenuDir\Uninstall \$AppName.lnk"
)
foreach (\$sc in \$shortcuts) {
    if (Test-Path \$sc) {
        Remove-Item \$sc -Force -ErrorAction SilentlyContinue
    }
}

# Remove Start Menu directory
if (Test-Path \$StartMenuDir) {
    Remove-Item \$StartMenuDir -Recurse -Force -ErrorAction SilentlyContinue
}

# Remove installation directory
if (Test-Path \$InstallDir) {
    Remove-Item \$InstallDir -Recurse -Force -ErrorAction SilentlyContinue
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
    Write-Log "=== ClearWin v$AppVersion Installer Started ==="
    Check-Prerequisites
    Create-InstallDirectory
    Copy-ApplicationFiles
    New-TweakManifestCatalog
    Register-AdminHelper
    Create-Shortcuts
    Register-AutoStart
    Register-AppPaths
    Create-Uninstaller
    Write-Log "=== Installation Completed Successfully ==="
    Write-Log ""
    Write-Log "Installed to: $InstallDir"
    Write-Log "Start Menu: $StartMenuDir"
    Write-Log "Desktop shortcut created"
    Write-Log "Auto-start enabled (HKCU\Run)"
    Write-Log "App Paths registered (run 'clearwin' from Win+R)"
    Write-Log "Uninstaller: $InstallDir\$UninstallExe"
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
    Write-Log "Check error above. Installation may be incomplete."
    exit 1
}