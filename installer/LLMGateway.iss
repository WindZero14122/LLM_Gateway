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
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  ResultCode: Integer;
begin
  Result := '';
  if FileExists(ExpandConstant('{app}\LLMGateway.exe')) then
  begin
    if not Exec(ExpandConstant('{app}\LLMGateway.exe'), '/installer-shutdown',
      ExpandConstant('{app}'), SW_HIDE, ewWaitUntilTerminated, ResultCode) then
      Log('Could not start the installed application shutdown request; Restart Manager will handle it.');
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
CloseApplications=yes
RestartApplications=no
ArchitecturesAllowed={#InstallerArchitecture}
ArchitecturesInstallIn64BitMode={#InstallerArchitecture}

[Tasks]
Name: "desktopicon"; Description: "创建桌面快捷方式"; GroupDescription: "附加快捷方式："; Flags: unchecked

[Files]
Source: "{#AppSource}\*"; Excludes: "*.pdb"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[InstallDelete]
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
