#ifndef AppDist
  #error AppDist must point to the built AeroPilot folder
#endif
#ifndef OutputRoot
  #error OutputRoot must point to the release folder
#endif
#ifndef ReleaseVersion
  #define ReleaseVersion "1.1.0"
#endif
#ifndef ReleaseAppId
  #define ReleaseAppId "AeroPilot.Desktop"
#endif
#ifndef OutputName
  #define OutputName "AeroPilot-Setup"
#endif
#ifndef ReleaseNumeric
  #define ReleaseNumeric "1.1.0.0"
#endif

[Setup]
AppId={#ReleaseAppId}
AppName=AeroPilot
AppVersion={#ReleaseVersion}
AppPublisher=AeroPilot
VersionInfoVersion={#ReleaseNumeric}
VersionInfoProductVersion={#ReleaseNumeric}
DefaultDirName={localappdata}\Programs\AeroPilot
DefaultGroupName=AeroPilot
PrivilegesRequired=lowest
OutputDir={#OutputRoot}
OutputBaseFilename={#OutputName}
SetupIconFile=AeroPilot.ico
UninstallDisplayIcon={app}\AeroPilot.exe
Uninstallable=yes
UninstallFilesDir={app}
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut"; GroupDescription: "Shortcuts:"

[Registry]
; Clean up autostart entry on uninstall
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: none; ValueName: "AeroPilot"; Flags: uninsdeletevalue dontcreatekey

[Files]
Source: "{#AppDist}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\AeroPilot"; Filename: "{app}\AeroPilot.exe"
Name: "{autodesktop}\AeroPilot"; Filename: "{app}\AeroPilot.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\AeroPilot.exe"; Description: "{cm:LaunchProgram,AeroPilot}"; Flags: nowait postinstall skipifsilent

[Code]
var
  PermissionsPage: TInputOptionWizardPage;

function BoolJson(Value: Boolean): String;
begin
  if Value then
    Result := 'true'
  else
    Result := 'false';
end;

procedure InitializeWizard;
begin
  PermissionsPage := CreateInputOptionPage(
    wpSelectTasks,
    'Permissions & Privacy',
    'Choose which permissions and defaults AeroPilot starts with.',
    'All other settings start clean with no API keys saved and diagnostics logging disabled unless you turn it on below. You can change any of these later inside Settings.',
    False,
    False
  );

  PermissionsPage.Add('Require approval before destructive actions (delete / send)');
  PermissionsPage.Add('Require approval before terminal and payment commands');
  PermissionsPage.Add('Hide floating capsule and pointer from screenshots');
  PermissionsPage.Add('Show AeroPilot icon in the system tray');
  PermissionsPage.Add('Start AeroPilot automatically with Windows');
  PermissionsPage.Add('Allow AeroPilot to borrow the physical mouse for clicks');
  PermissionsPage.Add('Enable local detailed diagnostics logging');

  { Safe, clean defaults: no logging, no autostart, no mouse borrow, approvals & tray ON }
  PermissionsPage.Values[0] := True;
  PermissionsPage.Values[1] := True;
  PermissionsPage.Values[2] := True;
  PermissionsPage.Values[3] := True;
  PermissionsPage.Values[4] := False;
  PermissionsPage.Values[5] := False;
  PermissionsPage.Values[6] := False;
end;

procedure WriteInitialSettings;
var
  DataDir, SettingsPath, Json: String;
  ReqDestructive, ReqTerminal, HideCap, KeepTray, StartWin, BorrowMouse, DetailedLog: Boolean;
begin
  ReqDestructive := PermissionsPage.Values[0];
  ReqTerminal    := PermissionsPage.Values[1];
  HideCap        := PermissionsPage.Values[2];
  KeepTray       := PermissionsPage.Values[3];
  StartWin       := PermissionsPage.Values[4];
  BorrowMouse    := PermissionsPage.Values[5];
  DetailedLog    := PermissionsPage.Values[6];

  if StartWin then
    RegWriteStringValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', 'AeroPilot', ExpandConstant('"{app}\AeroPilot.exe"'))
  else
    RegDeleteValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', 'AeroPilot');

  DataDir := ExpandConstant('{localappdata}\AeroPilot');
  SettingsPath := DataDir + '\settings.json';

  { Only write defaults on a clean install; preserve existing user settings on upgrade. }
  if not FileExists(SettingsPath) then
  begin
    ForceDirectories(DataDir);
    Json := '{' +
      '"Theme":"dunes",' +
      '"ThemeMode":"dark",' +
      '"ThemeBackground":"anime-cinematic",' +
      '"ThemeOpacity":70,' +
      '"ThemeBlur":20,' +
      '"ThemeBrightness":88,' +
      '"RequireApprovalForDestructive":' + BoolJson(ReqDestructive) + ',' +
      '"RequireApprovalTerminalPayment":' + BoolJson(ReqTerminal) + ',' +
      '"HideFromCapture":' + BoolJson(HideCap) + ',' +
      '"KeepInTray":' + BoolJson(KeepTray) + ',' +
      '"StartWithWindows":' + BoolJson(StartWin) + ',' +
      '"BorrowMouse":' + BoolJson(BorrowMouse) + ',' +
      '"DetailedLog":' + BoolJson(DetailedLog) + ',' +
      '"OnboardingCompleted":false,' +
      '"AutoMode":false,' +
      '"DailyTaskEnabled":false,' +
      '"RunMissedOnOpen":false' +
      '}';
    SaveStringToFile(SettingsPath, Json, False);
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
    WriteInitialSettings;
end;
