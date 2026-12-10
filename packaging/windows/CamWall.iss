; CamWall installer for Windows (Inno Setup 6). Build with: packaging\windows\build.ps1
; Installs CamWall as a Windows service under its own virtual account "NT SERVICE\CamWall", adds Windows Firewall
; rules tied to CamWall.exe (TCP on its port, and mDNS for camwall.local; private and domain networks, private address
; ranges), and the "CamWall Network Helper" task that lets Settings > Network change those rules later without an
; admin prompt. ffmpeg: tools\windows\Install-Ffmpeg.ps1 (also run by the NVR and AI installers) makes a winget
; ffmpeg usable by the service accounts and keeps a shared copy in "C:\Program Files\CamWall ffmpeg".
; The service doesn't start with Windows unless "Start CamWall when Windows starts" is checked; it is
; started at the end of the install either way. The "CamWall Startup Helper" task (StartupHelper.ps1) lets Settings >
; Add-ons change that later.

#ifndef AppVersion
  #define AppVersion "2.1.0"
#endif
#ifndef SourceDir
  #define SourceDir "..\..\dist\win-x64"
#endif

[Setup]
AppId={{6F1B2C9A-4E7D-4B8F-9C3A-2D5E8F1A7B60}
AppName=CamWall
AppVersion={#AppVersion}
AppPublisher=CamWall contributors
AppPublisherURL=https://github.com/km6slf/CamWall
DefaultDirName={autopf}\CamWall
DefaultGroupName=CamWall
DisableProgramGroupPage=yes
LicenseFile=..\..\LICENSE
OutputDir=..\..\dist
OutputBaseFilename=CamWall-{#AppVersion}-windows-x64-setup
Compression=lzma2/max
SolidCompression=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=admin
MinVersion=10.0.17763
WizardStyle=modern
UninstallDisplayIcon={app}\CamWall.exe
CloseApplications=no

[Tasks]
Name: "ffmpeg"; Description: "Install ffmpeg with winget (needed for live video and snapshot stamps; skip if you already have ffmpeg)"; Flags: unchecked
Name: "desktopicon"; Description: "Create a desktop shortcut"
Name: "bootstart"; Description: "Start CamWall when Windows starts (you can change this later in CamWall: Settings > Add-ons)"; Flags: unchecked

[Files]
; a file still in use at uninstall (a service slow to stop) is deleted at the next restart
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: recursesubdirs ignoreversion uninsrestartdelete

[Dirs]
Name: "{commonappdata}\CamWall"
Name: "{commonappdata}\CamWall\data"

[INI]
; Shortcuts open the camera wall in the default browser.
Filename: "{app}\CamWall.url"; Section: "InternetShortcut"; Key: "URL"; String: "http://localhost:8088/"
Filename: "{app}\CamWall.url"; Section: "InternetShortcut"; Key: "IconFile"; String: "{app}\CamWall.exe"
Filename: "{app}\CamWall.url"; Section: "InternetShortcut"; Key: "IconIndex"; String: "0"

[Icons]
Name: "{group}\CamWall"; Filename: "{app}\CamWall.url"
Name: "{group}\CamWall Settings"; Filename: "http://localhost:8088/settings"
Name: "{group}\Uninstall CamWall"; Filename: "{uninstallexe}"
Name: "{autodesktop}\CamWall"; Filename: "{app}\CamWall.url"; Tasks: desktopicon

[Run]
; ffmpeg: optionally installed with winget (machine-wide); then, whether new or already there, made usable by the
; service accounts (winget leaves it readable only by the installing user) and copied to "Program Files\CamWall ffmpeg".
Filename: "powershell.exe"; Parameters: "-NoProfile -ExecutionPolicy Bypass -File ""{app}\tools\windows\Install-Ffmpeg.ps1"" -Winget"; StatusMsg: "Installing ffmpeg..."; Flags: runhidden waituntilterminated; Tasks: ffmpeg
Filename: "powershell.exe"; Parameters: "-NoProfile -ExecutionPolicy Bypass -File ""{app}\tools\windows\Install-Ffmpeg.ps1"""; StatusMsg: "Checking for ffmpeg..."; Flags: runhidden waituntilterminated; Tasks: not ffmpeg
; Default settings file (only if none exists: an upgrade keeps yours).
Filename: "{sys}\cmd.exe"; Parameters: "/c if not exist ""{commonappdata}\CamWall\config.json"" copy ""{app}\config.example.json"" ""{commonappdata}\CamWall\config.json"""; Flags: runhidden
; The service, under its own virtual account (no password, no rights beyond what is granted here).
Filename: "{sys}\sc.exe"; Parameters: "create CamWall binPath= ""\""{app}\CamWall.exe\"""" start= demand obj= ""NT SERVICE\CamWall"" DisplayName= ""CamWall camera wall"""; Flags: runhidden
Filename: "{sys}\sc.exe"; Parameters: "description CamWall ""Web camera wall with PTZ control. Open http://localhost:8088/"""; Flags: runhidden
; Restart after a crash or a "restart" from Settings (exit code 3).
Filename: "{sys}\sc.exe"; Parameters: "failure CamWall reset= 86400 actions= restart/2000/restart/5000/restart/30000"; Flags: runhidden
Filename: "{sys}\sc.exe"; Parameters: "failureflag CamWall 1"; Flags: runhidden
; Start with Windows: off unless the box is checked (Manual from "sc create" above). An upgrade keeps the service's
; setting unless the box is changed (Common.iss).
Filename: "{sys}\sc.exe"; Parameters: "config CamWall start= delayed-auto"; Flags: runhidden; Tasks: bootstart
Filename: "{sys}\sc.exe"; Parameters: "config CamWall start= demand"; Flags: runhidden; Tasks: not bootstart; Check: BootTurnedOff
; Data folder: only the service, SYSTEM and Administrators (it holds account hashes and encrypted camera passwords).
Filename: "{sys}\icacls.exe"; Parameters: """{commonappdata}\CamWall"" /inheritance:r /grant:r ""*S-1-5-18:(OI)(CI)F"" ""*S-1-5-32-544:(OI)(CI)F"" ""NT SERVICE\CamWall:(OI)(CI)M"""; Flags: runhidden
; Firewall rules + network helper task.
Filename: "powershell.exe"; Parameters: "-NoProfile -ExecutionPolicy Bypass -File ""{app}\tools\windows\Enable-NetworkAccess.ps1"" -Install -Account ""NT SERVICE\CamWall"" -Program ""{app}\CamWall.exe"" -DataDir ""{commonappdata}\CamWall\data"""; StatusMsg: "Setting up network access..."; Flags: runhidden waituntilterminated
; Startup helper task: lets Settings > Add-ons turn start with Windows on or off for CamWall and the add-on services
; (the service account itself may not change a service: that right would let it run any program as SYSTEM).
Filename: "powershell.exe"; Parameters: "-NoProfile -ExecutionPolicy Bypass -File ""{app}\tools\windows\StartupHelper.ps1"" -Install -Account ""NT SERVICE\CamWall"" -DataDir ""{commonappdata}\CamWall\data"""; Flags: runhidden waituntilterminated
; Started now, whether or not it starts with Windows.
Filename: "{sys}\sc.exe"; Parameters: "start CamWall"; Flags: runhidden
; First run: create the admin account in the browser (only this computer can do that until an account exists).
Filename: "http://localhost:8088/settings#users"; Description: "Open CamWall to create the admin account"; Flags: postinstall shellexec nowait skipifsilent

[UninstallRun]
; the service was stopped (and waited for) in CurUninstallStepChanged(usUninstall)
Filename: "{sys}\sc.exe"; Parameters: "delete CamWall"; Flags: runhidden; RunOnceId: "DelSvc"
Filename: "powershell.exe"; Parameters: "-NoProfile -ExecutionPolicy Bypass -File ""{app}\tools\windows\Enable-NetworkAccess.ps1"" -Remove"; Flags: runhidden; RunOnceId: "Net"
Filename: "powershell.exe"; Parameters: "-NoProfile -ExecutionPolicy Bypass -File ""{app}\tools\windows\StartupHelper.ps1"" -Remove"; Flags: runhidden; RunOnceId: "Startup"

[UninstallDelete]
Type: files; Name: "{app}\CamWall.url"

[Code]
const
  BootServiceName = 'CamWall';
#include "Common.iss"

// Upgrades: stop the running service (and wait for it) before files are replaced.
function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  StopServiceAndWait('CamWall', 'CamWall.exe');
  Result := '';
end;

// Uninstall: stop the service and wait for it before files are deleted. Keep or remove the data (accounts, cameras,
// logs); the shared ffmpeg copy goes with the last CamWall product.
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usUninstall then StopServiceAndWait('CamWall', 'CamWall.exe');
  if CurUninstallStep = usPostUninstall then RemoveSharedFfmpegIfLast(CamWallAppId);
  if CurUninstallStep = usPostUninstall then
    if SuppressibleMsgBox('Also delete CamWall''s settings, accounts and camera list (' + ExpandConstant('{commonappdata}\CamWall') + ')?',
              mbConfirmation, MB_YESNO or MB_DEFBUTTON2, IDNO) = IDYES then
      DelTree(ExpandConstant('{commonappdata}\CamWall'), True, True, True);
end;
