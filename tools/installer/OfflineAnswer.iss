#ifndef MyAppName
  #define MyAppName "OfflineAnswer"
#endif
#ifndef MyAppVersion
  #define MyAppVersion "1.1.0"
#endif
#ifndef SourceDir
  #define SourceDir "..\..\dist\stage"
#endif
#ifndef OutputDir
  #define OutputDir "..\..\dist"
#endif
#ifndef AppIconPath
  #define AppIconPath "..\..\src\AppLogo.ico"
#endif

[Setup]
AppId={{9D5B2A1E-7F4C-4B8D-9E2A-3C6F8A1D5E4B}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} v{#MyAppVersion}
AppPublisher=OfflineAnswer
AppPublisherURL=https://github.com/Cyan-7/OfflineAnswer
DefaultDirName={autopf}\{#MyAppName}
PrivilegesRequired=lowest
UsePreviousAppDir=yes
DisableProgramGroupPage=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir={#OutputDir}
OutputBaseFilename=OfflineAnswer-Setup-v{#MyAppVersion}-win-x64
SetupIconFile={#AppIconPath}
UninstallDisplayIcon={app}\OfflineAnswer.exe
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
CloseApplicationsFilter=*.exe,*.dll
RestartApplications=no

[Languages]
#if FileExists(AddBackslash(CompilerPath) + "Languages\ChineseSimplified.isl")
Name: "chinesesimplified"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"
#elif FileExists(AddBackslash(CompilerPath) + "Languages\Unofficial\ChineseSimplified.isl")
Name: "chinesesimplified"; MessagesFile: "compiler:Languages\Unofficial\ChineseSimplified.isl"
#else
Name: "english"; MessagesFile: "compiler:Default.isl"
#endif

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"

[Dirs]
Name: "{app}\library"
Name: "{app}\.offlineanswer\model"

[Files]
Source: "{#SourceDir}\OfflineAnswer.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#SourceDir}\config.json"; DestDir: "{app}"; Flags: onlyifdoesntexist
Source: "{#SourceDir}\.offlineanswer\*"; DestDir: "{app}\.offlineanswer"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#MyAppName}"; Filename: "{app}\OfflineAnswer.exe"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\OfflineAnswer.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\OfflineAnswer.exe"; Description: "{cm:LaunchProgram,{#StringChange(MyAppName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent
