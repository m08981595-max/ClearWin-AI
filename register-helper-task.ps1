$ErrorActionPreference = 'Stop'

$appDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$helper = Join-Path $appDir 'ClearWin.AdminHelper.exe'
$taskName = 'ClearWin AdminHelper'
# SECURITY-FIX F-10: per-install RANDOM pipe name. The previous fixed name ('ClearWinAgentHost')
# could be squat-occupied by any local process (DoS + spoofed elevated-kill responses). The name
# is published to agenthost_helper.pipe for the in-app client (HelperIpc.cs) to read.
$pipeName = 'ClearWinAgentHost_' + [guid]::NewGuid().ToString('N').Substring(0, 20)

if (-not (Test-Path -LiteralPath $helper)) {
    Write-Warning "AdminHelper not found: $helper"
    exit 0
}

$tokenDir = Join-Path $env:LOCALAPPDATA 'ClearWin'
if (-not (Test-Path -LiteralPath $tokenDir)) {
    New-Item -ItemType Directory -Path $tokenDir -Force | Out-Null
}
$tokenPath = Join-Path $tokenDir 'agenthost_helper.token'
$token = [guid]::NewGuid().ToString('N')
Set-Content -LiteralPath $tokenPath -Value $token -Encoding ASCII

# SECURITY-FIX F-01: lock the token file ACL to SYSTEM, Administrators and the current user only
# (inheritance removed, all other ACEs dropped) so unrelated processes cannot read the secret.
$userSid = ([Security.Principal.WindowsIdentity]::GetCurrent()).User.Value
& icacls $tokenPath /inheritance:r /grant:r "*S-1-5-18:(R)" "*S-1-5-32-544:(R)" "*$($userSid):(R)" | Out-Null

# SECURITY-FIX F-10: publish the random pipe name for the client.
Set-Content -LiteralPath (Join-Path $tokenDir 'agenthost_helper.pipe') -Value $pipeName -Encoding ASCII

$user = [Security.Principal.WindowsIdentity]::GetCurrent().Name
# SECURITY-FIX F-01: '--parent 0' removed. The helper now ALWAYS verifies the connecting client's
# identity (exact parent-PID match when known, otherwise a ClearWin image-name allowlist), instead
# of skipping verification when launched with --parent 0.
# SECURITY-FIX F-09: the token is passed via --token-file (ACL-restricted above) instead of the
# command line, where it was visible in the Scheduled Task XML, WMI, and ETW.
$action = New-ScheduledTaskAction -Execute $helper -Argument ('--pipe "{0}" --token-file "{1}"' -f $pipeName, $tokenPath)
$principal = New-ScheduledTaskPrincipal -UserId $user -LogonType Interactive -RunLevel Highest
$trigger = New-ScheduledTaskTrigger -AtLogOn -User $user
$settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -Hidden

Register-ScheduledTask -TaskName $taskName -Action $action -Principal $principal -Trigger $trigger -Settings $settings -Force | Out-Null

# SECURITY-FIX F-10: restart the helper so any already-running instance picks up the NEW random
# pipe name and token file (otherwise it would keep serving the stale registration until its
# 30-minute idle timeout or the next logon, while the client connects to the new name).
try { Stop-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue } catch { }
try { Start-ScheduledTask -TaskName $taskName } catch { Write-Warning "Helper will start at next logon." }

Write-Host "Registered scheduled task: $taskName (Highest privileges)."
Write-Host "Token written to: $tokenPath (ACL restricted to SYSTEM/Administrators/current user)."
Write-Host "Pipe name published to: $tokenDir\agenthost_helper.pipe"
