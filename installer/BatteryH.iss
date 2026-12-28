#define MyAppName "BatteryH"
#define MyAppVersion "1.2.0"
#define MyAppPublisher "TanNX072906"
#define MyAppURL "https://github.com/TanNX072906/BatteryH"
#define MyAppExeName "BatteryH.exe"

[Setup]
AppId={{8E9A74C1-4B2A-4D1F-9B6A-5E3C8F7D2A10}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppURL}/issues
AppUpdatesURL={#MyAppURL}/releases
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
AllowNoIcons=yes
LicenseFile=..\LICENSE
PrivilegesRequired=lowest
OutputDir=..\dist
OutputBaseFilename=BatteryH-Setup-{#MyAppVersion}
SetupIconFile=..\Assets\app.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
UninstallDisplayName={#MyAppName}
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
CloseApplications=yes
AppMutex=Global\BatteryH_SingleInstance_Mutex

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "Create a &desktop shortcut"; GroupDescription: "Additional shortcuts:"; Flags: unchecked
Name: "startup"; Description: "Start {#MyAppName} automatically with Windows (minimized to Taskbar)"; GroupDescription: "Startup:";

[Files]
Source: "..\publish\win-x64\{#MyAppExeName}"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{group}\Uninstall {#MyAppName}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "{#MyAppName}"; ValueData: """{app}\{#MyAppExeName}"" --minimized"; Flags: uninsdeletevalue; Tasks: startup

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "Launch {#MyAppName}"; Flags: nowait postinstall skipifsilent

[Code]
const
  UninstallSubKey = 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{8E9A74C1-4B2A-4D1F-9B6A-5E3C8F7D2A10}_is1';

function GetExistingUninstallString(out InstalledVersion: String): String;
begin
  Result := '';
  InstalledVersion := '';

  if RegQueryStringValue(HKCU, UninstallSubKey, 'UninstallString', Result) then
  begin
    RegQueryStringValue(HKCU, UninstallSubKey, 'DisplayVersion', InstalledVersion);
    Exit;
  end;

  if RegQueryStringValue(HKLM, UninstallSubKey, 'UninstallString', Result) then
  begin
    RegQueryStringValue(HKLM, UninstallSubKey, 'DisplayVersion', InstalledVersion);
    Exit;
  end;
end;

function UninstallExistingVersion(UninstallCmd: String): Boolean;
var
  ResultCode: Integer;
  ExePath: String;
begin
  Result := True;
  ExePath := RemoveQuotes(UninstallCmd);

  { Ensure any running BatteryH instance is closed cleanly before uninstalling }
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /IM {#MyAppExeName}', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Sleep(400);

  if FileExists(ExePath) then
  begin
    if not Exec(ExePath, '/SILENT /NORESTART /SUPPRESSMSGBOXES', '', SW_HIDE, ewWaitUntilTerminated, ResultCode) then
    begin
      Result := False;
      Exit;
    end;
    Result := (ResultCode = 0);
    Sleep(500);
  end;
end;

function InitializeSetup(): Boolean;
var
  UninstallCmd: String;
  OldVersion: String;
  PromptText: String;
begin
  Result := True;
  UninstallCmd := GetExistingUninstallString(OldVersion);

  if UninstallCmd <> '' then
  begin
    if OldVersion = '' then OldVersion := 'previous';
    PromptText :=
      'BatteryH version ' + OldVersion + ' is already installed on this computer.' + #13#10 + #13#10 +
      'Setup will uninstall the existing version before installing version {#MyAppVersion} ' +
      '(your saved device preferences in AppData will be preserved).' + #13#10 + #13#10 +
      'Do you want to continue?';

    if WizardSilent or (MsgBox(PromptText, mbConfirmation, MB_YESNO) = IDYES) then
    begin
      if not UninstallExistingVersion(UninstallCmd) then
      begin
        if not WizardSilent then
          MsgBox('Failed to uninstall the previous version of BatteryH. Please uninstall it manually from Windows Settings and try again.', mbError, MB_OK);
        Result := False;
      end;
    end
    else
    begin
      Result := False;
    end;
  end;
end;
