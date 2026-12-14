; Inno Setup 6 installer script for VRCXD (Windows Companion for VRCX-Worker)
; Built per-user (zero UAC elevation) into %LocalAppData%\Programs\VRCXD
; with default-enabled background auto-start (HKCU Run) and clean upgrade/uninstall.

#ifndef AppVersion
  #define AppVersion "1.14.12"
#endif
#ifndef SourceDir
  #define SourceDir "..\..\build\VRCX-Agent\publish-selfcontained"
#endif
#ifndef OutputDir
  #define OutputDir "..\..\build\Installer"
#endif
#ifndef OutputBaseFilename
  #define OutputBaseFilename "VRCXD-Setup-win-x64"
#endif
#ifndef IconPath
  #define IconPath "..\..\images\VRCX.ico"
#endif

[Setup]
AppId={{7F4D9C2E-6A38-4D91-9B14-6E2A11C9D8B0}
AppName=VRCXD
AppVersion={#AppVersion}
AppVerName=VRCXD {#AppVersion}
AppPublisher=nuomew (VRCX-Worker)
AppPublisherURL=https://github.com/nuomew/VRCX-Worker
AppSupportURL=https://github.com/nuomew/VRCX-Worker/issues
AppUpdatesURL=https://github.com/nuomew/VRCX-Worker/releases
DefaultDirName={autopf}\VRCXD
DefaultGroupName=VRCXD
DisableProgramGroupPage=yes
AllowNoIcons=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir={#OutputDir}
OutputBaseFilename={#OutputBaseFilename}
SetupIconFile={#IconPath}
UninstallDisplayIcon={app}\VRCXD.exe
UninstallDisplayName=VRCXD
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
ShowLanguageDialog=auto
CloseApplications=force

[Languages]
#ifdef ChineseIslPath
Name: "chinesesimplified"; MessagesFile: "{#ChineseIslPath}"
#endif
Name: "english"; MessagesFile: "compiler:Default.isl"

[CustomMessages]
#ifdef ChineseIslPath
chinesesimplified.AutoStartTask=开机自动在后台启动 VRCXD（驻留系统托盘，推荐）
chinesesimplified.DesktopIconTask=创建桌面快捷方式
chinesesimplified.AdditionalTasks=附加选项：
chinesesimplified.LaunchAfterInstall=安装完成后立即启动 VRCXD
chinesesimplified.UninstallShortcut=卸载 VRCXD
#endif
english.AutoStartTask=Start VRCXD automatically in background with Windows (Recommended)
english.DesktopIconTask=Create a desktop shortcut
english.AdditionalTasks=Additional options:
english.LaunchAfterInstall=Launch VRCXD now
english.UninstallShortcut=Uninstall VRCXD

[Tasks]
Name: "autostart"; Description: "{cm:AutoStartTask}"; GroupDescription: "{cm:AdditionalTasks}"; Flags: checkedonce
Name: "desktopicon"; Description: "{cm:DesktopIconTask}"; GroupDescription: "{cm:AdditionalTasks}"; Flags: unchecked

[InstallDelete]
; Clean legacy binaries & shortcuts when upgrading in-place from VRCX.Agent / VRCD while keeping %LocalAppData%\VRCX-Agent\ config intact
Type: files; Name: "{app}\VRCX.Agent.exe"
Type: files; Name: "{app}\VRCD.exe"
Type: files; Name: "{group}\VRCX.Agent.lnk"
Type: files; Name: "{group}\VRCD.lnk"
Type: files; Name: "{group}\卸载 VRCX 云端伴侣.lnk"
Type: files; Name: "{group}\Uninstall VRCX Cloud Agent.lnk"
Type: files; Name: "{group}\卸载 VRCX.Agent.lnk"
Type: files; Name: "{group}\卸载 VRCD.lnk"
Type: files; Name: "{group}\Uninstall VRCX.Agent.lnk"
Type: files; Name: "{group}\Uninstall VRCD.lnk"
Type: files; Name: "{autodesktop}\VRCX.Agent.lnk"
Type: files; Name: "{autodesktop}\VRCD.lnk"

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\VRCXD"; Filename: "{app}\VRCXD.exe"; IconFilename: "{app}\VRCX.ico"
Name: "{group}\{cm:UninstallShortcut}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\VRCXD"; Filename: "{app}\VRCXD.exe"; IconFilename: "{app}\VRCX.ico"; Tasks: desktopicon

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "VRCXD"; ValueData: """{app}\VRCXD.exe"" --autostart"; Tasks: autostart; Check: ShouldWriteAutoStart; Flags: uninsdeletevalue

[Run]
Filename: "{app}\VRCXD.exe"; Description: "{cm:LaunchAfterInstall}"; Flags: nowait postinstall skipifsilent
Filename: "{app}\VRCXD.exe"; Parameters: "--autostart"; Flags: nowait skipifnotsilent

[Code]
var
  WasAlreadyInstalled: Boolean;
  HadExistingAutoStart: Boolean;
  PreviousInstallDir: String;
  PreviousIconGroup: String;

function InitializeSetup(): Boolean;
var
  UninstallSubKey: String;
  ExistingRunValue: String;
  LegacyVrcdRunValue: String;
  LegacyRunValue: String;
begin
  UninstallSubKey := 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{7F4D9C2E-6A38-4D91-9B14-6E2A11C9D8B0}_is1';
  WasAlreadyInstalled := RegKeyExists(HKEY_CURRENT_USER, UninstallSubKey);
  PreviousInstallDir := '';
  PreviousIconGroup := '';
  if WasAlreadyInstalled then
  begin
    if not RegQueryStringValue(HKEY_CURRENT_USER, UninstallSubKey, 'InstallLocation', PreviousInstallDir) or (Trim(PreviousInstallDir) = '') then
    begin
      RegQueryStringValue(HKEY_CURRENT_USER, UninstallSubKey, 'Inno Setup: App Path', PreviousInstallDir);
    end;
    RegQueryStringValue(HKEY_CURRENT_USER, UninstallSubKey, 'Inno Setup: Icon Group', PreviousIconGroup);
    PreviousInstallDir := Trim(PreviousInstallDir);
    PreviousIconGroup := Trim(PreviousIconGroup);
  end;
  HadExistingAutoStart :=
    (RegQueryStringValue(HKEY_CURRENT_USER, 'Software\Microsoft\Windows\CurrentVersion\Run', 'VRCXD', ExistingRunValue) and (Trim(ExistingRunValue) <> '')) or
    (RegQueryStringValue(HKEY_CURRENT_USER, 'Software\Microsoft\Windows\CurrentVersion\Run', 'VRCD', LegacyVrcdRunValue) and (Trim(LegacyVrcdRunValue) <> '')) or
    (RegQueryStringValue(HKEY_CURRENT_USER, 'Software\Microsoft\Windows\CurrentVersion\Run', 'VRCX.Agent', LegacyRunValue) and (Trim(LegacyRunValue) <> ''));
  Result := True;
end;

function ShouldWriteAutoStart(): Boolean;
begin
  { On silent upgrades, respect the user's live HKCU Run state so disabling auto-start from the tray persists across updates. }
  if WasAlreadyInstalled and WizardSilent() then
  begin
    Result := HadExistingAutoStart;
  end
  else
  begin
    Result := True;
  end;
end;

procedure StopRunningAgent();
var
  ResultCode: Integer;
begin
  { Tray-only WinForms apps have no top-level window for WM_CLOSE; stop cleanly before overwriting or uninstalling. }
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /IM VRCXD.exe', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /IM VRCD.exe', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /IM VRCX.Agent.exe', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Sleep(400);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  StopRunningAgent();
  { Clean legacy VRCX.Agent & VRCD auto-start keys so VRCXD does not double-launch on boot. }
  RegDeleteValue(HKEY_CURRENT_USER, 'Software\Microsoft\Windows\CurrentVersion\Run', 'VRCD');
  RegDeleteValue(HKEY_CURRENT_USER, 'Software\Microsoft\Windows\CurrentVersion\Run', 'VRCX.Agent');
  Result := '';
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  OldDir: String;
  NewDir: String;
  OldGroupDir: String;
  NewGroupDir: String;
begin
  if CurStep = ssPostInstall then
  begin
    { Preserve tray-enabled auto-start on silent upgrades even if the initial install unchecked the autostart task. }
    if WasAlreadyInstalled and WizardSilent() and HadExistingAutoStart then
    begin
      RegWriteStringValue(
        HKEY_CURRENT_USER,
        'Software\Microsoft\Windows\CurrentVersion\Run',
        'VRCXD',
        '"' + ExpandConstant('{app}\VRCXD.exe') + '" --autostart'
      );
    end;

    { Clean legacy binaries from a previous install directory if the user changed target directory during upgrade (never touches %LocalAppData%\VRCX-Agent config). }
    if PreviousInstallDir <> '' then
    begin
      OldDir := RemoveBackslashUnlessRoot(PreviousInstallDir);
      NewDir := RemoveBackslashUnlessRoot(ExpandConstant('{app}'));
      if (OldDir <> '') and (CompareText(OldDir, NewDir) <> 0) and DirExists(OldDir) then
      begin
        DeleteFile(AddBackslash(OldDir) + 'VRCX.Agent.exe');
        DeleteFile(AddBackslash(OldDir) + 'VRCD.exe');
        DeleteFile(AddBackslash(OldDir) + 'VRCX.ico');
        RemoveDir(OldDir);
      end;
    end;

    { Clean legacy Start Menu shortcuts from a previous icon group if group name changed during upgrade. }
    if PreviousIconGroup <> '' then
    begin
      OldGroupDir := RemoveBackslashUnlessRoot(AddBackslash(ExpandConstant('{autoprograms}')) + PreviousIconGroup);
      NewGroupDir := '';
      if not WizardNoIcons then
      begin
        NewGroupDir := RemoveBackslashUnlessRoot(ExpandConstant('{group}'));
      end;
      if (OldGroupDir <> '') and (CompareText(OldGroupDir, NewGroupDir) <> 0) and DirExists(OldGroupDir) then
      begin
        DeleteFile(AddBackslash(OldGroupDir) + 'VRCX.Agent.lnk');
        DeleteFile(AddBackslash(OldGroupDir) + 'VRCD.lnk');
        DeleteFile(AddBackslash(OldGroupDir) + '卸载 VRCX 云端伴侣.lnk');
        DeleteFile(AddBackslash(OldGroupDir) + 'Uninstall VRCX Cloud Agent.lnk');
        DeleteFile(AddBackslash(OldGroupDir) + '卸载 VRCX.Agent.lnk');
        DeleteFile(AddBackslash(OldGroupDir) + '卸载 VRCD.lnk');
        DeleteFile(AddBackslash(OldGroupDir) + 'Uninstall VRCX.Agent.lnk');
        DeleteFile(AddBackslash(OldGroupDir) + 'Uninstall VRCD.lnk');
        RemoveDir(OldGroupDir);
      end;
    end;
  end;
end;

function InitializeUninstall(): Boolean;
begin
  StopRunningAgent();
  Result := True;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usPostUninstall then
  begin
    { Always remove auto-start Run entries even if toggled on later from the tray menu. }
    RegDeleteValue(HKEY_CURRENT_USER, 'Software\Microsoft\Windows\CurrentVersion\Run', 'VRCXD');
    RegDeleteValue(HKEY_CURRENT_USER, 'Software\Microsoft\Windows\CurrentVersion\Run', 'VRCD');
    RegDeleteValue(HKEY_CURRENT_USER, 'Software\Microsoft\Windows\CurrentVersion\Run', 'VRCX.Agent');
  end;
end;
