# SkillsPage WinUI regression

Run from an unlocked Windows desktop with the .NET 10 SDK:

```powershell
pwsh -NoProfile -File eng/Validate-SkillsUi.ps1
```

This standalone executable compiles the production `SkillsPage.xaml` and code behind, filesystem stores, and Markdown renderer. It performs three real `Frame.Navigate` calls and checks initial loading, search, filters, damaged entries, resource previews, saving while preserving selection, and Codex enable/disable round trips. It detects constructor/XAML event failures that the platform-neutral unit test project cannot exercise.

The host creates a unique fixture below its ignored `bin` folder and overrides `USERPROFILE` and `CODEX_HOME` only in its own process. It never opens the user's Gateway database. JSON reports are written under `artifacts`; a failure or a 45-second timeout fails the script.

For manual interaction with the same fixtures, launch the built `LLMGateway.SkillsSmoke.exe` directly (without `--report`); it opens the production page in a 1120 × 760 window and keeps the isolated fixture alive. Close that window before rebuilding the test host. The production app's installed entry point must still be accepted separately.
