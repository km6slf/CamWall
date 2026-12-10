; CamWall AI installer for Windows (Inno Setup 6). Build with: packaging\windows\build.ps1 -Product AI
; Installs CamWall AI as a Windows service under its own virtual account "NT SERVICE\CamWallAi", with Windows
; Firewall rules tied to CamWallAI.exe (TCP, and mDNS so CamWall can find it; private and domain networks, private
; address ranges), and a default config.json. Models and the MemryX shim ship in the folder; the MemryX runtime itself
; comes from MemryX's own SDK installer (detected at startup, optional). ffmpeg: as the NVR's installer
; (tools\windows\Install-Ffmpeg.ps1, "C:\Program Files\CamWall ffmpeg").

#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif
#ifndef SourceDir
  #define SourceDir "..\..\dist\ai-win-x64"
#endif

[Setup]
AppId={{B3D6E1F4-7A2C-4E59-9F18-5C0A6D3E9B21}
AppName=CamWall AI
AppVersion={#AppVersion}
AppPublisher=CamWall contributors
AppPublisherURL=https://github.com/km6slf/CamWall
DefaultDirName={autopf}\CamWall AI
DefaultGroupName=CamWall AI
DisableProgramGroupPage=yes
LicenseFile=..\..\LICENSE
OutputDir=..\..\dist
OutputBaseFilename=CamWallAI-{#AppVersion}-windows-x64-setup
Compression=lzma2/max
SolidCompression=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=admin
MinVersion=10.0.17763
WizardStyle=modern
UninstallDisplayIcon={app}\CamWallAI.exe
CloseApplications=no

[Tasks]
Name: "ffmpeg"; Description: "Install ffmpeg with winget (needed to decode camera video; skip if you already have ffmpeg)"; Flags: unchecked
Name: "bootstart"; Description: "Start CamWall AI when Windows starts (CamWall can also start it, and change this in Settings > Add-ons)"; Flags: unchecked

[Files]
; a file still in use at uninstall (the service slow to release its models) is deleted at the next restart
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: recursesubdirs ignoreversion uninsrestartdelete
Source: "Install-Ffmpeg.ps1"; DestDir: "{app}\tools\windows"; Flags: ignoreversion uninsrestartdelete
Source: "Grant-ServiceStart.ps1"; DestDir: "{app}\tools\windows"; Flags: ignoreversion uninsrestartdelete

[Dirs]
Name: "{commonappdata}\CamWallAI"
Name: "{commonappdata}\CamWallAI\data"
Name: "{commonappdata}\CamWallAI\models"

[INI]
Filename: "{app}\CamWall AI.url"; Section: "InternetShortcut"; Key: "URL"; String: "http://localhost:8090/"

[Icons]
Name: "{group}\CamWall AI"; Filename: "{app}\CamWall AI.url"
Name: "{group}\Uninstall CamWall AI"; Filename: "{uninstallexe}"

[Run]
; ffmpeg: optionally installed with winget (machine-wide); then, whether new or already there (CamWall's installer
; may have installed it), made usable by the service accounts and copied to "Program Files\CamWall ffmpeg".
Filename: "powershell.exe"; Parameters: "-NoProfile -ExecutionPolicy Bypass -File ""{app}\tools\windows\Install-Ffmpeg.ps1"" -Winget"; StatusMsg: "Installing ffmpeg..."; Flags: runhidden waituntilterminated; Tasks: ffmpeg
Filename: "powershell.exe"; Parameters: "-NoProfile -ExecutionPolicy Bypass -File ""{app}\tools\windows\Install-Ffmpeg.ps1"""; StatusMsg: "Checking for ffmpeg..."; Flags: runhidden waituntilterminated; Tasks: not ffmpeg
; Default settings file (only if none exists: an upgrade keeps yours).
Filename: "{sys}\cmd.exe"; Parameters: "/c if not exist ""{commonappdata}\CamWallAI\config.json"" copy ""{app}\config.example.json"" ""{commonappdata}\CamWallAI\config.json"""; Flags: runhidden
; The service, under its own virtual account (no password, no rights beyond what is granted here).
Filename: "{sys}\sc.exe"; Parameters: "create CamWallAi binPath= ""\""{app}\CamWallAI.exe\"""" start= demand obj= ""NT SERVICE\CamWallAi"" DisplayName= ""CamWall AI"""; Flags: runhidden
Filename: "{sys}\sc.exe"; Parameters: "description CamWallAi ""Detection, tracking and event profiles for CamWall. Open http://localhost:8090/"""; Flags: runhidden
Filename: "{sys}\sc.exe"; Parameters: "failure CamWallAi reset= 86400 actions= restart/2000/restart/5000/restart/30000"; Flags: runhidden
Filename: "{sys}\sc.exe"; Parameters: "failureflag CamWallAi 1"; Flags: runhidden
; Start with Windows: off unless the box is checked (Manual from "sc create" above). An upgrade keeps the service's
; setting unless the box is changed (Common.iss).
Filename: "{sys}\sc.exe"; Parameters: "config CamWallAi start= delayed-auto"; Flags: runhidden; Tasks: bootstart
Filename: "{sys}\sc.exe"; Parameters: "config CamWallAi start= demand"; Flags: runhidden; Tasks: not bootstart; Check: BootTurnedOff
; CamWall starts the add-ons on its computer when it starts: let its service account (NT SERVICE\CamWall) start this one.
Filename: "powershell.exe"; Parameters: "-NoProfile -ExecutionPolicy Bypass -File ""{app}\tools\windows\Grant-ServiceStart.ps1"" -Service CamWallAi"; Flags: runhidden waituntilterminated
; Data folder: only the service, SYSTEM and Administrators (it holds the account copy and encrypted camera logins).
Filename: "{sys}\icacls.exe"; Parameters: """{commonappdata}\CamWallAI"" /inheritance:r /grant:r ""*S-1-5-18:(OI)(CI)F"" ""*S-1-5-32-544:(OI)(CI)F"" ""NT SERVICE\CamWallAi:(OI)(CI)M"""; Flags: runhidden
; Firewall: TCP for CamWallAI.exe (any port, so a changed web port keeps working) on private and domain networks,
; private address ranges only (CamWall, the NVR and browsers on the LAN; the same networks as CamWall's own rules).
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=""CamWall AI"""; Flags: runhidden
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall add rule name=""CamWall AI"" dir=in action=allow protocol=TCP program=""{app}\CamWallAI.exe"" profile=private,domain remoteip=localsubnet,10.0.0.0/8,172.16.0.0/12,192.168.0.0/16"; StatusMsg: "Setting up network access..."; Flags: runhidden
; mDNS (UDP 5353, this network segment only), so CamWall's "Find add-ons on this network" sees it.
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=""CamWall AI (mDNS)"""; Flags: runhidden
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall add rule name=""CamWall AI (mDNS)"" dir=in action=allow protocol=UDP localport=5353 program=""{app}\CamWallAI.exe"" profile=private,domain remoteip=localsubnet"; Flags: runhidden
Filename: "{sys}\sc.exe"; Parameters: "start CamWallAi"; Flags: runhidden
Filename: "http://localhost:8090/"; Description: "Open CamWall AI to pair it with CamWall"; Flags: postinstall shellexec nowait skipifsilent

[UninstallRun]
; the service was stopped (and waited for: it takes seconds to release ONNX and DirectML) in CurUninstallStepChanged
Filename: "{sys}\sc.exe"; Parameters: "delete CamWallAi"; Flags: runhidden; RunOnceId: "DelSvc"
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=""CamWall AI"""; Flags: runhidden; RunOnceId: "Fw"
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=""CamWall AI (mDNS)"""; Flags: runhidden; RunOnceId: "FwMdns"

[InstallDelete]
; earlier builds shipped a firewall script here
Type: filesandordirs; Name: "{app}\packaging"

[UninstallDelete]
Type: files; Name: "{app}\CamWall AI.url"

[Code]
const
  BootServiceName = 'CamWallAi';
#include "Common.iss"

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  StopServiceAndWait('CamWallAi', 'CamWallAI.exe');
  Result := '';
end;

// Stop the service and wait for it before files are deleted; the shared ffmpeg copy goes with the last CamWall product.
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usUninstall then StopServiceAndWait('CamWallAi', 'CamWallAI.exe');
  if CurUninstallStep = usPostUninstall then RemoveSharedFfmpegIfLast(AiAppId);
  if CurUninstallStep = usPostUninstall then
    if SuppressibleMsgBox('Also delete CamWall AI''s data (profiles, zones, events, pairing) in ' + ExpandConstant('{commonappdata}\CamWallAI') + '?',
              mbConfirmation, MB_YESNO or MB_DEFBUTTON2, IDNO) = IDYES then
      DelTree(ExpandConstant('{commonappdata}\CamWallAI'), True, True, True);
end;
