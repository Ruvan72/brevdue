; Built by: dotnet publish src/iPhoneLink.App -c Release -p:Installer=true
; Installs for the current user only, so it needs no administrator rights.

[Setup]
AppId={{6E0B7A52-3C1D-4E0B-9B57-5D6C1F0A8E34}
AppName=iPhoneLink
AppVersion={#Version}
AppPublisher=Ruvan Fernando
DefaultDirName={userpf}\iPhoneLink
DisableDirPage=yes
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.19041
; The app hides in the tray instead of closing, so it must be forced. Drafts are saved at every keystroke.
CloseApplications=force
RestartApplications=no
OutputBaseFilename=iPhoneLink-{#Version}-setup
SetupIconFile={#Source}\Assets\app.ico
UninstallDisplayIcon={app}\iPhoneLink.exe
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
; In the language Windows uses, without asking. English when Windows uses a language the setup program does not have.
ShowLanguageDialog=no
LanguageDetectionMethod=uilanguage

[Languages]
; The first one is used when none of them matches.
Name: "en"; MessagesFile: "compiler:Default.isl"
Name: "da"; MessagesFile: "compiler:Languages\Danish.isl"

[CustomMessages]
en.AutostartTask=Start iPhoneLink when I sign in to Windows
da.AutostartTask=Start iPhoneLink, når jeg logger på Windows
en.OpenApp=Open iPhoneLink
da.OpenApp=Åbn iPhoneLink
en.DeleteDataQuestion=Do you also want to delete your messages, drafts and contacts from this PC?%n%nChoose No if you want to install iPhoneLink again later. The messages on the iPhone are not touched.
da.DeleteDataQuestion=Vil du også slette dine beskeder, kladder og kontakter fra denne pc?%n%nVælg Nej, hvis du vil installere iPhoneLink igen senere. Beskederne på iPhonen bliver ikke rørt.
; %1 is the folder.
en.DeleteDataFailed=Your messages could not be deleted completely. Delete this folder yourself when the uninstall has finished:%n%n%1
da.DeleteDataFailed=Dine beskeder kunne ikke slettes helt. Slet selv denne mappe, når afinstallationen er færdig:%n%n%1

[Tasks]
; Only asked the first time. After that the choice is made in the app, and an update must not change it.
Name: "autostart"; Description: "{cm:AutostartTask}"; Check: IsFirstInstall

[InstallDelete]
; Program files that a newer version no longer uses. Only known types, so nothing else in the folder is touched.
Type: files; Name: "{app}\*.dll"
Type: files; Name: "{app}\*.winmd"
Type: files; Name: "{app}\*.pri"
Type: files; Name: "{app}\*.json"

[Files]
Source: "{#Source}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{userprograms}\iPhoneLink"; Filename: "{app}\iPhoneLink.exe"

[Registry]
; Same value as in Autostart.cs.
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "iPhoneLink"; ValueData: """{app}\iPhoneLink.exe"" --background"; Tasks: autostart
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run"; ValueType: none; ValueName: "iPhoneLink"; Flags: deletevalue dontcreatekey; Tasks: autostart
; The app may have written the value itself, so it is always removed when uninstalling.
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: none; ValueName: "iPhoneLink"; Flags: uninsdeletevalue dontcreatekey
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run"; ValueType: none; ValueName: "iPhoneLink"; Flags: uninsdeletevalue dontcreatekey

[Run]
Filename: "{app}\iPhoneLink.exe"; Description: "{cm:OpenApp}"; Flags: postinstall nowait skipifsilent
; The app updates itself by running this program silently, see Updater.cs.
Filename: "{app}\iPhoneLink.exe"; Flags: nowait skipifnotsilent; Check: RelaunchIs('window')
Filename: "{app}\iPhoneLink.exe"; Parameters: "--background"; Flags: nowait skipifnotsilent; Check: RelaunchIs('--background')

[Code]
function IsFirstInstall: Boolean;
begin
  Result := not RegKeyExists(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{6E0B7A52-3C1D-4E0B-9B57-5D6C1F0A8E34}_is1');
end;

function RelaunchIs(Value: String): Boolean;
begin
  Result := ExpandConstant('{param:RELAUNCH|}') = Value;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Parameters: String;
  ResultCode: Integer;
begin
  if CurUninstallStep <> usUninstall then Exit;
  Parameters := '--uninstall';
  { Messages are only deleted when the user says so. A silent uninstall keeps them. }
  if not UninstallSilent then
    if MsgBox(CustomMessage('DeleteDataQuestion'), mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
      Parameters := Parameters + ' --delete-data';
  { The app closes itself and cleans up while its files are still there. }
  if not Exec(ExpandConstant('{app}\iPhoneLink.exe'), Parameters, '', SW_HIDE, ewWaitUntilTerminated, ResultCode) then
    ResultCode := 1;
  if (ResultCode <> 0) and (Pos('--delete-data', Parameters) > 0) then
    MsgBox(FmtMessage(CustomMessage('DeleteDataFailed'), [ExpandConstant('{localappdata}\iPhoneLink')]), mbError, MB_OK);
end;
