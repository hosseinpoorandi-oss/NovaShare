; Inno Setup script — compiled by the GitHub Actions workflow (or locally: iscc installer\NovaShare.iss)
#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif

[Setup]
AppId={{7C1F5E0A-4B3D-4E8A-9A55-2D6B0E7A1C42}
AppName=NovaShare
AppVersion={#AppVersion}
AppPublisher=Seoirani
AppPublisherURL=https://seoirani.ir
DefaultDirName={autopf}\NovaShare
DefaultGroupName=NovaShare
OutputDir=Output
OutputBaseFilename=NovaShare-Setup-{#AppVersion}
SetupIconFile=..\src\NovaShare.App\Assets\app.ico
UninstallDisplayIcon={app}\NovaShare.exe
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=admin
CloseApplications=yes

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut"; Flags: unchecked

[Files]
Source: "..\publish\NovaShare.exe"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{group}\NovaShare"; Filename: "{app}\NovaShare.exe"
Name: "{autodesktop}\NovaShare"; Filename: "{app}\NovaShare.exe"; Tasks: desktopicon

[Run]
; Allow LAN discovery (UDP 45454) and transfers (TCP 45455) through Windows Firewall
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall add rule name=""NovaShare"" dir=in action=allow program=""{app}\NovaShare.exe"" enable=yes profile=private,public"; Flags: runhidden
Filename: "{app}\NovaShare.exe"; Description: "Launch NovaShare"; Flags: nowait postinstall skipifsilent

[UninstallRun]
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=""NovaShare"""; Flags: runhidden
