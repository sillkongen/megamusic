#define AppName    "MegaMusic"
#define AppVersion "0.1.7"
#define AppPublisher "Oskar Agustsson"
#define AppURL     "https://github.com/sillkongen/megamusic"
#define ExeSrc     "..\bin\Release\net10.0-windows\win-x64\publish\MegaMusic.exe"

[Setup]
AppId={{A1B2C3D4-E5F6-7890-ABCD-EF1234567890}
AppName={#AppName}
AppVersion={#AppVersion}
AppPublisher={#AppPublisher}
AppPublisherURL={#AppURL}
AppSupportURL={#AppURL}/issues
AppUpdatesURL={#AppURL}/releases
DefaultDirName={localappdata}\Programs\{#AppName}
DefaultGroupName={#AppName}
LicenseFile=..\LICENSE
OutputDir=..\dist
OutputBaseFilename=MegaMusic-{#AppVersion}-win-x64-setup
SetupIconFile=..\files\MegaMusic.ico
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
UninstallDisplayIcon={app}\MegaMusic.exe
UninstallDisplayName={#AppName}
VersionInfoVersion={#AppVersion}
VersionInfoCompany={#AppPublisher}
VersionInfoDescription={#AppName} Installer

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "Create a &desktop shortcut"; GroupDescription: "Additional icons:"; Flags: unchecked

[Files]
Source: "{#ExeSrc}";   DestDir: "{app}"; Flags: ignoreversion
Source: "..\LICENSE";  DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{group}\{#AppName}";           Filename: "{app}\MegaMusic.exe"
Name: "{group}\Uninstall {#AppName}"; Filename: "{uninstallexe}"
Name: "{userdesktop}\{#AppName}";     Filename: "{app}\MegaMusic.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\MegaMusic.exe"; Description: "Launch {#AppName}"; Flags: nowait postinstall skipifsilent
