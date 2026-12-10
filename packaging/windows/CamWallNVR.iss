; CamWall NVR installer for Windows (Inno Setup 6). Build with: packaging\windows\build.ps1 -Product NVR
; Installs the NVR as a Windows service under its own virtual account "NT SERVICE\CamWallNvr" with write access only
; to its data and recordings folder, and Windows Firewall rules tied to CamWallNVR.exe (TCP, and mDNS so CamWall can
; find it; private and domain networks, private address ranges). Offers ffmpeg through winget, and uses one that
; CamWall's or CamWall AI's installer set up (tools\windows\Install-Ffmpeg.ps1, "C:\Program Files\CamWall ffmpeg");
; no AI libraries (those come with CamWall AI).

#ifndef AppVersion
  #define AppVersion "0.1.0"
#endif
#ifndef SourceDir
  #define SourceDir "..\..\dist\nvr-win-x64"
#endif

[Setup]
AppId={{B3D2E8A4-7C51-4F0E-9A6D-1E4C2B8F7D35}
AppName=CamWall NVR
AppVersion={#AppVersion}
AppPublisher=CamWall contributors
AppPublisherURL=https://github.com/km6slf/CamWall
DefaultDirName={autopf}\CamWall NVR
DefaultGroupName=CamWall NVR
DisableProgramGroupPage=yes
LicenseFile=..\..\LICENSE
OutputDir=..\..\dist
OutputBaseFilename=CamWallNVR-{#AppVersion}-windows-x64-setup
Compression=lzma2/max
SolidCompression=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=admin
MinVersion=10.0.17763
WizardStyle=modern
UninstallDisplayIcon={app}\CamWallNVR.exe
CloseApplications=no

[Tasks]
Name: "ffmpeg"; Description: "Install ffmpeg with winget (required for recording; skip if you already have ffmpeg 5.1 or later)"
Name: "bootstart"; Description: "Start CamWall NVR when Windows starts (CamWall can also start it, and change this in Settings > Add-ons)"; Flags: unchecked

[Files]
; a file still in use at uninstall (a service slow to stop) is deleted at the next restart
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: recursesubdirs ignoreversion uninsrestartdelete
Source: "Install-Ffmpeg.ps1"; DestDir: "{app}\tools\windows"; Flags: ignoreversion uninsrestartdelete
Source: "Grant-ServiceStart.ps1"; DestDir: "{app}\tools\windows"; Flags: ignoreversion uninsrestartdelete

[Dirs]
Name: "{commonappdata}\CamWallNVR"
Name: "{commonappdata}\CamWallNVR\data"
Name: "{commonappdata}\CamWallNVR\recordings"

[INI]
Filename: "{app}\CamWall NVR.url"; Section: "InternetShortcut"; Key: "URL"; String: "http://localhost:8089/"

[Icons]
Name: "{group}\CamWall NVR"; Filename: "{app}\CamWall NVR.url"
Name: "{group}\Uninstall CamWall NVR"; Filename: "{uninstallexe}"

[Run]
; ffmpeg: optionally installed with winget (machine-wide); then, whether new or already there (CamWall's installer
; may have installed it), made usable by the service accounts and copied to "Program Files\CamWall ffmpeg".
Filename: "powershell.exe"; Parameters: "-NoProfile -ExecutionPolicy Bypass -File ""{app}\tools\windows\Install-Ffmpeg.ps1"" -Winget"; StatusMsg: "Installing ffmpeg..."; Flags: runhidden waituntilterminated; Tasks: ffmpeg
Filename: "powershell.exe"; Parameters: "-NoProfile -ExecutionPolicy Bypass -File ""{app}\tools\windows\Install-Ffmpeg.ps1"""; StatusMsg: "Checking for ffmpeg..."; Flags: runhidden waituntilterminated; Tasks: not ffmpeg
Filename: "{sys}\cmd.exe"; Parameters: "/c if not exist ""{commonappdata}\CamWallNVR\config.json"" copy ""{app}\config.example.json"" ""{commonappdata}\CamWallNVR\config.json"""; Flags: runhidden
Filename: "{sys}\sc.exe"; Parameters: "create CamWallNVR binPath= ""\""{app}\CamWallNVR.exe\"" --home \""{commonappdata}\CamWallNVR\"""" start= demand obj= ""NT SERVICE\CamWallNvr"" DisplayName= ""CamWall NVR"""; Flags: runhidden
Filename: "{sys}\sc.exe"; Parameters: "description CamWallNVR ""Records CamWall cameras and plays them back. Open http://localhost:8089/"""; Flags: runhidden
Filename: "{sys}\sc.exe"; Parameters: "failure CamWallNVR reset= 86400 actions= restart/2000/restart/5000/restart/30000"; Flags: runhidden
Filename: "{sys}\sc.exe"; Parameters: "failureflag CamWallNVR 1"; Flags: runhidden
; Start with Windows: off unless the box is checked (Manual from "sc create" above). An upgrade keeps the service's
; setting unless the box is changed (Common.iss).
Filename: "{sys}\sc.exe"; Parameters: "config CamWallNVR start= delayed-auto"; Flags: runhidden; Tasks: bootstart
Filename: "{sys}\sc.exe"; Parameters: "config CamWallNVR start= demand"; Flags: runhidden; Tasks: not bootstart; Check: BootTurnedOff
; CamWall starts the add-ons on its computer when it starts: let its service account (NT SERVICE\CamWall) start this one.
Filename: "powershell.exe"; Parameters: "-NoProfile -ExecutionPolicy Bypass -File ""{app}\tools\windows\Grant-ServiceStart.ps1"" -Service CamWallNVR"; Flags: runhidden waituntilterminated
; Data and recordings: only the service, SYSTEM and Administrators (pairing secrets, account copy, footage).
Filename: "{sys}\icacls.exe"; Parameters: """{commonappdata}\CamWallNVR"" /inheritance:r /grant:r ""*S-1-5-18:(OI)(CI)F"" ""*S-1-5-32-544:(OI)(CI)F"" ""NT SERVICE\CamWallNvr:(OI)(CI)M"""; Flags: runhidden
; Firewall: TCP for CamWallNVR.exe (any port, so a changed web port keeps working) on private and domain networks,
; private address ranges only (the same networks as CamWall's own rules).
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=""CamWall NVR"""; Flags: runhidden
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall add rule name=""CamWall NVR"" dir=in action=allow protocol=TCP program=""{app}\CamWallNVR.exe"" profile=private,domain remoteip=localsubnet,10.0.0.0/8,172.16.0.0/12,192.168.0.0/16"; Flags: runhidden
; mDNS (UDP 5353, this network segment only), so CamWall's "Find add-ons on this network" sees it.
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=""CamWall NVR (mDNS)"""; Flags: runhidden
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall add rule name=""CamWall NVR (mDNS)"" dir=in action=allow protocol=UDP localport=5353 program=""{app}\CamWallNVR.exe"" profile=private,domain remoteip=localsubnet"; Flags: runhidden
Filename: "{sys}\sc.exe"; Parameters: "start CamWallNVR"; Flags: runhidden
Filename: "http://localhost:8089/"; Description: "Open CamWall NVR (shows the pairing code for CamWall)"; Flags: postinstall shellexec nowait skipifsilent

[UninstallRun]
; the service was stopped (and waited for) in CurUninstallStepChanged(usUninstall)
Filename: "{sys}\sc.exe"; Parameters: "delete CamWallNVR"; Flags: runhidden; RunOnceId: "DelSvc"
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=""CamWall NVR"""; Flags: runhidden; RunOnceId: "Fw"
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=""CamWall NVR (mDNS)"""; Flags: runhidden; RunOnceId: "FwMdns"

[UninstallDelete]
Type: files; Name: "{app}\CamWall NVR.url"

[Code]
const
  BootServiceName = 'CamWallNVR';
#include "Common.iss"

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  StopServiceAndWait('CamWallNVR', 'CamWallNVR.exe');
  Result := '';
end;

// Stop the service and wait for it before files are deleted. Recordings are evidence: never deleted without asking,
// and the default answer is No. The shared ffmpeg copy goes with the last CamWall product.
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usUninstall then StopServiceAndWait('CamWallNVR', 'CamWallNVR.exe');
  if CurUninstallStep = usPostUninstall then RemoveSharedFfmpegIfLast(NvrAppId);
  if CurUninstallStep = usPostUninstall then
    if SuppressibleMsgBox('Also delete the NVR''s settings, database AND ALL RECORDINGS (' + ExpandConstant('{commonappdata}\CamWallNVR') + ')?',
              mbConfirmation, MB_YESNO or MB_DEFBUTTON2, IDNO) = IDYES then
      DelTree(ExpandConstant('{commonappdata}\CamWallNVR'), True, True, True);
end;
