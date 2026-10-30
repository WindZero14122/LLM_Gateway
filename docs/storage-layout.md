# Local storage layout

LLM Gateway uses one `IDataDirectoryProvider` for its databases, settings, integration cache, attachments, diagnostics, audit records, and application logs. A new installation stores this data at:

```text
<AppContext.BaseDirectory>\data
```

On Windows, an existing `%LOCALAPPDATA%\LLMGateway` directory remains authoritative while it contains data. An empty legacy directory does not pin the old location. If the install-local directory cannot be created or written, startup reports the filesystem error; it does not silently create a new empty database under another root.

Set `LLMGATEWAY_DATA_DIRECTORY` to choose a process-specific data root. It must be an absolute path and is used exactly as supplied after normalization; the provider does not append `applicationName`. The environment override takes precedence over legacy detection and the install-local default. An explicit `dataDirectory` constructor argument takes precedence over the environment variable and retains its established behavior: it is treated as a parent directory and `applicationName` is appended. With the environment override set, the single-instance mutex and activation event are scoped to a hash of the same normalized root, so different data roots can run independently while launches using one root still activate one another.

## Offline migration

The old root is not copied while the Gateway is running. The offline script uses the SQLite libraries shipped beside the installed application, creates a consistent SQLite backup through `Microsoft.Data.Sqlite.SqliteConnection.BackupDatabase`, and checks both databases with `PRAGMA integrity_check`. It copies the remaining files to a staging directory under the install directory and moves that directory into place only after validation. It does not delete or alter the legacy files.

Run PowerShell 7 on .NET 8 or later from a normal user session, with the Gateway stopped. The installed script is under `tools`:

```powershell
pwsh -NoProfile -File 'D:\LLM Gateway\tools\Migrate-DataDirectory.ps1' `
  -InstallDirectory 'D:\LLM Gateway'
```

The selected install folder must contain `LLMGateway.exe` and the published SQLite assemblies. `-WhatIf` performs path, process, dependency, and read-only database checks without copying. The script asks before writing unless `-Confirm:$false` is supplied. It does not require a separately installed SQLite command-line program. It supports only the canonical `%LOCALAPPDATA%\LLMGateway` source; it refuses to run while `LLMGATEWAY_DATA_DIRECTORY` is set.

The migration scans text configuration files for absolute references to the old data root. It updates such references in a data-root `models.json` and verifies the JSON. Any reference in another text file stops the migration before the target is activated. It also checks every active `model_catalog_json` setting in the user's Codex `config.toml`; if a setting points into the old data root, first restore the Gateway Codex integration or update that key yourself, then rerun the migration and reconnect Codex after migration to write a fresh managed path. The script does not rewrite the user's Codex config. SQLite `gateway.db` is backed up with SQLite itself; the live database and `-wal` / `-shm` sidecars are not copied as ordinary files.

After the target is validated, the script writes `data-directory-migration.json` beside the legacy data. The provider follows the marker only when its schema is supported and its target exactly matches the current install's `data` directory and contains `gateway.db`. A missing marker keeps a populated legacy root active if the install-local root is empty. If both roots contain files but no valid marker exists, startup fails closed rather than choosing a possibly stale copy. A present but invalid marker also fails closed.

If target creation succeeded but marker writing was interrupted, run `-Action RepairMarker` after checking both roots. It checks both databases before replacing the marker:

```powershell
pwsh -NoProfile -File 'D:\LLM Gateway\tools\Migrate-DataDirectory.ps1' `
  -InstallDirectory 'D:\LLM Gateway' -Action RepairMarker
```

To explicitly use a verified root for one process, set `LLMGATEWAY_DATA_DIRECTORY` to that absolute root before launching the app. This override bypasses migration markers and does not move, merge, or delete either copy.

## Bounded logs

`request-bodies.log` is written only when detailed request logging is enabled and retains its existing body redaction. `LLMGateway-app.log`, `mcp-debug.log`, and `audit.ndjson` also live in the Gateway data root. Each file has a size limit and one `.old` generation; the audit sink still serializes only the allow-listed `AuditEvent` fields and flushes records to disk.
