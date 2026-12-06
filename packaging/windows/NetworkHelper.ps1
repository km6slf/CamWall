# CamWall Network Helper (Windows) - runs as SYSTEM, so it does exactly one job and trusts nothing:
# make the Windows Firewall rule "CamWall" match CamWall's network options, read from a request file CamWall writes.
#  * The rule is tied to the CamWall program (-Program, fixed at install) AND its port: other programs get nothing.
#  * Every value from the request is validated; nothing from it is echoed back.
#  * Answers go to a folder only SYSTEM/Administrators can write (-ResultDir, fixed at install).
# Installed to "C:\Program Files\CamWall\tools\windows" (not writable by normal users) and started by the scheduled
# task "CamWall Network Helper", which CamWall's service account may run but not change.
param(
  [Parameter(Mandatory = $true)][string]$RequestFile,
  [Parameter(Mandatory = $true)][string]$Program,
  [Parameter(Mandatory = $true)][string]$ResultDir
)
$ErrorActionPreference = 'Stop'
$rule = 'CamWall'

# Results folder: SYSTEM and Administrators write; Users (incl. the service account) read.
if (-not (Test-Path $ResultDir)) { New-Item -ItemType Directory $ResultDir | Out-Null }
$acl = New-Object Security.AccessControl.DirectorySecurity
$acl.SetAccessRuleProtection($true, $false)
foreach ($who in 'S-1-5-18', 'S-1-5-32-544') {
  $acl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule((New-Object Security.Principal.SecurityIdentifier($who)), 'FullControl', 'ContainerInherit,ObjectInherit', 'None', 'Allow')))
}
$acl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule((New-Object Security.Principal.SecurityIdentifier('S-1-5-32-545')), 'ReadAndExecute', 'ContainerInherit,ObjectInherit', 'None', 'Allow')))
Set-Acl $ResultDir $acl
$resultFile = Join-Path $ResultDir 'network-result.json'
$log = New-Object System.Collections.Generic.List[string]
$id = ''

function Write-Result($ok, $err) {
  $o = [ordered]@{ id = $id; ok = $ok; error = $err; log = $log; time = (Get-Date).ToString('o') }
  [IO.File]::WriteAllText($resultFile, ($o | ConvertTo-Json -Depth 3))
}

try {
  $item = Get-Item -LiteralPath $RequestFile
  if ($item.Length -gt 65536 -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'request file rejected' }
  try { $r = [IO.File]::ReadAllText($RequestFile) | ConvertFrom-Json } catch { throw 'request file is not valid' }
  if ("$($r.id)" -notmatch '^[A-Za-z0-9_-]{1,40}$') { throw 'request id is not valid' }
  $id = "$($r.id)"
  $access = "$($r.access)"
  if ($access -ne 'local' -and $access -ne 'network') { throw 'access must be local or network' }
  $port = 0
  if (-not [int]::TryParse("$($r.port)", [ref]$port) -or $port -lt 1 -or $port -gt 65535) { throw 'port must be 1-65535' }
  $profiles = @()
  foreach ($p in @($r.profiles)) { if (@('Private', 'Domain', 'Public') -ccontains "$p" -and $profiles -notcontains "$p") { $profiles += "$p" } }
  if ($profiles.Count -eq 0) { $profiles = @('Private') }
  $remote = @()
  foreach ($c in @($r.allowed)) {
    $s = "$c".Trim(); if ($s -eq '') { continue }
    $parts = $s.Split('/'); $ip = $null; $pre = 0
    if ($parts.Count -gt 2 -or -not [Net.IPAddress]::TryParse($parts[0], [ref]$ip)) { throw 'an allowed address is not valid' }
    $max = if ($ip.AddressFamily -eq 'InterNetwork') { 32 } else { 128 }
    if ($parts.Count -eq 2 -and (-not [int]::TryParse($parts[1], [ref]$pre) -or $pre -lt 0 -or $pre -gt $max)) { throw 'an allowed range is not valid' }
    $remote += $s
  }
  if ($remote.Count -gt 32) { throw 'too many allowed ranges' }

  # Replace the rule (and any rules from CamWall 1.x, which were named "CamWall (TCP <port>)").
  Get-NetFirewallRule -DisplayName $rule -ErrorAction SilentlyContinue | Remove-NetFirewallRule
  Get-NetFirewallRule -DisplayName 'CamWall (TCP *)' -ErrorAction SilentlyContinue | Remove-NetFirewallRule
  if ($access -eq 'local') {
    $log.Add('Network access off: CamWall answers this computer only. Firewall rule removed.')
  } else {
    $ra = if ($remote.Count) { $remote } else { 'Any' }
    New-NetFirewallRule -DisplayName $rule -Description 'CamWall camera wall (managed from CamWall Settings > Network)' -Direction Inbound `
      -Program $Program -Protocol TCP -LocalPort $port -Action Allow -Profile $profiles -RemoteAddress $ra | Out-Null
    $log.Add("Firewall: CamWall may accept TCP $port on $($profiles -join ', ') networks, from " + $(if ($remote.Count) { $remote -join ', ' } else { 'any address' }) + '.')
  }
  Write-Result $true $null
  exit 0
} catch {
  Write-Result $false "$($_.Exception.Message)"
  exit 2
}
