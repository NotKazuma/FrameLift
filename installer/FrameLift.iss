; FrameLift installer. Built by publish.ps1, which passes the version:  ISCC /DAppVersion=0.3.0 FrameLift.iss
; In-app updates run this same file with:  /SILENT /NORESTART /UPDATE

#ifndef AppVersion
  #error Pass the version with /DAppVersion=x.y.z
#endif

[Setup]
AppId={{6B0B8E0C-5B0F-4C0B-9C55-3E0E3C6D7A41}
AppName=FrameLift
AppVersion={#AppVersion}
AppVerName=FrameLift {#AppVersion}
AppPublisher=NotKazuma
AppPublisherURL=https://github.com/NotKazuma/FrameLift
AppSupportURL=https://github.com/NotKazuma/FrameLift/issues
AppUpdatesURL=https://github.com/NotKazuma/FrameLift/releases
VersionInfoVersion={#AppVersion}
; The folder is fixed on purpose. FrameLift can start as administrator at sign-in, so its exe has to live where
; ordinary programs cannot replace it.
DefaultDirName={autopf}\FrameLift
DisableDirPage=yes
DisableProgramGroupPage=yes
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
LicenseFile=..\LICENSE
SetupIconFile=..\src\FrameLift\app.ico
UninstallDisplayIcon={app}\FrameLift.exe
UninstallDisplayName=FrameLift
WizardStyle=modern dark
OutputDir=..\dist
OutputBaseFilename=FrameLift-Setup-{#AppVersion}
; The exe is already compressed, so a stronger setting only costs time.
Compression=lzma2/fast
; This script does its own waiting (WaitUntilClosed): Restart Manager would kill the watchdog in the middle of an undo.
CloseApplications=no

[Tasks]
Name: "desktopicon"; Description: "Create a &desktop shortcut"; Flags: unchecked
Name: "autostart"; Description: "&Start FrameLift in the tray when I sign in (so automatic Game Boost always works)"; Check: not IsUpdate

[Files]
Source: "..\dist\FrameLift.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\LICENSE"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\THIRD-PARTY-NOTICES.md"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\FrameLift"; Filename: "{app}\FrameLift.exe"; Comment: "Faster games, safely"
Name: "{autodesktop}\FrameLift"; Filename: "{app}\FrameLift.exe"; Tasks: desktopicon

[Run]
; runascurrentuser: Setup is already elevated, and FrameLift cannot start without administrator rights.
Filename: "{app}\FrameLift.exe"; Parameters: "--autostart-on"; Tasks: autostart; Flags: runascurrentuser runhidden waituntilterminated; StatusMsg: "Setting up start at sign-in..."
Filename: "{app}\FrameLift.exe"; Description: "Open FrameLift"; Flags: runascurrentuser nowait postinstall skipifsilent
Filename: "{app}\FrameLift.exe"; Flags: runascurrentuser nowait; Check: IsUpdate

[UninstallRun]
Filename: "{app}\FrameLift.exe"; Parameters: "--autostart-off"; Flags: runhidden waituntilterminated; RunOnceId: "AutostartOff"

[UninstallDelete]
Type: filesandordirs; Name: "{app}\Updates"

[Code]
const
  { Same names as in App.xaml.cs. }
  MainMutex = 'FrameLift.SingleInstance';
  WatchdogMutex = 'FrameLift.Watchdog';

function IsUpdate: Boolean;
var
  I: Integer;
begin
  Result := False;
  for I := 1 to ParamCount do
    if CompareText(ParamStr(I), '/UPDATE') = 0 then
      Result := True;
end;

function StillRunning: Boolean;
begin
  Result := CheckForMutexes(MainMutex + ',' + WatchdogMutex);
end;

{ Asks an installed copy to quit, then gives it and its watchdog time to undo Game Boost. }
function WaitUntilClosed(Exe: String): Boolean;
var
  Tries, Code: Integer;
begin
  if CheckForMutexes(MainMutex) and not IsUpdate and FileExists(Exe) then
    Exec(Exe, '--quit', '', SW_HIDE, ewWaitUntilTerminated, Code);
  Tries := 0;
  { An update always waits: the old copy is on its way out. Otherwise only wait when there was a copy that could be asked. }
  while StillRunning and (Tries < 60) and (IsUpdate or FileExists(Exe)) do
  begin
    Sleep(500);
    Tries := Tries + 1;
  end;
  Result := not StillRunning;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Exe: String;
begin
  Result := '';
  Exe := ExpandConstant('{app}\FrameLift.exe');
  while not WaitUntilClosed(Exe) do
    if SuppressibleMsgBox('FrameLift is still running. Right-click its icon next to the clock, choose Quit, then press Retry.',
         mbError, MB_RETRYCANCEL, IDCANCEL) <> IDRETRY then
    begin
      Result := 'FrameLift is still running, so nothing was changed.';
      Exit;
    end;
end;

function InitializeUninstall: Boolean;
var
  Exe: String;
begin
  Exe := ExpandConstant('{app}\FrameLift.exe');
  Result := True;
  while not WaitUntilClosed(Exe) do
    if SuppressibleMsgBox('FrameLift is still running. Right-click its icon next to the clock, choose Quit, then press Retry.',
         mbError, MB_RETRYCANCEL, IDCANCEL) <> IDRETRY then
    begin
      Result := False;
      Exit;
    end;
end;

procedure CurUninstallStepChanged(Step: TUninstallStep);
var
  Code: Integer;
begin
  if Step <> usUninstall then Exit;
  { A silent uninstall leaves them alone: undoing changes nobody asked about would be a surprise. }
  if SuppressibleMsgBox('Also undo the Windows and game changes you made with FrameLift?' + #13#10#13#10 +
       'Yes puts every one of them back as it was. No keeps them; installing FrameLift again lets you undo them later.',
       mbConfirmation, MB_YESNO, IDNO) = IDYES then
    if not Exec(ExpandConstant('{app}\FrameLift.exe'), '--undo-all', '', SW_HIDE, ewWaitUntilTerminated, Code) or (Code <> 0) then
      MsgBox('Some changes could not be put back. The app or game they belonged to may be gone.', mbInformation, MB_OK);
end;
