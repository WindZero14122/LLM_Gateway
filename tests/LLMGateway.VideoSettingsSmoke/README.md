# Video settings native UI acceptance

Run from an unlocked Windows desktop:

```powershell
pwsh -NoProfile -File eng/Validate-VideoSettingsUi.ps1
```

This executable links the production `VideoAnalysisSettingsDialog` source and opens real WinUI ContentDialogs. Native button automation exercises save, validation refusal and cancel. A synthetic catalog supplies eligible and ineligible model routes. Persistence uses a unique SQLite fixture beneath this test executable's `bin/fixtures` directory, then loads it into the real runtime configuration without starting an HTTP listener. No production App instance or user database is opened and no upstream request is sent.

The script writes a JSON check report under `artifacts` and fails on a failed check, process error or 45-second timeout. Use `-SkipBuild` after a successful build.

For manual visual inspection, launch the built `LLMGateway.VideoSettingsSmoke.exe` without arguments or with `--interactive`. It opens the same production dialog with the synthetic catalog; the dialog only returns a draft and does not save it. Close the isolated window before rebuilding. Automation IDs are `VideoModel`, `VideoProfile`, `VideoAudioVerified`, `VideoInlineMiB`, `VideoConcurrency`, `VideoTimeout` and `VideoSettingsError`.
