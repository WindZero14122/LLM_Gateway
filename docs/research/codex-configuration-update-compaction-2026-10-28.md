# Codex configuration updates and compaction failures — 2026-10-28

## Incident evidence

- `GW-68a3381dd68b4445a8232fec6d5cf4e4`: Gateway 0.63.2, first-party Codex OAuth Responses, portable context enabled. Preparation rejected `input[300].type` before sending upstream. The request had 301 input items. The matching local rollout recorded `{"type":"configuration_update","reasoning":{"effort":"low"}}` at 09:17:33 UTC, eight seconds before the rejection. Only this control item's structure was inspected; conversation bodies and opaque state are not included here.
- `GW-911b4945b6344786af4d6db30d652f58`: Gateway 0.63.2, CommandCode / `deepseek/deepseek-v4.1-flash`, remote compaction. The prepared upstream request retained 302 function calls and 302 results. The upstream returned HTTP 500 after 7.5 seconds; the endpoint replaced that failure with HTTP 502 `compaction_summary_unavailable`. The diagnostic did not retain the upstream error body, so the provider's internal failure cannot be reconstructed.

## Owning sources

- [Codex ResponseItem schema](https://github.com/openai/codex/blob/main/codex-rs/app-server-protocol/schema/typescript/ResponseItem.ts) declares `configuration_update` with `reasoning`.
- [ConfigurationReasoning](https://github.com/openai/codex/blob/main/codex-rs/protocol/src/models/configuration_update.rs) defines its `effort` field.
- [Codex reasoning effort state](https://github.com/openai/codex/blob/main/codex-rs/core/src/session/reasoning_effort.rs) pins the root request effort for a context window and appends trusted configuration updates when the selection changes. Successful compaction retires the overrides; a later root value can establish a new baseline. A third-party projection must therefore use the last surviving update, rather than the older root baseline.
- [Official compaction guidance](https://developers.openai.com/api/docs/guides/compaction) describes carrying compaction output into later input. Native opaque compaction remains source-route-only; Gateway summaries retain their existing envelope handling.

## Repair boundaries

Validated configuration updates retain their order in portable snapshots and survive first-party native forwarding. A third-party upstream receives an upstream-only projection of the latest update into `reasoning.effort`; the controls are removed from that outbound input, while other reasoning options survive. Unknown input types and malformed controls continue to fail explicitly. No global unknown-item passthrough is introduced.

Compaction HTTP errors retain their original status, headers and buffered body. A successful response without a usable summary remains an explicit failure and cannot create a completed checkpoint or an empty successful response. CommandCode DeepSeek compaction can retry one HTTP 500/502/503/504 response before delivery, under `AllowRetry`, cancellation and the existing total send budget, using the identical prepared request. This improves recovery from a temporary server failure; it cannot repair a persistent provider error or establish an exactly-once billing guarantee.

Validation uses synthetic upstreams and temporary databases. The original live sessions and real provider behavior still require acceptance after installation.
