---
status: Blocked
created: 2026-12-20
updated: 2026-12-20
summary: Let viewers ask about earlier episodes and the paused scene from the Apple TV player.
components: [src/api, src/apple]
---

# Viewing assistant

The viewer opens Ask on the current film or episode, asks a question with the system keyboard
or dictation and can follow up without leaving the player. Preserve the exact position and track
choices. Use the existing [native playback](../native-playback/feature.md) identity and server
metadata. The operator grants access to the shared Hosty Live provider and enables Ask. Explain the transfer
before sending. Use a foreground Live voice session while paused. Keep the text option.

## Deliverables

- [x] D1. Answer bounded questions from authenticated viewers using only earlier episodes marked watched by that viewer and dialogue up to the pause. Test filtering, unavailability and provider handling.
- [x] D2. Connect the native API and MediaKit to an Ask control for direct and remux playback. Include follow-up, cancellation, a return to the paused player and explicit resume.
- [ ] D3. Check server tests, contract, docs, MediaKit tests and tvOS build. Exercise the pause, dictation and return flow on Apple TV with movie and series fixtures.
- [x] D4. Use the reviewed Live v1 provider through Core with a fresh named binding for each question. Keep vendor credentials in the provider.
- [x] D5. Exchange live speech through an authenticated, bounded WebSocket with context from this pause. Support dictation and an available tvOS microphone. Stop the session before playback resumes.

## Verification

D3 is blocked on the tvOS SDK, Xcode and an Apple TV. The Windows host can parse Swift
and run the portable MediaKit tests in a Linux container. Both suites pass (14 tests).
The pre-voice Linux API run passed 2,404 tests. The six remaining tests passed with the
manifest, skill and Apple fixtures. The 19 targeted tests after the voice change include
the WebSocket relay and authenticated surface. The OpenAPI hash matches the Swift client.
Tests use local sockets and test doubles for the upstream. No paid calls were made.

Build the tvOS target on macOS and exercise the player with the Siri Remote, a compatible headset and a Live connection before closing D3.

Use synthetic profiles and a stub provider. Check a skipped episode, a later watched episode,
a rewind, an unavailable provider and an unconfigured server. Verify that neither the movie
synopsis nor the current episode synopsis reaches the provider. On the TV check the menu
again after a track switch and close it during a request.
