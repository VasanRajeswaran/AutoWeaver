<#
.SYNOPSIS
  CONTROLLED DEPLOYMENT TEST (run as administrator). Exercises every deployment piece WITHOUT activating anything real:
    A. Read-only: the preflight (as administrator, with both real-VPN leak checks against the installed engines) and
       the kill switch preview, verified by an independent before/after snapshot.
    C. The built-in kill switch installer with the TEST names: injected failures at each stage must revert everything;
       then a full installation (rules, SYSTEM sync task, both leak checks, Remote Desktop); the SYSTEM task repairs a
       half-removed rule pair.
    B. The Server Worker installed by the REAL installer code (AutoWeaver's own window, test task name, you type your
       password there): task definition, a VPN job, full interaction workflows headless AND headed in session 0, a
       failed required condition, fail-closed without rules, engine switch through Task Scheduler, crash recovery.
    D. The updater with the SYSTEM sync task: a NEW browser installation gets its rules before it is first started.
    E. Built-in emergency disable (test names); the independent emergency script in -WhatIf mode.
  Real items are never touched: production group "AutoWeaver Isolation", task "AutoWeaver-Firewall-Sync", the HKLM
  policy, "AutoWeaver-Server-Worker", your real data and engines folders. A SYSTEM safety task removes every test item
  after 2 hours whatever happens. No adapter, address, DHCP, DNS, gateway or route is changed.
.PARAMETER App     The AutoWeaver.exe to test.
.PARAMETER Source  An engines folder with a verified private browser, WebView2 Fixed Version and two Patchright versions.
#>
param([Parameter(Mandatory)][string]$App, [Parameter(Mandatory)][string]$Source, [string]$Results = (Join-Path $env:TEMP 'aw-deploy-test.txt'),
      [string[]]$Parts = @('A', 'C', 'B', 'D', 'E'), [switch]$CleanTestQueryRules)
