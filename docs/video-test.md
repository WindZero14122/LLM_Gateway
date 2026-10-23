# Video capability test

The model test center now includes a built-in video test.

## Behavior

- A deterministic, embedded H.264/MP4 fixture is sent as an OpenAI-compatible
  `video_url` data URL. No file picker, camera, download, or user media is used.
- The request asks the model to return `VIDEO_FRAME_READ` only when it can read
  at least one video frame, or `VIDEO_UNREADABLE` when it cannot.
- HTTP errors such as a provider rejecting `video_url` are reported as
  `Inconclusive`, because they indicate protocol/provider capability rather
  than a proven model failure.
- Every HTTP-success result is `Inconclusive`: echoing `VIDEO_FRAME_READ`
  proves neither frame reading nor audio understanding. An exact
  `VIDEO_UNREADABLE` response is described as unreadable; negated, mixed,
  quoted, or ambiguous markers never produce `Passed`.
- Timeout/cancellation is `Inconclusive`; unexpected request/JSON failures are
  `Failed`.

The result stores `assetBytes`, `statusCode`, and a small `judge` value in the
existing `MetricJson` field. The video bytes and prompt/response body are not
written to the database or audit log.

## Limitations

This is a capability smoke test, not a visual benchmark. Providers may expose
different video content schemas or reject data URLs; those cases remain visible
as `Inconclusive` instead of being silently treated as unsupported forever.

The fixture has no audio and cannot establish event order or timestamp quality.
Actual acceptance requires a separate known-content audiovisual fixture where
the prompt does not reveal the expected visual or spoken answers. A model's
manual Video capability or audio-verification setting is never enabled by this
transport smoke test.
