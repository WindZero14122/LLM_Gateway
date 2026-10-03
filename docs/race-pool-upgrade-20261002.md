# Competition Pool Upgrade 0.38.0

## 0.39.0 Card Interaction Update

Pool cards own member management. Competition and Fallback each expose a searchable, provider-grouped checkbox model picker; selected models are appended in a batch and cannot appear in both stages. Existing pools retain their members when only base settings are edited, while new pools start empty and disabled.

Members are always active. The former member toggle has been replaced by a drag handle at the same position, and ordering is constrained to the member's current stage. Removing the last competition member automatically disables the exposed pool. Data migration `202610030021_EnableRacePoolMembers` enables previously disabled members once; it changes data only and leaves the schema unchanged.

Unknown capabilities, internal reuse, delete, and pool enablement share one right-aligned card row. The warning copy is collapsed by default behind a circled information toggle. Clicking the card body opens the base settings editor; interactive children stop the card tap.

### 0.39.1 Layout And Drag Cleanup

The outer pool ListView and both member ListViews now use transparent, borderless containers with zero item padding. The pool summary row was removed, and the card footer is a left-aligned single row containing unknown capabilities, internal reuse, delete, and pool enablement.

The drag glyph is non-hit-testable so it cannot intercept pointer input. Native ListView reordering remains enabled on both member groups, and `DragItemsCompleted` persists the current collection order and stage priorities.

## Routing Contract

Each explicit pool owns one public downstream model ID. Members reference existing ProviderModel IDs and belong to Competition or Fallback, never both. Existing standalone provider model visibility is not changed.

Competition starts eligible members in parallel and selects the first meaningful text, reasoning, or tool arguments. Only when this stage fails does Fallback start. Serial fallback follows configured priority and stops on success; Race fallback launches the fallback group in parallel. Missing, disabled, or capability-incompatible members are excluded before execution.

The two first-output deadlines default to 30 seconds and accept integers from 1 through 86400. A deadline includes concurrency-gate waiting. It is disarmed before publishing a winner; provider overall timeout and client cancellation remain active. Client cancellation never starts fallback.

Non-streaming downstream requests use streaming competition internally, then buffer a bounded complete winner response. Failure before delivery permits fallback. Streaming downstream requests never switch after delivery; truncation is recorded as failure and the connection is aborted without appending JSON or inventing completion. No pool can guarantee success if every configured upstream fails.

## Protocol And Reuse

Candidates execute through the existing direct provider adapters, retaining provider identity, pricing, configured protocol, credentials, and optional legacy member upstream-model override. The bounded Pipe wakes its reader before writing large first frames, preventing backpressure from blocking OpenAsync.

Both Chat Completions and Responses are supported. Responses uses the existing tool-name mapping and a bounded, credential-partitioned conversation replay store; previous_response_id is resolved locally rather than sent to an arbitrary winning supplier. Missing, expired, foreign-account, or foreign-pool history returns 409. Cache is process-local and does not survive restart.

Internal reuse defaults off. When enabled, the pool becomes an explicit choice for inspiration review/merge and MCP vision. Trusted process-local execution uses the same race path; no external header bypass or Local API Key dependency is introduced. Turning the switch off does not silently replace a saved internal choice.

Codex catalog capability declarations use enabled members' shared tool/vision/reasoning support and smallest context window. Pool mutation reloads the gateway before refreshing an active Codex integration.

## Persistence And Accounting

Migration: 202610020020_RacePoolFallback. Existing pool IDs, public IDs, and member ordering are preserved; old members become Competition, fallback starts empty, and pools already selected by internal settings retain reuse. Pool options and stages are stored in SQLite. Attempts add nullable PoolStage and FailureReason; historical usage is not rewritten.

SaveRacePoolAsync saves a pool and its one public mapping in one transaction, validates member references and ID collisions, and refuses to replace a Direct or another pool's mapping. Public-ID rename updates only matching Inspiration.ReviewModel and Mcp.VisionModel settings in that transaction.

One logical request contains all started upstream attempts. Competition and fallback stages, cancellations, first-output measurements, failure reasons, known token usage, and known costs remain available. Unknown usage is not replaced with zero; racing may incur charges for losing attempts.

## Acceptance

Final full suite: 862/862 on October 2, 2026 with normal local loopback permission. Restricted execution previously passed 859/860, with only the existing OAuth callback listener permission failure; two large-frame regression cases were added before the final run. Evidence: tmp/race-pool-validation/final/WindZero_LAPTOP-EEROLNCA_2026-10-02_17_11_42_net10.0.trx.

Production WinUI Release and isolated preview build succeeded. Preview links the actual editor source and uses only fixture-data under tmp/race-pool-ui-preview plus dummy .invalid suppliers. It was started and then closed, but computer-use returned node_repl unavailable, so no screenshot, clicking, or production desktop acceptance is claimed. No real supplier/Codex acceptance, installation, production data migration, or remote push was performed. Installer details are recorded in HANDOFF.md.

External primary-source search was attempted for reliability patterns but returned no usable results in this session; implementation reuse and verification rely on the repository's provider/protocol contracts and local regressions, not unverified external citations.
