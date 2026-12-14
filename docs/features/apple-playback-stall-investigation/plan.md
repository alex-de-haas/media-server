---
status: In Progress
created: 2026-10-02
updated: 2026-12-14
summary: Find and fix why Apple TV playback occasionally freezes or loses audio, one symptom at a time.
---

# Apple Playback Stalls and Audio Dropouts

## Goal and owner direction

Identify why playback on Apple TV occasionally freezes or loses audio, establish
which component is responsible for each symptom, and verify targeted corrections.
The owner resumed this investigation on 2026-12-14 for the native tvOS client.
Use Starship Troopers (1997), the 66 and 85 GB editions. The earlier baseline was server 0.100.2.
Compare the same remux and tracks on the physical Apple TV. Keep production
services unchanged and keep the work local.

## Reported problems

The owner described two problems on 2026-10-02. This section records the
initial observations. The December device results follow below.

1. **Playback freezes**, with two observed recovery patterns:
   - A severe freeze lasts several seconds, followed by a brief dark screen;
     the picture then returns and playback resumes. The owner perceives this as
     the system detecting the stall and reloading the stream.
   - A shorter hitch clears by itself without the visible dark-screen restart.
     It may share the same cause and recover before a watchdog intervenes, but
     the relationship between these patterns is unconfirmed.
2. **Audio disappears while video continues normally.** Seeking approximately
   ten seconds forward or backward restores sound. After seeking backward, audio
   is present at the same media position that was previously silent. Record both
   the first loss and replay of that interval when reproducing the problem.

The owner suggested MP4 composition/packaging as a possible explanation for the
audio problem. This is a hypothesis only; neither a packaging defect nor a shared
cause with the freezes is established. Working buffers do not rule out client,
player, network, server or storage faults.

## Baseline and target behavior

[Apple playback buffering](../apple-playback-buffering/feature.md) provides disabled,
memory and disk cache modes with common player/network diagnostics and retained
stall/recovery snapshots. Its device experiment is complete; it does not establish
stall-free playback or a root cause.

The target is evidence-backed correction of the observed interruptions. Keep client
loading, AVPlayer behavior, network delivery, server range/remux processing and
storage latency as candidate boundaries until measurements distinguish them.
Do not assume that a larger buffer or a packaging change is the remedy.

## Device evidence, 2026-12-14

The paired AppleTV11,1 runs tvOS 27.2.1 over Ethernet with HDMI audio. Xcode 27.2 ran Debug 0.16.3
from the local Apple client at 0f25d66. Hosty reports Media Server 0.101.1.
The read-only trial uses the normal playback resolver and PlayerView without
watch-progress reporting. Each mode gets a fresh item starting at zero on the
same resolved remux for 105 one-second sampling intervals. The catalog title
is Звездный десант (1997). The larger source is 85,183,165,404 bytes,
Dolby Vision profile 7, hvc1, Russian AC-3 (audio index 0), subtitles off. Dynamic range metadata
on the source does not establish what the TV displays.

In the original Disk run, delivery stopped at 12.96 and 83.11 seconds with
zero pending requests. Prefetch continued during the first stop. The six
still readings triggered item replacement with 1.59 and 3.28 GB ahead,
respectively. This explains the repeat initialization. Short stalls also
occurred while the next requested byte was cached and the one-second grant
was spent. A separate Memory issue discarded the startup window for a
mid-file probe. A synthetic open request plus three midpoint reads lost its
cached data on the very first probe. Disk stalled without any window reset.

The captured server tail during Disk included 86 full-size range responses
with a median of 677 Mbit/s. This is a sample, not the entire session.
The same section played through native HTTP without a stall. AVFoundation
frequently cancelled overlapping reads. In one trace a 138-block read was
cancelled after 64 blocks and the next request began one block after its
start (64 KiB blocks). Altering only the grant interval and throughput, or
giving replacements an initial allowance, still produced long stops.
The first revision keeps live offsets during trim, limits cached delivery to
128 KiB per reader per turn and delays self-scheduled continuations by 1 ms
to let cancellations and parallel reads run. The watchdog stays unchanged.

