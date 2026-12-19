# Frosted Glass release evidence

Checklist for Gateway 1.9.7 (2026-12-19) and later changes to this material:

- Hosted Windows verification must pass for the candidate. `RealBlurAcceptance=INCONCLUSIVE` proves only the independently checked fallback, not live blur.
- Run `pwsh -NoProfile -File eng/Validate-FrostedBackdropUi.ps1 -RequireRealBlur` from the exact clean release-candidate checkout on an approved composition-capable Windows desktop (owned synthetic windows only).
- Record the date, version, and `TestedCommit` from the strict report. It must match the candidate commit, and `RealBlurAcceptance`, `CardBlur_dark.Status` and `CardBlur_light.Status` must all be `PASS` with both original and Liquid Glass positive controls. Preserve the JSON and synthetic screenshots under `artifacts/frosted-backdrop-strict`.
- Do not release on an inconclusive/missing result or after the candidate changes without repeating the applicable gates. This verifies in-app AcrylicBrush blur, not transparency through the Windows desktop.
