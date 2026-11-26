<#
.SYNOPSIS
  EMERGENCY ROLLBACK of AutoWeaver's firewall kill switch. Run as administrator. Independent of AutoWeaver: it uses
  only built-in Windows commands, so it works even if AutoWeaver.exe is missing, damaged or blocked.
  Removes: the "AutoWeaver Isolation" firewall rules, the "AutoWeaver-Firewall-Sync" task and the machine policy
  HKLM\SOFTWARE\AutoWeaver\FirewallEnforcement. Nothing else is touched (no other rules, no RDP, no adapters).
  Afterwards AutoWeaver still uses its VPN gateway and kill switch inside the app, but Windows no longer enforces it.
  0.20.4: the rules are found in the registry rule store and removed one by one by their ID; the firewall service is
  never asked to list rules (that listing crashed it on 21 Nov 2026). Only when the store cannot be read does it fall
  back to removing the group by name.
#>
param([switch]$WhatIf)
$ErrorActionPreference = 'Continue'
if (-not ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Run as administrator.' }
$group = 'AutoWeaver Isolation'; $task = 'AutoWeaver-Firewall-Sync'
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
function Get-GroupRuleIds { @(Get-AwFirewallRules | Where-Object { $_.Store -eq 'local' -and $_.Group -eq $group } | ForEach-Object { $_.Name }) }
$readable = $true
try { $ids = Get-GroupRuleIds } catch { $readable = $false; $ids = @(); Write-Host "The rule store could not be read ($($_.Exception.Message)); the group will be removed by name instead." }
Write-Host "Rules in '$group': $(if ($readable) { $ids.Count } else { 'unknown' }); sync task present: $([bool](Get-ScheduledTask -TaskName $task -ErrorAction SilentlyContinue)); machine policy: $((Get-ItemProperty 'HKLM:\SOFTWARE\AutoWeaver' -ErrorAction SilentlyContinue).FirewallEnforcement)"
if ($WhatIf) { Write-Host 'WhatIf: nothing changed.'; return }
# The task first, so it cannot re-add rules while they are being removed.
Unregister-ScheduledTask -TaskName $task -Confirm:$false -ErrorAction SilentlyContinue
if ($readable) { foreach ($id in $ids) { Remove-NetFirewallRule -PolicyStore PersistentStore -Name $id -ErrorAction Continue } }
else { Remove-NetFirewallRule -Group $group -ErrorAction SilentlyContinue }
# 0.20.5: removal by ID assumes a rule's registry value name is its NetSecurity name (true for every rule AutoWeaver
# creates, which are named explicitly). If rules of the group are still listed afterwards, that assumption failed for
# them: as the last resort the group is removed by name (this asks the firewall service to find the group's rules).
if ($readable -and $ids.Count -gt 0) {
    $still = try { @(Get-GroupRuleIds) } catch { @() }
    if ($still.Count -gt 0) {
        Write-Host "$($still.Count) rule(s) are still listed after removal by ID; removing the group by name as the last resort."
        Remove-NetFirewallRule -Group $group -ErrorAction SilentlyContinue
    }
}
Remove-ItemProperty -Path 'HKLM:\SOFTWARE\AutoWeaver' -Name 'FirewallEnforcement' -ErrorAction SilentlyContinue
$left = try { (Get-GroupRuleIds).Count } catch { -1 }
Write-Host "Done. Rules left: $(if ($left -lt 0) { 'unknown (rule store unreadable)' } else { $left }); sync task present: $([bool](Get-ScheduledTask -TaskName $task -ErrorAction SilentlyContinue)); machine policy present: $([bool]((Get-ItemProperty 'HKLM:\SOFTWARE\AutoWeaver' -ErrorAction SilentlyContinue).FirewallEnforcement))"
Write-Host 'If a user-level setting also requires enforcement, set it off in AutoWeaver: Settings > Browser & engine updates (manifest FirewallEnforcement).'
if ($left -ne 0) { exit 1 }
