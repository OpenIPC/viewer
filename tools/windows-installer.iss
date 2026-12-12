; Inno Setup script for the Windows desktop build. CI (.github/workflows/build.yml) compiles it
; after `dotnet publish` and ships openipc-viewer-setup-x64.exe next to the portable zip.
;
; Local build (Inno Setup 6, https://jrsoftware.org/isinfo.php):
;   dotnet publish src/OpenIPC.Viewer.Desktop/OpenIPC.Viewer.Desktop.csproj -c Release -r win-x64 ^
;     --self-contained true /p:PublishSingleFile=true /p:IncludeNativeLibrariesForSelfExtract=true ^
;     -p:IncludeMobileTargets=false -o publish/win-x64
;   iscc /DAppVersion=0.1.9 /DSourceDir=..\publish\win-x64 /DOutputDir=.. tools\windows-installer.iss
;
; Installs per user by default (no UAC prompt, like the HKCU registrations the app makes itself);
; the first page lets an admin pick "all users" instead. Settings, recordings and logs live in the
; user's AppData and are left alone on uninstall.

#ifndef AppVersion
  #define AppVersion "0.0.0"
#endif
#ifndef SourceDir
  #define SourceDir "..\publish\win-x64"
#endif
#ifndef OutputDir
  #define OutputDir ".."
#endif

#define AppName "OpenIPC Viewer"
#define AppExe  "OpenIPC.Viewer.Desktop.exe"

[Setup]
; Never change AppId: it is how Windows recognises an upgrade of an existing install.
AppId={{09F17714-EABF-42E8-8349-A73ECE22E5C2}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher=OpenIPC
AppPublisherURL=https://github.com/OpenIPC/viewer
AppSupportURL=https://github.com/OpenIPC/viewer/issues
AppUpdatesURL=https://github.com/OpenIPC/viewer/releases
DefaultDirName={autopf}\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir={#OutputDir}
OutputBaseFilename=openipc-viewer-setup-x64
SetupIconFile=..\src\OpenIPC.Viewer.Desktop\openipc.ico
UninstallDisplayIcon={app}\{#AppExe}
UninstallDisplayName={#AppName}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
; Close a running viewer before replacing its files, and start it again afterwards.
CloseApplications=yes
RestartApplications=no
; The HKCU cleanup entries below are deliberate in an all-users install too.
UsedUserAreasWarning=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#AppExe}"; Description: "{cm:LaunchProgram,{#AppName}}"; Flags: nowait postinstall skipifsilent

[Registry]
; The app registers these itself at startup (streq:// links, toast name + icon). Drop them on
; uninstall so they don't point at a deleted exe.
Root: HKCU; Subkey: "Software\Classes\streq"; Flags: uninsdeletekey dontcreatekey
Root: HKCU; Subkey: "Software\Classes\AppUserModelId\OpenIPC.Viewer"; Flags: uninsdeletekey dontcreatekey
