# Local Gateway activity reporting

This is an optional Windows activity marker, not a transcript, provider request, external service, or automatic monitor of Dot subagents. The desktop app must opt in and run the same-user local broker; the gateway HTTP proxy may stay stopped. Host disconnects must not block normal work.

A coordinator supplies disposable random UUIDs for Reporter and each marker Id. Run "lg-progress submit" with private redirected UTF-8 stdin, close stdin after one JSON object, and never pass payloads or capabilities as arguments or echo them into command logs, chat, or shared files. Exit 0 means applied or duplicate, 2 means malformed CLI input, 3 means unavailable, 4 means a rejected command.

- Start: Reporter + Command with Action=Start, Id, Sequence=1, Category, Role, and Stage. Optional ParentId identifies a live parent with the same Reporter. Optional Label is a short display label, never a prompt, path, command, output or secret. RequestedModel and RequestedEffort represent dispatch intentions, not observed execution.
- For a coordinator with a known requested model ID, send `RequestedModelId` on Start (for example, `gpt-6.2-astra`), not a name or an enum value. Omit legacy `RequestedModel` when sending it; keep `Inherited` for inherited dispatch. The desktop resolves the ID against the successful OpenAI OAuth model lists already fetched in the supplier flow, even for models not imported. The tool never fetches a list. If no list has been loaded, the desktop can show a narrowly formatted GPT version ID as unverified. This is not proof of which model actually ran. Older brokers do not accept `RequestedModelId`; leave it out when interoperating with them.
- Update: same Reporter and Id, greater Sequence, Action=Update, and Stage. Use a new sequence to record a true lifecycle transition or explicitly refresh active status.
- Finish: same Reporter and Id, greater Sequence and Action=Finish. Finishing a parent removes its children. Closed rows are hidden; tombstones are bounded and temporary.
- Scoped child close: assign a fresh ChildCloseCapability UUID at creation of that child. The child sends only a ChildFinish object under the root JSON object, with the matching Id and Capability. It can only clear that child. The capability expires within 30 minutes without extension; otherwise the coordinator can still finish. If no private stdin sink is available, leave completion to the coordinator.

A label can contain one ordinary decimal point between ASCII digits, for example `Astra 6.2`. A period cannot start or end a label, appear next to a non-digit, or appear more than once. Do not submit paths or network addresses. The middle dot (`·`) remains supported as a label separator.

Stage values are Working, Checking and Blocked. After five minutes without an accepted new update, a row is stale; after fifteen minutes it disappears. Disabling the feature and app exit clear all activity. No board history, transport URLs, provider calls, or logs are created by this tool.

The standard x64 and ARM64 installer puts lg-progress.exe next to LLMGateway.exe. Invoke it by its installed full path from the same Windows user; the installer does not add it to PATH or install any service. The companion shares the desktop's self-contained .NET runtime, so it does not require a system .NET installation.
