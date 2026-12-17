#ifndef AppVersion
  #error Pass /DAppVersion=<version> from build.ps1.
#endif
#ifndef PayloadDir
  #error Pass /DPayloadDir=<absolute publish directory> from build.ps1.
#endif
#ifndef HostHash
  #error Missing SHA-256 of the published desktop host.
#endif
#ifndef WorkerHash
  #error Missing SHA-256 of the published index worker.
#endif

[Setup]
AppId={{AFD16F05-765A-42BF-A0DF-84794A7254D4}
AppName=STools
AppVersion={#AppVersion}
AppPublisher=SinE
AppPublisherURL=https://github.com/SinEAI/STools-For-Win
AppSupportURL=https://github.com/SinEAI/STools-For-Win
AppUpdatesURL=https://github.com/SinEAI/STools-For-Win/releases
DefaultDirName={autopf}\SinE\STools
DefaultGroupName=STools
DisableProgramGroupPage=yes
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.19041
SetupIconFile=..\assets\STools.ico
UninstallDisplayIcon={app}\STools.exe
OutputDir=..\dist
OutputBaseFilename=STools-{#AppVersion}-Setup-win-x64
Compression=lzma2/normal
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
RestartApplications=no
VersionInfoCompany=SinE
VersionInfoProductName=STools
VersionInfoProductVersion={#AppVersion}
VersionInfoVersion={#AppVersion}

[Languages]
Name: "chinesesimplified"; MessagesFile: "ChineseSimplified.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "autostart"; Description: "{cm:AutoStartTask}"
Name: "desktopicon"; Description: "{cm:DesktopShortcut}"; Flags: unchecked

[CustomMessages]
chinesesimplified.AutoStartTask=开机自动启动 STools（后台托盘运行，资源占用极低，可放心开启）
chinesesimplified.DesktopShortcut=创建桌面快捷方式
chinesesimplified.LaunchApp=启动 STools
chinesesimplified.CloseFirst=请先从托盘退出 STools，然后重试。
chinesesimplified.RepairFirst=程序组件缺失或校验失败。请先使用原安装包修复 STools，然后重新卸载。
chinesesimplified.RepairOrContinue=程序组件缺失或校验失败，无法自动移除快速索引计划任务。是否仍继续卸载程序文件？（选择「否」将中止卸载以便先修复）
chinesesimplified.CleanupFailed=未能移除快速索引授权，已停止卸载。请确认任务计划程序可用后重试。
chinesesimplified.CleanupFailedAsk=未能移除快速索引授权。是否仍继续卸载程序文件？（稍后可在任务计划程序中移除 STools.Index 任务）
english.AutoStartTask=Start STools at login (ultra-low background footprint, safe to enable)
english.DesktopShortcut=Create a desktop shortcut
english.LaunchApp=Launch STools
english.CloseFirst=Please exit STools from the system tray and try again.
english.RepairFirst=Application files are missing or modified. Repair STools with the original installer before uninstalling.
english.RepairOrContinue=Application files are missing or modified, so fast index authorization cannot be removed automatically. Continue uninstalling program files anyway?
english.CleanupFailed=Could not remove fast index authorization. Uninstall stopped. Check Task Scheduler and retry.
english.CleanupFailedAsk=Could not remove fast index authorization. Continue uninstalling program files anyway?

[Files]
Source: "{#PayloadDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[InstallDelete]
Type: files; Name: "{app}\slink_core.dll"

[Icons]
Name: "{group}\STools"; Filename: "{app}\STools.exe"; WorkingDir: "{app}"
Name: "{autodesktop}\STools"; Filename: "{app}\STools.exe"; WorkingDir: "{app}"; Tasks: desktopicon

[Run]
Filename: "{app}\STools.exe"; Description: "{cm:LaunchApp}"; Flags: nowait postinstall skipifsilent runasoriginaluser

[Code]
{ Upgrades use Restart Manager. Never run a pre-existing executable from the
  selected installation directory to prepare for an elevated install. }
function OpenVerified(const FileName, ExpectedHash: String): TFileStream;
var
  Stream: TFileStream;
begin
  Result := nil;
  try
    Stream := TFileStream.Create(FileName, fmOpenRead or fmShareDenyWrite);
    try
      if CompareText(GetSHA256OfStream(Stream), ExpectedHash) = 0 then begin
        Result := Stream;
        Stream := nil;
      end;
    finally
      if Stream <> nil then Stream.Free;
    end;
  except
    Log('Could not open or hash the installed component.');
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  ExitCode, OwnerProcess: Integer;
  WorkerExe, HostExe: String;
  WorkerLock, HostLock: TFileStream;
begin
  if CurStep = ssPostInstall then begin
    WorkerExe := ExpandConstant('{app}\Workers\STools.IndexWorker.exe');
    WorkerLock := OpenVerified(WorkerExe, '{#WorkerHash}');
    if WorkerLock = nil then RaiseException('Installed index worker verification failed.');
    try
      OwnerProcess := 0;
      if (not ExecAsOriginalUser(WorkerExe, '--identify-installer-owner', '', SW_HIDE, ewWaitUntilTerminated, OwnerProcess)) or
         (OwnerProcess <= 0) then RaiseException('Could not identify the installing user.');
      ExitCode := 1;
      if (not Exec(WorkerExe, '--setup-index-access --installer-setup --installer-owner-process ' + IntToStr(OwnerProcess), '', SW_HIDE, ewWaitUntilTerminated, ExitCode)) or
         (ExitCode <> 0) then begin
        RaiseException(Format('NTFS fast index authorization setup failed (%d).', [ExitCode]));
      end;
    finally
      WorkerLock.Free;
    end;

    if WizardIsTaskSelected('autostart') then begin
      HostExe := ExpandConstant('{app}\STools.exe');
      HostLock := OpenVerified(HostExe, '{#HostHash}');
      if HostLock <> nil then begin
        try
          ExitCode := 1;
          if (not ExecAsOriginalUser(HostExe, '--enable-startup', '', SW_HIDE, ewWaitUntilTerminated, ExitCode)) or
             (ExitCode <> 0) then begin
            Log(Format('Auto-start registration returned non-zero (%d).', [ExitCode]));
          end;
        finally
          HostLock.Free;
        end;
      end;
    end;
  end;
end;

procedure StopUninstall(const Reason: String);
begin
  Log(Reason);
  if not UninstallSilent then MsgBox(Reason, mbError, MB_OK);
  Abort;
end;

procedure RemoveOwnedMenu(const Root, HostExe: String);
var
  Key, Owner: String;
  Owned: Boolean;
begin
  Key := 'Software\Classes\' + Root + '\shell\STools.FileDrop';
  if RegQueryStringValue(HKCU, Key, 'SToolsOwner', Owner) then
    Owned := CompareText(Owner, '"' + HostExe + '"') = 0
  else
    Owned := RegQueryStringValue(HKCU, Key, 'Icon', Owner) and
             (CompareText(Owner, '"' + HostExe + '",0') = 0);
  if Owned then RegDeleteKeyIncludingSubkeys(HKCU, Key);
end;

function HasOwnedIndexRegistration(const HostExe: String): Boolean;
var
  Root, RegPath: String;
  FindRec: TFindRec;
  Lines: TArrayOfString;
begin
  Result := False;
  Root := ExpandConstant('{commonpf}\SinE\STools');
  if FindFirst(Root + '\Index-S-1-*', FindRec) then begin
    try
      repeat
        if (FindRec.Attributes and FILE_ATTRIBUTE_DIRECTORY) <> 0 then begin
          RegPath := Root + '\' + FindRec.Name + '\registration.txt';
          if LoadStringsFromFile(RegPath, Lines) and (GetArrayLength(Lines) = 4) and
             (CompareText(Lines[1], HostExe) = 0) then begin
            Result := True;
            Exit;
          end;
        end;
      until not FindNext(FindRec);
    finally
      FindClose(FindRec);
    end;
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  ExitCode: Integer;
  WorkerExe, HostExe: String;
  WorkerLock, HostLock: TFileStream;
  StartupCommand: String;
  ExpectedCommand: String;
  ShellCmd: String;
  ExpectedPrefix: String;
begin
  if CurUninstallStep = usUninstall then begin
    HostExe := ExpandConstant('{app}\STools.exe');
    WorkerExe := ExpandConstant('{app}\Workers\STools.IndexWorker.exe');
    if FileExists(HostExe) then begin
      HostLock := OpenVerified(HostExe, '{#HostHash}');
      if HostLock <> nil then begin
        try
          ExitCode := 1;
          if (not Exec(HostExe, '--prepare-uninstall', '', SW_HIDE, ewWaitUntilTerminated, ExitCode)) or
             (ExitCode <> 0) then StopUninstall(ExpandConstant('{cm:CloseFirst}'));
        finally
          HostLock.Free;
        end;
      end else begin
        Log('Installed host missing or modified; skipping --prepare-uninstall.');
      end;
    end;

    WorkerLock := OpenVerified(WorkerExe, '{#WorkerHash}');
    if WorkerLock <> nil then begin
      try
        ExitCode := 1;
        if (not Exec(WorkerExe, '--setup-index-access --remove-index-access --installer-setup', '', SW_HIDE, ewWaitUntilTerminated, ExitCode)) or
           (ExitCode <> 0) then begin
          if UninstallSilent then
            StopUninstall(ExpandConstant('{cm:CleanupFailed}'))
          else if MsgBox(ExpandConstant('{cm:CleanupFailedAsk}'), mbError, MB_YESNO) <> IDYES then
            Abort;
        end;
      finally
        WorkerLock.Free;
      end;
    end else if HasOwnedIndexRegistration(HostExe) then begin
      if UninstallSilent then
        StopUninstall(ExpandConstant('{cm:RepairFirst}'))
      else if MsgBox(ExpandConstant('{cm:RepairOrContinue}'), mbError, MB_YESNO) <> IDYES then
        Abort;
    end else begin
      Log('Index worker missing or modified, and no owned index registration exists; continuing uninstall.');
    end;

    ExpectedCommand := '"' + ExpandConstant('{app}\STools.exe') + '" --tray';
    if RegQueryStringValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', 'STools', StartupCommand) and
       (CompareText(StartupCommand, ExpectedCommand) = 0) then begin
      RegDeleteValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', 'STools');
      RegDeleteValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run', 'STools');
    end;

    ExpectedPrefix := '"' + ExpandConstant('{app}\STools.exe') + '" ';
    RemoveOwnedMenu('AllFilesystemObjects', HostExe);
    RemoveOwnedMenu('*', HostExe);
    RemoveOwnedMenu('Directory', HostExe);
    if RegQueryStringValue(HKCU, 'Software\Classes\AllFilesystemObjects\shell\SendWithSTools\command', '', ShellCmd) and
       (Pos(LowerCase(ExpectedPrefix), LowerCase(ShellCmd)) = 1) then begin
      RegDeleteKeyIncludingSubkeys(HKCU, 'Software\Classes\AllFilesystemObjects\shell\SendWithSTools');
    end;

    if RegQueryStringValue(HKCU, 'Software\SinE\Apps\STools', 'Exe', ShellCmd) and
       (CompareText(ShellCmd, HostExe) = 0) then begin
      RegDeleteKeyIncludingSubkeys(HKCU, 'Software\SinE\Apps\STools');
    end;
  end;
end;
