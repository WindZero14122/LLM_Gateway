# Antigravity Codex instruction-template rate limit

Date: 2026-10-04

## Symptom

Codex 0.160.0 selected an Antigravity OAuth model through the gateway. Small
ordinary downstream requests succeeded, but Codex requests failed with
`exceeded retry limit, last status: 429 Too Many Requests`. The gateway audit
classified the failure as `antigravity_rate_limited`, not quota exhaustion or
capacity exhaustion.

## Controlled comparison

The same Codex CLI, model, workspace tools and user input were used. The only
intentional difference was `model_messages.instructions_template`:

| Instruction template | Request bytes | Decoded request bytes | Result |
| --- | ---: | ---: | --- |
| Bundled Codex template, 21,459 chars | 60,411 | 237,492 | HTTP 429 `antigravity_rate_limited` |
| Compact engineering template, 94 chars | 52,293 | 215,945 | HTTP 200, 53,496 input tokens |

The tool declarations were 174,666 JSON characters in both requests. The input
payload was approximately 34,522 characters in both requests. A second real
tool round with a 739-character compact engineering template also succeeded:
both HTTP requests returned 200, the continuation reported approximately
129,139 input tokens, and the returned `thoughtSignature` remained present.

## Conclusion

The trigger is the full Codex instruction template, not the Responses-to-Chat
conversion, tool schema, total input token count, thought-signature replay, or
the user's small prompt. Antigravity accepts the compact engineering guidance
while continuing to limit the bundled template on this account/model path.

The gateway therefore exposes compact instructions only for Antigravity Codex
routes and only overrides a routed model's inherited template when the gateway
provides non-empty compatibility instructions. Other providers retain their
existing catalog behavior.

## Follow-up: session switches and request-scoped instructions

The catalog override alone does not rewrite instructions that entered a
portable conversation snapshot before the switch. Responses `instructions` are
request-scoped and are not inherited through `previous_response_id`, so the
replay store now keeps them out of `SemanticItems`; explicit system/developer
messages in `input` remain ordinary conversation history.

Before Antigravity sends a request, the gateway also checks system/developer
text for a complete known Codex base-template prefix by normalized length and
SHA-256 fingerprint. A verified prefix is replaced with the compact
engineering instructions, while unknown templates, appended project rules,
user messages, tool payloads, and signature extensions are left unchanged.
This keeps the compatibility boundary at the actual Antigravity adapter and
does not alter mixed race-pool candidates from other providers.
