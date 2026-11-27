$ErrorActionPreference = 'Stop'

$appDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$helper = Join-Path $appDir 'ClearWin.AdminHelper.exe'
$taskName = 'ClearWin AdminHelper'
$pipeName = 'ClearWinAgentHost'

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

$user = [Security.Principal.WindowsIdentity]::GetCurrent().Name
$action = New-ScheduledTaskAction -Execute $helper -Argument ('--pipe "{0}" --token "{1}" --parent 0' -f $pipeName, $token)
$principal = New-ScheduledTaskPrincipal -UserId $user -LogonType Interactive -RunLevel Highest
$trigger = New-ScheduledTaskTrigger -AtLogOn -User $user
$settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -Hidden

Register-ScheduledTask -TaskName $taskName -Action $action -Principal $principal -Trigger $trigger -Settings $settings -Force | Out-Null

Write-Host "Registered scheduled task: $taskName (Highest privileges)."
Write-Host "Token written to: $tokenPath"
