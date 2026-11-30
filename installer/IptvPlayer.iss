; Inno Setup 6.3+ script for Loco's IPTV Player.
; Build: ISCC.exe /DAppVersion=2.1.0 installer\IptvPlayer.iss   (expects ..\publish\ to exist)

#ifndef AppVersion
  #define AppVersion "0.0.0"
#endif
#define AppName "Loco's IPTV Player"
; name before v2.3.2: its shortcuts and Start menu group are removed on upgrade
#define OldAppName "IPTV Player"
#define AppExe "IptvPlayer.exe"
#define Publisher "Mangeloco"
#define RepoUrl "https://github.com/Mangeloco/iptv-player"

[Setup]
AppId={{7E4C2F7B-3B7A-4C4E-9D0B-5A1C3E9F0B21}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#Publisher}
AppPublisherURL={#RepoUrl}
AppSupportURL={#RepoUrl}/issues
AppUpdatesURL={#RepoUrl}/releases
DefaultDirName={autopf}\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
; upgrades keep their existing folder (moving it would orphan the old one); the Start menu group follows the new name
UsePreviousAppDir=yes
UsePreviousGroup=no
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir=Output
OutputBaseFilename=IptvPlayer-Setup-{#AppVersion}
SetupIconFile=..\app.ico
UninstallDisplayIcon={app}\{#AppExe}
UninstallDisplayName={#AppName}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
RestartApplications=no
MinVersion=10.0

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"

[InstallDelete]
Type: filesandordirs; Name: "{autoprograms}\{#OldAppName}"
Type: files; Name: "{group}\{#OldAppName}.lnk"
Type: files; Name: "{group}\Uninstall {#OldAppName}.lnk"
Type: files; Name: "{autodesktop}\{#OldAppName}.lnk"

[Files]
Source: "..\publish\*"; DestDir: "{app}"; Flags: recursesubdirs ignoreversion

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExe}"
Name: "{group}\Uninstall {#AppName}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#AppExe}"; Description: "{cm:LaunchProgram,{#AppName}}"; Flags: nowait postinstall skipifsilent
; in-app updater runs "/SILENT ... /RELAUNCH=1": start the new version again, unelevated, and let it reconnect
Filename: "{app}\{#AppExe}"; Parameters: "--after-update"; Flags: nowait runasoriginaluser; Check: ShouldRelaunch

[Code]
const
  RuntimeUrl = 'https://aka.ms/dotnet/8.0/windowsdesktop-runtime-win-x64.exe';

var
  DownloadPage: TDownloadWizardPage;
  NeedRuntime: Boolean;

{ The .NET installer registers shared frameworks under the 32-bit registry view
  (HKLM\SOFTWARE\WOW6432Node\dotnet\...), so read HKLM32 explicitly even in 64-bit mode;
  fall back to the shared-framework folder on disk. }
function HasDesktopRuntime8: Boolean;
var
  Names: TArrayOfString;
  I: Integer;
  FindRec: TFindRec;
  Dir: String;
begin
  Result := False;
  if RegGetValueNames(HKLM32, 'SOFTWARE\dotnet\Setup\InstalledVersions\x64\sharedfx\Microsoft.WindowsDesktop.App', Names) or
     RegGetValueNames(HKLM64, 'SOFTWARE\dotnet\Setup\InstalledVersions\x64\sharedfx\Microsoft.WindowsDesktop.App', Names) then
    for I := 0 to GetArrayLength(Names) - 1 do
      if Pos('8.', Names[I]) = 1 then
      begin
        Result := True;
        Exit;
      end;
  Dir := ExpandConstant('{commonpf64}\dotnet\shared\Microsoft.WindowsDesktop.App');
  if FindFirst(Dir + '\8.*', FindRec) then
  begin
    FindClose(FindRec);
    Result := True;
  end;
end;

function ShouldRelaunch: Boolean;
begin
  Result := WizardSilent and (ExpandConstant('{param:RELAUNCH|0}') = '1');
end;

procedure InitializeWizard;
begin
  NeedRuntime := not HasDesktopRuntime8;
  DownloadPage := CreateDownloadPage(SetupMessage(msgWizardPreparing), SetupMessage(msgPreparingDesc), nil);
end;

function NextButtonClick(CurPageID: Integer): Boolean;
var
  ResultCode: Integer;
begin
  Result := True;
  if (CurPageID = wpReady) and NeedRuntime then
  begin
    DownloadPage.Clear;
    DownloadPage.Add(RuntimeUrl, 'windowsdesktop-runtime-8-x64.exe', '');
    DownloadPage.Show;
    try
      try
        DownloadPage.Download;
        if not Exec(ExpandConstant('{tmp}\windowsdesktop-runtime-8-x64.exe'), '/install /quiet /norestart', '',
                    SW_SHOW, ewWaitUntilTerminated, ResultCode) then
          RaiseException('Could not start the .NET runtime installer.');
        { 0 = ok, 1638 = another (newer) version already installed, 3010 = ok but reboot required }
        if (ResultCode <> 0) and (ResultCode <> 1638) and (ResultCode <> 3010) then
          RaiseException('The .NET 8 Desktop Runtime installer failed (code ' + IntToStr(ResultCode) + ').');
        NeedRuntime := False;
      except
        if DownloadPage.AbortedByUser then
          Log('Runtime download aborted by user.')
        else
          SuppressibleMsgBox('Loco''s IPTV Player needs the .NET 8 Desktop Runtime (x64).' + #13#10 +
            GetExceptionMessage + #13#10#13#10 +
            'You can install it manually from ' + RuntimeUrl + ' and run setup again.', mbCriticalError, MB_OK, IDOK);
        Result := False;
      end;
    finally
      DownloadPage.Hide;
    end;
  end;
end;

function UpdateReadyMemo(Space, NewLine, MemoUserInfoInfo, MemoDirInfo, MemoTypeInfo,
  MemoComponentsInfo, MemoGroupInfo, MemoTasksInfo: String): String;
begin
  Result := MemoDirInfo + NewLine + NewLine;
  if MemoTasksInfo <> '' then Result := Result + MemoTasksInfo + NewLine + NewLine;
  if NeedRuntime then
    Result := Result + 'Prerequisite:' + NewLine + Space + '.NET 8 Desktop Runtime (x64) will be downloaded and installed (~56 MB)' + NewLine
  else
    Result := Result + 'Prerequisite:' + NewLine + Space + '.NET 8 Desktop Runtime already present' + NewLine;
end;
