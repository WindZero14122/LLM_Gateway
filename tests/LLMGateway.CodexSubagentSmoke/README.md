# Codex subagent configuration smoke

Run `eng/Validate-CodexSubagentUi.ps1`, or pass `-SkipBuild` after building this project in Release.

The native WinUI host links the production connection panel, `MainPage.CodexSubagents.cs`, `MainPage.CodexConnectionState.cs`, coordinator and integration manager. Only the unrelated MainPage dependencies and the catalog-fetch boundary are supplied by the fixture. Save clicks use a ButtonAutomationPeer to invoke the production handler. A real SQLite repository and Codex profile are created in a unique temporary directory and removed after the checks.

Checks cover disconnected saves, explicit models and reasoning effort, follow-main with a disabled effort control, connected saves, restore and reconnect, saved preferences versus unsaved drafts, missing model choices, shared busy state and context-save exclusion. The fixture does not launch Gateway or Codex, call upstreams, or use the user's data or configuration. The connection/sync and restore wrappers enter the shared production coordinator; they do not test the MainPage network-fetch or confirmation-dialog handlers. The separate CodexConnectionSmoke project supplies layout screenshots and context-setting regressions.

JSON reports are written under `artifacts/codex-subagent-ui-*`. A passing report proves local UI/configuration behavior, not that a running Codex process has reloaded its configuration or executed a subagent.