| 85 GB run | Last position (s) | Stall count | Item recoveries | GETs | Network MB | Delivered MB |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Native HTTP | 105.89 | 0 | 0 | 1978 | 2327 | n/a |
| Original Memory | 101.21 | 1 | 0 | 295 | 1971 | 3697 |
| Original Disk | 85.08 | 7 | 2 | 172 | 4087 | 3562 |
| Revised Memory | 104.77 | 0 | 0 | 544 | 2205 | 2973 |
| Revised Disk | 103.57 | 0 | 0 | 136 | 4226 | 1921 |
| 128 KiB + seek changes, Memory | 104.70 | 0 | 0 | 398 | 1827 | 2635 |
| 128 KiB + seek changes, Disk | 103.81 | 0 | 0 | 186 | 4663 | 2021 |

Counts include startup. Notifications may cluster at one position. GET and
network totals come from the player access log or loader, sampled separately
from delivery. The original Memory run reset the window three times. With Disk
the play head traversed both prior freeze points without replacement.
Revised Memory had zero window resets, but more separate fetches and higher
network traffic. Its four dropped frames were already counted at startup.
The revised Disk run recorded zero dropped frames. The last two rows repeat
the test after the seek changes below, with the original watchdog active.
Both traversed the earlier stalls without a single stalled notification or
replacement. Memory recorded five dropped frames at startup. Disk recorded
none, but two window resets during early midpoint reads added network I/O.
The initial reader fix prevents eviction of a pending in-window read. It
does not identify every speculative read between requests.

### Seeking and track checks

For the 66,776,667,466 byte edition the URL resolved with Dolby Vision
profile 8 and Russian AC-3 and SubRip (both index 0). The player reported
dvh1 with HDR, ac-3 and selected tx3g. The owner confirmed picture, sound,
subtitles and Dolby Vision during the device checks. No independent audio
capture was made. These checks do not reproduce the historical audio-only
dropout or establish that a profile 7 source is output as Dolby Vision.

The 75-tick trial made exact seeks +10 s, −10 s and to 1320 s before ticks
28, 42 and 55. Each mode used the same resolved stream within a series.
All seeks completed. The first delivery change alone left the window
vulnerable to backward probes after a seek. Memory jumped from a window
near 220 MB to 13.7 MB, then back to 278 MB. Disk waited through 36 reads
before moving for the long jump. Stall notifications clustered in the first
seconds after landing. They are not counts of distinct visible freezes.

| 66 GB seek run | Stall notifications | Item recoveries | Last position (s) |
| --- | ---: | ---: | ---: |
| Native HTTP | 1 | 0 | 1340.63 |
| Memory with delivery change | 15 | 0 | 1339.89 |
| Disk with delivery change | 18 | 0 | 1339.55 |
| Memory with active reader protection | 1 | 0 | 1340.87 |
| Disk with active reader protection | 0 | 0 | 1340.28 |

Only pending reads can now move the window, in either direction, after
400 ms of quiet. The one remaining Memory notification followed the jump
to 1320 s, as in the native run. Both caches still revisited the first
seconds between bursts of play-head reads. The next change protects a
recently used window from those distant startup reads for two seconds.

The 128 KiB resume check started directly at 1320 s with the same track choices.
Over 40 one-second intervals, Memory reached 1358.90 s and Disk reached
1358.92 s. Neither recorded a stall, item replacement or playback error.
The loader repositioned its window three times per mode. Memory reported
six dropped frames and Disk five. This checks resume separately from the
earlier three-seek sequence. Repeating all three seeks with that change yielded zero stalls and zero
replacements in Memory (1340.87 s) and Disk (1340.43 s).

### Longer playback

The seven-minute Disk check on 85 GB with 128 KiB slices exposed another
stall at 171.84 s. At that instant the cache held 3,259 MB ahead with no
pending request, reset or storage failure. The first reset came *after*
the stall. Item replacement was followed by 7.45 s of accumulated delay
against a monotonic clock. A short hitch near 414 s took that to 7.88 s.
The run ended with four stall notifications, one replacement and zero
errors. The two shorter successes were insufficient.

