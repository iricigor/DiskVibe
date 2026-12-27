#if Ver < EncodeVer(6,7,4)
  #error Inno Setup 6.7.4 or later is required
#endif

#ifndef AppVersion
  #error AppVersion must be supplied by the release pipeline.
#endif

[Setup]
AppId={{69E4B157-F981-4E78-B449-F2BB3A0120DD}
AppName=DiskVibe
AppVersion={#AppVersion}
AppPublisher=iricigor
AppPublisherURL=https://github.com/iricigor/DiskVibe
DefaultDirName={localappdata}\Programs\DiskVibe
DefaultGroupName=DiskVibe
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir=..\artifacts\release
OutputBaseFilename=DiskVibe-Setup-win-x64
SetupIconFile=..\src\DiskVibe\Assets\DiskVibe.ico
UninstallDisplayIcon={app}\DiskVibe.exe
Compression=lzma2
SolidCompression=yes
WizardStyle=modern dynamic
CloseApplications=yes

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut"; Flags: unchecked

[Files]
Source: "..\artifacts\DiskVibe\DiskVibe.exe"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{group}\DiskVibe"; Filename: "{app}\DiskVibe.exe"
Name: "{autodesktop}\DiskVibe"; Filename: "{app}\DiskVibe.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\DiskVibe.exe"; Description: "Launch DiskVibe"; Flags: nowait postinstall skipifsilent
