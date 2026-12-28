; 云VRCXD + Built-in Lightweight Background Sync Plugin Installer (Inno Setup 6)
#ifndef AppVersion
  #define AppVersion "1.0.10"
#endif
#ifndef SourceDir
  #define SourceDir "..\..\build\VRCX-Desktop"
#endif
#ifndef OutputDir
  #define OutputDir "..\..\build\VRCX-Desktop-Installer"
#endif
#ifndef OutputBaseFilename
  #define OutputBaseFilename "CloudVRCXD-Setup-win-x64"
#endif
#ifndef IconPath
  #define IconPath "..\..\images\VRCX.ico"
#endif
#ifndef ChineseIslPath
  #define ChineseIslPath "compiler:Languages\ChineseSimplified.isl"
#endif

[Setup]
AppId={{8D6B4A7E-5D9F-4C2B-9A1E-4E7C1F8A2D91}
AppName=云VRCXD
AppVersion={#AppVersion}
AppPublisher=nuomew (VRCX-Worker)
AppPublisherURL=https://github.com/nuomew/VRCX-Worker
DefaultDirName={localappdata}\Programs\VRCX.Desktop
DefaultGroupName=云VRCXD
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir={#OutputDir}
OutputBaseFilename={#OutputBaseFilename}
SetupIconFile={#IconPath}
UninstallDisplayIcon={app}\云VRCXD.exe
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
CloseApplications=force
RestartApplications=no

[Languages]
Name: "chinesesimplified"; MessagesFile: "{#ChineseIslPath}"
Name: "english"; MessagesFile: "compiler:Default.isl"

[CustomMessages]
chinesesimplified.TaskDesktopIcon=创建桌面快捷方式
english.TaskDesktopIcon=Create a desktop shortcut
chinesesimplified.AdditionalTasks=后台同步选项：
english.AdditionalTasks=Background sync options:
chinesesimplified.TaskBgSync=开机自动启动内置轻量后台同步插件（即使关闭桌面主程序也持续后台同步）
english.TaskBgSync=Auto-start built-in lightweight background sync plugin with Windows
chinesesimplified.LaunchAfterInstall=安装完成后立即启动 云VRCXD
english.LaunchAfterInstall=Launch 云VRCXD now

[Tasks]
Name: "desktopicon"; Description: "{cm:TaskDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"
Name: "bgsyncautostart"; Description: "{cm:TaskBgSync}"; GroupDescription: "{cm:AdditionalTasks}"; Flags: unchecked

[InstallDelete]
; Remove legacy VRCX.Desktop.* binaries and old shortcuts when upgrading in place to 云VRCXD.exe
Type: files; Name: "{app}\VRCX.Desktop.exe"
Type: files; Name: "{app}\VRCX.Desktop.dll"
Type: files; Name: "{app}\VRCX.Desktop.deps.json"
Type: files; Name: "{app}\VRCX.Desktop.runtimeconfig.json"
Type: files; Name: "{app}\VRCX.Desktop.pdb"
Type: files; Name: "{autoprograms}\VRCX Cloud Desktop.lnk"
Type: files; Name: "{autodesktop}\VRCX Cloud Desktop.lnk"

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\云VRCXD"; Filename: "{app}\云VRCXD.exe"
Name: "{autodesktop}\云VRCXD"; Filename: "{app}\云VRCXD.exe"; Tasks: desktopicon

[Registry]
; Only register ultra-lightweight built-in plugin auto-start when explicitly checked (can also be toggled anytime inside Desktop UI)
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "VRCX.SyncPlugin"; ValueData: """{app}\VRCX.SyncPlugin.exe"" --autostart --background"; Flags: uninsdeletevalue; Tasks: bgsyncautostart

[Run]
Filename: "{app}\云VRCXD.exe"; Description: "{cm:LaunchAfterInstall}"; Flags: nowait postinstall skipifsilent

[UninstallRun]
Filename: "{app}\VRCX.SyncPlugin.exe"; Parameters: "--unregister-autostart"; Flags: runhidden; RunOnceId: "UnregSyncPlugin"

[Code]
procedure StopRunningProcesses();
var
  ResultCode: Integer;
begin
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /IM "云VRCXD.exe"', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /IM "VRCX.Desktop.exe"', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /IM "VRCX.SyncPlugin.exe"', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Sleep(400);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  StopRunningProcesses();
  Result := '';
end;

function InitializeUninstall(): Boolean;
begin
  StopRunningProcesses();
  Result := True;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usUninstall then
  begin
    StopRunningProcesses();
  end
  else if CurUninstallStep = usPostUninstall then
  begin
    { Always remove SyncPlugin auto-start Run entry even if toggled on later inside Desktop UI. }
    RegDeleteValue(HKEY_CURRENT_USER, 'Software\Microsoft\Windows\CurrentVersion\Run', 'VRCX.SyncPlugin');
  end;
end;
