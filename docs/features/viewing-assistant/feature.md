---
created: 2026-12-20
updated: 2026-12-21
summary: The Apple TV player pauses for questions about watched episodes and recent dialogue through a shared Hosty Live connection.
components: [src/api, src/apple]
---

# Viewing assistant

## Setup and controls

Grant Media Server the optional Core permission `providers.live`. Enable one named Live
connection with `pcm-stream` and `grounded-text` support, for example an OpenAI API connection in Codex
Provider. Turn on **Viewing assistant** (`VIEWING_ASSISTANT_ENABLED`, off by default).
The [native playback](../native-playback/feature.md) resolution carries the optional
`canAsk` flag. Older servers and installations with the feature switched off omit or
disable the action.

**Ask** in the Apple TV transport bar pauses direct or remux playback. A suggested
question only fills the field. These actions can incur provider charges.

- **Ask aloud** sends the typed or dictated question to Live. In the text field, hold the
  Siri button and speak, then release it. System dictation supplies text. Submit the field
  or choose **Ask aloud**. The app plays the spoken reply and shows captions. Dictate a
  follow-up in the same conversation. This mode never opens the app microphone.
- **Open microphone** starts hands-free conversation with a tvOS audio input such as a
  compatible headset. This requires microphone permission and streams voice until the
  session stops. If an input is unavailable, the text field still supports dictation.
- **Text answer** requests a written answer with sources. The panel retains the most
  recent text exchange for follow-ups. **Cancel** cancels a text request.

**End conversation** disconnects Live. **Close** and Back leave playback paused.
**Resume** continues with the same player and tracks. When the viewer returns from Home,
the panel stays paused at the original position. Live stays disconnected until the viewer
starts another conversation. Closing the panel discards the conversation. The app sends
no film audio or video frames.

## Live transport

The paired client opens a bearer-authenticated WebSocket at `/native/v1/playback/live`.
The first message identifies the item, edition, subtitle choice, position in ticks,
microphone mode and optional first question. The server validates the viewer and edition,
builds bounded context and binds to the provider's `/stream` endpoint. The app and
provider use separate credentials. The connection carries mono PCM16 at 24 kHz and
caption deltas. One connection per viewer lasts at most three minutes. The provider
ends a dictation session after a minute without a new question. Closing or resuming
playback and moving the app to the background stop the stream.

The initial Live history prioritizes recent completed dialogue, question matches and
coverage across watched seasons. Live can answer from general knowledge when summaries
are incomplete. Instructions discourage spoilers, guesses and unsupported identification.
The cutoff applies to supplied context. The model can still make mistakes.

## Evidence and privacy

For a written answer, authenticated viewers call `POST /native/v1/playback/ask` with the item and source IDs,
position in ticks, optional subtitle stream ID, question and optional previous exchange.
The server allows six requests per minute per viewer. A question has at most 500 UTF-16
code units. The server checks the item, source and position on every request.

- Episode context uses the same profile's played flag and earlier published episodes
  of the same series. It excludes specials, skipped episodes and combined episodes
  overlapping the current one. Among up to 300 recent candidates it prefers matches
  with question terms, then recency. Up to 48 summaries are included, each clipped
  to 600 characters. A played flag can also reflect a manual mark.
- Dialogue covers the last 90 seconds through the pause and up to 24 completed cues.
  The selected track has priority. The server can use another readable text track,
  including external subtitles or an indexed Matroska track. No movie or current
  episode synopsis is included.
- Media Server sends the title, season and episode numbers when applicable, playback
  time, evidence, question and previous exchange to the provider. The provider can
  forward this text to OpenAI. File paths and viewer IDs stay out of the model input.

The backend discovers one compatible named Live v1 implementation and requests a fresh
credential for its app, installation, key and implementation ID. An ambiguous directory,
changed binding or revoked permission fails closed. Only the provider receives the question
and short-lived credential. Text mode accepts answers with known source labels, such as
`S01E03` and `00:18:41`. Labels help verify an answer but cannot guarantee its accuracy
or the absence of spoilers. Missing evidence returns 422. Provider failures return 503.

## Testing Expectations

Use synthetic users, a mock Core and a mock provider. Cover a rewatch, another viewer,
missing metadata, a changed binding, incorrect citations, rewinding and both subtitle
formats. Check the generated OpenAPI fingerprint and MediaKit transport tests. Exercise
direct and remux playback, focus, dictation, cancellation, track switching, Back and
Resume on Apple TV. Check the first spoken answer and a follow-up with Siri dictation
and a tvOS microphone. Verify that disconnection stops audio capture and restores playback.
Press Home during Live and check that the socket closes before the app returns. With and
without Live, compare the pause time and reported progress before Home and after reopening
Ask. Check that Back stays paused and only Resume continues playback.

On a physical Apple TV, repeat the pause, question and resume flow with both a film
and a series. Use the Siri Remote for dictation and a compatible headset for microphone
input. Confirm that Home stops capture and that Resume restores the original audio track.
Simulator tests with keyboard input and a local WebSocket server cover captions, PCM
playback and pause restoration independently of the microphone.
