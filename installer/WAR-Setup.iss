; Win-Android Runtime (WAR) — Inno Setup 6 Installer Script
; Produces dist\WAR-Setup.exe
;
; IMPORTANT:
; - If ..\dist\WAR\Android.engine is present, it embeds Tinydroid (PolyForm Noncommercial
;   License 1.0.0: free for noncommercial/personal use with notices intact; commercial use
;   or commercial redistribution requires a paid license from fadla@biome.id).
; - Does NOT silently download external runtimes.
; - Registers .apk/.xapk/.apks/.apkm associations ONLY with explicit user consent (unchecked or optional task).
; - Installs per-user under %LOCALAPPDATA%\Programs\WAR by default (no admin required).

#define AppName "Win-Android Runtime (WAR)"
#define AppShortName "WAR"
#define AppVersion "1.0.4"
#define AppPublisher "Paras Tech Industries"
#define AppURL "https://github.com/PythonDevParas/Windows-Android-Runtime"
#define AppExeName "WAR.exe"

[Setup]
AppId={{8F6A9A70-9B4B-4F31-9B14-6E2E5C3E1A01}
AppName={#AppName}
AppVersion={#AppVersion}
AppPublisher={#AppPublisher}
AppPublisherURL={#AppURL}
AppSupportURL={#AppURL}
DefaultDirName={localappdata}\Programs\{#AppShortName}
DefaultGroupName={#AppName}
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir=..\dist
OutputBaseFilename=WAR 1.0.4 installer
VersionInfoProductName=WAR 1.0.4 installer
VersionInfoDescription=WAR 1.0.4 installer
Compression=lzma2/normal
SolidCompression=yes
WizardStyle=modern
DisableProgramGroupPage=yes
LicenseFile=..\LICENSE
SetupIconFile=..\icon\installer-app.ico
UninstallDisplayIcon={app}\{#AppExeName}
ChangesAssociations=yes

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "register_openwith"; Description: "Register WAR in the 'Open with' menu for .apk, .xapk, .apks, and .apkm files"; Flags: checkedonce
Name: "set_default_apk"; Description: "Set WAR as the default handler for .apk, .xapk, .apks, and .apkm files (requires consent)"; Flags: unchecked
Name: "aurora_shortcut"; Description: "Create Start Menu launcher for Aurora Store (optional official Android app store)"; Flags: checkedonce

[Files]
Source: "..\dist\WAR\*"; DestDir: "{app}"; Excludes: "runtime\*,storage\*,Android.engine\storage\*"; Flags: ignoreversion recursesubdirs createallsubdirs

[Dirs]
Name: "{app}\Android.engine\storage"; Permissions: users-modify

[Icons]
Name: "{autoprograms}\WAR Apps\Aurora Store"; Filename: "{app}\store.exe"; WorkingDir: "{app}"; IconFilename: "{app}\store.exe"; Comment: "Open official Aurora Store inside WAR"; Tasks: aurora_shortcut
Name: "{autoprograms}\WAR Apps\WAR App Uninstaller"; Filename: "{app}\WAR-Uninstaller.exe"; WorkingDir: "{app}"; IconFilename: "{app}\WAR-Uninstaller.exe"; Comment: "View and uninstall Android apps installed via WAR"
Name: "{autoprograms}\WAR Apps\WAR Updater"; Filename: "{app}\WAR updater.exe"; WorkingDir: "{app}"; IconFilename: "{app}\WAR updater.exe"; Comment: "Check for and install WAR updates (preserves installed apps)"
Name: "{autoprograms}\WAR Apps\WAR FPS Booster"; Filename: "{app}\WAR FPS Booster.exe"; WorkingDir: "{app}"; IconFilename: "{app}\WAR FPS Booster.exe"; Comment: "Diagnose frame bottlenecks and apply legitimate WAR FPS optimizations"

[Run]
Filename: "{app}\{#AppExeName}"; Parameters: "--register"; Tasks: register_openwith and not set_default_apk; Flags: runhidden waituntilterminated
Filename: "{app}\{#AppExeName}"; Parameters: "--register --default --consent"; Tasks: set_default_apk; Flags: runhidden waituntilterminated

[UninstallRun]
Filename: "{app}\{#AppExeName}"; Parameters: "--unregister"; Flags: runhidden waituntilterminated; RunOnceId: "WARUnregisterApk"

[Code]
procedure CurStepChanged(CurStep: TSetupStep);
var
  EmbeddedDir: String;
  ExternalDir: String;
  HasEmbedded: Boolean;
begin
  if CurStep = ssPostInstall then
  begin
    EmbeddedDir := ExpandConstant('{app}\Android.engine');
    ExternalDir := ExpandConstant('{localappdata}\WAR\runtime\tinydroid');
    HasEmbedded := FileExists(EmbeddedDir + '\tinydroid.exe') and DirExists(EmbeddedDir + '\image\system');
    if (not HasEmbedded) and (not DirExists(ExternalDir + '\image\system')) then
    begin
      MsgBox(
        'WAR has been installed with portable .NET 8' +
        ' (no separate .NET installation required).' + #13#10 + #13#10 +
        'NOTE: Embedded Android.engine\tinydroid.exe (and image\system) was not found.' + #13#10 +
        'To install the external Tinydroid runtime after reviewing its license, run:' + #13#10 +
        ExpandConstant('{app}\scripts\install_runtime.ps1'),
        mbInformation, MB_OK);
    end;
  end;
end;
