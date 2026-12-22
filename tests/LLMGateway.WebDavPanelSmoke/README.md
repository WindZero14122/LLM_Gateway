# Offline WebDAV preference panel acceptance

This disposable WinUI host links the real WebDavSyncPanel XAML and code-behind. It does not run the production App, start a gateway or tray process, read the real database, register anything, or contact a WebDAV endpoint. A uniquely named SQLite fixture under the smoke executable directory contains two synthetic account conflicts; sync and test-connection buttons are disabled before the window is attached.

From the repository root on a Windows x64 desktop:

    dotnet build tests/LLMGateway.WebDavPanelSmoke/LLMGateway.WebDavPanelSmoke.csproj -c Release -p:Platform=x64
    $exe = Get-ChildItem tests/LLMGateway.WebDavPanelSmoke/bin/x64/Release -Recurse -Filter LLMGateway.WebDavPanelSmoke.exe | Select-Object -First 1
    $p = Start-Process -FilePath $exe.FullName -WorkingDirectory $exe.DirectoryName -PassThru -Wait
    $p.ExitCode

Each run records checks in smoke-output/<run-id>/result.txt beside the executable. It exercises actual light/340-DIP and dark/900-DIP layout, the checkbox automation peer, account switching, and the conflict resolution button. Preference pulls, background/cache reloads, interrupted publications and draft reconciliation are covered independently by WebDavPreferencesTests with two temporary databases and an in-memory DAV transport.

The same offline host also checks the default-off project memory scope, immediate persistence keyed by account and space, reload and revocation, and dedicated local-only/remote-only conflict options using synthetic pending decisions. It does not create or upload real notes.
