[Setup]
AppName=DiskWatch
AppVersion=1.0.0
AppPublisher=VIBE-PROGRAMMS
DefaultDirName={autopf}\DiskWatch
DefaultGroupName=DiskWatch
OutputDir=Output
OutputBaseFilename=DiskWatch-Setup-v1.0
SetupIconFile=..\Assets\app_icon.ico
Compression=lzma2/ultra64
SolidCompression=yes
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "..\publish\win-x64-installer\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs

[Icons]
Name: "{group}\DiskWatch"; Filename: "{app}\DiskWatch.exe"
Name: "{group}\{cm:UninstallProgram,DiskWatch}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\DiskWatch"; Filename: "{app}\DiskWatch.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\DiskWatch.exe"; Description: "{cm:LaunchProgram,DiskWatch}"; Flags: nowait postinstall skipifsilent
