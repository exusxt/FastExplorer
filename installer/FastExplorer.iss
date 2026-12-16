; FastExplorer Windows setup - per-user install, no admin rights required.
; The portable zip stays the alternative for people who do not want an
; installer; every release publishes both plus SHA256SUMS.txt.
;
; Build from the repo root after `dotnet publish -r win-x64 -c Release`:
;   iscc /DMyAppVersion=0.1.1 /DMyAppNumeric=0.1.1 installer\FastExplorer.iss
; (Inno Setup 6.3+; MyAppNumeric is the numeric-only version for the file
; version resource - prerelease tags like 0.2.0-beta.1 cannot go there.)

#define MyAppName "FastExplorer"
#ifndef MyAppVersion
  #define MyAppVersion "0.1.1"
#endif
#ifndef MyAppNumeric
  #define MyAppNumeric "0.1.1"
#endif
#ifndef PublishDir
  #define PublishDir "..\publish"
#endif
#define MyAppPublisher "FastExplorer contributors"
#define MyAppURL "https://github.com/exusxt/FastExplorer"
#define MyAppExeName "FastExplorer.exe"

[Setup]
AppId={{8F2C6A51-4B7E-4E19-9C3D-5A0F21B7E6D4}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppURL}/issues
AppUpdatesURL={#MyAppURL}/releases
VersionInfoVersion={#MyAppNumeric}
VersionInfoProductTextVersion={#MyAppVersion}
; Per-user install: writable by the updater, no UAC prompt.
DefaultDirName={localappdata}\Programs\{#MyAppName}
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
OutputDir=..
OutputBaseFilename=FastExplorer-Setup-{#MyAppVersion}
SetupIconFile=..\src\FastExplorer.App\Assets\app.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
UninstallDisplayName={#MyAppName}
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
CloseApplications=yes
SetupLogging=yes
ShowLanguageDialog=no

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#MyAppName}}"; Flags: nowait postinstall skipifsilent
