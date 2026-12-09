# CamWall network setup for Windows (run by the installer; safe to run again). Needs administrator rights.
#   -Install            register the "CamWall Network Helper" task and apply the current network options
#   -ApplyRequest <f>   apply one request once (Settings' "Ask for approval on this computer", portable copies)
#   -Remove             remove the task and the firewall rule (uninstall)
# -Account: the Windows account CamWall runs as (installer: "NT SERVICE\CamWall"; portable: the current user).
param([switch]$Install, [string]$ApplyRequest = '', [switch]$Remove,
      [string]$Account = '', [string]$Program = '', [string]$DataDir = '')
$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$appDir = Split-Path -Parent (Split-Path -Parent $here)                     # ...\CamWall (tools\windows is inside it)
if ($Program -eq '') { $Program = Join-Path $appDir 'CamWall.exe' }
if ($DataDir -eq '') { $DataDir = Join-Path $env:ProgramData 'CamWall\data' }
if ($Account -eq '') { $Account = [Security.Principal.WindowsIdentity]::GetCurrent().Name }
$helper = Join-Path $here 'NetworkHelper.ps1'
$resultDir = Join-Path $env:ProgramData 'CamWall\helper'
$task = 'CamWall Network Helper'
$request = Join-Path $DataDir 'network-request.json'

$admin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $admin) { Write-Host 'Run this as an administrator.' -ForegroundColor Yellow; exit 1 }

function Show-Result {
  $rf = Join-Path $resultDir 'network-result.json'
  if (Test-Path $rf) { $r = Get-Content -Raw $rf | ConvertFrom-Json; foreach ($l in @($r.log)) { if ($l) { Write-Host $l } }; if (-not $r.ok) { Write-Host "FAILED: $($r.error)" -ForegroundColor Red } }
}

if ($ApplyRequest) {
  & $helper -RequestFile $ApplyRequest -Program $Program -ResultDir $resultDir
  Show-Result
  exit $LASTEXITCODE
}

if ($Remove) {
  Get-NetFirewallRule -DisplayName 'CamWall' -ErrorAction SilentlyContinue | Remove-NetFirewallRule
  Get-NetFirewallRule -DisplayName 'CamWall (TCP *)' -ErrorAction SilentlyContinue | Remove-NetFirewallRule
  Get-NetFirewallRule -DisplayName 'CamWall (mDNS)' -ErrorAction SilentlyContinue | Remove-NetFirewallRule
  Get-NetFirewallRule -DisplayName 'CamWall time server' -ErrorAction SilentlyContinue | Remove-NetFirewallRule
  $marker = Join-Path $resultDir 'w32time-before.json'
  if (Test-Path $marker) {
    # put Windows Time back the way it was before CamWall's time server
    $before = Get-Content -Raw $marker | ConvertFrom-Json
    $w32 = 'HKLM:\SYSTEM\CurrentControlSet\Services\W32Time'
    Set-ItemProperty "$w32\TimeProviders\NtpServer" -Name Enabled -Value $(if ($null -ne $before.enabled) { [int]$before.enabled } else { 0 }) -Type DWord
    Set-ItemProperty "$w32\Config" -Name AnnounceFlags -Value $(if ($null -ne $before.announce) { [int]$before.announce } else { 10 }) -Type DWord
    Restart-Service W32Time -Force -ErrorAction SilentlyContinue
  }
  schtasks /delete /tn "$task" /f 2>&1 | Out-Null
  if (Test-Path $resultDir) { Remove-Item -Recurse -Force $resultDir }
  Write-Host 'Removed the CamWall firewall rules and network helper task.'
  exit 0
}

if ($Install) {
  # Task runs the helper as SYSTEM. The service account may read and start it (GRGX) but not change it.
  $sid = (New-Object Security.Principal.NTAccount($Account)).Translate([Security.Principal.SecurityIdentifier]).Value
  $svc = New-Object -ComObject Schedule.Service
  $svc.Connect()
  $def = $svc.NewTask(0)
  $def.RegistrationInfo.Description = 'Updates the CamWall Windows Firewall rule when its network settings change. Started by CamWall from Settings > Network.'
  $def.Settings.ExecutionTimeLimit = 'PT2M'
  $def.Settings.DisallowStartIfOnBatteries = $false
  $def.Settings.StopIfGoingOnBatteries = $false
  $def.Settings.MultipleInstances = 2
  $def.Principal.RunLevel = 1
  $act = $def.Actions.Create(0)
  $act.Path = "$env:SystemRoot\System32\WindowsPowerShell\v1.0\powershell.exe"
  $act.Arguments = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File `"$helper`" -RequestFile `"$request`" -Program `"$Program`" -ResultDir `"$resultDir`""
  $sddl = "D:(A;;FA;;;SY)(A;;FA;;;BA)(A;;GRGX;;;$sid)"
  $svc.GetFolder('\').RegisterTaskDefinition($task, $def, 6, 'SYSTEM', $null, 5, $sddl) | Out-Null
  Write-Host "Task '$task' registered (runs as SYSTEM; $Account may start it)."
  # First rules: CamWall's defaults until Settings changes them (private and domain networks, as the add-ons' installers
  # use; port from config.json).
  $port = 8088
  try { $cfg = Get-Content -Raw (Join-Path (Split-Path $DataDir) 'config.json') | ConvertFrom-Json; if ($cfg.port) { $port = [int]$cfg.port } } catch { }
  New-Item -ItemType Directory -Force $DataDir | Out-Null
  $init = Join-Path $env:TEMP 'camwall-initial-request.json'
  [IO.File]::WriteAllText($init, (@{ id = 'setup'; access = 'network'; port = $port; profiles = @('Private', 'Domain');
    allowed = @('10.0.0.0/8', '172.16.0.0/12', '192.168.0.0/16', '100.64.0.0/10', 'fc00::/7', 'fe80::/10') } | ConvertTo-Json))
  & $helper -RequestFile $init -Program $Program -ResultDir $resultDir
  Remove-Item $init
  Show-Result
  exit 0
}

Write-Host 'Use -Install, -ApplyRequest <file> or -Remove.'
exit 1
