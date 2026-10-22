# Codex prompt cache compatibility repair (0.56.6)

## Failure and repair

The installed Codex CLI 0.163.0-alpha.11.1 sends complete `input` arrays with
`store=false`, a stable `prompt_cache_key`, `session-id` / `thread-id` headers,
and `client_metadata`. Its HTTP user-turn requests do not require
`previous_response_id`. The old same-route preservation check only handled a
locally known previous response ID, so portable-context mode deleted ordinary
native reasoning even without a model switch. Its identity extractor also
missed the current header and metadata spellings and fell back to random IDs.

`ResponsesConversationReplayStore` now retains ordinary reasoning alongside tool
reasoning under the existing entry count, byte, TTL and Local API Key partition
bounds. A full-input request may preserve an opaque item only when its payload
and supplied identity match a captured item on its actual source route. The
route includes provider, model record, resolved upstream model, endpoint,
protocol and OAuth account. Response-only `status` fields may be omitted by the
CLI. Unknown, altered, expired and other-route ordinary items are removed;
removing an old item does not prevent newly verified items from warming up.
Tool rounds retain the existing provenance and self-contained recovery rules.
Portable semantic snapshots never contain native encrypted reasoning.

Native Responses API-key upstreams may use the same route preservation when
they support it. CommandCode and SenseNova stateless compatibility routes and
Gemini OAuth keep their provider-specific preparation. Current instructions
remain a stable prefix during replay, but do not become inherited instructions
in the next snapshot.

Completed streamed responses are captured when the terminal write succeeds,
rather than waiting for upstream EOF. This makes the
next request's source verification independent of how long an upstream keeps
its completed connection open. Compaction capture waits until the summary is
rewritten into the Gateway checkpoint; summarizer responses are not stored as
ordinary conversation turns.

`CodexSessionAffinity` gives explicit session headers precedence over body
session fields, followed by thread identifiers and finally `prompt_cache_key`.
It ignores per-turn request IDs and rejects control characters. The original
cache key remains separate from the session header. Direct Responses, Chat
adaptation, pool relay and candidate transport share this extraction. Legacy
requests without any identity get one fallback per execution, reused by retries.

## Cache controls and provider boundaries

Responses and Chat conversions preserve nullable `prompt_cache_key`,
`prompt_cache_retention` (`in_memory` / `24h`), and their common
`prompt_cache_options` subset (`implicit` / `explicit`, `30m`). Text and image
content breakpoints survive conversion. Responses-only controls without an
equivalent (including prewarm and a request-wide 12-hour TTL converted to Chat) fail explicitly
rather than changing the requested retention or silently removing a breakpoint.
Native Responses requests do not pass through this cross-protocol restriction.

OpenAI keys are validated and omitted on the Anthropic wire. The standalone
protocol converter remains opt-in independently of the key. The native
Anthropic Responses adapter enables default ephemeral caching. The server's
Chat-to-Anthropic adapter enables the same policy for requests carrying stable
session identity (including a cache-key fallback); requests without identity
must explicitly request caching. Explicit
top-level Chat `cache_control` can choose `5m` or `1h`. Structured-output formats
and other unsupported generation parameters are still rejected. Cache-write
charges are determined by the upstream; pricing configuration is unchanged.

The pool still uses a Chat intermediate representation. This repair fixes cache
control failures and stable identity propagation, but does not make the pool
share native opaque state between models or provide every native Responses
feature. Each real upstream model/account has its own cache scope. Switching,
hedging, cancellation and fallback can incur extra cold work.

## Usage interpretation

The shared parser reads Responses `input_tokens_details.cached_tokens`,
`input_tokens_details.cache_write_tokens`, `output_tokens_details.reasoning_tokens`,
and DeepSeek `prompt_cache_hit_tokens` as a fallback. Existing explicit zero
values take precedence over fallback fields. Total reported input remains total
input; cache reads and writes are not added a second time.

`UsageSummary.CacheHitRate` now uses attempts with valid known input and cache
read counts. Total input and total reported cache counts are still reported
unchanged. The usage API adds:

- `cacheMeasuredInputTokens`: input from paired known samples.
- `cacheMeasuredReadTokens`: cache reads from those same samples.
- `cacheMeasuredAttemptCount`: number of paired known samples.
- `cacheMeasurementCoverage`: measured input / total known input.

For inputs 1000 and 1000 with cache counts 900 and unknown, the rate is 90%,
with 50% input coverage. It is no longer reported as 45%. No paired samples
means an unknown rate. The sidebar, home page and usage page explain coverage
in their tooltips. No database migration or historical usage rewrite is needed.

## Verification and limits

- Full suite: 1467 passed, 0 failed, 0 skipped (28 added cases).
- Additional assertions verify Chat session propagation and retry ID stability.
- Endpoints and real candidate transport are tested with synthetic upstreams,
  including complete-history ordinary/tool reasoning, source-route isolation,
  tampering, expiry/eviction, compaction, cache key round trips, native Anthropic
  caching, reported cache tokens, and partial measurement coverage.
- A gated upstream test verifies native provenance is available after a completed
  SSE event while upstream EOF is still blocked.
- Real CLI, isolated `CODEX_HOME`, local mock upstream, two user turns: both
  requests use full input without a previous ID; stable session/cache key;
  reasoning is preserved 1 -> 1 and request JSON semantics are unchanged.
  Evidence is under ignored `artifacts/cache-audit-20261022/cli-fixed-shape.json`.
- Release App and embedded Server compile successfully. Existing WMC1506 and
  nullable warnings remain. Installer packaging checks are recorded in CHANGELOG.
- No real inference requests were sent. No installed desktop acceptance or live
  cache/latency/quota A/B was performed. Do not claim a measured cache percentage
  improvement from synthetic tests or successful builds.

## Primary references

- [OpenAI prompt caching](https://developers.openai.com/api/docs/guides/prompt-caching)
- [OpenAI Chat cache controls](https://developers.openai.com/api/reference/resources/chat/subresources/completions/methods/create)
- [Claude prompt caching](https://platform.claude.com/docs/en/build-with-claude/prompt-caching)
- [DeepSeek context caching](https://api-docs.deepseek.com/guides/kv_cache/)

Public API caching documentation does not establish every behavior or supported
option of the ChatGPT OAuth execution endpoint. Keep route verification,
request-shape proof, and actual backend measurements as separate evidence.
