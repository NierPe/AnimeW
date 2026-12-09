[Setup]
AppId={{8E7E9C4B-5A2F-4D3E-9B1A-2C6F8E4A9D10}
AppName=AnimeW
#ifndef MyAppVersion
#define MyAppVersion "2.7"
#endif
AppVersion={#MyAppVersion}
AppPublisher=NierPe
DefaultDirName={autopf32}\AnimeW
DefaultGroupName=AnimeW
AllowNoIcons=yes
OutputDir=installer
OutputBaseFilename=AnimeW-Setup
SetupIconFile=AnimeW.ico
UninstallDisplayIcon={app}\AnimeW.exe
Compression=lzma2/ultra64
SolidCompression=yes
LZMAUseSeparateProcess=yes
WizardStyle=modern
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible

[Languages]
Name: "spanish"; MessagesFile: "compiler:Languages\Spanish.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"

[Files]
Source: "publish-sc\*"; DestDir: "{app}"; Excludes: "libvlc\win-x86\*,libvlc\win-arm64\*,libvlc\win-x64\plugins\access_output\*,libvlc\win-x64\plugins\stream_out\*,libvlc\win-x64\plugins\visualization\*,libvlc\win-x64\plugins\mux\*,libvlc\win-x64\plugins\lua\*,*.pdb,Microsoft.Web.WebView2.*.xml"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\AnimeW"; Filename: "{app}\AnimeW.exe"
Name: "{group}\Desinstalar AnimeW"; Filename: "{uninstallexe}"
Name: "{autodesktop}\AnimeW"; Filename: "{app}\AnimeW.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\AnimeW.exe"; Description: "{cm:LaunchProgram,AnimeW}"; Flags: nowait postinstall skipifsilent