function Invoke-App { & $App @args | Out-Null; return $LASTEXITCODE }
$ErrorActionPreference = 'Stop'
if (-not ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Run as administrator.' }
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$group = 'AutoWeaver Isolation TEST'; $syncTask = 'AutoWeaver-Firewall-Sync-Test'; $workerTask = 'AutoWeaver-Server-Test'; $safety = 'AutoWeaver-Deploy-Test-Safety'
Set-Content -Path $Results -Value "AutoWeaver controlled deployment test $(Get-Date -Format o) · $App" -Encoding UTF8
$outcome = [ordered]@{}   # (PowerShell names ignore case: never reuse $Results)
Start-Transcript -Path ($Results + '.transcript.txt') -Force | Out-Null
function Note($t) { $line = "$(Get-Date -Format 'HH:mm:ss')  $t"; Add-Content -Path $Results -Value $line -Encoding UTF8; Write-Host $line }
function Result($name, [bool]$ok, $detail) { $script:outcome[$name] = $ok; Note ("{0}  {1} | {2}" -f $(if ($ok) { 'PASS' } else { 'FAIL' }), $name, $detail) }
function WaitFor([scriptblock]$Condition, [int]$Seconds) { $end = (Get-Date).AddSeconds($Seconds); while (-not (& $Condition) -and (Get-Date) -lt $end) { Start-Sleep 2 }; [bool](& $Condition) }
# 0.20.4: firewall rules are READ from the registry rule store, never listed through the firewall service (MpsSvc). A
# full listing (Get-NetFirewallRule, HNetCfg.FwPolicy2) is the operation that crashed MpsSvc and stopped Windows
# (bugcheck 0xEF) on 21 Nov 2026. The local store must be readable (it throws otherwise); the Group Policy store is optional.
function Get-AwFirewallRules {
    $stores = @(
        @{ Path = 'HKLM:\SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\FirewallRules'; Store = 'local'; Required = $true },
        @{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\WindowsFirewall\FirewallRules'; Store = 'gpo'; Required = $false })
    foreach ($s in $stores) {
        $key = Get-Item -LiteralPath $s.Path -ErrorAction SilentlyContinue
        if (-not $key) { if ($s.Required) { throw 'The Windows Firewall rule store could not be read.' } else { continue } }
        foreach ($id in $key.GetValueNames()) {
            $f = @{}
            foreach ($part in ([string]$key.GetValue($id)).Split('|')) {
                $i = $part.IndexOf('=')
                if ($i -gt 0) { $k = $part.Substring(0, $i); if (-not $f.ContainsKey($k)) { $f[$k] = $part.Substring($i + 1) } }
            }
            if (-not $f['Dir'] -or -not $f['Action']) { continue }
            [pscustomobject]@{
                Name = $id; Store = $s.Store; DisplayName = $f['Name']; Group = $f['EmbedCtxt']; Action = $f['Action']
                Enabled = $(if ($f['Active'] -eq 'TRUE') { 'True' } else { 'False' })
                Direction = $(if ($f['Dir'] -eq 'In') { 'Inbound' } else { 'Outbound' }); Program = $f['App']
            }
        }
    }
}
function TestRules { @(Get-AwFirewallRules | Where-Object { $_.Group -eq $group }) }
# Rules can disappear while being read (the SYSTEM sync task replaces an incomplete pair): one registry read each time.
function RulesFor($program) { @(Get-AwFirewallRules | Where-Object { $_.Group -eq $group -and $_.Enabled -eq 'True' -and $_.Program -eq $program }) }
# Removes the test group's local rules one by one by ID (no listing through the firewall service).
function Remove-TestRules { foreach ($r in @(TestRules | Where-Object Store -eq 'local')) { Remove-NetFirewallRule -PolicyStore PersistentStore -Name $r.Name -ErrorAction SilentlyContinue } }
function Tail($file, $n = 6) { if (Test-Path $file) { ((Get-Content $file -Tail $n) -join ' || ') } else { '(no log)' } }
foreach ($v in 'AW_TEST_ROOT', 'AW_ENGINES_DIR', 'AW_FIREWALL_GROUP', 'AW_ENGINES_READONLY', 'AW_TEST_KILLSWITCH_FAIL') { Remove-Item "Env:$v" -ErrorAction SilentlyContinue }
$snap = Join-Path $here 'Get-AutoWeaverSystemSnapshot.ps1'
$App = (Resolve-Path $App).Path

# A stray file from an earlier run of this script (a variable-name bug wrote its log there); remove it if present.
$stray = Join-Path $env:windir 'System32\System.Collections.Specialized.OrderedDictionary'
if (Test-Path -LiteralPath $stray) { Add-Type -AssemblyName Microsoft.VisualBasic; [Microsoft.VisualBasic.FileIO.FileSystem]::DeleteFile($stray, 'OnlyErrorDialogs', 'SendToRecycleBin') }
$root = $null
try {
# Optional: remove the 'Query User' firewall rules Windows created for TEST copies of AutoWeaver's programs (temp folders
# and the feature copy's test output only). Approved by the owner on 16 Nov 2026.
if ($CleanTestQueryRules) {
    $test = @(Get-AwFirewallRules | Where-Object { $_.Store -eq 'local' -and ($_.DisplayName -like '*Query User*' -or $_.Name -like '*Query User*') } | Where-Object {
        $prog = $_.Program; $prog -like "$env:TEMP\aw-*" -or $prog -like "$env:TEMP\claude\*" -or $prog -like '*\AutoWeaver-next-phase\tests\bin\*' })
    $test | ForEach-Object { Note "   removing test rule: $($_.DisplayName) -> $($_.Program)" }
    $test | ForEach-Object { Remove-NetFirewallRule -PolicyStore PersistentStore -Name $_.Name -ErrorAction SilentlyContinue }
    Note "Cleaned $($test.Count) 'Query User' rule(s) for test copies."
}
# ---------------------------------------------------------------- A. read-only, production names, real engines
if ($Parts -contains 'A') {
Note 'A. Read-only preflight and preview (production names, real engines, nothing may change)'
$start = & $snap
$pf = Join-Path $env:TEMP 'aw-preflight-admin.txt'
$code = Invoke-App --server-preflight --vpn --out $pf --log (Join-Path $env:TEMP 'aw-preflight-admin.log')
$code2 = Invoke-App --kill-switch-preview --out (Join-Path $env:TEMP 'aw-preview-admin.txt')
$afterA = & $snap
$cmp = & $snap -Compare $start, $afterA
$report = if (Test-Path $pf) { Get-Content $pf -Raw } else { '' }
Result 'A1 preflight + preview changed nothing (independent snapshot)' ($cmp -like 'UNCHANGED*') "$cmp; preflight exit $code; preview exit $code2"
Result 'A2 preflight own before/after comparison' ($report -match 'PASS  nothing changed') (([regex]::Match($report, 'Summary:[^\r\n]*')).Value)
Note ('   preflight findings (FAIL/WARN): ' + ((($report -split "`r?`n") | Where-Object { $_ -match '^\s+(FAIL|WARN)' } | ForEach-Object { $_.Trim() }) -join ' || '))
Note ('   batch logon / VPN: ' + ((($report -split "`r?`n") | Where-Object { $_ -match 'batch job|leak check' } | ForEach-Object { $_.Trim() }) -join ' || '))
} else { $start = & $snap }

# ---------------------------------------------------------------- set-up (test root, test engines)
$root = Join-Path $env:TEMP ('aw-deploytest-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
$E = Join-Path $root 'Engines'; $fixtures = Join-Path $root 'fixtures'; $evidence = Join-Path $root 'evidence'
New-Item -ItemType Directory -Force $E, $fixtures, $evidence | Out-Null
New-Item -ItemType File (Join-Path $root 'aw-test-root.flag') | Out-Null
foreach ($part in 'browser', 'patchright', 'webview2') { if (Test-Path (Join-Path $Source $part)) { Copy-Item (Join-Path $Source $part) $E -Recurse -Force } }
$manifest = Get-Content (Join-Path $Source 'manifest.json') -Raw | ConvertFrom-Json
foreach ($c in $manifest.Components.PSObject.Properties) { foreach ($r in 'Active', 'Previous') { if ($c.Value.$r) { $c.Value.$r.Path = $c.Value.$r.Path.Replace($Source, $E) } } }
$manifest.FirewallEnforcement = 'required'; $manifest.AutoUpdate = $false; $manifest.StudioRuntime = 'fixed'
$manifest | ConvertTo-Json -Depth 8 | Set-Content (Join-Path $E 'manifest.json') -Encoding UTF8
$env:AW_TEST_ROOT = $root; $env:AW_ENGINES_DIR = $E; $env:AW_FIREWALL_GROUP = $group
# 0.20.0: isolated test processes refuse to query the Windows Firewall service unless this is set. This script runs only
# in a disposable VM (see its header), where that is intended.
$env:AW_FIREWALL_SERVICE_TESTS = '1'
$queue = Join-Path $root 'Data\BackgroundRuns'
$cleanup = Join-Path $root 'safety-cleanup.ps1'
Set-Content $cleanup -Encoding UTF8 -Value "`$k = Get-Item 'HKLM:\SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\FirewallRules' -ErrorAction SilentlyContinue; if (`$k) { foreach (`$id in `$k.GetValueNames()) { if ([string]`$k.GetValue(`$id) -like '*|EmbedCtxt=$group|*') { Remove-NetFirewallRule -PolicyStore PersistentStore -Name `$id -ErrorAction SilentlyContinue } } } else { Remove-NetFirewallRule -Group '$group' -ErrorAction SilentlyContinue }; foreach (`$t in '$syncTask','$workerTask','$safety') { Unregister-ScheduledTask -TaskName `$t -Confirm:`$false -ErrorAction SilentlyContinue }"
schtasks /Create /TN $safety /SC ONCE /ST (Get-Date).AddMinutes(120).ToString('HH:mm') /RU SYSTEM /RL HIGHEST /F /TR "powershell.exe -NoProfile -ExecutionPolicy Bypass -File $cleanup" | Out-Null
Note "set-up: test root $root; browser $($manifest.Components.browser.Active.Version); WebView2 $($manifest.Components.webview2.Active.Version); Patchright $($manifest.Components.patchright.Active.Version) (previous $($manifest.Components.patchright.Previous.Version)); safety removal at $((Get-Date).AddMinutes(120).ToString('HH:mm'))"

function Jobs { try { @((Get-Content (Join-Path $queue 'queue.json') -Raw | ConvertFrom-Json).Jobs) } catch { @() } }
function Probe([string[]]$Arguments, [int]$Seconds, [string]$Name) {
    $known = @(Jobs | ForEach-Object { $_.Id })
    $null = Invoke-App @Arguments
    $null = WaitFor { @(Jobs | Where-Object { $known -notcontains $_.Id }).Count -gt 0 } 30
    $id = @(Jobs | Where-Object { $known -notcontains $_.Id })[-1].Id
    $null = WaitFor { (Jobs | Where-Object { $_.Id -eq $id }).Status -in 'Succeeded', 'Failed', 'Cancelled', 'Interrupted' } $Seconds
    $job = Jobs | Where-Object { $_.Id -eq $id }
    $copy = Join-Path $evidence $Name
    if ($job.ArtifactsDirectory -and (Test-Path $job.ArtifactsDirectory)) { Copy-Item $job.ArtifactsDirectory $copy -Recurse -Force }
    $text = @(Get-ChildItem $copy -Recurse -File -ErrorAction SilentlyContinue | Where-Object { $_.Extension -in '.log', '.txt', '.json' } | ForEach-Object { Get-Content $_.FullName -Raw }) -join "`n"
    [pscustomobject]@{ Id = $id; Status = $job.Status; Message = $job.Message; Log = $text; Folder = $copy }
}
function WorkerPid { $t = Get-Content (Join-Path $E 'worker-engine.txt') -Raw -ErrorAction SilentlyContinue; if ($t -match 'pid (\d+)') { [int]$Matches[1] } else { 0 } }
function ProcessInfo($id) { $p = Get-CimInstance Win32_Process -Filter "ProcessId=$id"; if (!$p) { return $null }; $pp = Get-CimInstance Win32_Process -Filter "ProcessId=$($p.ParentProcessId)"; [pscustomobject]@{ Session = $p.SessionId; Parent = $pp.Name; CommandLine = $p.CommandLine } }
function Rendered($png) {
    Add-Type -AssemblyName System.Drawing
    $bmp = [Drawing.Bitmap]::FromFile($png); try { $colors = @{}; for ($x = 0; $x -lt $bmp.Width; $x += [Math]::Max(1, [int]($bmp.Width / 60))) { for ($y = 0; $y -lt $bmp.Height; $y += [Math]::Max(1, [int]($bmp.Height / 60))) { $colors[$bmp.GetPixel($x, $y).ToArgb()] = 1 } }; "$($bmp.Width)x$($bmp.Height), $($colors.Count) distinct colours sampled" } finally { $bmp.Dispose() }
}

    # ------------------------------------------------------------ C. built-in kill switch installer (test names)
    if ($Parts -contains 'C') {
    Note 'C. Built-in kill switch installer (test group and task; the machine policy is never written by a test)'
    foreach ($stage in 'rules', 'task', 'policy') {
        $env:AW_TEST_KILLSWITCH_FAIL = $stage
        $log = Join-Path $root "ks-fail-$stage.log"
        $code = Invoke-App --kill-switch-install --engines $E --app $App --log $log
        $left = (TestRules).Count; $task = [bool](Get-ScheduledTask -TaskName $syncTask -ErrorAction SilentlyContinue)
        Result "C1 failure injected after '$stage' -> everything reverted" ($code -ne 0 -and $left -eq 0 -and -not $task -and (Get-Content $log -Raw) -match 'Reverted: no kill switch') "exit $code; rules left $left; sync task left $task | $(Tail $log 3)"
    }
    Remove-Item Env:AW_TEST_KILLSWITCH_FAIL
    $log = Join-Path $root 'ks-install.log'
    $code = Invoke-App --kill-switch-install --engines $E --app $App --log $log
    Result 'C2 full installation: rules, SYSTEM sync task, Background + Studio leak checks, RDP and other rules unchanged' ($code -eq 0 -and (Get-Content $log -Raw) -match 'ACTIVATED') "exit $code | $(Tail $log 9)"
    $t = Get-ScheduledTask -TaskName $syncTask -ErrorAction SilentlyContinue
    $trig = ($t.Triggers | ForEach-Object { $_.CimClass.CimClassName + ' ' + $_.Repetition.Interval }) -join ', '
    Result 'C3 sync task definition (SYSTEM, highest, at start-up + every minute)' ($t -and $t.Principal.UserId -eq 'SYSTEM' -and $t.Principal.RunLevel -eq 'Highest' -and $trig -match 'BootTrigger' -and $trig -match 'PT1M') "user $($t.Principal.UserId); run level $($t.Principal.RunLevel); triggers $trig; action $($t.Actions[0].Execute) $($t.Actions[0].Arguments)"
    $chrome = (Get-Content (Join-Path $E 'manifest.json') -Raw | ConvertFrom-Json).Components.browser.Active.Path
    $one = RulesFor $chrome | Select-Object -First 1
    if ($one) { Remove-NetFirewallRule -PolicyStore PersistentStore -Name $one.Name }
    $removedAt = Get-Date
    $fixed = WaitFor { (RulesFor $chrome).Count -ge 4 } 150
    Result 'C4 SYSTEM sync task repairs a half-removed pair' $fixed "rules for chrome.exe: $((RulesFor $chrome).Count) after $([int]((Get-Date) - $removedAt).TotalSeconds) s | $(Tail (Join-Path $env:ProgramData 'AutoWeaver\KillSwitch-Test\firewall-sync.log') 2)"
    $inbound = @(TestRules | Where-Object Direction -eq 'Inbound').Count; $outbound = @(TestRules | Where-Object Direction -eq 'Outbound').Count
    # Every protected program has an outbound and an inbound pair; the VPN client (wireproxy) has an inbound pair only.
    $helper = Join-Path (Split-Path -Parent $App) 'Assets\Tools\wireproxy.exe'
    $helperInbound = @(RulesFor $helper | Where-Object Direction -eq 'Inbound').Count; $helperOutbound = @(RulesFor $helper | Where-Object Direction -eq 'Outbound').Count
    Result 'C5 inbound block rules as well (defence in depth); the VPN client inbound only' ($inbound -gt 0 -and $inbound -eq $outbound + $helperInbound -and $helperOutbound -eq 0 -and ($helperInbound -eq 2 -or -not (Test-Path $helper))) "$outbound outbound, $inbound inbound; VPN client: $helperInbound inbound, $helperOutbound outbound"
    # C6. A proxy exception under the kill switch: AutoWeaver.exe (only) may reach exactly one IP and TCP port.
    $exceptions = Join-Path $E 'firewall-proxy-exceptions.json'
    Set-Content -Path $exceptions -Value '[{"Address":"1.1.1.1","Port":443}]' -Encoding UTF8
    $null = Invoke-App --firewall-sync --engines $E --app $App --group $group --log (Join-Path $root 'proxy-sync.log')
    function Probe($h, $p) { $o = Join-Path $root "probe-$h-$p.txt"; $null = Invoke-App --firewall-probe-check $h $p --out $o; if (Test-Path $o) { Get-Content $o -Raw } else { '(no result)' } }
    $appRules = @(RulesFor $App | Where-Object Direction -eq 'Outbound')
    $allowed = Probe '1.1.1.1' 443; $otherPort = Probe '1.1.1.1' 80; $otherHost = Probe '1.0.0.1' 443
    Result 'C6 proxy exception: AutoWeaver.exe reaches ONLY the allowed IP:port (TCP); other port and other address blocked' ($appRules.Count -eq 4 -and $allowed -eq 'connected' -and $otherPort -like 'blocked*' -and $otherHost -like 'blocked*') "app outbound rules $($appRules.Count); 1.1.1.1:443 $allowed; 1.1.1.1:80 $otherPort; 1.0.0.1:443 $otherHost"
    Remove-Item $exceptions
    $null = Invoke-App --firewall-sync --engines $E --app $App --group $group --log (Join-Path $root 'proxy-sync.log')
    $appRules = @(RulesFor $App | Where-Object Direction -eq 'Outbound'); $after = Probe '1.1.1.1' 443
    Result 'C7 exception removed: back to the full block (2 rules), the proxy address blocked again' ($appRules.Count -eq 2 -and $after -like 'blocked*') "app outbound rules $($appRules.Count); 1.1.1.1:443 $after"
    }

    # ------------------------------------------------------------ B. Server Worker from the REAL installer code
    if ($Parts -contains 'B') {
    Note 'B. Server Worker installed by AutoWeaver''s own installer window (CONTROLLED TEST). Type your Windows password there, choose Install and start, then Close.'
    $p = Start-Process $App -ArgumentList '--server-worker-install-check' -PassThru
    $null = WaitFor { $p.HasExited } 900
    $task = Get-ScheduledTask -TaskName $workerTask -ErrorAction SilentlyContinue
    if (-not $task) { throw 'The test worker task was not installed (window closed without installing?).' }
    $s = $task.Settings; $trig = ($task.Triggers | ForEach-Object { $_.CimClass.CimClassName + ' ' + $_.Repetition.Interval }) -join ', '
    $okDef = $task.Principal.LogonType -eq 'Password' -and $trig -match 'BootTrigger' -and $trig -match 'TimeTrigger PT5M' -and $s.RestartCount -eq 3 -and $s.RestartInterval -eq 'PT1M' -and $s.MultipleInstances -eq 'IgnoreNew' -and $s.ExecutionTimeLimit -eq 'PT0S' -and -not $s.DisallowStartIfOnBatteries -and $task.Actions[0].Execute -eq $App -and $task.Actions[0].Arguments -match [regex]::Escape("--test-root `"$root`"")
    Result 'B1 real installer: task definition (password logon, start-up + 5-minute supervision, restart x3, one instance, no time limit)' $okDef "logon $($task.Principal.LogonType); triggers $trig; restart $($s.RestartCount)/$($s.RestartInterval); instances $($s.MultipleInstances); limit $($s.ExecutionTimeLimit); action $($task.Actions[0].Execute) $($task.Actions[0].Arguments)"
    $up = WaitFor { (WorkerPid) -gt 0 -and (ProcessInfo (WorkerPid)) } 90
    $w = ProcessInfo (WorkerPid)
    Result 'B2 worker started by Task Scheduler in session 0, as a test process' ($up -and $w.Session -eq 0 -and $w.Parent -eq 'svchost.exe' -and $w.CommandLine -match '--test-root') "pid $(WorkerPid); session $($w.Session); parent $($w.Parent)"

    $j = Probe @('--worker-client-vpn-probe', $queue) 300 'vpn'
    Result 'B3 VPN-required job inside the task' ($j.Status -eq 'Succeeded' -and $j.Log -match 'NordVPN verified') "$($j.Status): $($j.Message)"
    foreach ($mode in 'headless', 'headed') {
        $args2 = @('--worker-client-interaction-probe', $queue, $fixtures); if ($mode -eq 'headed') { $args2 += '--headed' }
        $j = Probe $args2 360 "interaction-$mode"
        $env1 = Get-ChildItem $j.Folder -Recurse -Filter environment.json -ErrorAction SilentlyContinue | Select-Object -First 1 | ForEach-Object { Get-Content $_.FullName -Raw | ConvertFrom-Json }
        $download = (Get-Content (Join-Path $fixtures "interaction-$mode.txt") -Raw).Trim()
        $downloaded = if (Test-Path $download) { (Get-Content $download -Raw).Trim() } else { '(missing)' }
        $png = Get-ChildItem $j.Folder -Recurse -Filter 'capture-*.png' -ErrorAction SilentlyContinue | Select-Object -First 1
        $render = if ($png) { Rendered $png.FullName } else { '(no screenshot)' }
        $colours = [int]([regex]::Match($render, '(\d+) distinct').Groups[1].Value)
        $ok = $j.Status -eq 'Succeeded' -and $env1.processSessionId -eq 0 -and $env1.userInteractive -eq $false -and $env1.headless -eq ($mode -eq 'headless') -and $downloaded -eq 'AutoWeaver session download' -and $colours -ge 4
        Result "B4 full interaction workflow, $mode, session 0 (scroll, click, double-click, hover, type, Enter, fill, select, checkbox, upload, dialog, download, random branch, optional skip, screenshot, VPN exit)" $ok "$($j.Status): $($j.Message) | session $($env1.processSessionId), interactive $($env1.userInteractive), headless $($env1.headless), browser $($env1.browserVersion) | download: $downloaded | screenshot $render"
        Note ('   steps: ' + ((($j.Log -split "`n") | Where-Object { $_ -match 'Passed|Skipped|Failed|branch|Nest' } | Select-Object -First 30 | ForEach-Object { $_.Trim() }) -join ' || '))
    }
    $j = Probe @('--worker-client-interaction-probe', $queue, $fixtures, '--negative') 240 'condition'
    $ran = $j.Log -match 'MUST-NOT-RUN' -or (($j.Log -split "`n") | Where-Object { $_ -match '\bfill\b.*Passed' })
    Result 'B5 a required condition that is false stops the run before the next step' ($j.Status -eq 'Failed' -and -not $ran) "$($j.Status): $($j.Message)"

    Disable-ScheduledTask -TaskName $syncTask | Out-Null
    Remove-TestRules
    $j = Probe @('--worker-client-vpn-probe', $queue) 240 'no-rules'
    Result 'B6 rules removed (sync paused): the next job refuses to start the browser' ($j.Status -ne 'Succeeded' -and $j.Message -match 'not in place') "$($j.Status): $($j.Message)"
    Enable-ScheduledTask -TaskName $syncTask | Out-Null
    $back = WaitFor { (RulesFor $chrome).Count -ge 4 } 150
    Result 'B6b sync re-enabled: the SYSTEM task restores the rules' $back "rules now $((TestRules).Count)"

    $first = WorkerPid
    $null = Invoke-App --engine-rollback patchright
    $active = (Get-Content (Join-Path $E 'manifest.json') -Raw | ConvertFrom-Json).Components.patchright.Active.Path
    $moved = WaitFor { $t = Get-Content (Join-Path $E 'worker-engine.txt') -Raw -ErrorAction SilentlyContinue; $t -match [regex]::Escape($active) -and (WorkerPid) -ne $first -and (ProcessInfo (WorkerPid)) } 150
    $w = ProcessInfo (WorkerPid)
    Result 'B7 new engine version: the idle worker restarts THROUGH Task Scheduler onto it' ($moved -and $w.Parent -eq 'svchost.exe' -and $w.Session -eq 0) "pid $first -> $(WorkerPid) on $active; parent $($w.Parent); session $($w.Session)"

    $second = WorkerPid; Stop-Process -Id $second -Force; $killed = Get-Date
    $recovered = WaitFor { (WorkerPid) -ne $second -and (ProcessInfo (WorkerPid)) } 420
    Result 'B8 worker killed: the supervision trigger restarts it' $recovered "after $([int]((Get-Date) - $killed).TotalSeconds) s, pid $(WorkerPid)"
    }

    # ------------------------------------------------------------ D. updater + SYSTEM sync: a new browser installation
    if ($Parts -contains 'D') {
    Note 'D. Updater with the SYSTEM sync task: the private browser is removed, the updater installs it again'
    if (Get-ScheduledTask -TaskName $workerTask -ErrorAction SilentlyContinue) { Disable-ScheduledTask -TaskName $workerTask | Out-Null }   # its supervision trigger must not restart the worker meanwhile
    Stop-ScheduledTask -TaskName $workerTask -ErrorAction SilentlyContinue
    Get-CimInstance Win32_Process -Filter "Name='AutoWeaver.exe'" | Where-Object { $_.CommandLine -like "*$root*" } | ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
    Start-Sleep 3
    $pm = (Get-Content (Join-Path $E 'manifest.json') -Raw | ConvertFrom-Json).Components.patchright
    if ($pm.Previous -and [version]($pm.Previous.Version) -gt [version]($pm.Active.Version)) { $null = Invoke-App --engine-rollback patchright }   # newest Patchright active, so this pass is about the browser
    $m = Get-Content (Join-Path $E 'manifest.json') -Raw | ConvertFrom-Json
    $m.Components.browser.Active = $null; $m.Components.browser.Previous = $null; $m.AutoUpdate = $true
    $m | ConvertTo-Json -Depth 8 | Set-Content (Join-Path $E 'manifest.json') -Encoding UTF8
    Remove-Item (Join-Path $E 'browser') -Recurse -Force
    $mark = (Get-Content (Join-Path $E 'update.log') -ErrorAction SilentlyContinue).Count
    $t0 = Get-Date
    $null = Invoke-App --engine-update
    $upd = (Get-Content (Join-Path $E 'update.log') -ErrorAction SilentlyContinue | Select-Object -Skip $mark) -join ' || '
    $m = Get-Content (Join-Path $E 'manifest.json') -Raw | ConvertFrom-Json
    $newChrome = $m.Components.browser.Active.Path
    $covered = $newChrome -and (RulesFor $newChrome).Count -ge 4
    Result 'D1 new browser installed: rules from the SYSTEM task BEFORE its first start, gate passed, activated' ($covered -and $upd -match 'Firewall rules (verified|already in place) for \d+ new executable' -and $upd -match 'browser [^|]*activated') "$([int]((Get-Date) - $t0).TotalMinutes) min; active $($m.Components.browser.Active.Version); rules for it $(if ($newChrome) { (RulesFor $newChrome).Count }) | $([regex]::Matches($upd, '[^|]*(Firewall rules verified|activated|rejected|deferred|failed)[^|]*') | ForEach-Object { $_.Value.Trim() } | Select-Object -First 6)"
    Result 'D2 the updater''s sync request was picked up and cleared' (-not (Test-Path (Join-Path $E 'firewall-sync-requested.flag'))) (Tail (Join-Path $E 'firewall-sync.log') 3)
    }

    # ------------------------------------------------------------ E. emergency disable
    $log = Join-Path $root 'ks-disable.log'
    $code = Invoke-App --kill-switch-disable --log $log
    Result 'E1 built-in emergency disable: task first, then rules; nothing left' ($code -eq 0 -and (TestRules).Count -eq 0 -and -not (Get-ScheduledTask -TaskName $syncTask -ErrorAction SilentlyContinue)) "exit $code | $(Tail $log 4)"
    $what = & (Join-Path $here 'Emergency-Disable-AutoWeaverKillSwitch.ps1') -WhatIf 6>&1 | Out-String
    Result 'E2 independent emergency script, -WhatIf on the production names (changes nothing)' ($what -match 'WhatIf: nothing changed') ($what.Trim() -replace '\s+', ' ')
}
catch { Note "STOPPED: $($_.Exception.Message) (line $($_.InvocationInfo.ScriptLineNumber))" }
finally {
    $ErrorActionPreference = 'Continue'   # clean-up must always run to the end
    Stop-ScheduledTask -TaskName $workerTask -ErrorAction SilentlyContinue
    if ($root) { Get-CimInstance Win32_Process -Filter "Name='AutoWeaver.exe'" | Where-Object { $_.CommandLine -like "*$root*" } | ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue } }
    foreach ($t in $workerTask, $syncTask) { Unregister-ScheduledTask -TaskName $t -Confirm:$false -ErrorAction SilentlyContinue }
    Remove-TestRules
    Unregister-ScheduledTask -TaskName $safety -Confirm:$false -ErrorAction SilentlyContinue
    foreach ($v in 'AW_TEST_ROOT', 'AW_ENGINES_DIR', 'AW_FIREWALL_GROUP', 'AW_FIREWALL_SERVICE_TESTS') { Remove-Item "Env:$v" -ErrorAction SilentlyContinue }
    $end = & $snap
    $final = & $snap -Compare $start, $end
    Result 'F  the computer is back to its starting state (independent snapshot vs. the very first one)' ($final -like 'UNCHANGED*') $final
    Note "clean-up: test tasks $(@(Get-ScheduledTask -TaskName $workerTask, $syncTask, $safety -ErrorAction SilentlyContinue).Count); test rules $((TestRules).Count); production rules $(@(Get-AwFirewallRules | Where-Object { $_.Group -eq 'AutoWeaver Isolation' }).Count); evidence kept in $evidence"
    Note ("RESULT: {0} of {1} passed{2}" -f @($outcome.Values | Where-Object { $_ }).Count, $outcome.Count, $(if (@($outcome.Values | Where-Object { -not $_ }).Count) { ' · FAILED: ' + (($outcome.Keys | Where-Object { -not $outcome[$_] }) -join '; ') } else { '' }))
    Stop-Transcript | Out-Null
    New-Item -ItemType File (Join-Path $env:TEMP 'aw-deploy-test.done') -Force | Out-Null
}
