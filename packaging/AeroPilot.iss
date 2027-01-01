#ifndef AppDist
  #error AppDist must point to the built AeroPilot folder
#endif
#ifndef OutputRoot
  #error OutputRoot must point to the release folder
#endif
#ifndef ReleaseVersion
  #define ReleaseVersion "1.0.0"
#endif
#ifndef ReleaseAppId
  #define ReleaseAppId "AeroPilot.Desktop"
#endif
#ifndef OutputName
  #define OutputName "AeroPilot-Setup"
#endif
#ifndef ReleaseNumeric
  #define ReleaseNumeric "1.0.0.0"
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
Name: "desktopicon"; Description: "Create a desktop shortcut"

[Registry]
; Remove the "Start with Windows" entry on uninstall.
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: none; ValueName: "AeroPilot"; Flags: uninsdeletevalue dontcreatekey

[Files]
Source: "{#AppDist}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\AeroPilot"; Filename: "{app}\AeroPilot.exe"
Name: "{autodesktop}\AeroPilot"; Filename: "{app}\AeroPilot.exe"; Tasks: desktopicon
