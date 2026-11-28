[Setup]
AppId={{8E7E9C4B-5A2F-4D3E-9B1A-2C6F8E4A9D10}
AppName=AnimeW
AppVersion=1.4
AppPublisher=NierPe
DefaultDirName={autopf32}\AnimeW
DefaultGroupName=AnimeW
AllowNoIcons=yes
OutputDir=d:\NierDEV\AnimeW\installer
OutputBaseFilename=AnimeW-Setup
SetupIconFile=d:\NierDEV\AnimeW\AnimeW.ico
UninstallDisplayIcon={app}\AnimeW.exe
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible

[Languages]
Name: "spanish"; MessagesFile: "compiler:Languages\Spanish.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"

[Files]
Source: "d:\NierDEV\AnimeW\publish-sc\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\AnimeW"; Filename: "{app}\AnimeW.exe"
Name: "{group}\Desinstalar AnimeW"; Filename: "{uninstallexe}"
Name: "{autodesktop}\AnimeW"; Filename: "{app}\AnimeW.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\AnimeW.exe"; Description: "{cm:LaunchProgram,AnimeW}"; Flags: nowait postinstall skipifsilent
