---
created: 2026-12-21
updated: 2026-12-21
summary: Apple TV offers Skip Intro and Next Episode at marked times and lets the viewer choose what to do when an episode ends.
components: [src/apple]
---

# Apple TV episode actions

An episode opened from the [series screen](../apple-series-browsing/feature.md)
carries its series identity and episode numbers into the player. AVKit shows
**Skip Intro** during the marked opening. Selecting it seeks to the end of
the opening. A button with the next episode number appears from the start
of marked end credits when a local successor exists. The short captions fit
the native overlay in English and Russian. Neither action runs automatically.

The player checks the current time five times per second while playing marked
content and checks again on selection. Seeking back can restore a button.
The end of each interval is exclusive, so a marked post-credits scene can
play without a button. AVKit controls the visibility of contextual actions
alongside its transport controls. The Ask panel suppresses both actions.

At [natural completion](../apple-client/feature.md#playback-completion), a
viewer with a successor can choose Next Episode or Close, even without any
markers. If the file ends before the episode list arrives, the viewer can
close the player while it waits. Movies and episodes without a successor
return to their details.

## Timing data

The client fetches the [IntroDB snapshot](https://api.introdb.app/open-data/)
independently of playback. It sends no title identifier, episode number or
server credentials to IntroDB. The compressed file lives in the device cache.
Concurrent reads share a refresh. A successful download is fresh for a day.
The player uses matching cached markers immediately during a refresh.
A lookup without usable markers waits for the new snapshot.
On failure the client keeps any valid previous copy and retries after 15
minutes on demand. Download and decompression limits are 8 and 48 MiB.

The lookup uses the series IMDb ID and positive season and episode numbers.
Specials and combined files have no timed actions. The player rejects
duplicate or overlapping segment data, confidence at or below 0.5 and times
outside the selected file. The marked end of the credits or a later scene
must be within five seconds of the file duration. An opening on its own
can only be checked for bounds. Different edits of similar length can
still have different timings. No percentage of the runtime triggers a button.

Contains data from IntroDB (introdb.app), available under the ODbL.
The attribution also appears in Settings.

## Episode order and history

The existing authenticated episodes endpoint lists local files across
seasons. The player follows the episode number after the last one covered
by the current file, even on a rewatch. It skips no known gaps and rejects
ambiguous ranges. With no later local episode in a regular season it looks
for episode one of the immediately following season. A missing season tail
can look like a finale. Specials stay in their own season.

The client requests the next title and playback plan only on selection.
An unsuccessful request leaves the original viewing intact. After a successful
resolution, Next Episode counts the remaining credits as skipped to the end.
Both this action and natural completion report the longest local edition's
duration, which the server uses to determine whether the episode was watched.
The buttons always follow the selected edition's timeline.
The next episode starts at its saved resume point or at the beginning, using
its own default version order and server track preferences. Each viewing
owns its session and serializes progress before its final stop. Manual Back
reports the actual position. The title screen follows the current episode.

## Testing Expectations

- Run the MediaKit suites for marker boundaries, invalid data, caching,
  season transitions, gaps, combined files and overlapping playback sessions.
- In the tvOS simulator, select both AVKit actions with the remote, let an
  opening play through, and verify an unmarked episode waits for input at
  the end. Verify the finale has no next action. Check the session IDs and
  stop positions across remux, direct play and manual dismissal.
- Build the Apple TV target and check the localized controls on device.
