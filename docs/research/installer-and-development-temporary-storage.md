# Installer and development temporary storage

## Installer staging and child process temporary files

`eng/Build-Installer.ps1` publishes into a unique directory below `artifacts/installer-staging/` and writes the final installer to `Release/`. The staging path must be a direct child of that directory with the expected product version, architecture, and random suffix. The script rejects reparse points at the artifact, release, and staging roots, and its `finally` block re-resolves the exact stage path and checks the tree for reparse points before deleting it. `-KeepStaging` retains that one publish directory for inspection. `eng/Prune-Installers.ps1` applies the same current-and-previous-version retention rule to installers under `Release/`; `artifacts/` is disposable and can be cleared when no build or test command is using it.

Build, restore, and Inno Setup child processes use `eng/ProjectScopedCommand.ps1`. Dot-source it in a PowerShell session and invoke each command with the repository root:

```powershell
. .\eng\ProjectScopedCommand.ps1
Invoke-ProjectScopedCommand `
  -RepositoryRoot (Get-Location).Path `
  -FilePath 'dotnet' `
  -ArgumentList @('test', 'LLMGateway.slnx', '-c', 'Release')
```

The helper sets `TEMP`, `TMP`, `TMPDIR`, and `NUGET_SCRATCH` to a fresh child under `artifacts/process-temp/`, restores the previous process environment, and removes that child in `finally`. When the command is specifically `dotnet test`, it also sets `LLMGATEWAY_DATA_DIRECTORY` to a unique `data` child there, so database-backed tests and test logs cannot fall back to a developer profile. Build, restore, and publish commands do not set this data-root override. `-KeepTemporaryDirectory` keeps one child for diagnosis. This redirects process scratch and NuGet scratch; it does not move the user's global NuGet package or HTTP caches. The helper never cleans other `artifacts/process-temp` children.

## Published payload reductions

The Windows App SDK 2.3.1 metapackage in the previous app graph selected WinUI 2.3.0, Foundation 2.3.5, InteractiveExperiences 2.1.3, Runtime 2.3.1, Base 2.0.4, and also AI, ML, Widgets, and DWrite components. Repository source search found no ONNX Runtime, DirectML, Windows AI Machine Learning, or Phi Silica API use in the production app. The app now references the WinUI component directly while keeping the existing Foundation, InteractiveExperiences, and Runtime versions explicit. `eng/Validate-Project.ps1` gates those component versions and fails a publish if `onnxruntime.dll` or `DirectML.dll` appears.

The official Windows App SDK issue [#6015](https://github.com/microsoft/WindowsAppSDK/issues/6015) was opened on 2025-11-18 for Windows App SDK 1.8.3. In a maintainer reply dated 2025-11-18, Microsoft explained that the metapackage references component packages and recommended `Microsoft.WindowsAppSDK.WinUI` alone for apps that only need WinUI, so unused ML binaries are not part of self-contained output. This is the basis for the component package change; it is not a substitute for the current x64/ARM64 publish checks and isolated launch smoke. The [self-contained deployment guide](https://learn.microsoft.com/en-us/windows/apps/package-and-deploy/self-contained-deploy/deploy-self-contained-apps) still requires shipping the Windows App SDK and .NET self-contained payloads; no native runtime files are manually removed.

The previous x64 and ARM64 Release outputs contained these obsolete root-level files:

| File | x64 bytes | ARM64 bytes |
| --- | ---: | ---: |
| `onnxruntime.dll` | 21,659,280 | 21,854,440 |
| `DirectML.dll` | 18,700,224 | 18,616,640 |
| **ONNX/DirectML total** | **40,359,504 (38.49 MiB)** | **40,471,080 (38.60 MiB)** |

The previous outputs also contained exactly five project symbol files: `LLMGateway.pdb`, `LLMGateway.Core.pdb`, `LLMGateway.Infrastructure.pdb`, `LLMGateway.Providers.pdb`, and `LLMGateway.Server.pdb` (1,006,452 raw bytes total for x64). Inno Setup excludes `*.pdb` from new installs. Its `[InstallDelete]` section removes only those five known root-level PDBs and the two known ML DLLs during upgrade; it has no wildcard delete and does not recurse through the installed directory. The installer build validates that exact allowlist. `CloseApplications=yes` covers files named in `[InstallDelete]`, and `RestartApplications=no` leaves the gateway stopped after an upgrade; see [Inno Setup CloseApplications](https://jrsoftware.org/ishelp/topic_setup_closeapplications.htm) and [installation order](https://jrsoftware.org/ishelp/topic_installorder.htm).

The byte totals above are the raw sizes observed in prior Release output. A worktree x64 `Build-Installer.ps1 -KeepStaging` run for 0.65.0 produced a 66,595,081-byte (63.51 MiB) installer; the prior 0.64.0 x64 installer was 82,820,325 bytes (78.98 MiB), an observed decrease of 16,225,244 bytes (15.47 MiB, about 19.6%). This is a complete installer comparison across app versions, not an isolated compression measurement of the removed DLLs or PDBs. The ARM64 comparison and final unified dual-architecture release build remain pending.

## Isolated launch smoke

The existing `eng/Validate-*Ui.ps1` scripts launch isolated UI fixtures; none is a full application startup smoke. The app's default data target is `AppContext.BaseDirectory\data`, but a populated legacy `LocalApplicationData\LLMGateway` without a valid migration marker takes precedence. Setting `USERPROFILE` and `LOCALAPPDATA` in a child process is not enough: a read-only process check in this environment left `Environment.SpecialFolder.UserProfile` pointing at the actual profile and returned an empty `LocalApplicationData` path.

After building the current publish output, run `pwsh -NoProfile -File eng/Smoke-PublishedApp.ps1 -PublishDirectory <path-from-Build-Installer>`. The script verifies the published infrastructure assembly contains the new `LLMGATEWAY_DATA_DIRECTORY` override and that the app assembly contains the profile-hash mutex implementation markers before launch. It copies the app into a unique disposable `artifacts/startup-smoke` child and sets that explicit data root plus temporary `USERPROFILE`, `CODEX_HOME`, `LOCALAPPDATA`, `APPDATA`, and temp directories through `ProcessStartInfo.Environment`. The app scopes its single-instance mutex and activation event to the normalized data-root path hash; the script checks only the mutex for its own unique profile, so a separately configured installed instance is not signaled.

The script first launches the app only to let EF apply the migrations in the empty temporary profile. That bootstrap may fail to bind its default 8317 port if another local instance owns it; the script treats this as initialization only, stops only its own PID, and makes no acceptance claim from that phase. Once the temporary schema is complete, it writes a dynamically selected free port into `app_settings.Gateway.Port` using `sqlite3.exe` (found on `PATH` or supplied with `-SqliteCli`), then starts a second isolated app process and requires its main window, temporary `gateway.db`, and TCP listener on that port. `-GatewayPort` can select a specific free port; its default `0` allocates one. No existing or real database is read or changed. The empty DB has no providers or credentials, so neither launch makes a model-upstream request. `-KeepSmokeFiles` retains the isolated copy and database for inspection; otherwise the script deletes only its exact generated child after checking the path and for reparse points.

The `LLMGATEWAY_DATA_DIRECTORY` override is the isolation boundary for the Gateway database. `USERPROFILE` and `CODEX_HOME` isolate app code that reads Codex files directly; the smoke does not exercise buttons that edit configuration. If the published assembly lacks the override, the script refuses to start it instead of risking a fallback to the actual user's legacy data directory.
