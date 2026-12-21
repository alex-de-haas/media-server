---
status: Blocked
created: 2026-12-20
updated: 2026-12-21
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

D3 still needs a physical Apple TV for Siri Remote dictation and a conversation over a
compatible headset with a Live provider. Check the first reply and a follow-up, confirm
that Home stops capture and verify that Resume restores the film's audio.

On macOS, the tvOS 26.5 and 27.3 simulators reproduced a Live session surviving Home.
On 26.5 the pause jumped from 3.36 to 4.00 seconds. After the fix, XCUITest confirmed
that Live disconnected in the background and that reopening Ask after Home preserved
the original position on both simulators. The tests used synthetic media, keyboard
input and a local WebSocket server with captions and PCM audio. They did not exercise
microphone capture or a paid provider.

The 266 MediaKit tests passed. The generated OpenAPI document matches the Swift client.
The prior API run passed 2,413 tests, including the Live relay and authentication tests.

Use synthetic profiles and a stub provider. Check a skipped episode, a later watched episode,
a rewind, an unavailable provider and an unconfigured server. Verify that neither the movie
synopsis nor the current episode synopsis reaches the provider. On the TV check the menu
again after a track switch and close it during a request.
