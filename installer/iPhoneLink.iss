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

[Languages]
Name: "da"; MessagesFile: "compiler:Languages\Danish.isl"

[Tasks]
; Only asked the first time. After that the choice is made in the app, and an update must not change it.
Name: "autostart"; Description: "Start iPhoneLink, når jeg logger på Windows"; Check: IsFirstInstall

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

[Run]
Filename: "{app}\iPhoneLink.exe"; Description: "Åbn iPhoneLink"; Flags: postinstall nowait skipifsilent

[UninstallRun]
Filename: "{app}\iPhoneLink.exe"; Parameters: "--quit"; RunOnceId: "Quit"

[Code]
function IsFirstInstall: Boolean;
begin
  Result := not RegKeyExists(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{6E0B7A52-3C1D-4E0B-9B57-5D6C1F0A8E34}_is1');
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  { Messages are only deleted when the user says so. A silent uninstall keeps them. }
  if (CurUninstallStep = usPostUninstall) and not UninstallSilent then
    if MsgBox('Vil du også slette dine beskeder, kladder og kontakter fra denne pc?' + #13#10#13#10 +
      'Vælg Nej, hvis du vil installere iPhoneLink igen senere. Beskederne på iPhonen bliver ikke rørt.',
      mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
      DelTree(ExpandConstant('{localappdata}\iPhoneLink'), True, True, True);
end;
