; CamWall AI installer for Windows (Inno Setup 6). Build with: packaging\windows\build.ps1 -Product AI
; Installs CamWall AI as a Windows service under its own virtual account "NT SERVICE\CamWallAi", with a Windows
; Firewall rule for TCP 8090 tied to CamWallAI.exe (private networks). Models and the MemryX shim ship in the folder;
; the MemryX runtime itself comes from MemryX's own SDK installer (detected at startup, optional).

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

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: recursesubdirs ignoreversion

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
Filename: "{sys}\cmd.exe"; Parameters: "/c winget install --id Gyan.FFmpeg -e --scope machine --silent --accept-source-agreements --accept-package-agreements"; StatusMsg: "Installing ffmpeg..."; Flags: runhidden waituntilterminated; Tasks: ffmpeg
; The service, under its own virtual account (no password, no rights beyond what is granted here).
Filename: "{sys}\sc.exe"; Parameters: "create CamWallAi binPath= ""\""{app}\CamWallAI.exe\"""" start= delayed-auto obj= ""NT SERVICE\CamWallAi"" DisplayName= ""CamWall AI"""; Flags: runhidden
Filename: "{sys}\sc.exe"; Parameters: "description CamWallAi ""Detection, tracking and event profiles for CamWall. Open http://localhost:8090/"""; Flags: runhidden
Filename: "{sys}\sc.exe"; Parameters: "failure CamWallAi reset= 86400 actions= restart/2000/restart/5000/restart/30000"; Flags: runhidden
Filename: "{sys}\sc.exe"; Parameters: "failureflag CamWallAi 1"; Flags: runhidden
; Data folder: only the service, SYSTEM and Administrators (it holds the account copy and encrypted camera logins).
Filename: "{sys}\icacls.exe"; Parameters: """{commonappdata}\CamWallAI"" /inheritance:r /grant:r ""*S-1-5-18:(OI)(CI)F"" ""*S-1-5-32-544:(OI)(CI)F"" ""NT SERVICE\CamWallAi:(OI)(CI)M"""; Flags: runhidden
; Firewall: TCP for CamWallAI.exe (any port, so a changed web port keeps working) on private networks, private address ranges only (CamWall, the NVR and
; browsers on the LAN).
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=""CamWall AI"""; Flags: runhidden
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall add rule name=""CamWall AI"" dir=in action=allow protocol=TCP program=""{app}\CamWallAI.exe"" profile=private,domain remoteip=localsubnet,10.0.0.0/8,172.16.0.0/12,192.168.0.0/16"; StatusMsg: "Setting up network access..."; Flags: runhidden
; mDNS (UDP 5353, this network segment only), so CamWall's "Find add-ons on this network" sees it.
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=""CamWall AI (mDNS)"""; Flags: runhidden
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall add rule name=""CamWall AI (mDNS)"" dir=in action=allow protocol=UDP localport=5353 program=""{app}\CamWallAI.exe"" profile=private,domain remoteip=localsubnet"; Flags: runhidden
Filename: "{sys}\sc.exe"; Parameters: "start CamWallAi"; Flags: runhidden
Filename: "http://localhost:8090/"; Description: "Open CamWall AI to pair it with CamWall"; Flags: postinstall shellexec nowait skipifsilent

[UninstallRun]
Filename: "{sys}\sc.exe"; Parameters: "stop CamWallAi"; Flags: runhidden; RunOnceId: "StopSvc"
Filename: "powershell.exe"; Parameters: "-NoProfile -ExecutionPolicy Bypass -Command ""Start-Sleep 3"""; Flags: runhidden; RunOnceId: "Wait"
Filename: "{sys}\sc.exe"; Parameters: "delete CamWallAi"; Flags: runhidden; RunOnceId: "DelSvc"
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=""CamWall AI"""; Flags: runhidden; RunOnceId: "Fw"
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=""CamWall AI (mDNS)"""; Flags: runhidden; RunOnceId: "FwMdns"

[InstallDelete]
; earlier builds shipped a firewall script here
Type: filesandordirs; Name: "{app}\packaging"

[UninstallDelete]
Type: files; Name: "{app}\CamWall AI.url"

[Code]
function PrepareToInstall(var NeedsRestart: Boolean): String;
var ResultCode: Integer;
begin
  Exec(ExpandConstant('{sys}\sc.exe'), 'stop CamWallAi', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Sleep(2000);
  Result := '';
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usPostUninstall then
    if MsgBox('Also delete CamWall AI''s data (profiles, zones, events, pairing) in ' + ExpandConstant('{commonappdata}\CamWallAI') + '?',
              mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
      DelTree(ExpandConstant('{commonappdata}\CamWallAI'), True, True, True);
end;
