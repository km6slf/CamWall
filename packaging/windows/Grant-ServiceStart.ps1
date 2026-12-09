# Lets the CamWall service start an add-on's service (CamWall 2.2: CamWall starts the add-ons installed on the same
# computer when it starts). Run by the NVR and AI installers, as administrator, after "sc create":
#   Grant-ServiceStart.ps1 -Service CamWallNVR
# Adds one entry to the add-on service's permissions: CamWall's service account (NT SERVICE\CamWall) may query and
# start it (not stop, change or delete it). The account's SID comes from its name ("sc showsid"), so this works whether
# CamWall is installed before or after the add-on. Running it again changes nothing.
param(
  [Parameter(Mandatory = $true)][string]$Service,
  [string]$Hub = 'CamWall'
)
$ErrorActionPreference = 'Stop'
$sid = ((& sc.exe showsid $Hub) | Select-String -Pattern 'S-1-5-80-[0-9-]+').Matches | Select-Object -First 1 -ExpandProperty Value
if (-not $sid) { Write-Warning "Could not work out the SID of NT SERVICE\$Hub"; exit 1 }
$sddl = ((& sc.exe sdshow $Service) | Where-Object { $_.Trim() -ne '' }) -join ''
$sddl = $sddl.Trim()
if (-not $sddl.StartsWith('D:')) { Write-Warning "Could not read the permissions of service $Service"; exit 1 }
if ($sddl.Contains(";$sid)")) { exit 0 }
# CC query config, LC query status, RP start, RC read permissions
$ace = "(A;;CCLCRPRC;;;$sid)"
$i = $sddl.IndexOf('S:')
$new = if ($i -ge 0) { $sddl.Substring(0, $i) + $ace + $sddl.Substring($i) } else { $sddl + $ace }
& sc.exe sdset $Service $new | Out-Null
if ($LASTEXITCODE -ne 0) { Write-Warning "sc sdset $Service failed ($LASTEXITCODE)"; exit 1 }
