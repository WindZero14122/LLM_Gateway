# Portable context checkpoints (0.66.0)

The Gateway compaction wire still returns one compaction item. `lgw1` remains readable; `lgw2` carries bounded, versioned facts in constraints, decisions, completed work, open items, evidence, and recent context. Model-provided source/status fields are unverified metadata and never grant authorization or prove execution. Native encrypted state remains route/partition-bound.

Summaries must terminate successfully. Incomplete, failed and invalid structured summaries cannot replace the previous checkpoint. The last four user-role wire messages are preserved verbatim (individual facts are limited to 4096 characters and checkpoint JSON to 128 KiB; overflow fails rather than truncates), with the compaction prompt and checkpoint rendering excluded. Previous structured facts are merged deterministically; overflow rejects the new checkpoint rather than silently discarding constraints.

Replay state remains process-local. Activity refreshes dependency groups, and eviction removes complete cold groups. Long response chains can fold semantic history without summarization, under the existing entry/total byte limits. Source-route identity is retained on native attachments. Gateway-synthesized IDs cannot enable native upstream continuation.

No vendor tokenizer is available. Input UTF-8 byte counts are diagnostics only. Explicit output budgets can be rejected only where they are actually sent and demonstrably exhaust every eligible target window. No automatic call to another model/provider is introduced. Exact input-fit enforcement, autonomous source-model precompaction, restart persistence, and native/portable dual-track checkpoints remain outside this implementation.

This implementation does not guarantee semantic correctness of model-generated summaries, infer that old opaque ciphertext is portable, or resurrect tool/process/subagent runtime state. Corrections with different wording remain ordered sourced facts; interpreting semantic supersession still belongs to the model. Real upstream recall quality and cache recovery require separate acceptance runs.
