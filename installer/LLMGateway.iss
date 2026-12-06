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

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  ExitEvent, InstanceMutex: THandle;
  WaitResult: LongWord;
begin
  Result := '';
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
