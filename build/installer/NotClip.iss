; Inno Setup script for NotClip.
;
; Compiled by build/build-windows.ps1, which supplies AppVersion, SourceDir and OutputDir on the
; command line. The three #ifndef blocks below only exist so the script can also be opened in the
; Inno Setup IDE without those definitions.
;
; THE UNINSTALLER MUST NOT DELETE %APPDATA%\NotClip. That folder holds the user's bookmarks, which
; they chose to keep. There is deliberately no [UninstallDelete] section.

#define AppName "NotClip"
#define AppExe  "NotClip.exe"

#ifndef AppVersion
  #define AppVersion "1.1.0"
#endif

#ifndef SourceDir
  #define SourceDir "..\..\artifacts\win-x64"
#endif

#ifndef OutputDir
  #define OutputDir "..\..\artifacts"
#endif

[Setup]
AppId={{E039C6B7-D541-4CF8-BF85-24CC360B61B4}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher=NotClip
DefaultDirName={autopf}\NotClip
DefaultGroupName={#AppName}
UninstallDisplayName={#AppName}
UninstallDisplayIcon={app}\{#AppExe}
OutputDir={#OutputDir}
OutputBaseFilename=NotClip-{#AppVersion}-setup
Compression=lzma2/max
SolidCompression=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
; Per-user only: the autostart entry goes in HKCU, which must be the signed-in user's, not an elevating admin's.
PrivilegesRequired=lowest
WizardStyle=modern
LicenseFile=LICENSE.txt
DisableProgramGroupPage=yes
; NotClip is a tray app and is usually running. The single-instance mutex (AppConstants) lets setup
; and the uninstaller ask the user to close it instead of failing to replace a locked exe.
AppMutex=NotClip.SingleInstance
CloseApplications=yes

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{#AppName}";        Filename: "{app}\{#AppExe}"
Name: "{autodesktop}\{#AppName}";  Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut"; GroupDescription: "Additional shortcuts:"; Flags: unchecked
Name: "autostart";   Description: "Start NotClip when I sign in"; GroupDescription: "Startup:"

[Registry]
; Per-user Run entry. Ctrl+V only behaves the NotClip way while NotClip is running, so starting it
; at sign-in is what most people want; it is a task so it can be declined.
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "{#AppName}"; ValueData: """{app}\{#AppExe}"""; Flags: uninsdeletevalue; Tasks: autostart

[Run]
Filename: "{app}\{#AppExe}"; Description: "Launch {#AppName}"; Flags: nowait postinstall skipifsilent

[Code]
procedure CurStepChanged(CurStep: TSetupStep);
begin
  // Unticking the task on a reinstall or upgrade must remove the entry an earlier install made.
  if (CurStep = ssPostInstall) and not WizardIsTaskSelected('autostart') then
    RegDeleteValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', '{#AppName}');
end;

[Messages]
; Stated in the wizard so that "my bookmarks are still there" is not a surprise either way.
FinishedLabel=Setup has installed {#AppName} on your computer.%n%nYour settings and bookmarks are stored in %APPDATA%\NotClip and are kept there when you uninstall. Clipboard history is never written to disk.
