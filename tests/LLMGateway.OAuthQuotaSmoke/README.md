# OAuth quota reference UI smoke

Run `eng/Validate-OAuthQuotaUi.ps1` from PowerShell. The fixture renders the production `OAuthQuotaReferenceView` with a deterministic Antigravity presentation and checks the visible amount, confidence/history labels, usage values, unavailable reason, counters in the tooltip, and hidden group description. It does not connect to the gateway, database, OAuth account, or upstream.
