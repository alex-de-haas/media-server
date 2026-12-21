---
created: 2026-08-10
updated: 2026-12-21
summary: The first-party Apple client that pairs a television with a server, browses the library and plays it through server-side repackaging.
---

# Apple Client

The first-party client for Apple platforms. It exists because AVFoundation will not open
Matroska and this library is Matroska — the server answers that by
[repackaging](../remux-streaming/feature.md), and this is what asks.

Today a viewer pairs a television with a server, browses the library in two tabs, opens a
title and watches it. All of it is verified against production, and playback on the hardware
it was built for: a 33.7 GB Dolby Vision profile 8.1 film plays on an Apple TV 4K without
stutter, badge lit, seeking responsive.

First frame takes about ten seconds there against three on a Mac — the television's processor
parsing the container's tables — and that is left as it is for now.

What remains is planned in [`apple-client-core`](../apple-client-core/plan.md) and tracked by
the [epic](plan.md): the local mirror that was deliberately
deferred.

## Layout

```text
src/apple/
├── MediaKit/            — Swift package: everything shared, nothing that draws
└── MediaServerTV/       — the tvOS app, alongside MediaServerTV.xcodeproj
```

`MediaKit` is a package rather than a framework target so it builds and tests on its own:
the logic worth testing is the logic with no screen, and `swift test` runs it in a second
without a simulator.

The Xcode project is written by hand and kept small by synchronized file groups — a file
added to `MediaServerTV/` joins the target without the project file changing. XcodeGen or
Tuist would be a tool everyone must install before they can build, which a project this
size does not earn.

## Local signing configuration

Debug and Release use `src/apple/Config/Signing.xcconfig`. Its optional, Git-ignored
`Signing.local.xcconfig` supplies `MEDIASERVER_TEAM`, which resolves the development
team for builds started directly from Xcode. The shared project contains no personal
team identifier. Command-line build-setting arguments can override the local choice;
unsigned and simulator builds do not require the local file. Setup and provisioning
requirements are documented in `src/apple/README.md`.

## Pairing

A television has no keyboard worth the name, no browser, and no business showing a password.
So it shows a code, and a human approves it somewhere else.

The app writes **no** authentication of its own. Hosty Core already gives a browserless
client a full path into any runtime app, and this walks it:

1. The viewer types an address. `GET /native/v1/server/public` — the one anonymous route,
   because needing a token to discover where tokens come from is a loop — answers with the
   server's name, the app id and the Core origin, in a field spelled `coreOrigin`.
2. `POST {core}/api/auth/device/code` returns an eight-character code in a lookalike-free
   alphabet. It goes on the television at 120pt, with the address that approves it beside
   it — or, when the host runs no Shell and Core returns none, where to look instead.
3. Someone approves it in Shell → Settings → Access tokens, from anything with a browser.
4. `POST {core}/api/auth/device/token`, polled no faster than Core asks and no longer than
   the code lives, collects a Core access token.
5. On Hosty app-auth protocol 2, the client uses that token as a bearer to discover Media Server's
   installed web origin through `GET {core}/api/apps`. It submits a fresh S256 code challenge to
   `POST {core}/api/auth/apps/authorize` using the web origin as the redirect.
6. The client sends the one-time code and verifier to `POST {web}/api/auth/app-code`. The web
   service redeems the code with its own service credential. The client keeps the resulting
   app-scoped token for the streaming address entered in step 1.

### The address, and why a bare one is not always `https`

A viewer types a host, not a URL, and a television is no place to type a scheme. A bare address
therefore becomes `https` — **except** one on this network, which becomes `http`.

That exception is not a convenience. A server across the room has no public name and so can hold no
certificate for one; assuming `https` turned every attempt into a TLS handshake against a server
speaking plain HTTP, which made the ordinary self-hosted case unreachable from this app entirely.
Local means the private IPv4 ranges, loopback, link-local, and a `.local` name — and nothing that
merely resembles them: `172.32.0.1` is outside the private range and is somebody's public address,
and sending a credential there in the clear is how one leaves a house.

The spelling has to be canonical decimal, which is a security property and not tidiness. `010.0.0.1`
is ten-dot-something to anything parsing it as a number and **8.0.0.1** to the resolver that dials
it, because a leading zero is octal there. An address that is not plainly decimal is therefore not
classified at all and falls through to `https` — the safe direction for a guess to be wrong in. The
host is parsed rather than split by hand for the same reason: a stray port, path or query must not be
able to move an address onto another network.

The app carries the matching App Transport Security exception, `NSAllowsLocalNetworking`, and only
that one. A server out on the internet must still present a valid certificate, which is the part
worth keeping. A typed scheme always wins over the assumption.

On verified legacy Core releases, the client redeems the code directly with Core.
`redirectUri` on that path is
checked against the app's installed endpoint origins, even though nothing navigates and the
authorization code comes back in the body.

**The server names that origin; the client does not assume it.** Bootstrap carries
`pairingOrigin`, and that is what gets sent. The address a viewer types need not be one Core
has ever heard of — a television reaching a server across the room types its address on this
network, and Core knows the app by its installed endpoint. Sending the typed address worked
only for as long as the two happened to coincide, and when they stopped, pairing failed at
**step 5**: after the code was displayed, read out, and approved by hand. The most expensive
place in the whole flow to discover an address was wrong.

That origin is **kept with the pairing**, because every exchange is checked against it and not
only the first. A grant is re-minted whenever it lapses, by the same call — so storing the
typed address would refuse a television a week after it paired successfully, which is
precisely the failure the refresh path exists to prevent.

Nothing new is trusted by taking it from the server. `redirectUri` is checked by Core, so a
value invented by a hostile endpoint is refused rather than followed, and `coreOrigin` — the
field that actually matters — already comes from the same answer and is pinned. A server that
returns no `pairingOrigin` is paired against the typed address, which is what every pairing
did before this existed and what an older server still gets; the field is optional on the
stored credential for the same reason, so a Keychain written before it existed still decodes.

