; YtbDownloader installer (Inno Setup 6)
;
; Build (from the repository root, after `dotnet publish`):
;   ISCC.exe /DAppVersion=0.3.2 installer\YtbDownloader.iss
;
; The installer sources are read from the staging folder defined by
; StageDir (default: ..\dist\stage, relative to this script). The folder
; must contain: YtbDownloader.exe, start-tray.bat, config.example.toml,
; README.md. CI passes StageDir pointing at the zip staging folder.
;
; Design decisions:
; - Per-user install into {localappdata}\Programs\YtbDownloader.
;   Program Files is NOT used because config.toml must sit next to the
;   exe and stay writable by the user.
; - config.toml is created from config.example.toml on first install
;   only, and is never overwritten or uninstalled.
; - yt-dlp / ffmpeg are NOT bundled (same as the portable zip).

#define MyAppName "YtbDownloader"
#define MyAppPublisher "OArikui"
#define MyAppExeName "YtbDownloader.exe"

#ifndef AppVersion
  #define AppVersion "0.3.2"
#endif

#ifndef StageDir
  #define StageDir "..\dist\stage"
#endif

; Numeric file version for VersionInfoVersion (x.y.z). AppVersion may
; carry a prerelease suffix (e.g. 0.3.2-beta.1), which is invalid there,
; so CI passes FileVersion separately with the suffix stripped.
#ifndef FileVersion
  #define FileVersion AppVersion
#endif

[Setup]
AppId={{B7C92D6E-8F41-4A3B-9D25-6E10A2F73C81}
AppName={#MyAppName}
AppVersion={#AppVersion}
VersionInfoVersion={#FileVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={localappdata}\Programs\{#MyAppName}
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64
ArchitecturesInstallIn64BitMode=x64
Uninstallable=yes
UninstallDisplayName={#MyAppName}
UninstallDisplayIcon={app}\{#MyAppExeName}
WizardStyle=modern
Compression=lzma2
SolidCompression=yes
OutputDir=..\dist
OutputBaseFilename=YtbDownloader-v{#AppVersion}-win-x64-Setup
SetupIconFile=..\src\YtbDownloader\favicon.ico

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"
Name: "japanese"; MessagesFile: "compiler:Languages\Japanese.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked
Name: "startup"; Description: "Start YtbDownloader in the tray when Windows starts"; GroupDescription: "Startup:"; Flags: unchecked

[Files]
Source: "{#StageDir}\YtbDownloader.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#StageDir}\start-tray.bat"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#StageDir}\config.example.toml"; DestDir: "{app}"; Flags: ignoreversion
; Create the real config only if none exists yet; never uninstall it.
Source: "{#StageDir}\config.example.toml"; DestDir: "{app}"; DestName: "config.toml"; Flags: onlyifdoesntexist uninsneveruninstall
Source: "{#StageDir}\README.md"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Parameters: "--tray"; WorkingDir: "{app}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Parameters: "--tray"; WorkingDir: "{app}"; Tasks: desktopicon

[Registry]
; Optional logon autostart for the current user (no admin rights needed).
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "{#MyAppName}"; ValueData: """{app}\{#MyAppExeName}"" --tray"; Flags: uninsdeletevalue; Tasks: startup

[Run]
Filename: "{app}\{#MyAppExeName}"; Parameters: "--tray"; Description: "Launch YtbDownloader"; Flags: nowait postinstall skipifsilent unchecked

[Code]
procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
  begin
    { If the startup task is not selected (e.g. unchecked during an
      upgrade), remove any previously registered autostart entry. }
    if not WizardIsTaskSelected('startup') then
    begin
      RegDeleteValue(HKEY_CURRENT_USER,
        'Software\Microsoft\Windows\CurrentVersion\Run', 'YtbDownloader');
    end;
  end;
end;
