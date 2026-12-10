; Taskbar Agent — Native Windows Installer (Inno Setup 6)
; Per-user install (zero UAC admin prompt), Start Menu shortcut, auto-start,
; detected AI/IDE notification replacement picker with "Selecionar todos",
; automatic hook wiring, and 100% reversible uninstall.

#ifndef MyAppVersion
  #define MyAppVersion "1.2.0"
#endif

#ifndef DistDir
  #define DistDir "..\dist\app"
#endif

[Setup]
AppId={{7F6A4E19-8C3A-4C6B-A79D-6D4E9A1E2F01}
AppName=Taskbar Agent
AppVersion={#MyAppVersion}
AppVerName=Taskbar Agent {#MyAppVersion}
AppPublisher=Rafael Schade
AppPublisherURL=https://github.com/schaderafa/taskbar-agent
AppSupportURL=https://github.com/schaderafa/taskbar-agent/issues
AppUpdatesURL=https://github.com/schaderafa/taskbar-agent/releases
DefaultDirName={localappdata}\TaskbarAgent\app
DisableDirPage=auto
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir=..\dist\installer
OutputBaseFilename=TaskbarAgent-Setup-{#MyAppVersion}
SetupIconFile=..\src\TaskbarAgent\Assets\app.ico
UninstallDisplayIcon={app}\TaskbarAgent.exe
UninstallDisplayName=Taskbar Agent
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
RestartApplications=no

[Languages]
Name: "ptbr"; MessagesFile: "compiler:Languages\BrazilianPortuguese.isl"
Name: "en"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "autostart"; Description: "Iniciar automaticamente com o Windows"; GroupDescription: "Integração:"; Flags: checkedonce
Name: "connecthooks"; Description: "Conectar hooks automaticamente nos agentes instalados (Antigravity, Claude, Gemini, Codex)"; GroupDescription: "Integração:"; Flags: checkedonce

[Files]
Source: "{#DistDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{userprograms}\Taskbar Agent"; Filename: "{app}\TaskbarAgent.exe"; WorkingDir: "{app}"; Comment: "Dynamic Island minimalista na barra de tarefas"

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "TaskbarAgent"; ValueData: """{app}\TaskbarAgent.exe"""; Tasks: autostart; Flags: uninsdeletevalue

[Run]
Filename: "{app}\TaskbarAgent.exe"; Parameters: "--apply-install-choices --replace-notifications ""{code:GetReplaceNotificationsArg}"" --start-with-windows ""{code:GetStartWithWindowsArg}"" {code:GetConnectHooksArg}"; Flags: runhidden waituntilterminated
Filename: "{app}\TaskbarAgent.exe"; Description: "Abrir o Taskbar Agent agora"; Flags: nowait postinstall skipifsilent

[UninstallRun]
Filename: "taskkill.exe"; Parameters: "/F /IM TaskbarAgent.exe"; Flags: runhidden; RunOnceId: "StopTaskbarAgent"
Filename: "{app}\TaskbarAgent.exe"; Parameters: "--restore-notifications"; Flags: runhidden waituntilterminated; RunOnceId: "RestoreWindowsNotifications"

[Code]
var
  NotifPage: TWizardPage;
  MasterReplaceCheck: TNewCheckBox;
  SelectAllCheck: TNewCheckBox;
  AppsListBox: TNewCheckListBox;
  EmptyHintLabel: TNewStaticText;
  DetectedKeys: TStringList;
  UpdatingChecks: Boolean;

function HasNotificationSubkeyContaining(const Token: string): Boolean;
var
  Names: TArrayOfString;
  I: Integer;
  LowerToken: string;
begin
  Result := False;
  LowerToken := LowerCase(Token);
  if RegGetSubkeyNames(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Notifications\Settings', Names) then
  begin
    for I := 0 to GetArrayLength(Names) - 1 do
    begin
      if (Pos('taskbaragent', LowerCase(Names[I])) = 0) and (Pos(LowerToken, LowerCase(Names[I])) > 0) then
      begin
        Result := True;
        Exit;
      end;
    end;
  end;
end;

procedure AddDetectedApp(const Key, DisplayName: string);
begin
  DetectedKeys.Add(Key);
  AppsListBox.AddCheckBox(DisplayName, '', 0, True, True, False, True, nil);
end;

procedure SyncSelectAllCheckbox;
var
  I: Integer;
  AllChecked: Boolean;
begin
  if UpdatingChecks then Exit;
  UpdatingChecks := True;
  try
    if AppsListBox.Items.Count = 0 then
    begin
      SelectAllCheck.Checked := False;
      Exit;
    end;

    AllChecked := True;
    for I := 0 to AppsListBox.Items.Count - 1 do
    begin
      if not AppsListBox.Checked[I] then
      begin
        AllChecked := False;
        Break;
      end;
    end;
    SelectAllCheck.Checked := AllChecked;
  finally
    UpdatingChecks := False;
  end;
end;

procedure MasterReplaceClick(Sender: TObject);
var
  EnabledNow: Boolean;
begin
  EnabledNow := MasterReplaceCheck.Checked and (AppsListBox.Items.Count > 0);
  SelectAllCheck.Enabled := EnabledNow;
  AppsListBox.Enabled := EnabledNow;
end;

procedure SelectAllClick(Sender: TObject);
var
  I: Integer;
begin
  if UpdatingChecks then Exit;
  UpdatingChecks := True;
  try
    for I := 0 to AppsListBox.Items.Count - 1 do
      AppsListBox.Checked[I] := SelectAllCheck.Checked;
  finally
    UpdatingChecks := False;
  end;
end;

procedure AppsListClickCheck(Sender: TObject);
begin
  SyncSelectAllCheckbox;
end;

procedure PopulateDetectedApps;
var
  LocalApp, UserProf, ProgFiles: string;
begin
  LocalApp := ExpandConstant('{localappdata}');
  UserProf := ExpandConstant('{userprofile}');
  ProgFiles := ExpandConstant('{autopf}');

  if HasNotificationSubkeyContaining('antigravity')
     or DirExists(LocalApp + '\Programs\antigravity')
     or DirExists(UserProf + '\.gemini\antigravity') then
    AddDetectedApp('antigravity', 'Antigravity');

  if HasNotificationSubkeyContaining('claude')
     or DirExists(LocalApp + '\AnthropicClaude')
     or DirExists(UserProf + '\.claude') then
    AddDetectedApp('claude', 'Claude / Claude Code');

  if HasNotificationSubkeyContaining('visualstudiocode')
     or DirExists(LocalApp + '\Programs\Microsoft VS Code')
     or DirExists(ProgFiles + '\Microsoft VS Code') then
    AddDetectedApp('vscode', 'Visual Studio Code');

  if HasNotificationSubkeyContaining('cursor')
     or DirExists(LocalApp + '\Programs\cursor') then
    AddDetectedApp('cursor', 'Cursor');

  if HasNotificationSubkeyContaining('windsurf')
     or DirExists(LocalApp + '\Programs\windsurf') then
    AddDetectedApp('windsurf', 'Windsurf');

  if HasNotificationSubkeyContaining('chatgpt')
     or HasNotificationSubkeyContaining('openai') then
    AddDetectedApp('chatgpt', 'ChatGPT');

  if HasNotificationSubkeyContaining('jetbrains')
     or DirExists(LocalApp + '\JetBrains') then
    AddDetectedApp('jetbrains', 'JetBrains IDEs');

  if HasNotificationSubkeyContaining('dev.zed.zed')
     or DirExists(LocalApp + '\Programs\Zed') then
    AddDetectedApp('zed', 'Zed');

  if HasNotificationSubkeyContaining('windowsterminal')
     or FileExists(LocalApp + '\Microsoft\WindowsApps\wt.exe') then
    AddDetectedApp('terminal', 'Windows Terminal');
end;

procedure InitializeWizard;
var
  IntroLabel: TNewStaticText;
begin
  DetectedKeys := TStringList.Create;
  UpdatingChecks := False;

  NotifPage := CreateCustomPage(
    wpSelectTasks,
    'Substituir notificações dos apps',
    'Deseja substituir os popups de notificação do Windows pelo Taskbar Agent?'
  );

  IntroLabel := TNewStaticText.Create(NotifPage);
  IntroLabel.Parent := NotifPage.Surface;
  IntroLabel.Left := 0;
  IntroLabel.Top := 0;
  IntroLabel.Width := NotifPage.SurfaceWidth;
  IntroLabel.Height := 34;
  IntroLabel.AutoSize := False;
  IntroLabel.WordWrap := True;
  IntroLabel.Caption := 'Detectamos os apps instalados abaixo. As notificações nativas selecionadas serão silenciadas com backup reversível (restauradas automaticamente ao desinstalar).';

  MasterReplaceCheck := TNewCheckBox.Create(NotifPage);
  MasterReplaceCheck.Parent := NotifPage.Surface;
  MasterReplaceCheck.Left := 0;
  MasterReplaceCheck.Top := 42;
  MasterReplaceCheck.Width := NotifPage.SurfaceWidth;
  MasterReplaceCheck.Caption := 'Deseja substituir as notificações dos apps selecionados?';
  MasterReplaceCheck.Font.Style := [fsBold];
  MasterReplaceCheck.Checked := True;
  MasterReplaceCheck.OnClick := @MasterReplaceClick;

  SelectAllCheck := TNewCheckBox.Create(NotifPage);
  SelectAllCheck.Parent := NotifPage.Surface;
  SelectAllCheck.Left := 14;
  SelectAllCheck.Top := 68;
  SelectAllCheck.Width := NotifPage.SurfaceWidth - 14;
  SelectAllCheck.Caption := 'Selecionar todos';
  SelectAllCheck.Checked := True;
  SelectAllCheck.OnClick := @SelectAllClick;

  AppsListBox := TNewCheckListBox.Create(NotifPage);
  AppsListBox.Parent := NotifPage.Surface;
  AppsListBox.Left := 14;
  AppsListBox.Top := 92;
  AppsListBox.Width := NotifPage.SurfaceWidth - 14;
  AppsListBox.Height := NotifPage.SurfaceHeight - 100;
  AppsListBox.BorderStyle := bsSingle;
  AppsListBox.OnClickCheck := @AppsListClickCheck;

  PopulateDetectedApps;

  if AppsListBox.Items.Count = 0 then
  begin
    MasterReplaceCheck.Checked := False;
    MasterReplaceCheck.Enabled := False;
    SelectAllCheck.Checked := False;
    SelectAllCheck.Enabled := False;
    AppsListBox.Visible := False;

    EmptyHintLabel := TNewStaticText.Create(NotifPage);
    EmptyHintLabel.Parent := NotifPage.Surface;
    EmptyHintLabel.Left := 14;
    EmptyHintLabel.Top := 96;
    EmptyHintLabel.Width := NotifPage.SurfaceWidth - 14;
    EmptyHintLabel.Height := 44;
    EmptyHintLabel.AutoSize := False;
    EmptyHintLabel.WordWrap := True;
    EmptyHintLabel.Caption := 'Nenhum app de IA/IDE compatível foi detectado ainda. Você poderá ativar a substituição de notificações a qualquer momento nas Configurações do Taskbar Agent.';
  end
  else
  begin
    SyncSelectAllCheckbox;
    MasterReplaceClick(nil);
  end;
end;

procedure DeinitializeSetup;
begin
  if Assigned(DetectedKeys) then
    DetectedKeys.Free;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  DataDir: string;
  ResultCode: Integer;
begin
  Result := '';
  DataDir := ExpandConstant('{localappdata}\TaskbarAgent');
  ForceDirectories(DataDir);
  SaveStringToFile(DataDir + '\autowake.lock', 'installing', False);
  Exec('taskkill.exe', '/F /IM TaskbarAgent.exe', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Sleep(250);
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  LockFile: string;
begin
  if CurStep = ssPostInstall then
  begin
    LockFile := ExpandConstant('{localappdata}\TaskbarAgent\autowake.lock');
    if FileExists(LockFile) then
      DeleteFile(LockFile);
  end;
end;

function GetReplaceNotificationsArg(Param: string): string;
var
  I: Integer;
  Selected: string;
begin
  if (not MasterReplaceCheck.Checked) or (AppsListBox.Items.Count = 0) then
  begin
    Result := 'none';
    Exit;
  end;

  Selected := '';
  for I := 0 to AppsListBox.Items.Count - 1 do
  begin
    if AppsListBox.Checked[I] and (I < DetectedKeys.Count) then
    begin
      if Selected <> '' then
        Selected := Selected + ',';
      Selected := Selected + DetectedKeys[I];
    end;
  end;

  if Selected = '' then
    Result := 'none'
  else
    Result := Selected;
end;

function GetStartWithWindowsArg(Param: string): string;
begin
  if WizardIsTaskSelected('autostart') then
    Result := 'true'
  else
    Result := 'false';
end;

function GetConnectHooksArg(Param: string): string;
begin
  if WizardIsTaskSelected('connecthooks') then
    Result := '--connect-hooks'
  else
    Result := '';
end;
