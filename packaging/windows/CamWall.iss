; CamWall installer for Windows (Inno Setup 6). Build with: packaging\windows\build.ps1
; Installs CamWall as a Windows service under its own virtual account "NT SERVICE\CamWall", adds a Windows Firewall
; rule tied to CamWall.exe (private networks, private address ranges), and the "CamWall Network Helper" task that lets
; Settings > Network change that rule later without an admin prompt.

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

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: recursesubdirs ignoreversion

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
; ffmpeg (optional): machine-wide winget install, found by the service under Program Files\WinGet\Packages.
Filename: "{sys}\cmd.exe"; Parameters: "/c winget install --id Gyan.FFmpeg -e --scope machine --silent --accept-source-agreements --accept-package-agreements"; StatusMsg: "Installing ffmpeg..."; Flags: runhidden waituntilterminated; Tasks: ffmpeg
; Default settings file (only if none exists: an upgrade keeps yours).
Filename: "{sys}\cmd.exe"; Parameters: "/c if not exist ""{commonappdata}\CamWall\config.json"" copy ""{app}\config.example.json"" ""{commonappdata}\CamWall\config.json"""; Flags: runhidden
; The service, under its own virtual account (no password, no rights beyond what is granted here).
Filename: "{sys}\sc.exe"; Parameters: "create CamWall binPath= ""\""{app}\CamWall.exe\"""" start= delayed-auto obj= ""NT SERVICE\CamWall"" DisplayName= ""CamWall camera wall"""; Flags: runhidden
Filename: "{sys}\sc.exe"; Parameters: "description CamWall ""Web camera wall with PTZ control. Open http://localhost:8088/"""; Flags: runhidden
; Restart after a crash or a "restart" from Settings (exit code 3).
Filename: "{sys}\sc.exe"; Parameters: "failure CamWall reset= 86400 actions= restart/2000/restart/5000/restart/30000"; Flags: runhidden
Filename: "{sys}\sc.exe"; Parameters: "failureflag CamWall 1"; Flags: runhidden
; Data folder: only the service, SYSTEM and Administrators (it holds account hashes and encrypted camera passwords).
Filename: "{sys}\icacls.exe"; Parameters: """{commonappdata}\CamWall"" /inheritance:r /grant:r ""*S-1-5-18:(OI)(CI)F"" ""*S-1-5-32-544:(OI)(CI)F"" ""NT SERVICE\CamWall:(OI)(CI)M"""; Flags: runhidden
; Firewall rule + network helper task.
Filename: "powershell.exe"; Parameters: "-NoProfile -ExecutionPolicy Bypass -File ""{app}\tools\windows\Enable-NetworkAccess.ps1"" -Install -Account ""NT SERVICE\CamWall"" -Program ""{app}\CamWall.exe"" -DataDir ""{commonappdata}\CamWall\data"""; StatusMsg: "Setting up network access..."; Flags: runhidden waituntilterminated
Filename: "{sys}\sc.exe"; Parameters: "start CamWall"; Flags: runhidden
; First run: create the admin account in the browser (only this computer can do that until an account exists).
Filename: "http://localhost:8088/settings#users"; Description: "Open CamWall to create the admin account"; Flags: postinstall shellexec nowait skipifsilent

[UninstallRun]
Filename: "{sys}\sc.exe"; Parameters: "stop CamWall"; Flags: runhidden; RunOnceId: "StopSvc"
Filename: "powershell.exe"; Parameters: "-NoProfile -ExecutionPolicy Bypass -Command ""Start-Sleep 3"""; Flags: runhidden; RunOnceId: "Wait"
Filename: "{sys}\sc.exe"; Parameters: "delete CamWall"; Flags: runhidden; RunOnceId: "DelSvc"
Filename: "powershell.exe"; Parameters: "-NoProfile -ExecutionPolicy Bypass -File ""{app}\tools\windows\Enable-NetworkAccess.ps1"" -Remove"; Flags: runhidden; RunOnceId: "Net"

[UninstallDelete]
Type: files; Name: "{app}\CamWall.url"

[Code]
// Upgrades: stop the running service before files are replaced.
function PrepareToInstall(var NeedsRestart: Boolean): String;
var ResultCode: Integer;
begin
  Exec(ExpandConstant('{sys}\sc.exe'), 'stop CamWall', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Sleep(2000);
  Result := '';
end;

// Keep or remove the data (accounts, cameras, logs) on uninstall.
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usPostUninstall then
    if MsgBox('Also delete CamWall''s settings, accounts and camera list (' + ExpandConstant('{commonappdata}\CamWall') + ')?',
              mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
      DelTree(ExpandConstant('{commonappdata}\CamWall'), True, True, True);
end;
