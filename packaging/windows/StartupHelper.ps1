# CamWall Startup Helper (Windows) - lets Settings > Add-ons "Start when this computer starts" turn the services'
# start at boot on or off. CamWall's service account (NT SERVICE\CamWall) can't change a service's configuration (that
# right would let it run any program as SYSTEM), so this task, running as SYSTEM, does exactly one job and trusts
# nothing: set the startup type of CamWall, CamWallNVR or CamWallAi (only these) to Automatic (delayed start) or Manual.
#  * The request (data\startup-request.json, written by CamWall) names one of those services and "auto" or "manual";
#    anything else is refused. A service set to Disabled is left alone (an administrator turned it off on purpose).
#  * The answer goes to a folder only SYSTEM/Administrators can write (%ProgramData%\CamWall\helper).
# Installed to "C:\Program Files\CamWall\tools\windows" (not writable by normal users) by the CamWall installer:
#   StartupHelper.ps1 -Install [-Account "NT SERVICE\CamWall"] [-DataDir <CamWall data folder>]   register the task
#   StartupHelper.ps1 -Remove                                                                     remove it (uninstall)
# The task runs: StartupHelper.ps1 -RequestFile <data>\startup-request.json -ResultDir <ProgramData>\CamWall\helper
param([switch]$Install, [switch]$Remove, [string]$Account = 'NT SERVICE\CamWall', [string]$DataDir = '',
      [string]$RequestFile = '', [string]$ResultDir = '')
$ErrorActionPreference = 'Stop'
$task = 'CamWall Startup Helper'
$me = $MyInvocation.MyCommand.Path
if ($DataDir -eq '') { $DataDir = Join-Path $env:ProgramData 'CamWall\data' }
if ($ResultDir -eq '') { $ResultDir = Join-Path $env:ProgramData 'CamWall\helper' }

if ($Remove) {
  schtasks /delete /tn "$task" /f 2>&1 | Out-Null
  Remove-Item -Force -ErrorAction SilentlyContinue (Join-Path $ResultDir 'startup-result.json')
  exit 0
}

if ($Install) {
  # Runs this script as SYSTEM. The service account may read and start the task (GRGX) but not change it.
  $sid = (New-Object Security.Principal.NTAccount($Account)).Translate([Security.Principal.SecurityIdentifier]).Value
  $svc = New-Object -ComObject Schedule.Service
  $svc.Connect()
  $def = $svc.NewTask(0)
  $def.RegistrationInfo.Description = 'Turns starting CamWall and its add-ons with Windows on or off. Started by CamWall from Settings > Add-ons.'
  $def.Settings.ExecutionTimeLimit = 'PT1M'
  $def.Settings.DisallowStartIfOnBatteries = $false
  $def.Settings.StopIfGoingOnBatteries = $false
  $def.Settings.MultipleInstances = 2
  $def.Principal.RunLevel = 1
  $act = $def.Actions.Create(0)
  $act.Path = "$env:SystemRoot\System32\WindowsPowerShell\v1.0\powershell.exe"
  $act.Arguments = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File `"$me`" -RequestFile `"$(Join-Path $DataDir 'startup-request.json')`" -ResultDir `"$ResultDir`""
  $sddl = "D:(A;;FA;;;SY)(A;;FA;;;BA)(A;;GRGX;;;$sid)"
  $svc.GetFolder('\').RegisterTaskDefinition($task, $def, 6, 'SYSTEM', $null, 5, $sddl) | Out-Null
  Write-Host "Task '$task' registered (runs as SYSTEM; $Account may start it)."
  exit 0
}

if ($RequestFile -eq '') { Write-Host 'Use -Install, -Remove, or -RequestFile <file> (as the task does).'; exit 1 }

# Results folder: SYSTEM and Administrators write; Users (incl. the service account) read. (The Network Helper uses
# the same folder and permissions.)
if (-not (Test-Path $ResultDir)) { New-Item -ItemType Directory $ResultDir | Out-Null }
$acl = New-Object Security.AccessControl.DirectorySecurity
$acl.SetAccessRuleProtection($true, $false)
foreach ($who in 'S-1-5-18', 'S-1-5-32-544') {
  $acl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule((New-Object Security.Principal.SecurityIdentifier($who)), 'FullControl', 'ContainerInherit,ObjectInherit', 'None', 'Allow')))
}
$acl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule((New-Object Security.Principal.SecurityIdentifier('S-1-5-32-545')), 'ReadAndExecute', 'ContainerInherit,ObjectInherit', 'None', 'Allow')))
Set-Acl $ResultDir $acl
$resultFile = Join-Path $ResultDir 'startup-result.json'
$id = ''

function Write-Result($ok, $err) {
  $o = [ordered]@{ id = $id; ok = $ok; error = $err; time = (Get-Date).ToString('o') }
  [IO.File]::WriteAllText($resultFile, ($o | ConvertTo-Json -Depth 2))
}

try {
  $item = Get-Item -LiteralPath $RequestFile
  if ($item.Length -gt 4096 -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'request file rejected' }
  try { $r = [IO.File]::ReadAllText($RequestFile) | ConvertFrom-Json } catch { throw 'request file is not valid' }
  if ("$($r.id)" -notmatch '^[A-Za-z0-9_-]{1,40}$') { throw 'request id is not valid' }
  $id = "$($r.id)"
  $name = @('CamWall', 'CamWallNVR', 'CamWallAi') | Where-Object { $_ -eq "$($r.service)" } | Select-Object -First 1
  if (-not $name) { throw 'only CamWall, CamWallNVR and CamWallAi can be changed' }
  $start = "$($r.start)"
  if ($start -ne 'auto' -and $start -ne 'manual') { throw 'start must be auto or manual' }
  $s = Get-Service -Name $name -ErrorAction SilentlyContinue
  if (-not $s) { throw "service $name is not installed" }
  if ("$($s.StartType)" -eq 'Disabled') { throw "service $name is set to Disabled; an administrator can change that in Services (services.msc)" }
  $type = if ($start -eq 'auto') { 'delayed-auto' } else { 'demand' }
  $out = & "$env:SystemRoot\System32\sc.exe" config $name start= $type 2>&1
  if ($LASTEXITCODE -ne 0) { throw "sc config $name start= $type failed ($LASTEXITCODE): $out" }
  Write-Result $true $null
  exit 0
} catch {
  Write-Result $false "$($_.Exception.Message)"
  exit 2
}