The Core a device was approved against is **pinned at pairing time**. Refreshing never re-asks
an anonymous route where Core lives: the token about to be presented is the full-privilege
one, and an endpoint that could name its own origin could be handed a credential reaching
Core and every other app on the host. An origin that changes is a re-pairing, not a redirect.

### The credential worth being careful with is Core's own

Core has no scopes, so its access token carries its holder's full Core role — it can reach
Core itself and every other app on the host. The app identity token cannot: it is
audience-scoped, and it is the only one that ever leaves the device on a request to us.

Both live in the Keychain as **one** item, because a device holding one and not the other
is a state nothing knows how to resume from. `kSecAttrAccessibleAfterFirstUnlock`: a
television unlocks itself, and anything stricter would leave the app unable to read its own
credential on a cold boot.

The two lifetimes decide what a viewer sees. The app grant is seven days idle and thirty
absolute; Core's token is ninety days idle with no absolute expiry. So a lapsed app grant is
re-minted silently on launch, and the pairing screen comes back only when Core's own token
has gone — or when the account behind it stopped being assigned to this app, which is a
different sentence on screen.

### Every failure says which one it is

An address that answers but is not a Media Server, a server that cannot say where its Core
is, a Core too old for the device routes (they arrived in 0.73.0), a host already holding
too many pending requests, a code nobody approved in time, an approval declined, an account
with no access, a credential the host now refuses. "Could not sign in" is the answer that
helps nobody, so it is not one of them.

A revoked credential or an unassigned account ends the pairing. A transient failure keeps the
credential and stays paired. **Sign out** in Settings clears the saved credential and immediately
returns to server address entry. A token refresh in progress cannot restore the cleared credential.

## The server's surface is generated, not transcribed

Everything under `/native/v1` reaches this client through code generated from
[the committed OpenAPI document](../../../src/api/openapi/MediaServer.Api_native.json) by
Apple's `swift-openapi-generator`. `MediaKit`'s own `ServerBootstrap` is *built from* the
generated type rather than decoded by hand, so a surface that changes shape stops the client
compiling instead of failing quietly on a television.

This exists because the hand-written version got it wrong in the only way that mattered:
`surfaceVersion` was modelled as a number where the contract says string, which meant no
real server could be decoded at all — and the test fixture that should have caught it had
been written from the model rather than from the document. Both halves of the mistake are
things generation removes.

The Swift target holds a **symlink** to the document, not a copy, so the repository has one
and they cannot disagree. What can go stale is the generated code, so
`scripts/generate-apple-client.sh` records the document's hash beside it and CI compares
that on Linux — the generator needs a Mac, which is why the check is a hash rather than a
regeneration.

A generated client wraps both "nothing answered" and "something answered wrongly" in one
error type, and they are different sentences on screen — so the cause is unwrapped rather
than collapsed. A `URLError` underneath is a server that is asleep; anything else is a
surface this client does not recognise.

**Core's API is not generated**, because Core publishes no document. The pairing chain's four
calls are read by hand against Core's sources, which is a real difference in confidence
between the two halves and is worth remembering when either changes.

## The capability profile

`CapabilityProfile.current()` fills in the five axes the server negotiates on — container,
video codec, audio codec, dynamic range, channel count — from what the hardware reports,
not from what the device is called. A model table would age every autumn, and the platform
split guarantees more than one device class.

| Asked | Answers |
| --- | --- |
| `VTIsHardwareDecodeSupported(kCMVideoCodecType_DolbyVisionHEVC)` | whether the box decodes Dolby Vision |
| `AVPlayer.eligibleForHDRPlayback` | whether the output chain is eligible for HDR at all |

**Dolby Vision is claimed only when both hold.** Decode support with no HDR-eligible output
would ask the server for a `dvh1` entry the display cannot show, and the spike established
that such a track does not degrade gracefully — it breaks.

Two things are never claimed:

- **Matroska**, because that it cannot be opened is the entire reason the server repackages.
- **AV1**, which recent hardware decodes and the server has no sample entry for. Claiming it
  would earn a refusal at the request instead of an honest `unsupported` at resolve time.

The device is reached through a `DeviceCapabilities` protocol, so every branch is testable
without hardware. On macOS `presentsHDR` is `false` rather than assumed: the honest answer
lives on the screen a window is on, which a synchronous property has no business reaching
for and which means nothing before there is a window. Under-claiming costs an SDR picture
that always works; over-claiming breaks one.

## Playback completion

At the end of a movie or the last available episode, the tvOS player closes
and returns to the current title. With a successor, the viewer can choose
[Next Episode](../apple-episode-actions/feature.md) or Close. Playback never
advances on a timer. Completed episodes report the duration the library uses
for watched status. Manual dismissal reports the actual position. Both refresh
the title's watched state through the same stop path.
The player stops its loader, recovery and track-switch tasks before dismissal.
Teardown reports the stop only once. Releasing the completion observer also removes its
notification registration, even without an explicit stop. Completion follows the current
player item after track switches or loader recovery and ignores notifications from
replaced or unrelated items.

## Feeding the player

On the remux path the player is not handed a URL. It is handed an asset on a scheme it cannot fetch —
`mediaserver-remux://`, the origin with only its scheme swapped so the signed token rides along — and
`RemuxLoader` answers its byte-range requests instead. Same endpoint, same ranges on the wire, same
container and decoder, so Dolby Vision is unaffected. What changes is who decides when to fetch and how
much.

It exists because of what the server's range log showed: the player asking in half-megabyte pieces,
with a separate 64 KB request for every handful of audio frames — roughly seven extra round trips a
second — and re-fetching about 1.4 times what it kept. Answers come from a **window** in the selected cache storage. Settings → Playback
exposes Enable cache and Memory / Disk. Memory is the default and keeps the 128 MiB window
with an 8 MiB tail; disabling caching preserves direct AVPlayer loading.
The [disk cache](../apple-playback-buffering/feature.md) estimates five minutes ahead and one minute
behind from resource length and duration, within a 6 GiB limit and available space. Until duration
is known, its target is 128 MiB. Disk errors fall back to the earlier 128 MiB RAM window with an
8 MiB tail. Fills use bounded requests of up to 32 MiB to avoid leaving an idle
connection open. A cached read delivers at most 64 KiB per turn.

