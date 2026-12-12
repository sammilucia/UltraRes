; UltraRes Inno Setup Script
; MIT License

#define MyAppName "UltraRes"
#define MyAppVersion "1.0.0_rc2"
#define MyAppPublisher "SammiLucia"
#define MyAppURL "https://theultraplace.com/"
#define MyAppExeName "UltraRes.exe"

[Setup]
AppId={{AD339484-4D5B-442C-911B-DB56AF4CD7B1}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} v{#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppURL}
AppUpdatesURL={#MyAppURL}
DefaultDirName={autopf}\{#MyAppName}
UninstallDisplayIcon={app}\{#MyAppExeName}
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
DisableProgramGroupPage=yes
LicenseFile=..\LICENSE.txt
SetupIconFile=..\UltraRes\Assets\icon.ico
SolidCompression=yes
WizardStyle=modern dynamic
OutputBaseFilename=Install {#MyAppName} v{#MyAppVersion}

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "startup"; Description: "Start {#MyAppName} with Windows"; GroupDescription: "Additional options:"

[Files]
Source: "..\UltraRes\bin\Release\net8.0-windows\win-x64\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs
; Scaling overlay (C++, built with CMake into OverlayHost\build)
Source: "..\OverlayHost\build\Release\OverlayHost.exe"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{userstartup}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: startup

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#MyAppName}}"; Flags: nowait postinstall skipifsilent
