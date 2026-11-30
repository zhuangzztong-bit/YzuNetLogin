; 扬大校园网自动认证 安装脚本 v1.0.2.1
#define MyAppName "扬大校园网自动认证"
#define MyAppVersion "1.0.2.2"
#define MyAppExeName "YzuNetLogin.exe"

[Setup]
AppId={{8F3B7A2C-9D41-4E6B-B5A0-2C7E1F9A4D58}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
DefaultDirName={localappdata}\YzuNetLogin
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
OutputDir=D:\YzuNetLogin-dev\dist\安装包
OutputBaseFilename=扬大校园网自动认证-安装包-v{#MyAppVersion}
SetupIconFile=D:\YzuNetLogin-dev\dist\YzuNetLogin-完整版\yzu_app_icon.ico
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
UninstallDisplayIcon={app}\YzuNetLogin.exe
CloseApplications=force

[Languages]
Name: "chinesesimplified"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"

[Files]
Source: "D:\YzuNetLogin-dev\dist\YzuNetLogin-完整版\YzuNetLogin.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "D:\YzuNetLogin-dev\dist\YzuNetLogin-完整版\YzuNetLogin.ico"; DestDir: "{app}"; Flags: ignoreversion
Source: "D:\YzuNetLogin-dev\dist\YzuNetLogin-完整版\yzu_app_icon.ico"; DestDir: "{app}"; Flags: ignoreversion
Source: "D:\YzuNetLogin-dev\dist\YzuNetLogin-完整版\config.ini"; DestDir: "{app}"; Flags: ignoreversion onlyifdoesntexist
Source: "D:\YzuNetLogin-dev\dist\YzuNetLogin-完整版\portable.txt"; DestDir: "{app}"; Flags: ignoreversion
Source: "D:\YzuNetLogin-dev\dist\YzuNetLogin-完整版\使用说明.txt"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: checkedonce

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#MyAppName}}"; Flags: nowait postinstall skipifsilent

[UninstallDelete]
Type: filesandordirs; Name: "{app}\logs"
Type: files; Name: "{app}\secret.dat"
Type: files; Name: "{app}\license.dat"
Type: files; Name: "{app}\config.ini"
Type: files; Name: "{app}\\pause.txt"
