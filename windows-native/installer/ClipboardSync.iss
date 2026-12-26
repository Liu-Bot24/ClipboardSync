; Per-user installer for the native Windows client. Built by package.ps1.
#ifndef AppVersion
  #error AppVersion must be defined
#endif
#ifndef PayloadDir
  #error PayloadDir must point to the folder holding ClipboardSync.exe
#endif
#ifndef OutputDirPath
  #error OutputDirPath must be defined
#endif
#ifndef SetupIcon
  #error SetupIcon must point to a multi-size .ico
#endif
#define AppMutex "Local\ClipboardSync.Native.SingleInstance"

[Setup]
AppId={{9071161B-27FA-4F49-B9C9-C4DD23805C42}
AppName=ClipboardSync
AppVersion={#AppVersion}
VersionInfoVersion={#AppVersion}.0
VersionInfoProductVersion={#AppVersion}.0
VersionInfoProductTextVersion={#AppVersion}
AppVerName=ClipboardSync {#AppVersion}
AppPublisher=ClipboardSync
AppPublisherURL=https://github.com/Liu-Bot24/ClipboardSync
AppSupportURL=https://github.com/Liu-Bot24/ClipboardSync/issues
DefaultDirName={localappdata}\Programs\ClipboardSync-Native
DisableDirPage=yes
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.18362
WizardStyle=modern
SetupIconFile={#SetupIcon}
UninstallDisplayIcon={app}\ClipboardSync.exe
UninstallDisplayName=ClipboardSync
CloseApplications=no
RestartApplications=no
OutputDir={#OutputDirPath}
OutputBaseFilename=ClipboardSync-windows-x64-setup
Compression=lzma2/max
SolidCompression=yes
LicenseFile=..\..\LICENSE
ShowLanguageDialog=auto

[Languages]
Name: "chinesesimplified"; MessagesFile: "ChineseSimplified.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[CustomMessages]
chinesesimplified.QuitFirst=ClipboardSync 正在运行。请在托盘菜单里选择“退出”，然后再继续。
english.QuitFirst=ClipboardSync is running. Choose Quit from its tray menu, then continue.
chinesesimplified.LaunchApp=打开 ClipboardSync
english.LaunchApp=Open ClipboardSync

[Files]
Source: "{#PayloadDir}\ClipboardSync.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#PayloadDir}\LICENSE.txt"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{userprograms}\ClipboardSync"; Filename: "{app}\ClipboardSync.exe"; WorkingDir: "{app}"

[Registry]
; The app writes its own startup entry; remove it when the app is uninstalled.
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueName: "ClipboardSync"; ValueType: none; Flags: uninsdeletevalue dontcreatekey

[Run]
Filename: "{app}\ClipboardSync.exe"; Description: "{cm:LaunchApp}"; Flags: nowait postinstall skipifsilent

[Code]
function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := '';
  if CheckForMutexes('{#AppMutex}') then
    Result := CustomMessage('QuitFirst');
end;

function InitializeUninstall(): Boolean;
begin
  Result := True;
  while CheckForMutexes('{#AppMutex}') do
  begin
    if MsgBox(CustomMessage('QuitFirst'), mbInformation, MB_OKCANCEL) = IDCANCEL then
    begin
      Result := False;
      exit;
    end;
  end;
end;
