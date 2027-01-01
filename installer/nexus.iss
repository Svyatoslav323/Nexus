; NEXUS Git Manager installer (Inno Setup 6.3+). Build with build-installer.ps1 or the GitHub workflow.
#ifndef AppVersion
  #define AppVersion "2.0.0"
#endif
#ifndef SourceDir
  #define SourceDir "..\out"
#endif

[Setup]
AppId={{6B1E5C1A-9D0B-4F57-9C1E-3A2F7D8B4E21}
AppName=NEXUS Git Manager
AppVersion={#AppVersion}
DefaultDirName={localappdata}\Programs\NEXUS
DefaultGroupName=NEXUS
DisableProgramGroupPage=yes
; Per-user install: NEXUS must not run elevated (Discord would not see it).
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
AppMutex=NEXUS.Single
CloseApplications=yes
SetupIconFile=..\Assets\NexusGitManager.ico
UninstallDisplayIcon={app}\Nexus.exe
OutputDir=Output
OutputBaseFilename=NEXUS-Setup-{#AppVersion}
Compression=lzma2
SolidCompression=yes
WizardStyle=modern

[Languages]
Name: "uk"; MessagesFile: "compiler:Languages\Ukrainian.isl"
Name: "en"; MessagesFile: "compiler:Default.isl"

[CustomMessages]
uk.Installing=Завантаження та встановлення %1…
en.Installing=Downloading and installing %1…
uk.Failed=Не вдалося встановити %1 автоматично. Відкрити сторінку завантаження?
en.Failed=Could not install %1 automatically. Open its download page?

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs

[Icons]
Name: "{group}\NEXUS"; Filename: "{app}\Nexus.exe"
Name: "{userdesktop}\NEXUS"; Filename: "{app}\Nexus.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\Nexus.exe"; Description: "{cm:LaunchProgram,NEXUS}"; Flags: nowait postinstall skipifsilent

[Code]
function HasTool(Exe, Folder: String): Boolean;
var Code: Integer;
begin
  Result := FileExists(ExpandConstant('{commonpf}\') + Folder + '\' + Exe + '.exe')
    or FileExists(ExpandConstant('{localappdata}\Programs\') + Folder + '\' + Exe + '.exe')
    or (Exec(ExpandConstant('{cmd}'), '/C where ' + Exe, '', SW_HIDE, ewWaitUntilTerminated, Code) and (Code = 0));
end;

procedure Need(Exe, Folder, Id, Title, Url: String);
var Code: Integer;
begin
  if HasTool(Exe, Folder) then exit;
  WizardForm.StatusLabel.Caption := FmtMessage(CustomMessage('Installing'), [Title]);
  // winget downloads the official package and checks its hash; Windows may ask for confirmation.
  Exec(ExpandConstant('{cmd}'), '/C winget install --id ' + Id + ' -e --source winget --silent --accept-package-agreements --accept-source-agreements',
    '', SW_SHOW, ewWaitUntilTerminated, Code);
  if (Code <> 0) and not HasTool(Exe, Folder) then
    if SuppressibleMsgBox(FmtMessage(CustomMessage('Failed'), [Title]), mbConfirmation, MB_YESNO, IDNO) = IDYES then
      ShellExec('open', Url, '', '', SW_SHOWNORMAL, ewNoWait, Code);
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
  begin
    Need('git', 'Git\cmd', 'Git.Git', 'Git', 'https://git-scm.com/download/win');
    Need('gh', 'GitHub CLI', 'GitHub.cli', 'GitHub CLI', 'https://cli.github.com');
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  // Autostart is switched on from inside NEXUS; user data and repositories are kept.
  if CurUninstallStep = usPostUninstall then
    RegDeleteValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', 'NEXUS');
end;
