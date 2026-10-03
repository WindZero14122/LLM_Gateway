# Codex Context Portability Review

Date: 2026-10-03. Scope: Gateway v0.40.0, CommandCode Responses requests, model-window catalog metadata and compaction replay. No production configuration, credentials, database schema or installed instance was modified.

## Incident Evidence

- The exact user-provided trace `6f99d8279d30369c26c236ef759fae44` appears in the local Codex task completion event at 2026-10-03 08:02:24.943 UTC (16:02:24.943 Asia/Shanghai).
- A ReadOnly SQLite inspection matched a CommandCode/DeepSeek-V4.1-Flash request at 08:02:20.6867169 UTC, final HTTP 400, duration 4244 ms. Earlier tool rounds had succeeded. The next user turn at 08:03:08 UTC succeeded. This is not a universal authentication failure.
- The last successful usage recorded 275475 input tokens; the client reported a 380000-token usable window. The installed catalog declared a 400000-token CommandCode model with effective window 95%; no global model_context_window/model_auto_compact_token_limit override was present.
- No exact wire request or response body from that failed call was retained by the Gateway. The generic trace does not identify the rejected field. We cannot identify its unique cause, claim it was a compaction call, or claim the screenshot incident is conclusively fixed.
- Live single-variable upstream probes with the same saved credential and model returned HTTP 200 for BOTH a minimal compaction_trigger request and a plain summarizer request. The former emitted ordinary reasoning/message items, NOT the compaction item Codex requires. This proves a compaction protocol mismatch, not reproduction of the reported 400.

## Queries And Sources

Searches attempted: Codex model_context_window model_auto_compact_token_limit; Responses compact encrypted_content model switching. The web tool returned no usable results; no search snippets were used as evidence. The following primary pages were actually retrieved using PowerShell HTTPS requests:

- https://developers.openai.com/codex/config-reference/ (HTTP 200): model_context_window is the active model window; an unset model_auto_compact_token_limit uses model defaults. Global overrides can supersede per-model defaults.
- https://developers.openai.com/api/docs/guides/compaction (HTTP 200): compacted state is carried by a compaction item; streamed compaction requires its terminal result. Encrypted state is not ordinary readable conversation text.
- https://raw.githubusercontent.com/openai/codex/main/codex-rs/protocol/src/openai_models.rs (HTTP 200): resolved_context_window prefers context_window, otherwise max_context_window; usable window is multiplied by effective_context_window_percent; auto compact uses min(configured_limit, window * 90%). Source read on this date, not proof that the desktop's installed binary matches main.
- https://github.com/openai/codex/blob/main/codex-rs/models-manager/src/model_info.rs (catalog worker retrieved primary source): fallback metadata does not establish a fixed 275k compression threshold. The incident token count alone is insufficient to infer the trigger.

## Confirmed Findings And Fixes

### P1: Direct Third-Party Responses Compaction Was Not Adapted

ResponsesEndpoint only treated ChatCompletions routes as synthetic compaction turns. CommandCode Responses received Codex's request but could return an ordinary answer, not exactly one compaction item. Now all non-CodexOAuth Direct routes use the existing summarizer and single-item relay, including Antigravity through its own adapter. Codex OAuth preserves native compaction. Tools/structured-output and turn metadata are removed from the summarizer request. Failed, incomplete or unterminated results cannot be minted as successful compaction.

### P1: Compaction Could Lose Context Across Providers

Full-input requests previously bypassed replay normalization; Gateway envelopes could reach a strict Responses provider as unsupported state. Chat/replay also substituted a placeholder for unreadable native encrypted summaries, silently losing the actual summary. Gateway-owned summaries now decode to portable user text even without previous_response_id. Native opaque summaries remain available only on Codex OAuth; unsupported cross-provider use returns an explicit conflict instead of pretending context was retained. Malformed envelopes and invalid UTF-8 are rejected. Completed compaction checkpoints must reset the replay chain so previous_response_id cannot restore pre-compaction history.

### P2: Window Metadata And Compression Threshold Could Diverge

Native catalog merge copied window sizes while retaining a previous model's compact threshold and effective percentage. Both merged and Gateway-only entries now explicitly advertise an auto compact limit derived from the target model's window (90%) and 95% effective window. Example: 400000 => compact 360000 / usable 380000; 256000 => compact 230400 / usable 243200. Tests cover small-to-large and large-to-small metadata changes and conservative race-pool member windows.

## Remaining Boundaries And Repair Options

- The Gateway catalog declares user-configured windows; it does not verify vendor limits or tokenize and pre-trim arbitrary requests. A wrongly configured window, a stale desktop catalog, or a global override can still cause overflow. Refresh the model catalog and restart Codex after model-window edits. Do not silently truncate a tool transcript at an arbitrary character boundary.
- A fresh target-model threshold permits use of a larger window, but cannot recover full text already replaced by a summary. That is expected irreversible summarization, not a stale-threshold bug.
- Native first-party encrypted summaries cannot be decoded by the Gateway. Switching such a conversation to a third-party model requires an explicit readable handoff/new conversation or returning to its source model. This release fails clearly instead of silently dropping state; seamless opaque-state migration is not implemented.
- Gateway-owned summaries are base64 envelopes, not encryption; normal privacy/body-log defaults remain unchanged. Replay storage remains process-local, credential-partitioned, bounded and expiring; missing history gives an explicit conflict.
- Same-window desktop model switching at the actual context boundary has not been exercised in the UI. Static/source evidence and endpoint tests must not be described as desktop acceptance.
- For recurrence of the screenshot 400, collect a bounded, redacted request-shape capture at the failing round (control-item types, tool pairing, route, measured usage, terminal status) or provide the exact failed wire request securely. Do not enable persistent full prompt/credential logging by default. Only new request-level evidence can select a provider-specific fix.

## Acceptance

Live isolated Gateway with a random loopback port and separate database: CommandCode compaction HTTP 200/completed with exactly one compaction item; generated summary retained CONTEXT_OK; replay HTTP 200/completed with CONTEXT_OK preserved; initial function call and previous_response_id tool-result continuation both HTTP 200/completed. These are real upstream protocol checks, not a desktop same-window switch test or reproduction of the original 400.

Final automated tests, package metadata and Git delivery are recorded in HANDOFF.md. No installer was run and no production instance was replaced.