The next trial limits continued reads to one 64 KiB block per scheduled
turn. Unrelated requests and refill callbacks previously advanced all old
reads even while their continuation timer was pending. In a queue test,
an overlapping audio request led to 262,144 video bytes delivered before
cancellation. With the new limit, only the first 65,536 bytes are handed
over and the parallel audio request still completes immediately.

At 64 KiB the first two short stalls occurred at 39.40 and 41.74 s.
One request was pending at each notification. Neither was out of quota.
A third notification at 172.29 s showed no pending request. It cleared
without recovery, with 1.31 s of accumulated delay at that point. The
request history included concurrent single-block reads and cancellation
of a 28-block read after 21 blocks. The full 420-tick run reached 421.61 s
with six notifications, zero recoveries and a cumulative delay of 2.39 s.
The smaller delivery unit alone did not prevent short interruptions.

### AVPlayer controls

A direct run stopped moving at 132.48 s with no error or stall indication.
The viewer reported leaving the app, so exclude this run. Subsequent
trials log foreground state, player rate, time control status and wait
reason alongside the independent monotonic-clock measurement. After the
first positive media time that measurement compares elapsed time with
the advance of the play head. It is valid only for continuous runs.

Requesting five seconds of forward buffering on the same custom asset
did not produce five seconds of coverage. At 60, 90, 120 and 150 samples
the estimate was 1.29, 1.49, 1.86 and 1.72 s. At sample 150 the loader
had delivered 5,321 MB versus 2,678 MB with the default. Its window
stopped advancing. At 171.69 s AVPlayer reported waiting to minimize
stalls, with 0.09 s playable. The first and third short stalls were at
36.08 s and 287.19 s. At sample 300 the 3,288 MB window still reported
3,280 MB ahead. Past 312 s the loader started fetching large numbers of
ranges beside the pinned window. The separate fetch count rose from 23
at sample 300 to 993 by sample 338, with 78 stall indications. This is
a regression introduced by the experiment. The entire 420-sample run
ended with 91 stall indications, 76 dropped frames and 9.29 s of delay.
Keep the default setting.

An independent direct run with the app active and default buffering
stopped at 74.732 s and reported a stall. AVPlayer held the requested
rate at 1 but reported waiting to minimize stalls. Empty and full buffer
flags were both set and likelyToKeepUp was false. Playback never resumed.
By sample 210 cumulative delay reached 139.24 s. The access log stayed
at 1,393 requests and 1,546 MB. The server tail ended in an aborted
response for media near 82 s, with no request left open. There was no loader,
client cache or guardian on this path. This makes the custom delegate
unnecessary for a severe stall. It does not distinguish an AVFoundation
issue from an interaction with the remux or network.

The installed tvOS SDK's AVPlayer.h recommends disabling automatic waiting
when the delegate supplies media bytes. Test this directly, watching for
a paused state with zero rate on underrun. A paused player also counts as
a failed test. Defer the experimental local HTTP bridge, since the same
failure was reproduced with AVFoundation's native HTTP reader.

With automatic waiting disabled, Disk ran until 171.708 s. The player
then paused at rate 0 (foreground app, no user action in the test), with
0.089 s playable and 3,261 MB in the cache. The test switched modes after
four stopped samples. This is a failure, even though no watchdog fired.
Keep automatic waiting enabled and compare selected audio tracks across
the 172 s boundary using the normal server track selector.

The direct 210-sample test with automatic waiting disabled reached
212.04 s without a stall. The Disk pause makes the blanket setting
unsuitable for release. Keep both AVPlayer settings at their defaults.

### Switching the same asset to on-demand reading

Repeat the Disk run from 147 s for 53 one-second intervals. Within each
pair only the content information flag `isEntireLengthAvailableOnDemand`
changed. Media selection, 64 KiB cache deliveries, the recovery policy
and the server remained the same.

