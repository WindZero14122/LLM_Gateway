# 0.67.4 remote compaction and quota diagnostics

## Observed incidents

Diagnostic records were read from the existing local diagnostic store without changing user configuration or calling a model.

| Trace ID | Observed version and result | Supported conclusion |
| --- | --- | --- |
| GW-ca7d17eddc624db4ac95d9096c40eb50 | 0.67.2; CommandCode DeepSeek V4.1 Flash; upstream HTTP 200 after about 49 seconds, local result 502 `compaction_summary_unavailable` | Summary generation succeeded, then local checkpoint creation failed. Body-free diagnostics cannot identify which fact exceeded the limit. |
| GW-9104ffd5db35427e97b7ce1f4da001a9 | 0.67.3; CommandCode; one send, status 0, `SecureConnectionError`, about 3.2 seconds | No response headers were obtained. The retained enum does not identify certificate, protocol or socket details. |
| GW-2f113856b1dc4bc2b1432bc4cd8237c8 | 0.67.3; CommandCode; one send, status 0, `SecureConnectionError`, about 3.2 seconds | Same observable pre-header handshake failure class; a successful retry cannot be guaranteed. |
| GW-3a1b4720c27d49cd8d2702faf6217622 | 0.67.3; Codex OAuth, gpt-6.1-sol; quota protection enabled, stage `replay_prepared`, only a 409 outcome in about 10 ms and no transport attempt | Strongly matches the local quota gate before token acquisition and transport, whose plain-text response was normalized to `upstream_error`. The old record lacks the decision snapshot, so exact incident quota and threshold are unproven. |

## Checkpoint repair

The relay wraps an unstructured model summary in one `assistant/legacy_summary` fact whenever prior checkpoints or recent user text must also be retained. The old 4096-character cutoff therefore rejected valid narrative summaries as well as long structured facts. Version 0.67.3 had exempted persisted exact user text but left these other paths limited.

All structured paths now validate nonempty fact fields and source/status lengths, while serialized checkpoint JSON remains bounded to 128 KiB of UTF-8. Model parsing, replay-marker parsing and envelope reading retain their byte guards; encoding and merging check the resulting serialized size. Long facts are retained intact. Recent context retains the existing rolling 16 distinct records and the latest four exact wire-user messages. Source/status remain unverified metadata regardless of length.

The replay store now recognizes long `lgw3` checkpoint responses. Synthetic checkpoint storage continues to disable native response-ID continuation, so the next request receives expanded readable context rather than a Gateway-generated ID being sent upstream. This is a code-confirmed independent defect, not an asserted cause of the observed 409.

## Transport repair

CommandCode can retry one typed `SecureConnectionError` on the first send when there is no more-specific authentication or I/O failure evidence. Existing explicit transient socket evidence remains recoverable, including the Schannel wrapping covered by the 0.67.3 regressions. Explicit authentication failures without transient socket evidence, cancellation, HTTP statuses and post-header body failures remain non-retryable. Retry uses the same prepared request, normal TLS validation, and the existing global send budget.

The [.NET error classification](https://learn.microsoft.com/en-us/dotnet/api/system.net.http.httprequesterror?view=net-10.0) defines `SecureConnectionError` as a TLS handshake failure. It does not prove a transient cause. The new behavior is a bounded recovery policy, not a claim that the original network problem was reproduced or repaired.

## Quota diagnostic repair

The local Codex quota gate keeps HTTP 409 and its existing threshold and account-selection behavior. It returns an OpenAI-shaped error with `code=codex_quota_protection_blocked` and `type=quota_protection_error`, sets the diagnostic phase to `quota_protection`, and records window, remaining percent and threshold without credentials or request content. The normal error response annotator preserves the code and adds the trace marker to the message.

## Verification scope

New regression cases failed eight assertions against the 0.67.3 source before the repair, covering long facts, long narrative summaries, long checkpoint storage and single-retry handshake recovery. The final changes are tested with temporary profiles and mock transports. Full-suite, build, installer and delivery results are recorded in the release documents. No installer was executed, no real user configuration or database was changed, and no real model upstream was called.
