; 锚点 Anchor — Inno Setup 安装脚本（Windows x64，当前用户安装，无需管理员）
#define MyAppName "锚点 Anchor"
#ifndef MyAppVersion
  #define MyAppVersion "0.14.1"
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
  DataDirParam: String;
  DataExitToken: String;

function QuoteArg(const Value: String): String;
var
  I, Trailing: Integer;
begin
  // Windows command-line quoting: a run of backslashes immediately before the closing
  // quote must be doubled (important for a data directory such as D:\ or D:\AnchorData\).
  I := Length(Value);
  Trailing := 0;
  while (I >= 1) and (Value[I] = '\') do
  begin
    Dec(I);
    Inc(Trailing);
  end;
  Result := '"' + Copy(Value, 1, I);
  while Trailing > 0 do
  begin
    Result := Result + '\\';
    Dec(Trailing);
  end;
  Result := Result + '"';
end;

function HasUnsafeArgumentChars(const Value: String): Boolean;
begin
  Result := (Pos('"', Value) > 0) or (Pos(#13, Value) > 0) or (Pos(#10, Value) > 0) or (Pos(#0, Value) > 0);
end;

function ReadInstanceFile(const FileName: String; var DataDir, ExitEvent, MutexName, ExePath: String): Boolean;
var
  Lines: TStringList;
  I, Eq: Integer;
  Line, Key, Value: String;
begin
  DataDir := '';
  ExitEvent := '';
  MutexName := '';
  ExePath := '';
  Result := False;
  Lines := TStringList.Create;
  try
    if FileExists(FileName) then
    begin
      Lines.LoadFromFile(FileName);
      for I := 0 to Lines.Count - 1 do
      begin
        Line := Lines[I];
        Eq := Pos('=', Line);
        if Eq > 1 then
        begin
          Key := Copy(Line, 1, Eq - 1);
          Value := Copy(Line, Eq + 1, Length(Line) - Eq);
          if CompareText(Key, 'dataDir') = 0 then
            DataDir := Value
          else if CompareText(Key, 'event') = 0 then
            ExitEvent := Value
          else if CompareText(Key, 'mutex') = 0 then
            MutexName := Value
          else if CompareText(Key, 'exe') = 0 then
            ExePath := Value;
        end;
      end;
      Result := (DataDir <> '') and (ExitEvent <> '') and (MutexName <> '') and (ExePath <> '');
    end;
  finally
    Lines.Free;
  end;
end;

// Ask every registered custom-data instance that was started from this exact installation's
// Anchor.exe to exit. Each running instance confirms with its own user (there is no maintenance
// token for an external installer/uninstaller); wait up to 60 seconds in total for them to leave.
// Returns how many instances were still running when the wait ended.
function RequestRegisteredExits(const TargetExe: String; WaitMs: Integer): Integer;
var
  InstanceDir, FileName, DataDir, ExitEvent, MutexName, ExePath, Args: String;
  FindRec: TFindRec;
  Mutexes: TStringList;
  I, J, ResultCode, Running: Integer;
  Found: Boolean;
begin
  Running := 0;
  InstanceDir := ExpandConstant('{localappdata}\Anchor\instances');
  if not DirExists(InstanceDir) then
  begin
    Result := 0;
    Exit;
  end;
  if not FileExists(TargetExe) then
  begin
    Result := 0;
    Exit;
  end;
  Mutexes := TStringList.Create;
  try
    if FindFirst(AddBackslash(InstanceDir) + 'pid-*.txt', FindRec) then
    begin
      try
        repeat
          if (FindRec.Attributes and FILE_ATTRIBUTE_DIRECTORY) = 0 then
          begin
            FileName := AddBackslash(InstanceDir) + FindRec.Name;
            if ReadInstanceFile(FileName, DataDir, ExitEvent, MutexName, ExePath) then
            begin
              if (not HasUnsafeArgumentChars(DataDir))
                 and (not HasUnsafeArgumentChars(ExitEvent))
                 and (not HasUnsafeArgumentChars(MutexName))
                 and (CompareText(ExePath, TargetExe) = 0)
                 and CheckForMutexes(MutexName) then
              begin
                Args := '--request-exit --data-dir ' + QuoteArg(DataDir) +
                        ' --exit-event ' + QuoteArg(ExitEvent);
                Log(Format('requesting registered Anchor exit: dataDir=%s event=%s', [DataDir, ExitEvent]));
                Exec(TargetExe, Args, '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
                Mutexes.Add(MutexName);
              end;
            end;
          end;
        until not FindNext(FindRec);
      finally
        FindClose(FindRec);
      end;
    end;

    if Mutexes.Count > 0 then
    begin
      for I := 1 to WaitMs div 100 do
      begin
        Found := False;
        for J := 0 to Mutexes.Count - 1 do
          if CheckForMutexes(Mutexes[J]) then
            Found := True;
        if not Found then
          Break;
        Sleep(100);
      end;
    end;
    for J := 0 to Mutexes.Count - 1 do
      if CheckForMutexes(Mutexes[J]) then
        Inc(Running);
  finally
    Mutexes.Free;
  end;
  Result := Running;
end;

function InitializeSetup(): Boolean;
var
  I: Integer;
begin
  RestartAfterSilent := False;
  DataDirParam := '';
  DataExitToken := '';
  for I := 1 to ParamCount do
  begin
    if CompareText(ParamStr(I), '/ANCHORRESTART=1') = 0 then
      RestartAfterSilent := True;
    if Pos('/ANCHORDATADIR=', ParamStr(I)) = 1 then
      DataDirParam := Copy(ParamStr(I), 16, Length(ParamStr(I)));
    if Pos('/ANCHOREXITTOKEN=', ParamStr(I)) = 1 then
      DataExitToken := Copy(ParamStr(I), 18, Length(ParamStr(I)));
  end;
  Result := True;
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  ResultCode: Integer;
  Args: String;
begin
  // In-app updates start the installer silently; bring Anchor back once files are in place.
  if (CurStep = ssPostInstall) and WizardSilent and RestartAfterSilent then
  begin
    Args := '--minimized';
    if DataDirParam <> '' then
      Args := Args + ' --data-dir "' + DataDirParam + '"';
    Exec(ExpandConstant('{app}\Anchor.exe'), Args, '', SW_SHOWNORMAL, ewNoWait, ResultCode);
  end;
end;

function WaitForDefaultExit: Boolean;
var
  I: Integer;
begin
  Result := False;
  for I := 1 to 120 do
  begin
    if not CheckForMutexes('Local\Anchor.Desktop.Singleton') then
    begin
      Result := True;
      Exit;
    end;
    Sleep(100);
  end;
end;

procedure RequestAnchorExit(WaitDefault: Boolean);
var
  ResultCode: Integer;
  Args: String;
begin
  // Newer builds listen for --request-exit, flush usage and release their mutex. Older builds
  // ignore the flag; only the default instance then falls back to taskkill below.
  Args := '--request-exit';
  if DataDirParam <> '' then
    Args := Args + ' --data-dir "' + DataDirParam + '"';
  if DataExitToken <> '' then
    Args := Args + ' --maintenance-token "' + DataExitToken + '"';
  if FileExists(ExpandConstant('{app}\Anchor.exe')) then
    Exec(ExpandConstant('{app}\Anchor.exe'), Args, '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  if WaitDefault then
  begin
    if not WaitForDefaultExit then
      Exec(ExpandConstant('{sys}\taskkill.exe'), '/IM Anchor.exe /F', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  end
  else if DataDirParam <> '' then
    Sleep(1800);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  HadDefault: Boolean;
  StillRunning: Integer;
begin
  Result := '';
  HadDefault := CheckForMutexes('Local\Anchor.Desktop.Singleton');
  if DataDirParam = '' then
  begin
    // Discover instances launched with --data-dir or ANCHOR_DATA_DIR. These run from the same
    // installation and hold the same program files, so an install/upgrade must ask them to exit too.
    StillRunning := RequestRegisteredExits(ExpandConstant('{app}\Anchor.exe'), 60000);
    if StillRunning > 0 then
      Log(Format('custom Anchor instances still running after exit request: %d', [StillRunning]));
    if HadDefault then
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
      RequestAnchorExit(True);
    end;
  end
  else
  begin
    if HadDefault then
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
      RequestAnchorExit(True);
    end
    else
    begin
      // A custom --data-dir instance uses a data-specific mutex. Ask that instance to exit and
      // give it time to flush; never kill every Anchor.exe (that could kill an unrelated test copy).
      RequestAnchorExit(False);
    end;
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  StillRunning: Integer;
begin
  // The app owns this HKCU value; remove it on uninstall so it cannot point at a deleted exe.
  if CurUninstallStep = usUninstall then
  begin
    RegDeleteValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', 'Anchor');
    StillRunning := RequestRegisteredExits(ExpandConstant('{app}\Anchor.exe'), 60000);
    if StillRunning > 0 then
      Log(Format('custom Anchor instances still running after uninstall exit request: %d', [StillRunning]));
    RequestAnchorExit(CheckForMutexes('Local\Anchor.Desktop.Singleton'));
  end;
end;
