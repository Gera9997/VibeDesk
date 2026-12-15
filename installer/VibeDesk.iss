#ifndef MyAppVersion
  #define MyAppVersion "2.0.7"
#endif
#ifndef PublishDir
  #define PublishDir "..\publish"
#endif
#ifndef OutputDir
  #define OutputDir "..\publish"
#endif

[Setup]
AppId={{8E9F4A1B-6C3D-4B8F-9A2E-1D7C5F3B8E20}
AppName=VibeDesk
AppVersion={#MyAppVersion}
AppVerName=VibeDesk {#MyAppVersion}
AppPublisher=Gera9997
AppPublisherURL=https://github.com/Gera9997/VibeDesk
AppSupportURL=https://github.com/Gera9997/VibeDesk/issues
DefaultDirName={autopf}\VibeDesk
DefaultGroupName=VibeDesk
AllowNoIcons=yes
PrivilegesRequired=admin
OutputDir={#OutputDir}
OutputBaseFilename=VibeDeskSetup
SetupIconFile=..\Assets\icon.ico
UninstallDisplayIcon={app}\VibeDesk.exe
UninstallDisplayName=VibeDesk
Compression=lzma2/normal
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
CloseApplicationsFilter=VibeDesk.exe,VibeWatchdog.exe
RestartApplications=no
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible

[Languages]
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"
Name: "autostart"; Description: "Запускать VibeDesk при входе в Windows (свёрнутым в трей, без запроса UAC)"; GroupDescription: "Система:"
Name: "firewall"; Description: "Разрешить VibeDesk в Брандмауэре Windows (UDP 15890-15891)"; GroupDescription: "Система:"

[Files]
Source: "{#PublishDir}\VibeDesk.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#PublishDir}\VibeWatchdog.exe"; DestDir: "{app}"; Flags: ignoreversion

[InstallDelete]
Type: files; Name: "{app}\VibeDesk.exe.bak"
Type: files; Name: "{app}\VibeDesk.exe.old_bak"
Type: files; Name: "{app}\VibeWatchdog.exe.old_bak"
Type: files; Name: "{app}\VibeDesk_update.exe"

[Icons]
Name: "{group}\VibeDesk"; Filename: "{app}\VibeDesk.exe"; IconFilename: "{app}\VibeDesk.exe"; AppUserModelID: "Gera9997.VibeDesk"
Name: "{group}\Удалить VibeDesk"; Filename: "{uninstallexe}"
Name: "{autodesktop}\VibeDesk"; Filename: "{app}\VibeDesk.exe"; IconFilename: "{app}\VibeDesk.exe"; AppUserModelID: "Gera9997.VibeDesk"; Tasks: desktopicon

[Registry]
; Clean up legacy HKCU Run entry from older setups if present
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: none; ValueName: "VibeDesk"; Flags: deletevalue uninsdeletevalue

[Run]
Filename: "netsh"; Parameters: "advfirewall firewall delete rule name=""VibeDesk UDP 15890"""; Flags: runhidden; Tasks: firewall
Filename: "netsh"; Parameters: "advfirewall firewall delete rule name=""VibeDesk UDP Ports"""; Flags: runhidden; Tasks: firewall
Filename: "netsh"; Parameters: "advfirewall firewall add rule name=""VibeDesk UDP Ports"" dir=in action=allow protocol=UDP localport=15890-15891 profile=any edge=yes"; Flags: runhidden; Tasks: firewall
Filename: "netsh"; Parameters: "advfirewall firewall delete rule name=""VibeDesk App"""; Flags: runhidden; Tasks: firewall
Filename: "netsh"; Parameters: "advfirewall firewall delete rule name=""VibeDesk Application"""; Flags: runhidden; Tasks: firewall
Filename: "netsh"; Parameters: "advfirewall firewall add rule name=""VibeDesk Application"" dir=in action=allow program=""{app}\VibeDesk.exe"" enable=yes profile=any edge=yes"; Flags: runhidden; Tasks: firewall
Filename: "schtasks"; Parameters: "/Create /TN ""VibeDeskAutoStart"" /TR ""\""{app}\VibeWatchdog.exe\"" --minimized"" /SC ONLOGON /RL HIGHEST /F"; Flags: runhidden; Tasks: autostart
Filename: "{app}\VibeDesk.exe"; Description: "{cm:LaunchProgram,VibeDesk}"; Flags: nowait postinstall shellexec skipifsilent
Filename: "{app}\VibeDesk.exe"; Flags: nowait postinstall shellexec skipifnotsilent

[UninstallRun]
Filename: "schtasks"; Parameters: "/Delete /TN ""VibeDeskAutoStart"" /F"; Flags: runhidden; RunOnceId: "RemoveAutoStartTask"
Filename: "taskkill"; Parameters: "/F /IM VibeWatchdog.exe"; Flags: runhidden; RunOnceId: "KillWatchdog"
Filename: "taskkill"; Parameters: "/F /IM VibeDesk.exe"; Flags: runhidden; RunOnceId: "KillVibeDesk"

[Code]
function WaitAndMoveAside(const TargetPath: String): Boolean;
var
  BackupPath: String;
  Attempt: Integer;
  KillCode: Integer;
begin
  if not FileExists(TargetPath) then
  begin
    Result := True;
    Exit;
  end;

  BackupPath := TargetPath + '.old_bak';
  for Attempt := 1 to 40 do
  begin
    if FileExists(BackupPath) then
      DeleteFile(BackupPath);

    if RenameFile(TargetPath, BackupPath) then
    begin
      Result := True;
      Exit;
    end;

    if (Attempt mod 8) = 0 then
    begin
      Exec('taskkill', '/F /T /IM VibeWatchdog.exe', '', SW_HIDE, ewWaitUntilTerminated, KillCode);
      Exec('taskkill', '/F /T /IM VibeDesk.exe', '', SW_HIDE, ewWaitUntilTerminated, KillCode);
    end;
    Sleep(250);
  end;

  Result := False;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  ResultCode: Integer;
  AppExe, WatchdogExe: String;
begin
  Exec('taskkill', '/F /T /IM VibeWatchdog.exe', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec('taskkill', '/F /T /IM VibeDesk.exe', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Sleep(500);

  WatchdogExe := ExpandConstant('{app}\VibeWatchdog.exe');
  AppExe := ExpandConstant('{app}\VibeDesk.exe');

  if not WaitAndMoveAside(WatchdogExe) then
  begin
    Result := 'Не удалось освободить файл VibeWatchdog.exe перед обновлением. Закройте VibeDesk вручную и повторите попытку.';
    Exit;
  end;

  if not WaitAndMoveAside(AppExe) then
  begin
    if FileExists(WatchdogExe + '.old_bak') and not FileExists(WatchdogExe) then
      RenameFile(WatchdogExe + '.old_bak', WatchdogExe);
    Result := 'Не удалось освободить файл VibeDesk.exe перед обновлением. Закройте VibeDesk вручную и повторите попытку.';
    Exit;
  end;

  Result := '';
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  BakFile: String;
begin
  if CurStep = ssPostInstall then
  begin
    BakFile := ExpandConstant('{app}\VibeWatchdog.exe.old_bak');
    if FileExists(BakFile) then DeleteFile(BakFile);
    BakFile := ExpandConstant('{app}\VibeDesk.exe.old_bak');
    if FileExists(BakFile) then DeleteFile(BakFile);
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  DataDir: String;
begin
  if CurUninstallStep = usPostUninstall then
  begin
    if not UninstallSilent then
    begin
      DataDir := ExpandConstant('{userappdata}\VibeDesk');
      if DirExists(DataDir) then
      begin
        if MsgBox('Удалить также сохранённые настройки, ключи безопасности и историю подключений (' + DataDir + ')?',
                  mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
        begin
          DelTree(DataDir, True, True, True);
        end;
      end;
    end;
  end;
end;
