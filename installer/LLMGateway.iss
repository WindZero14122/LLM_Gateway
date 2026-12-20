#define ProductVersion GetEnv("LLMGATEWAY_PRODUCT_VERSION")
#define AppSource GetEnv("LLMGATEWAY_APP_SOURCE")
#define OutputDir GetEnv("LLMGATEWAY_OUTPUT_DIR")
#define OutputBaseFilename GetEnv("LLMGATEWAY_OUTPUT_FILENAME")
#define InstallerArchitecture GetEnv("LLMGATEWAY_INSTALLER_ARCHITECTURE")

#if ProductVersion == ""
  #error LLMGATEWAY_PRODUCT_VERSION must be set by eng/Build-Installer.ps1.
#endif
#if AppSource == ""
  #error LLMGATEWAY_APP_SOURCE must point to the self-contained publish payload.
#endif
#if OutputDir == ""
  #error LLMGATEWAY_OUTPUT_DIR must point to the installer output directory.
#endif
#if OutputBaseFilename == ""
  #error LLMGATEWAY_OUTPUT_FILENAME must set the installer filename without an extension.
#endif
#if (InstallerArchitecture != "x64compatible") && (InstallerArchitecture != "arm64")
  #error LLMGATEWAY_INSTALLER_ARCHITECTURE must be x64compatible or arm64.
#endif

[Languages]
Name: "chinesesimplified"; MessagesFile: "ChineseSimplified.isl"

[Code]
function OpenEvent(DesiredAccess: LongWord; InheritHandle: Boolean; Name: String): THandle;
  external 'OpenEventW@kernel32.dll stdcall';
function SetEvent(EventHandle: THandle): Boolean;
  external 'SetEvent@kernel32.dll stdcall';
function CloseHandle(Handle: THandle): Boolean;
  external 'CloseHandle@kernel32.dll stdcall';

function OpenMutex(DesiredAccess: LongWord; InheritHandle: Boolean; Name: String): THandle;
  external 'OpenMutexW@kernel32.dll stdcall';
function WaitForSingleObject(Handle: THandle; Milliseconds: LongWord): LongWord;
  external 'WaitForSingleObject@kernel32.dll stdcall';
function ReleaseMutex(MutexHandle: THandle): Boolean;
  external 'ReleaseMutex@kernel32.dll stdcall';

type
  TUpdateFileTime = record
    Low, High: LongWord;
  end;

var
  UpdateLease: THandle;

function OpenProcess(DesiredAccess: LongWord; InheritHandle: Boolean; ProcessId: LongWord): THandle;
  external 'OpenProcess@kernel32.dll stdcall';
function GetProcessTimes(Process: THandle; var Created, Exited, Kernel, User: TUpdateFileTime): Boolean;
  external 'GetProcessTimes@kernel32.dll stdcall';
function LastWin32Error(): LongWord;
  external 'GetLastError@kernel32.dll stdcall';
function CreateFile(Name: String; Access, Share: LongWord; Security: LongWord;
  Disposition, Flags: LongWord; Template: THandle): THandle;
  external 'CreateFileW@kernel32.dll stdcall';

function GetTempFileName(Path, Prefix: String; Unique: LongWord; Buffer: String): LongWord;
  external 'GetTempFileNameW@kernel32.dll stdcall';

function RmStartSession(var Session: LongWord; Flags: LongWord; Key: String): LongWord;
  external 'RmStartSession@Rstrtmgr.dll stdcall';
function RmEndSession(Session: LongWord): LongWord;
  external 'RmEndSession@Rstrtmgr.dll stdcall';
function RmRegisterResources(Session, FileCount: LongWord; var FileName: String;
  AppCount: LongWord; Applications: LongWord; ServiceCount: LongWord; Services: LongWord): LongWord;
  external 'RmRegisterResources@Rstrtmgr.dll stdcall';
function RmGetList(Session: LongWord; var Required, Available: LongWord;
  Applications: LongWord; var RebootReasons: LongWord): LongWord;
  external 'RmGetList@Rstrtmgr.dll stdcall';

function PositiveDecimal(const Value: String): Int64;
var
  I: Integer;
begin
  Result := -1;
  if Value = '' then Exit;
  for I := 1 to Length(Value) do
    if (Value[I] < '0') or (Value[I] > '9') then Exit;
  Result := StrToInt64Def(Value, -1);
end;

function WaitForUpdateParent(const PidText, StartText: String): Boolean;
var
  Pid, Started: Int64;
  Process: THandle;
  Created, Exited, Kernel, User: TUpdateFileTime;
