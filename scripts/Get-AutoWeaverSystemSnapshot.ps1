<#
.SYNOPSIS
  Read-only. Captures what an AutoWeaver preview or preflight must leave unchanged, using built-in Windows commands only
  (independent of AutoWeaver's own comparison): firewall rules and profiles, scheduled task definitions, AutoWeaver's
  machine policy, the engines and data folders (except the worker's queue), adapters, DHCP, addresses, DNS, gateways,
  routes and the WinHTTP proxy. Compare two snapshots with -Compare.
.EXAMPLE
  $a = .\Get-AutoWeaverSystemSnapshot.ps1; <run the preview>; $b = .\Get-AutoWeaverSystemSnapshot.ps1
  .\Get-AutoWeaverSystemSnapshot.ps1 -Compare $a, $b
#>
param([string]$Engines = (Join-Path $env:LOCALAPPDATA 'AutoWeaver\Engines'), [string]$Data = (Join-Path $env:LOCALAPPDATA 'AutoWeaver'), [object[]]$Compare)
if ($Compare) {
    $a, $b = $Compare
    $changed = @($a.Keys | Where-Object { $a[$_] -ne $b[$_] })
    if ($changed.Count -eq 0) { "UNCHANGED: $($a.Keys.Count) areas identical ($(($a.Keys | Sort-Object) -join ', '))" }
    else { foreach ($k in $changed) { $x = $a[$k] -split "`n"; $y = $b[$k] -split "`n"; "CHANGED: $k :: removed/changed $((Compare-Object $x $y | Where-Object SideIndicator -eq '<=' | Select-Object -First 3).InputObject -join ' | ') :: added $((Compare-Object $x $y | Where-Object SideIndicator -eq '=>' | Select-Object -First 3).InputObject -join ' | ')" } }
    return
}
function Tree($root, $skip) {
    if (-not (Test-Path -LiteralPath $root)) { return '(absent)' }
    (Get-ChildItem -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue | Where-Object { -not $skip -or $_.FullName -notlike (Join-Path $root $skip) + '*' } |
        ForEach-Object { "$($_.FullName.Substring($root.Length))|$(if ($_.PSIsContainer) { 'dir' } else { $_.Length })|$($_.LastWriteTimeUtc.Ticks)" } | Sort-Object) -join "`n"
}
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
$s = [ordered]@{}
$s['firewall rules'] = try { (Get-AwFirewallRules | ForEach-Object { "$($_.Store)|$($_.Name)|$($_.Group)|$($_.Enabled)|$($_.Action)|$($_.Direction)|$($_.Program)" } | Sort-Object) -join "`n" } catch { '(rule store unreadable)' }
$s['firewall profiles'] = (Get-NetFirewallProfile | ForEach-Object { "$($_.Name)|$($_.Enabled)|$($_.DefaultOutboundAction)|$($_.DefaultInboundAction)" }) -join "`n"
$s['scheduled tasks'] = (Get-ScheduledTask -ErrorAction SilentlyContinue | ForEach-Object { "$($_.TaskPath)$($_.TaskName)|$($_.Settings.Enabled)|$(($_.Triggers | ForEach-Object { $_.CimClass.CimClassName + $_.Repetition.Interval }) -join ',')|$(($_.Actions | ForEach-Object { $_.Execute + ' ' + $_.Arguments }) -join ',')" } | Sort-Object) -join "`n"
$s['machine policy'] = try { ((Get-ItemProperty 'HKLM:\SOFTWARE\AutoWeaver' -ErrorAction Stop).PSObject.Properties | Where-Object Name -notlike 'PS*' | ForEach-Object { "$($_.Name)=$($_.Value)" }) -join ',' } catch { '(no key)' }
$s['engines folder'] = Tree $Engines $null
$s['data folder'] = Tree $Data 'BackgroundRuns'
$s['adapters'] = (Get-NetAdapter -ErrorAction SilentlyContinue | ForEach-Object { "$($_.Name)|$($_.Status)|$($_.MacAddress)" } | Sort-Object) -join "`n"
$s['DHCP'] = (Get-NetIPInterface -ErrorAction SilentlyContinue | ForEach-Object { "$($_.InterfaceAlias)|$($_.AddressFamily)|$($_.Dhcp)" } | Sort-Object) -join "`n"
$s['addresses'] = (Get-NetIPAddress -ErrorAction SilentlyContinue | ForEach-Object { "$($_.InterfaceAlias)|$($_.IPAddress)/$($_.PrefixLength)|$($_.PrefixOrigin)" } | Sort-Object) -join "`n"
$s['DNS servers'] = (Get-DnsClientServerAddress -ErrorAction SilentlyContinue | ForEach-Object { "$($_.InterfaceAlias)|$($_.AddressFamily)|$($_.ServerAddresses -join ',')" } | Sort-Object) -join "`n"
$s['routes'] = (Get-NetRoute -ErrorAction SilentlyContinue | ForEach-Object { "$($_.DestinationPrefix)|$($_.NextHop)|$($_.InterfaceIndex)|$($_.RouteMetric)|$($_.Store)" } | Sort-Object) -join "`n"
$s['WinHTTP proxy'] = (netsh winhttp show proxy) -join "`n"
$s
