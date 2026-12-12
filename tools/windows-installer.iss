; Inno Setup script for the Windows desktop build. CI (.github/workflows/build.yml) compiles it
; after `dotnet publish` and ships openipc-viewer-setup-x64.exe next to the portable zip.
;
; Local build (Inno Setup 6, https://jrsoftware.org/isinfo.php):
;   dotnet publish src/OpenIPC.Viewer.Desktop/OpenIPC.Viewer.Desktop.csproj -c Release -r win-x64 ^
;     --self-contained true /p:PublishSingleFile=true /p:IncludeNativeLibrariesForSelfExtract=true ^
;     -p:IncludeMobileTargets=false -o publish/win-x64
;   iscc /DAppVersion=0.1.9 /DSourceDir=..\publish\win-x64 /DOutputDir=.. tools\windows-installer.iss
;
; Installs per user only (no UAC prompt). The app registers its streq:// handler and toast identity
; in HKCU at startup, so an all-users install would leave other accounts pointing at a deleted exe
; after uninstall; add that mode only with an installer-owned machine-wide registration. Settings,
; recordings and logs live in the user's AppData and are left alone on uninstall.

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
; Close a running viewer before replacing its files; the "Launch" box on the last page starts it again.
CloseApplications=yes
RestartApplications=no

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

[Code]
// The app registers the streq:// handler itself at startup, as "<exe>" "%1" (UrlSchemeRegistration.cs),
// and the last copy to start owns it, which may be a portable one. Remove it only while it still
// points at this install's exe. The toast identity (HKCU\Software\Classes\AppUserModelId\OpenIPC.Viewer)
// is shared by every copy and holds only a name and icon, so it stays.
const
  StreqKey = 'Software\Classes\streq';

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Command: String;
begin
  if CurUninstallStep <> usUninstall then Exit;
  if not RegQueryStringValue(HKCU, StreqKey + '\shell\open\command', '', Command) then Exit;
  if CompareText(Command, '"' + ExpandConstant('{app}\{#AppExe}') + '" "%1"') = 0 then
    RegDeleteKeyIncludingSubkeys(HKCU, StreqKey);
end;
