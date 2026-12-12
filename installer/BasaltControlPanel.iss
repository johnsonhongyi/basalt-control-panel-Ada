; Basalt Control Panel - per-user installer
; Build with: powershell -ExecutionPolicy Bypass -File .\build-installer.ps1
; Requires Inno Setup 6 (ISCC.exe). The installer contains only the launcher;
; Basalt runtime, Python environment and models are installed by the app wizard.

#ifndef MyAppVersion
  #define MyAppVersion "3.2.0"
#endif
#ifndef MyAppFileVersion
  #define MyAppFileVersion "3.2.0.0"
#endif

#define MyAppName "Basalt 控制台"
#define MyAppExeName "Basalt控制台.exe"
#define MyAppId "{{B7E1B6B4-6E6D-4A56-9A3E-6D4F6B1C2A90}"

[Setup]
AppId={#MyAppId}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher=Basalt 控制台
VersionInfoVersion={#MyAppFileVersion}
VersionInfoDescription={#MyAppName} 安装程序
VersionInfoProductName={#MyAppName}
VersionInfoCompany=Basalt 控制台
DefaultDirName={localappdata}\Programs\BasaltControlPanel
DefaultGroupName={#MyAppName}
DisableDirPage=no
DisableProgramGroupPage=yes
AllowNoIcons=yes
OutputDir=..\dist
OutputBaseFilename=BasaltControlPanel-Setup-{#MyAppVersion}
SetupIconFile=..\assets\Basalt512.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
UninstallDisplayName={#MyAppName}
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
RestartApplications=no
SetupLogging=yes
LanguageDetectionMethod=uilanguage

[Languages]
Name: "chinesesimplified"; MessagesFile: "ChineseSimplified.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[CustomMessages]
chinesesimplified.CreateDesktopIcon=创建桌面快捷方式
english.CreateDesktopIcon=Create a desktop shortcut
chinesesimplified.AdditionalIcons=附加图标：
english.AdditionalIcons=Additional icons:
chinesesimplified.LaunchApp=启动 Basalt 控制台
english.LaunchApp=Launch Basalt Control Panel

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "..\Basalt控制台.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\README.md"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\LICENSE"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\THIRD_PARTY_NOTICES.md"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"; IconFilename: "{app}\{#MyAppExeName}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"; IconFilename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchApp}"; Flags: nowait postinstall skipifsilent

[UninstallDelete]
Type: files; Name: "{app}\launcher_paths.ini"
Type: files; Name: "{app}\control_prefs.ini"
Type: files; Name: "{app}\launcher_run.log"
Type: files; Name: "{app}\launcher_run.log.1"
Type: files; Name: "{app}\control_error.log"

[Code]
function InitializeSetup(): Boolean;
var
  Release: Cardinal;
begin
  Result := False;
  if RegQueryDWordValue(HKLM64, 'SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full', 'Release', Release) then
  begin
    if Release >= 528040 then
      Result := True;
  end;

  if not Result then
  begin
    MsgBox('Basalt 控制台需要 .NET Framework 4.8 或更高版本。' + #13#10 +
      'Windows 10/11 通常已经自带；如果系统较旧，请先安装 .NET Framework 4.8 后重新运行安装程序。',
      mbError, MB_OK);
  end;
end;


