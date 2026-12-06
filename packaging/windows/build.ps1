# Builds CamWall for Windows: dist\win-x64 (portable folder + zip) and the Setup.exe (needs Inno Setup 6).
#   powershell -ExecutionPolicy Bypass -File packaging\windows\build.ps1
$ErrorActionPreference = 'Stop'
$repo = Resolve-Path (Join-Path $PSScriptRoot '..\..')
$proj = Join-Path $repo 'src\CamWall\CamWall.csproj'
$version = ([xml](Get-Content $proj)).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
$out = Join-Path $repo 'dist\win-x64'
if (Test-Path $out) { Remove-Item -Recurse -Force $out }

dotnet publish $proj -c Release -r win-x64 -o $out -nologo -v q
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed' }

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

$iscc = Get-ChildItem 'C:\Program Files (x86)\Inno Setup 6\ISCC.exe', 'C:\Program Files\Inno Setup 6\ISCC.exe', "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe" -ErrorAction SilentlyContinue | Select-Object -First 1
if (-not $iscc) { Write-Host 'Inno Setup 6 not found: skipping Setup.exe (install it from https://jrsoftware.org/isdl.php).' -ForegroundColor Yellow; exit 0 }
& $iscc.FullName "/DAppVersion=$version" "/DSourceDir=$out" (Join-Path $PSScriptRoot 'CamWall.iss')
if ($LASTEXITCODE -ne 0) { throw 'Inno Setup failed' }
Write-Host "Installer: $(Join-Path $repo "dist\CamWall-$version-windows-x64-setup.exe")"
