param(
    [string]$Executable = (Join-Path $PSScriptRoot '..\AutoWeaver.exe'),
    [string]$TaskName = 'AutoWeaver-Server-Worker',
    [switch]$Uninstall
)
$ErrorActionPreference = 'Stop'
if ($TaskName -notmatch '^AutoWeaver-Server-[A-Za-z0-9_-]+$') { throw 'Invalid task name.' }
# AutoWeaver 0.9.13 moved its data from %LOCALAPPDATA%\Saturn64 to %LOCALAPPDATA%\AutoWeaver. Until that move has
# happened on this computer, the old folder is the one in use.
$dataRoot = Join-Path $env:LOCALAPPDATA 'AutoWeaver'
$legacyRoot = Join-Path $env:LOCALAPPDATA 'Saturn64'
if (-not (Test-Path -LiteralPath $dataRoot) -and (Test-Path -LiteralPath $legacyRoot)) { $dataRoot = $legacyRoot }
$queueRoot = Join-Path $dataRoot 'BackgroundRuns'
$marker = Join-Path $queueRoot 'server-task.txt'
if ($Uninstall) {
    Stop-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue
    Unregister-ScheduledTask -TaskName $TaskName -Confirm:$false
    if (Test-Path -LiteralPath $marker) { Remove-Item -LiteralPath $marker }
    return
}
$exePath = (Resolve-Path -LiteralPath $Executable).Path
if ([IO.Path]::GetExtension($exePath) -ne '.exe') { throw 'Select the published AutoWeaver.exe.' }
# Stop the interactive worker before registering its independent replacement. An existing server task is disabled
# first so its supervision trigger cannot start a worker meanwhile (re-registration below re-enables it).
Disable-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue | Out-Null
& $exePath --stop-background-worker
if ($LASTEXITCODE -ne 0) { throw 'Could not request shutdown of the desktop worker.' }
$deadline = (Get-Date).AddSeconds(45)
do {
    try {
        $lease = [IO.File]::Open((Join-Path $queueRoot 'worker.lock'), 'OpenOrCreate', 'ReadWrite', 'None')
        $lease.Dispose()
        $workerStopped = $true
    } catch [IO.IOException] {
        $workerStopped = $false
        Start-Sleep -Milliseconds 500
    }
} until ($workerStopped -or (Get-Date) -ge $deadline)
if (!$workerStopped) { throw 'The previous worker is still stopping. Close the desktop app and retry.' }
$account = [Security.Principal.WindowsIdentity]::GetCurrent().Name
Write-Host 'Use the SAME Windows account that imported your VPN profiles and reporting credentials.'
Write-Host 'The registered server worker continues after sign-out and after closing the desktop app.'
$credential = Get-Credential -UserName $account -Message 'Windows Task Scheduler account password (not a Windows Hello PIN)'
if (!$credential) { throw 'Registration cancelled.' }
if ($credential.UserName -ne $account) { throw 'Use the current account so encrypted app settings remain readable.' }
New-Item -ItemType Directory -Path $queueRoot -Force | Out-Null
$action = New-ScheduledTaskAction -Execute $exePath -Argument ('--background-worker --server-worker --background-worker-root "' + $queueRoot + '"') -WorkingDirectory (Split-Path -Parent $exePath)
# At start-up, plus crash supervision: Task Scheduler's restart setting covers only a failed launch, not a worker that
# exits or is killed. A start attempt every 5 minutes is ignored while the worker runs (one instance) and restarts it otherwise.
$trigger = @((New-ScheduledTaskTrigger -AtStartup), (New-ScheduledTaskTrigger -Once -At (Get-Date).AddMinutes(5) -RepetitionInterval (New-TimeSpan -Minutes 5)))
$settings = New-ScheduledTaskSettingsSet -ExecutionTimeLimit ([TimeSpan]::Zero) -MultipleInstances IgnoreNew -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 1) -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries
$plainPassword = $credential.GetNetworkCredential().Password
try {
    Register-ScheduledTask -TaskName $TaskName -Action $action -Trigger $trigger -Settings $settings -User $account -Password $plainPassword -Force | Out-Null
} finally { $plainPassword = $null; $credential = $null }
New-Item -ItemType Directory -Path $queueRoot -Force | Out-Null
[IO.File]::WriteAllText($marker, $TaskName)
Write-Host 'Registered. The server task is ready; it is separate from the desktop app.'
Write-Host ('Then run: Start-ScheduledTask -TaskName ' + $TaskName)
Write-Host 'In Task Scheduler, verify: Run whether user is logged on or not.'