| Source and tracks | Earlier stalls / recoveries | On-demand stalls / recoveries | On-demand final position |
| --- | ---: | ---: | ---: |
| 85 GB Russian AC-3 | 6 / 0 | 0 / 0 | 198.55 s |
| 85 GB English E-AC-3 | 4 / 1 | 0 / 0 | 198.69 s |
| 66 GB Russian AC-3 and subtitles | ≥2 / 1 by sample 40 | 0 / 0 | 198.65 s |

The English track previously stopped at 171.197 s. In the Russian 85 GB
pair the loader delivered 456 MB instead of 932 MB by sample 50. The
identical range provider can produce different request patterns depending
on what the player expects about availability. This implicates scheduling
of progressive reads on these assets. The native HTTP stop rules out a
requirement for the delegate. Neither test establishes an Apple defect.

[Apple's flag](https://developer.apple.com/documentation/avfoundation/avassetresourceloadingcontentinformationrequest/isentirelengthavailableondemand)
describes immediate access to all data. The local optimization assumes a
fast LAN origin serving a fixed MP4 by range. A private host and valid
headers cannot guarantee immediate access during a network or disk delay.
The final client requires a local host, an unredirected HTTP(S) HEAD 200,
a positive length, MP4 MIME type, ETag and byte ranges. Remote and unknown
origins keep progressive scheduling. Direct play and cache-off use native
HTTP and remain outside this correction.

The diagnostic overlay at 44 s showed 7,724.6 s of loaded time and just 3.38 GiB
received. The reported range extended to EOF. The revised overlay charts
cache bytes ahead in MiB and suppresses the meaningless minimum for these
assets. Open requests still receive a bounded allowance even when the player
reports the entire timeline. Evaluate continuity using position versus uptime,
stalls, item replacements and errors. Frame drops were unavailable on this
path and are recorded as unknown.

### Continuous playback with on-demand reading

Starting at zero, the 85 GB Disk trial reached 425.21 s over 420 samples.
After startup the play head tracked elapsed time within 1 ms at the
one-second readings. It crossed 12.96, 83.11, 171.84, 287.19 and 414 s.
There were no stalls, item replacements, errors, cache failures or window
resets. At the last sample the process reported 92 MB resident, 3,266 MB
ahead, a 3,924 MB window, 7,785 MB received, 3,649 MB delivered and 233
GETs. Only one separate fetch occurred. This trial used the immediate
availability flag before the LAN gate and diagnostic graph change.

Memory on the same 85 GB source reached 211.27 s in 210 samples. No
stalls, replacements, errors or accumulated delay appeared. At sample
180 the Memory and Disk trials had both delivered 1,497 MB. Memory had
115 MB ahead versus 3,270 MB on Disk. The successful traversal of 171 s
therefore did not depend on having several gigabytes in the cache.

On 66 GB with the selected Russian AC-3 and tx3g subtitle track, repeat
the same three seeks. Both modes reached all targets, including a cold
jump to 1320 s. The numbers below time completion of the seek call.
They do not measure the first displayed frame or audible sample.

| Cache | +10 s | −10 s | To 1320 s | End position | Stalls / recoveries / errors |
| --- | ---: | ---: | ---: | ---: | ---: |
| Disk | 0.38 s | 0.49 s | 0.90 s | 1340.38 s | 0 / 0 / 0 |
| Memory | 0.46 s | 0.71 s | 0.47 s | 1340.54 s | 0 / 0 / 0 |

### Final LAN and overlay check

With the LAN check, on-demand grant handling and revised overlay together,
both caches selected on-demand access on both sources. Each of the four
runs finished with zero stalls, recoveries and playback errors. In both
85 GB repeats starting from 147 s the play head tracked elapsed time after
startup within 1 ms at the sample points. Disk reached 197.92 s and Memory
reached 198.75 s. At sample 12 the chart recorded 983.25 and 119.53 MiB
respectively and neither retained a synthetic minimum.

On 66 GB both modes reported dvh1 with HDR, AC-3 and selected tx3g. All
six seeks completed. The jumps to 1320 s took 0.96 s in Disk and 0.45 s
in Memory. The revised overlay matches the 43.90 s Disk sample
(87 GETs, 253 MB resident, 2,878 MB ahead). The chart showed a 2,745 MiB
scale. The long seek moved the disk window once, with 116 MB ahead at
1320.34 s and 2,194 MB ahead at 1340.34 s. At this point the test
explicitly closed the item and started Memory, which ended at 1340.14 s.
The earlier owner confirmation of Dolby Vision, sound and subtitles on
this source preceded the scheduling change. These logs confirm track
selection but cannot verify physical audio output or the display mode.

## Deliverables

### Phase 1 — reproduce and localize

- [x] D1. Record a reproducible source/track selection, playback position and observation
  duration, exact client/server/tvOS versions, device, network path and cache mode.
- [x] D2. Reproduce and distinguish the severe freeze/dark-screen recovery and the
  shorter self-recovering hitch; identify the actual recovery trigger from logs.
- [ ] D3. Reproduce audio loss with uninterrupted video, recording the selected audio
  track, output route, seek direction/distance and sound at the same position after replay.
- [x] D4. Capture diagnostic snapshots at freezes and recoveries and correlate them
  with timed server requests and storage/network observations. Record any missing
  telemetry needed to distinguish the candidate boundaries.
- [x] D5. Compare disabled, memory and disk cache modes on the same remux source under
  controlled conditions; account for direct play bypassing the application cache.
- [ ] D6. Establish the failing boundary and supported root-cause hypothesis for each
  problem, including competing explanations and reproducers suitable for validating
  corrections. Determine whether the freeze variants and audio loss share a cause.

### Phase 2 — correct and verify

- [x] D7. Define the smallest evidence-supported correction and its affected components
  before implementation; coordinate with their existing plans without duplicating work.
- [x] D8. Implement the correction and appropriate regression coverage, preserving
  source/track selection, seeking, resume and bounded resource use.
- [ ] D9. Repeat the failing device scenario and baseline comparisons; record stalls,
  recoveries, audio continuity and observation duration. Automatic recovery alone
  is not uninterrupted playback; seeking to restore sound is not a fix.
- [ ] D10. Update affected reality documentation, record verification and version outcomes,
  remove this plan after all deliverables are complete, and regenerate the docs index.

## Interactions and open questions

The [Apple client](../apple-client/feature.md) owns player/loader behavior and
diagnostics; [remux streaming](../remux-streaming/feature.md) owns virtual media
delivery. Its [existing plan](../remux-streaming/plan.md) retains its format and
load-test deliverables. This investigation owns the reported intermittent freezes
and audio loss, including their possible relationship.

Two independent contributions are supported by the device trials. Competing
reads could move or pin the window. Progressive scheduling also stalled on
the native path with no application cache. The reason AVFoundation stopped
requesting bytes internally remains unknown. Full-length
viewing and the separate audio-only case remain unverified. Keep D3, D6 and
the broader verification open. The physical trials ran with the 0.16.3 Debug version.
The client patch moves to 0.16.4. The server version is unchanged.

## Verification

MediaKit passed all 261 tests across 42 suites in both Debug and Release.
The Release run used `-debug-info-format none` for the local toolchain. Regression
cases cover overlapping reads and cancellation, invalidation of pending
grants, shared allowance across concurrent requests, trimming with an open
reader, repeated backward probes, source eligibility and open reads under
synthetic full-length coverage. A chart regression test also checks that
1 MiB ahead is recorded in on-demand mode and omitted for native playback.

After the trials, the automatic launcher and trace instrumentation were
removed. Xcode built and launched the normal Debug app with the revised
loader on the same Apple TV. The build had zero errors and four warnings.
The normal home page was confirmed on the television with the original
cache preference intact. A subsequent manual viewing session reached
approximately ten minutes without reported freezes.
Documentation checks use `node scripts/docs-index.mjs --check` and
`git diff --check`.