**The window follows recent readers and live request offsets.**
AVFoundation reads a film with more than one reader: one at the play head, one a few seconds
ahead of it taking sixty-four kilobytes of audio frames at a time, and a speculative one tens of
megabytes ahead in bigger pieces or open-ended. The third television run measured what following
the pending reads does: the play-head reader is between reads most of the time, so the trim
followed the audio reader, threw the play head's bytes away, and every read at the play head
became a fetch of its own — five hundred of them, all behind the window, the window itself
discarded and refilled forty megabytes back once every two seconds. The fifth run measured what
telling the readers apart by the size of their reads does: on one film the play head read in
pieces of half a megabyte to one, on the next in pieces of two to four, and on the second film
the rule took the play head for the speculative reader and the window followed the audio again.

Every bounded request enters the `ReaderLedger`. It matches each new offset
to the nearest expected continuation within a tolerance and forgets readers
after five seconds of inactivity. The first two reads count as a probe. This
threshold comes from earlier midpoint reads, but a probe can make three or
more reads on tvOS 27. The third read makes a reader eligible to move the
window. The loader also checks which requests are active before moving it.
For trimming, even a reader between calls or on its first read can protect
the lowest offset still in reach, along with a trailing margin.

Only an outstanding request from a settled reader can move the window.
A near miss within the small trailing margin uses a separate fetch. A more distant
read in either direction can restart the window once no requests need bytes inside
it and the previous readers have been quiet for 400 ms. Repeated reads near the
start of the file can occur during playback far into a film. Being the lowest
offset alone does not establish a backward seek. A distant return to the
initial RAM-sized range allows two seconds of quiet when recent reads are
still cached. Separate requests serve these reads in the meantime. A restart
includes a short preroll for keyframe alignment.

The current offset of every live request inside the window, including a request
to the end of the resource, also protects its next byte during trimming. The end
is inclusive so a consumer can drain the window and still move it forward. A
probe beyond sequential fill range cannot pull the trim point past the cache.
A request beyond a full window is fetched separately when no fill can reach it.

**Each request has one data producer at a time.** While a separate HTTP response is outstanding,
the window does not answer that request, even if a seek or refill makes its bytes available.
The response is delivered only at the offset it was fetched for. Cancellation cancels that
request's HTTP task. This prevents a delayed response from appending duplicate bytes after the
window has already advanced the request. The overlay counts restarts and separate fetches.
It also reports separate fetches behind and ahead of the window, how many request at most
64 KiB, and their mean requested size. The last reset records the discarded byte interval,
the triggering offset, request length, and whether it requests the rest of the resource.
Each reset is also written to the loader log without URLs or tokens. The overlay identifies
the running client version. These readings diagnose false resets during continuous playback;
a reset alone does not establish that the viewer actually sought. The
overlay also shows how many readers are still reading and how far apart they are: two, tens of
megabytes apart, is the measured shape; one is a window following the wrong thing again. And it
keeps the loader's figures — window, ahead, readers, separate fetches — from the instant of the
last stall and from the buffer's lowest point, because those instants are over before anyone can
photograph them and the fourth run's stalls were reported from memory.

**Delivery to an open-ended request is metered.** The initial allowance is
32 MiB. Once a second LoaderGuardian reports contiguous coverage. For a
progressive asset, at 20 seconds
or above the loader stops feeding open requests. Below that target it issues up
to eight non-accumulating grants 125 ms apart. Each grant is 2 MiB, or 16 MiB
when coverage drops below three seconds. All open requests share the grant,
including separate fetches that reserve bytes when started. A new measurement
invalidates older scheduled grants. A cache hit delivers at most 64 KiB per
request per turn. Its own continuation waits 1 ms so AVFoundation can cancel
or change ranges. New readers can take their first block immediately. While
the continuation is queued, an unrelated new request or refill cannot give
a reader that already took a block another turn early.

