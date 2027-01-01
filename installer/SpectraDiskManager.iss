; SpectraDiskManager Inno Setup Script
; Production installer packaging for Windows 10 & 11 (x64)
; Biohazard Corp / Creator-NL

#ifndef MyAppVersion
  #define MyAppVersion "1.0.0"
#endif

#ifndef MyAppReleaseTag
  #define MyAppReleaseTag "1.0.0-beta.1"
#endif

#define MyAppName "SpectraDiskManager"
#define MyAppPublisher "Biohazard Corp / Creator-NL"
#define MyAppURL "https://github.com/Creator-NL/SpectraDiskManager"
#define MyAppExeName "SpectraDiskManager.exe"

[Setup]
AppId={{D47A9E2B-8C41-4F3A-9B62-7E51C0D4A819}
AppName={#MyAppName}
AppVersion={#MyAppReleaseTag}
AppVerName={#MyAppName} v{#MyAppReleaseTag} (Public Beta)
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppURL}/issues
AppUpdatesURL={#MyAppURL}/releases
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
LicenseFile=..\LICENSE
OutputDir=output
OutputBaseFilename={#MyAppName}-v{#MyAppReleaseTag}-Setup
Compression=lzma2/ultra64
SolidCompression=yes
ArchitecturesInstallIn64BitMode=x64compatible
ArchitecturesAllowed=x64compatible
MinVersion=10.0.17763
PrivilegesRequired=admin
WizardStyle=modern
UsedUserAreasWarning=no
CloseApplications=force
RestartApplications=no
UninstallDisplayName={#MyAppName}
UninstallDisplayIcon={app}\{#MyAppExeName}
SetupIconFile=app.ico
VersionInfoVersion={#MyAppVersion}.0
VersionInfoCompany={#MyAppPublisher}
VersionInfoDescription={#MyAppName} Setup
VersionInfoProductName={#MyAppName}

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
; Published self-contained win-x64 application files
Source: "..\publish\app\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
; Documentation & license
Source: "..\README.md"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\LICENSE"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\docs\IMPLEMENTATION_PLAN.md"; DestDir: "{app}\docs"; Flags: ignoreversion

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Comment: "Biohazard Corp Forensic Disk, USB Bench & Recovery Workstation"
Name: "{group}\README & Documentation"; Filename: "{app}\README.md"
Name: "{group}\{cm:UninstallProgram,{#MyAppName}}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon; Comment: "Biohazard Corp Forensic Disk, USB Bench & Recovery Workstation"

[Run]
; shellexec is required because SpectraDiskManager.exe requests elevation (requireAdministrator) in its manifest
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#StringChange(MyAppName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent shellexec

[Code]
// Keep user's rescued disk images, rescue .map files, and pre-repair .bak snapshots in Documents untouched on uninstall.
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usPostUninstall then
  begin
    if not UninstallSilent then
    begin
      MsgBox(
        'SpectraDiskManager has been uninstalled.' + #13#10#13#10 +
        'Any rescued disk images (.img), rescue maps (.map), or pre-repair metadata backups (.bak) saved in your Documents\SpectraDiskManager folder were preserved for your safety.',
        mbInformation, MB_OK);
    end;
  end;
end;
