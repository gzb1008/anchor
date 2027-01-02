; 锚点 Anchor — Inno Setup 安装脚本（Windows x64，当前用户安装，无需管理员）
#define MyAppName "锚点 Anchor"
#ifndef MyAppVersion
  #define MyAppVersion "0.12.0"
#endif
#ifndef LanguageFile
  #define LanguageFile "ChineseSimplified.isl"
#endif
#define MyAppPublisher "Anchor contributors"
#define MyAppExeName "Anchor.exe"

[Setup]
AppId={{A1F6D8C2-5E4B-4A7E-9D3C-6B2E8F1A4C7D}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
VersionInfoVersion={#MyAppVersion}.0
VersionInfoProductName={#MyAppName}
DefaultDirName={localappdata}\Programs\Anchor
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir=..\dist
OutputBaseFilename=Anchor-Setup-{#MyAppVersion}
SetupIconFile=..\src\Anchor\Assets\anchor.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
CloseApplications=no
RestartApplications=no
UsePreviousAppDir=yes
AllowUNCPath=no
MinVersion=10.0.17763

[Languages]
Name: "chinesesimplified"; MessagesFile: "{#LanguageFile}"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: checkedonce

[Files]
; 自包含程序文件；永远不要把用户的 data\ 目录打进安装包，也不要覆盖它。
Source: "..\dist\Anchor\*"; DestDir: "{app}"; Excludes: "data,data\*"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"; Tasks: desktopicon; Comment: "{#MyAppName}"
Name: "{autoprograms}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"; Comment: "{#MyAppName}"
Name: "{autoprograms}\卸载 {#MyAppName}"; Filename: "{uninstallexe}"; Comment: "卸载 {#MyAppName}"

[Run]
Filename: "{app}\{#MyAppExeName}"; Parameters: "--minimized"; Description: "启动 {#MyAppName}（最小化到托盘）"; Flags: nowait postinstall skipifsilent

[Code]
var
  RestartAfterSilent: Boolean;

function InitializeSetup(): Boolean;
var
  I: Integer;
begin
  RestartAfterSilent := False;
  for I := 1 to ParamCount do
    if CompareText(ParamStr(I), '/ANCHORRESTART=1') = 0 then
      RestartAfterSilent := True;
  Result := True;
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  ResultCode: Integer;
begin
  // In-app updates start the installer silently; bring Anchor back once files are in place.
  if (CurStep = ssPostInstall) and WizardSilent and RestartAfterSilent then
    Exec(ExpandConstant('{app}\Anchor.exe'), '--minimized', '', SW_SHOWNORMAL, ewNoWait, ResultCode);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  ResultCode: Integer;
begin
  Result := '';
  if CheckForMutexes('Local\Anchor.Desktop.Singleton') then
  begin
    if not WizardSilent then
    begin
      if MsgBox('安装或升级需要先退出正在运行的锚点 Anchor。' + #13#10 + #13#10 +
                '是否让安装程序现在结束它？你今天的用量、规则和解锁记录会保留。',
                mbConfirmation, MB_YESNO) <> IDYES then
      begin
        Result := '请先从系统托盘退出锚点 Anchor，然后重新运行安装程序。';
        Exit;
      end;
    end;
    Exec(ExpandConstant('{sys}\taskkill.exe'), '/IM Anchor.exe /F', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  // The app owns this HKCU value; remove it on uninstall so it cannot point at a deleted exe.
  if CurUninstallStep = usUninstall then
    RegDeleteValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', 'Anchor');
end;