begin
  Result := False;
  Pid := PositiveDecimal(PidText);
  Started := PositiveDecimal(StartText);
  if (Pid <= 0) or (Pid > $7fffffff) or (Started <= 0) then Exit;

  { Synchronize + query-limited; never request terminate rights. }
  Process := OpenProcess($00101000, False, Pid);
  if Process = 0 then
  begin
    { INVALID_PARAMETER: the requested process no longer exists. Access denied or any other
      failure is not evidence of exit. }
    Result := LastWin32Error() = 87;
    Exit;
  end;
  try
    if not GetProcessTimes(Process, Created, Exited, Kernel, User) then Exit;
    if Int64(Created.High) * 4294967296 + Int64(Created.Low) <> Started then Exit;
    Result := WaitForSingleObject(Process, 20000) = 0;
  finally
    CloseHandle(Process);
  end;
end;

function InstalledGatewayFilesAreIdle: Boolean;
var
  Session, Required, Available, Reasons: LongWord;
  Key, FileName: String;
begin
  Result := False;
  Key := StringOfChar(#0, 33);
  if RmStartSession(Session, 0, Key) <> 0 then Exit;
  try
    FileName := ExpandConstant('{app}\LLMGateway.exe');
    if not FileExists(FileName) then Exit;
    if RmRegisterResources(Session, 1, FileName, 0, 0, 0, 0) <> 0 then Exit;
    FileName := ExpandConstant('{app}\LLMGateway.dll');
    if not FileExists(FileName) then Exit;
    if RmRegisterResources(Session, 1, FileName, 0, 0, 0, 0) <> 0 then Exit;
    Required := 0;
    Available := 0;
    Reasons := 0;
    { ERROR_MORE_DATA means some process is still using the installation. No shutdown or
      reboot actions are attempted. Any other nonzero result also fails closed. }
    Result := (RmGetList(Session, Required, Available, 0, Reasons) = 0) and
      (Required = 0) and (Reasons = 0);
  finally
    RmEndSession(Session);
  end;
end;

procedure ReleaseUpdateLease;
begin
  if UpdateLease <> 0 then
  begin
    CloseHandle(UpdateLease);
    UpdateLease := 0;
  end;
end;

procedure DeinitializeSetup();
begin
  ReleaseUpdateLease;
end;

function PrepareInAppUpdate(const PidText, StartText: String): String;
begin
  Result := '未能确认发起更新的 LLM Gateway 已退出。请关闭应用后重新检查更新。';
  if not WaitForUpdateParent(PidText, StartText) then Exit;

  Result := '原安装文件仍在使用或无法验证。请退出从此目录启动的所有 LLM Gateway 实例后重试。';
  { Hold the installation-directory lease through replacement, then check for older
    copies that do not acquire it. Custom data roots do not bypass the lease. }
  if UpdateLease = 0 then
  begin
    UpdateLease := CreateFile(ExpandConstant('{app}\.llmgateway-update.lock'),
      $C0000000, 0, 0, 4, $80, 0);
    if UpdateLease = THandle(-1) then
    begin
      UpdateLease := 0;
      Exit;
    end;
  end;
  if not InstalledGatewayFilesAreIdle() then
  begin
    ReleaseUpdateLease;
    Exit;
  end;
  Result := '';
end;

function CanCreateUpgradeTemporaryFile(const Directory: String): Boolean;
var
  TempName: String;
  ZeroAt: Integer;
  ErrorCode: LongWord;
begin
  Result := False;
  TempName := StringOfChar(#0, 260);
  { With Unique = 0, Windows atomically chooses and creates a blank file in the
    target directory under the current installer process. No existing file is changed. }
  if GetTempFileName(Directory, 'lgw', 0, TempName) = 0 then
  begin
    ErrorCode := LastWin32Error();
    Log(Format('GW_UPGRADE_WRITE_PREFLIGHT_CREATE_FAILED win32=%d', [ErrorCode]));
    Exit;
  end;
  ZeroAt := Pos(#0, TempName);
  if ZeroAt > 0 then SetLength(TempName, ZeroAt - 1);
  if not DeleteFile(TempName) then
  begin
    Log('GW_UPGRADE_WRITE_PREFLIGHT_CLEANUP_FAILED');
    Exit;
  end;
  Log('GW_UPGRADE_WRITE_PREFLIGHT_OK');
  Result := True;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  ExitEvent, InstanceMutex: THandle;
  WaitResult: LongWord;
  UpdatePid, UpdateStart: String;
begin
  Result := '';
  { An existing installation should stay open and untouched if this installer cannot
    allocate a temporary replacement beside its files. New installs are unaffected. }
  if FileExists(ExpandConstant('{app}\LLMGateway.exe')) then
    if not CanCreateUpgradeTemporaryFile(ExpandConstant('{app}')) then
    begin
      Result := '安装程序无法在原安装目录创建或清理临时文件。已停止覆盖，未请求关闭网关。请查看安装日志，确认拒绝访问的来源后再重试。';
      Exit;
    end;
  UpdatePid := ExpandConstant('{param:UPDATEPID|}');
  UpdateStart := ExpandConstant('{param:UPDATESTART|}');
  if (UpdatePid <> '') or (UpdateStart <> '') then
  begin
    Result := PrepareInAppUpdate(UpdatePid, UpdateStart);
    if Result <> '' then Log(Result);
    Exit;
  end;
  { Signal supported running instances without launching an older executable.
    Custom data roots and legacy versions are handled by Restart Manager. }
  ExitEvent := OpenEvent($0002, False, 'Local\LLMGateway.SingleInstance.InstallerExit');
  if ExitEvent <> 0 then
  begin
    try
      if not SetEvent(ExitEvent) then
      begin
        Result := '无法请求 LLM Gateway 安全退出。请在应用中处理未保存的更改并退出，再重试安装。';
        Log(Result);
      end
      else
      begin
        InstanceMutex := OpenMutex($00100001, False, 'Local\LLMGateway.SingleInstance.Mutex');
        if InstanceMutex <> 0 then
        begin
          try
            WaitResult := WaitForSingleObject(InstanceMutex, 20000);
            if (WaitResult = 0) or (WaitResult = $80) then
              ReleaseMutex(InstanceMutex)
            else
            begin
              Result := 'LLM Gateway 尚未退出。请切回应用处理未保存的更改并退出，再重试安装。';
              Log(Result);
            end;
          finally
            CloseHandle(InstanceMutex);
          end;
        end;
      end;
    finally
      CloseHandle(ExitEvent);
    end;
  end;
end;

[Setup]
AppId={{A4DD2E28-7463-4C51-9C6B-2B4171495BC2}
AppName=LLM Gateway
AppVersion={#ProductVersion}
AppVerName=LLM Gateway {#ProductVersion}
AppPublisher=LLM Gateway
DefaultDirName={localappdata}\Programs\LLMGateway
DefaultGroupName=LLM Gateway
DisableProgramGroupPage=yes
DisableDirPage=no
UsePreviousAppDir=yes
PrivilegesRequired=lowest
Uninstallable=yes
CreateUninstallRegKey=yes
UninstallDisplayName=LLM Gateway
UninstallDisplayIcon={app}\LLMGateway.exe
VersionInfoVersion={#ProductVersion}.0
VersionInfoProductVersion={#ProductVersion}
OutputDir="{#OutputDir}"
OutputBaseFilename="{#OutputBaseFilename}"
SetupIconFile="..\src\LLMGateway.App\Assets\AppIcon.ico"
WizardStyle=modern
Compression=lzma2/ultra64
SolidCompression=yes
; Restart Manager may request a normal close for legacy installations, but must not force it.
CloseApplications=yes
RestartApplications=no
ArchitecturesAllowed={#InstallerArchitecture}
ArchitecturesInstallIn64BitMode={#InstallerArchitecture}

[Tasks]
Name: "desktopicon"; Description: "创建桌面快捷方式"; GroupDescription: "附加快捷方式："; Flags: unchecked

[Files]
Source: "{#AppSource}\*"; Excludes: "*.pdb"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[InstallDelete]
Type: files; Name: "{app}\App.xbf"
Type: files; Name: "{app}\InspirationPage.xbf"
Type: files; Name: "{app}\InspirationWindow.xbf"
Type: files; Name: "{app}\MainPage.xbf"
Type: files; Name: "{app}\MainWindow.xbf"
Type: files; Name: "{app}\OAuthQuotaReferenceView.xbf"
Type: files; Name: "{app}\ProjectMemoryPage.xbf"
Type: files; Name: "{app}\SidebarCostPage.xbf"
Type: files; Name: "{app}\SidebarCostQuotaCard.xbf"
Type: files; Name: "{app}\SidebarFilesPage.xbf"
Type: files; Name: "{app}\SkillsPage.xbf"
Type: files; Name: "{app}\LLMGateway.pri"
Type: files; Name: "{app}\onnxruntime.dll"
Type: files; Name: "{app}\DirectML.dll"
Type: files; Name: "{app}\LLMGateway.pdb"
Type: files; Name: "{app}\LLMGateway.Core.pdb"
Type: files; Name: "{app}\LLMGateway.Infrastructure.pdb"
Type: files; Name: "{app}\LLMGateway.Providers.pdb"
Type: files; Name: "{app}\LLMGateway.Server.pdb"

[Icons]
Name: "{autoprograms}\LLM Gateway"; Filename: "{app}\LLMGateway.exe"; WorkingDir: "{app}"
Name: "{autodesktop}\LLM Gateway"; Filename: "{app}\LLMGateway.exe"; WorkingDir: "{app}"; Tasks: desktopicon

[Run]
Filename: "{app}\LLMGateway.exe"; Description: "启动 Gateway"; Flags: nowait postinstall skipifsilent