**On-demand playback for local remux.** A successful HEAD must return the
original HTTP(S) URL, MP4 type, positive length, ETag and byte-range support.
For local hosts identified by the pairing network rules, the loader sets
[`isEntireLengthAvailableOnDemand`](https://developer.apple.com/documentation/avfoundation/avassetresourceloadingcontentinformationrequest/isentirelengthavailableondemand)
on the content information. This changes how AVFoundation requests data. It
assumes low-latency access to any byte on the LAN, including a cold seek.
Headers alone cannot guarantee that latency. Most of the file is still on
the server. Remote and unverified origins retain progressive loading.
For on-demand playback, the reported ranges can span the entire timeline.
Open reads share the steady eight 2 MiB grants regardless of that estimate.

**Recovery.** Once per second, LoaderGuardian compares playback position,
delivered bytes and bytes held ahead through `WedgeDetector`. After six
consecutive readings with no advance in either position or delivery, bytes
ahead and no pause, PlayerView replaces the item at the same position using
the existing loader. This can cause repeat initialization while the cache
is full. Each replacement counts as a recovery. A successful recovery still
means playback was interrupted.

Direct play keeps the plain asset: the server never assembled that file. A switch in Settings turns
the loader off while the mechanism is new on the hardware, so a film that will not play through it
still plays the old way. The overlay shows what only this layer knows — how much is held, how far
ahead, and how many requests actually reached the server.

## Playback diagnostics

The opt-in Settings switch overlays common playback and network metrics in every
cache mode: disabled, memory or disk. The compact common column shows client
version, active cache mode, position/watched time, loading mode or AVPlayer buffer
coverage and minimum, stalls/recoveries, dropped frames, errors, process resident RAM,
resolve/open time, network traffic and the player's throughput estimate. A second
column exists only when the application cache is active; it contains cache
occupancy, reader/request state and retained cache snapshots.

Without a loader, network totals sum `numberOfMediaRequests` and
`numberOfBytesTransferred` across AVPlayer access-log events. Apple's
[`numberOfMediaRequests`](https://developer.apple.com/documentation/avfoundation/avplayeritemaccesslogevent/numberofmediarequests)
counts HTTP GET byte-range requests for progressive downloads; it is not the
number of log entries. The plain AVPlayer loading path is unchanged: diagnostics
add no proxy, resource loader or network requests.

With a loader, network counters come from its HTTP fills and separate requests,
not AVPlayer's reads from the custom resource. The overlay labels the source:
AVPlayer access log or loader counters. Loader GET counts include started and
cancelled attempts and exclude the metadata HEAD; received separate-response
bytes enter the counter on completion. These measurements are useful comparisons,
but their update timing and cancellation accounting are not identical.

Network totals cover the **current native item or loader**. Replacing that source
resets rate history and peak, including when its new total is larger than the old
one. Recovery reusing the same loader preserves its network counters. Receive
rate and GET frequency use a rolling window of up to ten seconds. The displayed
peak is the highest such rate for that source. Native logs can update in batches,
so these are reported-counter rates, not packet-level throughput measurements.
Absent or partially unknown counters display `—`, including derived averages.

`Bytes / GET` divides received bytes by counted requests. It can reveal a low
average alongside a high request frequency, but cannot establish the exact size
distribution or number of tiny requests. In-flight/cancelled requests and delayed
log updates affect it. Downloaded bytes divided by watched time is not displayed
as the film's bitrate: prefetch and repeated reads distort that ratio. A high
receive-rate peak does not rule out an intermittent network problem.

The progressive chart measures contiguous loaded time from the play head.
It merges touching and overlapping ranges, stops at gaps and colors the
bars using `isPlaybackLikelyToKeepUp`. In on-demand mode the overlay labels
the mode, omits synthetic coverage and its minimum, and charts **cache
ahead in MiB**. Orange means zero bytes ahead of the read position in
this mode. A zero reading on either chart cannot establish a visible
freeze. The last stall and recovery positions remain available in both.

Stalls use the larger of notification and access-log counts for each item and
accumulate across replacements. Queued notifications from retired items are
ignored. Errors accumulate across items while the error-log cursor resets with
each item, so a track change neither hides new errors nor discards the session's
count. Dropped-frame and player-throughput readings come from the current item's
access log and remain unavailable when the player supplies no value.

## AVKit is the only player

Playback is always `AVPlayerViewController`. There is no alternative presentation and no switch to one,
and that is a decision rather than an omission: a bare `AVPlayerLayer` costs the transport bar, the skip
gestures, the track picker, the Siri remote's whole vocabulary and **Dolby Vision**, since the controller
is also what negotiates the display mode.

The bare layer existed briefly, to establish that AVKit's scrubbing filmstrip was **not** what read the
film from the beginning while it played. It was not — that was `preferredForwardBufferDuration`, below —
and the finding is recorded here so the theory is not proposed again from an empty Settings screen.

`PlaybackPreferences` accordingly decodes and ignores `usesSimplePlayer`, which is still stored on any
device where the switch was turned on. Refusing an unknown key would take the viewer's dynamic-range
choice down with it, and that is the one control that fixes a dark picture.

## What asks for sixty seconds gets sixty-one

Every one of those re-reads stops at the same place. They start anywhere — nought, eight, twenty,
twenty-four, thirty-three, forty-six seconds in — and each runs forward to **sixty-one seconds** and
stops.

`preferredForwardBufferDuration` was set to 60 in #211, to make the television hold more than two
seconds of buffer. Two runs later the buffer was still two seconds, so it never did that; and no range
log exists from before it, because it shipped first. Sixty seconds asked for, sixty-one seconds fetched,
none of it near the play head.

So the request is gone and the player chooses again, which is what it did before #211 and while
playback was no worse than it is now.

**Measured after removing it: the re-reading stopped.** A three-minute run now moves under a gigabyte
where it moved more than seven, and the server's log is almost nothing but playback — reads walking
forward through the film a second or two ahead of the play head, with nothing carrying the opening
minute at all. Seven times less traffic, from deleting one line.

In that run the buffer estimate remained thin — one and a half to two seconds — but stopped
reaching zero. Earlier runs reached zero alongside freezes. Later tvOS 27 observations include zero
estimates without visible interruption, so that historical correlation is not a stall detector.

It is worth recording how long that took. The re-reading was found by the range attribution, and the
cause by reading those ranges rather than by reasoning about them: four hypotheses came first — the
tunnel, the container's interleaving, our own sample table, and AVKit's scrubbing filmstrip — and each
was tested and wrong. The number that mattered had been in every log since the first, and it was the
same number as the setting that caused it.

## The escape hatch

One thing genuinely cannot be detected. `VTIsHardwareDecodeSupported` reports what the
*box* decodes, not what the *panel* shows, and a 4K box behind a receiver that strips the
signalling still says yes. The symptom is a washed-out or dark picture and, without a
switch, a bug report with nothing to act on.

`PlaybackPreferences` offers `automatic / hdr10 / sdr`, and it **narrows the detected
profile before it is sent** — so the server's own negotiation does the work and there is no
second decision path to keep in step. An override can only ever narrow: a viewer choosing
HDR10 on a device that reports none still gets SDR.

The choice is persisted through `PlaybackPreferencesStore`, in `UserDefaults` rather than
the Keychain, because nothing here is a secret and a preference that survived a reinstall
would not be wanted. A switch that forgets is worse than no switch: someone who set SDR to
fix a dark picture would find it dark again next launch, having already tried the one
control offered.

There is no transport switch while there is one transport. A control that does nothing is
worse than an absent one, because it becomes the first thing a puzzled viewer changes.

## Verified

The whole chain was run against production on 2026-08-14 — `media.zayats.io`, its Core at
`core.zayats.io`, approved in Shell — and every step answered: the bootstrap, the device
code, the poll that collected a 64-character Core token, and the exchange that narrowed it
to a 50-character app identity.

That mattered more than the usual "it works". Four of the six calls are written against
Core's source rather than a published document, because Core publishes none, so the stubbed
tests could only ever confirm what their author already believed. The `surfaceVersion`
mistake — modelled as a number, delivered as the string `"1"` — passed forty of them and
would have failed here on the first line. `LivePairingCheck` in the test target is kept for
exactly that, gated behind an environment variable so it can never run in CI.

It runs the whole chain — pair, drain the library, open a title, resolve playback, and probe
the stream with the two-byte range request AVFoundation opens with — against whatever
`MEDIASERVER_LIVE` names, a local dev server as readily as production:

| Variable | What it does |
| --- | --- |
| `MEDIASERVER_LIVE` | The address to run against. Absent, the check does nothing. |
| `MEDIASERVER_LIVE_LOG` | Where to write the running commentary, which is worth setting: `swift test` holds its own output until the run ends, long after the pairing code has to be read and approved. |
| `MEDIASERVER_LIVE_TITLE` | A **film** to target rather than whichever has a poster. The interesting questions are about a particular file — the one with nine subtitle tracks, the one on a spinning disk. A name matching nothing is a failure, not a quiet fallback to some other film. Series are refused with a reason: their media sources hang off episodes, which this feed does not list. |
| `MEDIASERVER_LIVE_TOKENS` | Print the stream URL with its signed token, for pointing `ffprobe` or `curl` at exactly those bytes. Off by default, because logs get pasted into issues. |

It asks as an **Apple TV 4K** rather than as the Mac it runs on. A detected profile would ask
"what would a Mac with no HDR be offered", which is a real question and not the one this
client exists to answer — and answering the wrong one hid a dynamic-range defect for two
rounds.

## Browsing

Verified against production on 2026-08-14, after the two failures below were fixed:

```text
→ draining the sync feed
  128 titles: 113 films, 15 series
  userData: 0 started, 62 watched
→ detail for 2012
  1 version(s), runtime 158 min
    MKV — 33,7 GB, 7 audio, 8 subtitle
→ artwork primary
  1559701 bytes
```

Two things that run did **not** exercise, and neither is a claim this document makes: no
title was mid-watch, so the resume marker was never drawn from real data, and the film
opened had no track beside the file, so the sidecar mark is still only under test.


Movies and Series tabs provide poster grids beside the separate Home tab. Catalogs are mixed rather than shown as a
level of their own — whether a film sits on the SSD or the spinning disk is an operator's
concern, not a viewer's — and `catalogId` travels on every title so a filter can be laid
over this later.

**There is no route that lists a library.** `items/{id}` fetches one title and everything
else goes through `sync`, so browsing drains that feed into memory at launch. Nothing is
persisted: the schema, the cursor kept between launches, the reset when a cursor goes stale
and the tombstones are the expensive half of a local mirror, and none of it is built. A few
hundred titles cost a couple of requests.

**Artwork comes from this instance**, not from the provider's CDN that `posterUrl` names —
a client on the same network keeps working with no internet at all, and browsing stops being
visible to TMDb. That route is bearer-authenticated, which is why `AsyncImage` cannot be
used and there is a loader of our own.

A title's own screen is fetched when it opens: versions ordered so the default leads, audio
and subtitle tracks, and a mark against the ones beside the file rather than inside it.
The playback checkmark is populated from capability resolution on opening the screen.
Automatic selection follows this default-first order and skips incompatible copies;
Play/Resume resolves again with the same order. An explicit version selection remains
exact, including a refusal when that version cannot play.

Switching browsing tabs resets the incoming tab to its root before presentation,
preserving the outgoing screen throughout the transition. Returning opens the Home,
Movies, Series, Groups or Collections root; ordinary Back within the current tab
still returns to the parent screen.

A started title is marked as started and **not** with a progress bar. The feed carries a
resume position but no runtime, so there is no fraction to draw, and a full-width bar for
something stopped after a minute would be a worse lie than saying nothing.

**A started title offers both ways in**: Resume, from where the viewer left, and From the
beginning. A film never started has one button. Which was pressed is where the player is
told to begin and where the session is opened — a viewer who chose the beginning is not
reported as having skipped to the middle.

**The screen and the card follow the viewing.** The title's screen is fetched when it opens;
once a viewing has been reported closed it is fetched again, so a film left halfway offers to
resume and one watched to the end is marked so — the screen used to keep saying "Play" about
a film the viewer had just left, until they went out to the grid and back. And every fetch of
a title's screen brings its card in the grid up to date, because the feed the grid was read
from is read once at launch and would otherwise show a card that knew nothing of the evening
until the app was relaunched.

Sign out and the dynamic-range override are a third tab. Both are answers to a symptom — the
wrong server, or a dark picture — and something that fixes a symptom has to be findable
while looking at it.

### What the title screen says about the picture

Over a version's tracks the title screen shows its dynamic range as capsules — `Dolby
Vision 8.1`, `HDR10` — one per format the server named, the Dolby Vision one carrying
the profile when the server recorded it and staying the bare name while it has not. A
dual-layer profile 7 adds *Plays as HDR10 on this device*: no Apple device decodes it,
and the client is the one that knows what the device does. The labels and the note are
computed in `MediaKit` (`DynamicRange`), not in the view, so they are tested. Text marks
rather than logos — the Dolby Vision mark is licensed, and a capsule reads the same. See
[dolby-vision-profile](../dolby-vision-profile/feature.md).

### The credential refreshes on a refusal, not on a clock

The app grant states an `expiresAt` thirty days out — its *absolute* cap — but it also
lapses after seven days idle, and nothing in the token says which comes first. A television
left alone for a week holds a credential that looks fresh and is not. Only a request can
tell, so a `401` re-mints the grant and retries once, in a middleware where the retry is
invisible to everything above it. Concurrent failures produce one exchange, not one each,
and a request carrying a body is never retried — an `HTTPBody` is a stream consumed by the
attempt that failed.

### Three ways ASP.NET and the generator disagree

All three are described below, and they were found in three different ways — which is the
part worth remembering, because only one of them was a test.

| Defect | Found by | What it did |
| --- | --- | --- |
| Nullable references dropped | the compiler, while browsing was being written | removed `userData` and seven other properties, silently |
| Dates with seven fractional digits | `LivePairingCheck`, first run against production | **the entire sync feed failed to decode** |
| Enums with no type | the compiler, on the first playback build | `decision` and `transport` arrived untyped |

None was found by the unit suite, and the reason is the same each time: stubs written to
match the client agree with the client. Sixty-one passing tests said browsing worked while
it could not decode a single real response.

The compiler is the cheaper of the two that did the finding, which is the argument for
generating the client at all. `LivePairingCheck` is what catches the rest, and is worth
running *before* building on something rather than after.

### The generated client and .NET disagree about dates, too

`lastPlayedDate` is a `DateTimeOffset`, and .NET writes those with **seven** fractional
digits — `2026-08-14T14:38:22.1234567+00:00`. The generated client's default transcoder is
`ISO8601DateFormatter` with `.withInternetDateTime` and nothing else, which rejects any
fractional part at all, so **the entire sync feed failed to decode** with a `dataCorrupted`
that named no field.

`LenientDateTranscoder` reads what the server actually sends. Fixed on the client rather
than the server: what .NET emits is valid ISO-8601 and a valid `date-time`, so it is the
reader that is too narrow — and narrowing the server to suit one client would break the
Jellyfin surface and the web UI, which read the same dates.

This is the second time the generator's defaults and .NET's output have disagreed, after
the nullable references below, and neither showed up in a stubbed test because the stubs
were written to match the client. Only a run against the real server found either.

### The generated client was quietly dropping fields

`swift-openapi-generator` does not support a bare `null` schema, and ASP.NET describes a
nullable reference as `oneOf: [{ "type": "null" }, { "$ref": … }]`. The generator **skipped
those properties entirely**, with a warning nobody read — eight of them, including
`LibraryItemDto.userData`, which carries resume position and watched state, and
`NativePlaybackResolution.transport`, which decides how playback is delivered.

That is worse than either failure generating a client was meant to prevent: not a compile
error, not a decoding failure, just a field that silently is not there.
`NullableRefSchemaTransformer` on the server now rewrites those unions into the plain
reference every generator reads — the wire is unchanged, only its description — and
`scripts/generate-apple-client.sh` fails on any remaining "skipping" so the next one cannot
pass unnoticed.

## Playback

A viewer who picks a version gets that one when it plays: a picker that changes what is
listed and not what happens is worse than no picker. The server decides, and it decides
**per copy**: `resolve` answers with a verdict for every
media source a title has, because a 4K copy this device cannot open can sit beside a 1080p
one it can, and one verdict would hide the copy that works. Without an explicit version
selection, the client takes the first playable copy. Opening or refreshing the title screen
does not select a version; only activating a version row pins playback to that source.
An explicitly selected version keeps
its own verdict: pending indexing displays the live preparation state and does not open the
player or substitute another copy. A selected source absent from the response is reported
as missing. Retrying playback resolves its readiness again.

Presentation is `AVPlayerViewController` and not a player of our own — the transport bar,
the skip gestures and the Siri remote's whole vocabulary come free.

The one thing it cannot do here is choose a track. The container carries a single dub and a
single subtitle, which is what made its header small enough to play at all, so AVKit's own
picker has nothing to choose between. **Ours sits in the transport bar beside it**, built
from the tracks the title screen already knows, so opening the menu costs no request.
The custom **Audio Tracks** button uses a globe icon and appears when the edition has more
than one audio track. The **Subtitles** button uses a captions bubble icon and appears
when the edition has subtitle tracks; its menu includes **Off**. These buttons list
the edition's tracks, while AVKit's built-in menus only see the tracks in the current stream.
The globe distinguishes track selection from AVKit's waveform button for audio adjustments
such as dialogue enhancement and loud-sound reduction.
Both track menus lead each row with the language name in the device's locale and retain
the source track title, distinguishing entries such as "Russian · full" and "English · full".
Missing or undefined language is shown as "Unknown language". Audio rows also show the
codec and channel count in a secondary line, for example "E-AC-3 · 6 ch". Missing details
are omitted, and a channel count is not treated as evidence of a speaker layout.
**The title screen's track lists read the same way**, from the same `menuTitle()`, so a
viewer who opens the menu a moment later recognises the row they have already seen. There
is one name for a track, not one per screen.

For remux playback the client explicitly selects the delivered subtitle option in
AVFoundation after opening or replacing an item, including loader recovery. **Off** explicitly
deselects it. This overrides automatic subtitle preferences that can otherwise leave a
server-selected track hidden — and the player is told to stop applying those preferences at
all (`appliesMediaSelectionCriteriaAutomatically` off), so the device's own "Subtitles Off"
cannot be put back over the choice when the current item changes. Pending selection is
cancelled when an item is replaced or playback ends, and a cancelled one is silent whether
AVFoundation reports it as a cancellation or as an error of its own. Direct play retains
AVKit's own selection behavior.

Choosing resolves the same edition with a different `audioStreamId`, replaces the player's
item and seeks back to where the viewer was — exactly, because landing a second early
repeats a line of dialogue they just heard. A second of interruption, against a film that
plays. The edition is pinned across the switch, so changing a dub cannot quietly move a
viewer to another copy, and a refusal leaves the film playing as it was rather than stopping
a working film because a menu did not get its way.

The tick goes against **what the server said it chose**, not what was asked for: a stored
preference answers when nothing was picked, so the first menu already has a row marked that
nobody selected in this session — and a track the packager cannot write is refused there
rather than ticked against sound the viewer is not hearing.

The menu appears only on the remux path. Direct play serves the file as it stands, so the
server reports no tracks and switching would fetch the same complete file again; AVKit's own
picker is the one that works there.

A switch still in flight is cancelled when the viewer leaves. Without that, a resolve landing
after the film has gone replaces the item and starts it playing — heard rather than watched.

The player item is built explicitly to attach the resource loader and apply track selection.
Read-ahead belongs to the loader's selected cache; `preferredForwardBufferDuration` remains unset
because the earlier 60-second preference caused repeated opening-minute reads, as documented above.
The cache's estimated time coverage and AVPlayer's loaded-time buffer are separate measurements.

Progress is reported every ten seconds, which is often enough that a resume lands where the
viewer left and rare enough that a two-hour film is a few hundred requests. The reporter is
held by the player's coordinator rather than captured by AVFoundation's periodic observer:
that block is `@Sendable` and a plain closure is not, so the two meet through the coordinator,
which is main-actor bound — and the observer is asked for on the main queue, which is where it
already runs. The session it is filed against opens **alongside** the player rather than in front of it: opening it at all is
what leaves a record for somebody who stops after ten seconds, and it was always best effort,
so a server slow to answer should never have been something a viewer waits on. It was on the
critical path for no reason but the order the code was written in.

Its answer is taken only if the viewing that asked for it is still the one on screen. Counted
rather than compared against the film, because leaving and starting the same one again is two
viewings, and the first one's session must not collect the second one's progress. When it
arrives after its viewing ended it is **closed** at the position the viewer reached rather than
dropped: the request had already gone out, so the session exists on the server either way.

The `open` time measures movement from **where playback was asked to begin**, not from zero.
A resume seeks to its destination before anything appears, and counting that as the film opening
would report a resumed title — the very one anybody would be timing — as instant.

What a viewer waits for is now one round trip — `resolve`, which the player needs the URL
from — and then the player itself. The overlay reports both halves separately, `сервер
ответил` and `первый кадр через`, because ten seconds to first frame on a television against
three on a Mac had been argued about on assertions: the tables, the round trips, the tunnel.
They divide in the one place they can, either side of the URL existing.

**Every refusal is shown as itself.** The server answers with a machine-readable reason
precisely so a client need not say "cannot play this", and a reason this build has never
heard of is carried through rather than flattened — an older client meeting a newer server
must not turn a specific answer into a shrug. `packaging_pending` is not a refusal at all:
it means the walk has not reached this file, which on a spinning disk is minutes, so it is a
state with a retry.

Two things are refused on the client's side rather than passed on. A decision to play that
carries no URL is a server contradicting itself, and handing it to AVFoundation would fail
where the reason is lost. And HLS, which the server deliberately has not built — meeting it
means meeting a server newer than this build.

## Building

```bash
cd src/apple/MediaKit && swift test
```

```bash
xcodebuild -project src/apple/MediaServerTV.xcodeproj -scheme MediaServerTV -destination 'generic/platform=tvOS Simulator' build
```

Requires Xcode 26 or later for the tvOS 26 SDK. Simulator builds sign themselves locally
and need no developer account; device builds and TestFlight do, and neither is set up.

Both configurations compile as Swift 6 and the build is expected to be clean: a warning here
is a defect, because the only thing keeping this client honest about concurrency is the
compiler saying so. The project also sets `ALWAYS_SEARCH_USER_PATHS = NO`, which is what
Xcode asks for now that traditional headermaps are gone and costs nothing — the local
`MediaKit` package is the only non-system dependency, and no header is found by searching
user paths.

The client is **not** built in CI, decided on 2026-08-09: macOS runners cost roughly ten
times the Linux ones already in use, and until there is a client worth protecting they
would break more often than they would catch anything. `MediaKit` is where the logic worth
protecting lives and it runs in a second locally. See [`src/apple/README.md`](../../../src/apple/README.md).

## Versioning

The clients ship through TestFlight rather than through Core, so `MARKETING_VERSION` in the
Xcode project is theirs and `manifest.json` is the server's. A change touching only
`src/apple/` leaves the manifest alone.

## Native tvOS visual design and collections

The native Apple TV client exposes Home, Movies, Series, Groups, Collections, and Settings.
[Apple TV Home](../apple-tv-home/feature.md) owns resume, next-up, and held recommendations.
The visual layout and authenticated collection list, detail, and artwork routes
are described in [Apple client visual design](../apple-client-visual-design/feature.md).
Collection reads exclude removed movies from counts, members, and poster fallbacks.

## Series detail

Series show a season selector and episode cards. Focusing a season changes the
rail below it; selecting an episode opens its versions and playback controls.
There is no series-level Play action. See
[Apple series browsing](../apple-series-browsing/feature.md).

## Indexing progress

Movie and episode Versions display [indexing progress](../indexing-progress/feature.md) before playback. External audio tracks display their own preparation state. A shared MediaKit SSE connection updates progress and reconciles detail on reconnect; the last visible subscriber releases the connection.

## Groups

[Manual and smart groups](../groups/feature.md) are separate from franchises.
The Groups tab sits between Series and Collections and shows folders, then the
standard title poster grid. Each group has a fixed Movie, Series, or Anime
catalog type. Configuration is in web Settings; Apple TV reads the authenticated
native group list and paged member routes using the generated Swift client.

## Testing Expectations

- Resolve Debug and Release signing settings with a local team file and a command-line
  override; verify unsigned builds work without the optional file and the local file
  stays ignored by Git.

- `PlaybackCompletionTests` covers natural completion with the local video fixture,
  replacement and unrelated items, duplicate notifications, and observer removal on stop.
  On Apple TV, let a movie and a final episode finish, including after a track switch,
  and verify return to their details with the watched state refreshed. Test both
  choices at the end of an episode with a successor. Manual Back still dismisses
  playback and preserves the resume position.

- Explicit version selection preserves pending and unsupported refusals even when another
  copy plays; missing selected sources do not fall back, and automatic selection still
  chooses the first playable copy.

- `TrackMenuTests` covers language and title combinations, localized language names,
  codec formatting, channel counts and missing metadata. An untitled track is named by its
  language alone, the codec staying on the detail line rather than joining the name.

- `RemuxSubtitlesTests` exercises explicit selection, Off, cancellation and AVPlayer text
  delivery from `Fixtures/remux-subtitle.mp4`. Its source, `Fixtures/remux-subtitle.mkv`,
  holds three seconds of generated black H.264 video and one English cue, "Visible
  subtitle", from 0.5 to 2.5 seconds. The `.mp4` beside it is output rather than a
  fixture: the server rebuilds it from that source on every run and compares it byte for
  byte (`AppleSubtitleFixtureTests`), so it cannot drift away from the synthesiser it
  came from.

- **The card follows the title screen** (`LibraryStoreTests.detailRefreshesTheCard`): a
  title the feed called never started shows the resume point and then the tick after its
  screen is fetched, without the feed being read again.
- **The reader ledger** (`ReaderLedgerTests`): contiguous reads are one reader and it settles once
  it has read more than a probe does; a read far from every reader is a new one and the lowest is
  what the window keeps even when the reader ahead read last; a request re-issued for the rest of
  a range continues its reader; one or two reads are a probe; a reader unheard within the patience
  is forgotten; after a restart only the reader it was made for is known; only readers heard from
  lately or still waiting for an answer are reading, and only the settled ones among them may move
  the window; the lowest at or above a floor counts a probe and ignores a reader far below the
  window.
- Loader lifecycle tests use controlled HTTP responses and verify byte identity across repeated
  refills, a delayed separate response overlapping a seek, cancellation of its HTTP task, a
  speculative request beyond a full window, preservation of the next small play-head read, a
  reader a little behind the window carried aside while one farther back restarts it a tail
  earlier, a settled reader far ahead and a probe far behind each fetched separately without moving
  the window, a play head of one read keeping the window while a speculative reader settles ahead
  of it, a forward seek restarting the window only once the reader it left falls quiet, and a fill
  whose connection dropped resumed from the window's end a moment later rather than at once — what
  the window held still answering meanwhile, and no separate fetch for either side of the gap.
  A long hardware playback check covers sound continuity, recovery, seeking, and Dolby Vision;
  package tests do not establish those hardware outcomes.

- **The dynamic range on the title screen** (`DynamicRangeTests`): the Dolby Vision label
  naming profile 8 by its base layer and the others by profile, one badge per format the
  server named and none for SDR, the dual-layer note and nothing else, and a track
  decoding the server's record and its absence.
- **The pairing chain**, against a transport of canned answers — because every failure it
  has to handle is a state a real Core will not produce on request. Each poll answer maps to
  its own outcome; `approved` with no token is treated as expired rather than looped on; the
  Core token is presented as a bearer. Protocol 2 uses the app's installed web origin and redeems
  the code with its matching proof. The Core bearer never goes to the web endpoint, and an
  unverifiable protocol cannot fall back to legacy exchange.
- **The session**, as a state machine: a code reaches the screen before anyone is asked to
  wait, pending is waited through, cancelling stops the poll rather than leaving it asking
  in the background, a lapsed grant is re-minted silently, and a pairing that can no longer
  be refreshed is forgotten. Signing out clears the stored pairing, returns to address entry,
  and allows a new sign-in even if a refresh was in progress.
- **What a viewer types**, which is not a URL: a bare host, an explicit scheme, a stray
  path, and nonsense that must be refused before anything reaches the network.
- **The bootstrap against the committed contract**, not against the model: `surfaceVersion`
  is a string and `coreOrigin` is nullable. A fixture written to match the model instead
  passed while the client could not decode a single real server. It now goes through the
  generated client, so the fixture is checked against the document's own shape.
- **That a refresh cannot be redirected**: a bootstrap naming a different Core must not
  receive the stored full-privilege token.
- **The capability profile**, every branch, through the `DeviceCapabilities` protocol rather
  than on hardware: Dolby Vision claimed only when decode *and* HDR eligibility hold, HDR10
  alone on an older box, and neither on a device reporting no HDR.
- **What is never claimed** — Matroska and AV1 — asserted rather than assumed, since both
  are absences a later edit could silently undo.
- **The wire shape**, encoded and checked against the server's own field names, and an
  unstated channel limit absent from the body rather than sent as zero.
- **Overrides narrow and never widen**, for every case of the enum.
- **The store**: a choice survives a relaunch, a fresh install gets the automatic answer,
  and something written by a version with a different shape falls back rather than throwing.
- **The credential refresh**: a `401` re-mints and retries with the new token, the result is
  stored, concurrent failures cause one exchange rather than several, and a refusal Core
  will not fix is passed through instead of retried.
- **Draining the feed**: every page is read, a feed claiming more without moving its cursor
  stops *before* taking the repeat rather than showing it twice, kinds this client does not
  list are dropped, and `userData` arrives — the last because it is exactly what the
  generator used to remove.
- **Which refusals end a pairing**: a revoked credential or a lost assignment forgets it, a
  server having a bad day does not. The distinction has to hold in both places that refresh,
  because the stored grant's absolute expiry outlives its idle window.
- **The simulator cannot answer the Dolby Vision question** and never will, reporting no
  HDR-eligible output. Every claim about it is checked on an Apple TV 4K, which is how every
  measurement in the epic was taken.

- **Common playback diagnostics**: native media-request event totals, unknown/zero
  distinction, bounded rate history, replacement/reset baselines, same-loader
  continuity, loader-to-native transitions and ignored retired-item notifications.
- **Buffer estimates**: shared boundaries, overlapping/unsorted intervals, actual
  gaps and invalid times. A chart minimum alone is not evidence of a visible stall.
- **Device comparison**: photograph the same film in no-cache, memory and disk
  modes with diagnostics enabled; record GET count/frequency, bytes/GET, traffic,
  stalls and OS/client versions. Verify overlay legibility in the maximum layout.
