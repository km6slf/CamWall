# Builds CamWall and its add-ons for Windows into dist\ (the Setup.exe files need Inno Setup 6).
#   powershell -ExecutionPolicy Bypass -File packaging\windows\build.ps1 [-Product CamWall|NVR|AI|All]
# CamWall (the default): dist\win-x64, CamWall-<v>-windows-x64-portable.zip and CamWall-<v>-windows-x64-setup.exe
# NVR:                   dist\nvr-win-x64 and CamWallNVR-<v>-windows-x64-setup.exe
# AI:                    dist\ai-win-x64 and CamWallAI-<v>-windows-x64-setup.exe. Runs src\CamWall.Ai\tools\get-models.ps1
#                        first (YOLOX-S ONNX), and builds native\memx-shim when the MemryX SDK and the Visual Studio C++
#                        tools are present; models\memryx\yolox_s.dfp is included when it exists (see models\README.md).
param([ValidateSet('CamWall', 'NVR', 'AI', 'All')][string]$Product = 'CamWall')
$ErrorActionPreference = 'Stop'
$repo = Resolve-Path (Join-Path $PSScriptRoot '..\..')
$iscc = Get-ChildItem 'C:\Program Files (x86)\Inno Setup 6\ISCC.exe', 'C:\Program Files\Inno Setup 6\ISCC.exe', "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe" -ErrorAction SilentlyContinue | Select-Object -First 1
if (-not $iscc) { Write-Host 'Inno Setup 6 not found: skipping the Setup.exe files (install it from https://jrsoftware.org/isdl.php).' -ForegroundColor Yellow }

# Version from the project file (<InformationalVersion> first when asked, then <Version>).
function Get-ProjectVersion([string]$proj, [string[]]$props = @('Version')) {
  $groups = ([xml](Get-Content $proj)).Project.PropertyGroup
  foreach ($p in $props) {
    $v = $groups | ForEach-Object { $_.$p } | Where-Object { $_ } | Select-Object -First 1
    if ($v) { return $v }
  }
  throw "No version in $proj"
}

function Publish-Project([string]$proj, [string]$out) {
  if (Test-Path $out) { Remove-Item -Recurse -Force $out }
  dotnet publish $proj -c Release -r win-x64 -o $out -nologo -v q
  if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed: $proj" }
}

function Build-Installer([string]$iss, [string]$version, [string]$out, [string]$name) {
  if (-not $iscc) { return }
  & $iscc.FullName "/DAppVersion=$version" "/DSourceDir=$out" (Join-Path $PSScriptRoot $iss)
  if ($LASTEXITCODE -ne 0) { throw "Inno Setup failed: $iss" }
  Write-Host "Installer: $(Join-Path $repo "dist\$name-$version-windows-x64-setup.exe")"
}

function Build-CamWall {
  $proj = Join-Path $repo 'src\CamWall\CamWall.csproj'
  $version = Get-ProjectVersion $proj
  $out = Join-Path $repo 'dist\win-x64'
  Publish-Project $proj $out

  # Portable zip: add a config.json (makes the folder its own home) and a start script.
  $portable = Join-Path $repo "dist\CamWall-$version-windows-x64-portable"
  if (Test-Path $portable) { Remove-Item -Recurse -Force $portable }
  Copy-Item $out $portable -Recurse
  Copy-Item (Join-Path $out 'config.example.json') (Join-Path $portable 'config.json')
  Copy-Item (Join-Path $PSScriptRoot 'run-portable.cmd') (Join-Path $portable 'CamWall.cmd')
  $zip = "$portable.zip"
  if (Test-Path $zip) { Remove-Item $zip }
  Compress-Archive -Path "$portable\*" -DestinationPath $zip
  Remove-Item -Recurse -Force $portable
  Write-Host "Portable: $zip"

  Build-Installer 'CamWall.iss' $version $out 'CamWall'
}

function Build-Nvr {
  $proj = Join-Path $repo 'src\CamWall.Nvr\CamWall.Nvr.csproj'
  $version = Get-ProjectVersion $proj
  $out = Join-Path $repo 'dist\nvr-win-x64'
  Publish-Project $proj $out
  # the installer copies it to %ProgramData%\CamWallNVR\config.json when there is none
  Copy-Item (Join-Path $PSScriptRoot '..\nvr.config.example.json') (Join-Path $out 'config.example.json')
  Build-Installer 'CamWallNVR.iss' $version $out 'CamWallNVR'
}

function Build-Ai {
  $ai = Join-Path $repo 'src\CamWall.Ai'
  $proj = Join-Path $ai 'CamWall.Ai.csproj'
  $version = Get-ProjectVersion $proj @('InformationalVersion', 'Version')
  $out = Join-Path $repo 'dist\ai-win-x64'

  & (Join-Path $ai 'tools\get-models.ps1')
  $shim = Join-Path $repo 'native\memx-shim'
  if (Test-Path 'C:\Program Files\MemryX\include') {
    & (Join-Path $shim 'build.cmd')
    if ($LASTEXITCODE -ne 0) { Write-Host 'memx-shim did not build: the MemryX backend will be unavailable.' -ForegroundColor Yellow }
  }

  Publish-Project $proj $out
  # a Linux shim left in native\memx-shim\build is of no use here
  Remove-Item (Join-Path $out 'libmemx_shim.so') -ErrorAction SilentlyContinue
  # the installer copies it to %ProgramData%\CamWallAI\config.json when there is none
  Copy-Item (Join-Path $PSScriptRoot '..\ai.config.example.json') (Join-Path $out 'config.example.json')
  Build-Installer 'CamWallAI.iss' $version $out 'CamWallAI'
}

$products = if ($Product -eq 'All') { @('CamWall', 'NVR', 'AI') } else { @($Product) }
foreach ($p in $products) {
  Write-Host "== $p" -ForegroundColor Cyan
  switch ($p) {
    'CamWall' { Build-CamWall }
    'NVR' { Build-Nvr }
    'AI' { Build-Ai }
  }
}
