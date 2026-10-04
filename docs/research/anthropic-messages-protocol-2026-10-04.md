# Anthropic Messages Protocol Integration (2026-10-04)

Status: implemented in source `v0.46.0`; no production deployment or real Claude Code acceptance in this round.

## Scope

- `/v1/messages` accepts Anthropic Messages requests and keeps the native `anthropic-version` and `anthropic-beta` headers when the selected provider model also uses Anthropic Messages.
- Chat Completions and Responses routes can use an Anthropic Messages provider model; Messages requests can use Chat Completions or Responses provider models. Direct and explicit race-pool paths share the same converters.
- Upstream Anthropic requests use `x-api-key`. The downstream route accepts Bearer or `x-api-key` Local API Keys and rejects requests where both values are present but different. The separate Codex client-token authentication bypass is not enabled for this route.
- Anthropic usage normalizes `input_tokens + cache_read_input_tokens + cache_creation_input_tokens` as internal input. Streaming snapshots are merged by non-null fields and final totals are recalculated from the merged input/output counters.

## Explicit boundaries

- Native Anthropic streams require a final `message_stop`; Chat-to-Anthropic conversion requires `finish_reason`, and usage-only tail chunks are consumed before terminal events are emitted. Early EOF or upstream read failure is recorded as failed and never fabricates `message_stop`.
- Anthropic `thinking` signatures, `redacted_thinking`, unknown content/delta blocks, and structured-output requests that have no lossless mapping are rejected instead of silently dropped.
- `/v1/messages/count_tokens` returns an authenticated `501 unverified_count_unsupported`. `/v1/models` remains the existing OpenAI-format catalog and does not yet negotiate the Anthropic paginated model shape.
- Mixed 5-minute/1-hour cache pricing is not represented as an exact cost because the existing ledger has one cache-write price field.

## Verification

- Anthropic-focused tests: 45/45.
- Full Release test suite: 1070/1070 with loopback OAuth listener permission.
- Release solution build: 0 errors, existing `MainPage.xaml` WMC1506 warning only.
- `eng/Publish-App.ps1`: self-contained win-x64 publish, XBF/PRI and version gates passed; installer compiled only and was not run or installed.

## Related official references

- https://platform.claude.com/docs/en/api/messages/create
- https://platform.claude.com/docs/en/build-with-claude/streaming
- https://platform.claude.com/docs/en/agents-and-tools/tool-use/implement-tool-use
- https://platform.claude.com/docs/en/build-with-claude/extended-thinking
- https://code.claude.com/docs/en/llm-gateway
