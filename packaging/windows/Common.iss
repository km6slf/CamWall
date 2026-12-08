// Shared [Code] for CamWall.iss, CamWallNVR.iss and CamWallAI.iss (#include'd; not an installer itself).

const
  CamWallAppId = '{6F1B2C9A-4E7D-4B8F-9C3A-2D5E8F1A7B60}';
  NvrAppId = '{B3D2E8A4-7C51-4F0E-9A6D-1E4C2B8F7D35}';
  AiAppId = '{B3D6E1F4-7A2C-4E59-9F18-5C0A6D3E9B21}';

// Stop a service and wait until it has stopped and its program has exited, so its files aren't in use when they are
// replaced or deleted. "sc stop" only asks: CamWall AI takes several seconds to release its ONNX and DirectML
// sessions. After 30 s the service's process is ended; a file still in use is deleted at the next restart
// ([Files] uninsrestartdelete).
procedure StopServiceAndWait(const Name, ExeName: String);
var
  ResultCode, i: Integer;
begin
  Exec(ExpandConstant('{sys}\sc.exe'), 'stop ' + Name, '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  ResultCode := 1;
  for i := 1 to 30 do
  begin
    // STOPPED, or 1060: no such service
    Exec(ExpandConstant('{cmd}'), '/c sc query ' + Name + ' 2>&1 | findstr /c:"STOPPED" /c:"1060" >nul', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
    if ResultCode = 0 then break;
    Sleep(1000);
  end;
  if ResultCode <> 0 then
    Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /FI "SERVICES eq ' + Name + '"', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  // the program exits a moment after the service reports STOPPED
  for i := 1 to 15 do
  begin
    Exec(ExpandConstant('{cmd}'), '/c tasklist /NH /FI "IMAGENAME eq ' + ExeName + '" | find /i "' + ExeName + '" >nul', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
    if ResultCode <> 0 then break;
    Sleep(1000);
  end;
end;

function ProductInstalled(const AppId: String): Boolean;
begin
  Result := RegKeyExists(HKLM, 'Software\Microsoft\Windows\CurrentVersion\Uninstall\' + AppId + '_is1');
end;

// The shared ffmpeg copy (Install-Ffmpeg.ps1) goes with the last CamWall product uninstalled.
procedure RemoveSharedFfmpegIfLast(const MyAppId: String);
begin
  if ((MyAppId = CamWallAppId) or not ProductInstalled(CamWallAppId)) and
     ((MyAppId = NvrAppId) or not ProductInstalled(NvrAppId)) and
     ((MyAppId = AiAppId) or not ProductInstalled(AiAppId)) then
    DelTree(ExpandConstant('{commonpf}\CamWall ffmpeg'), True, True, True);
end;
