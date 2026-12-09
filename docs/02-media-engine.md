# 02 — Media Engine

The media engine is the reason v2 exists. Read this before touching anything under `UltrastarDJ.Media`.

## Goals

1. Play every media case in `00-vision.md` from one code path.
2. **YouTube is fetched and decoded once per role**, never once per window.
3. Every player has its own **output device** (and channel pair) — including YouTube preview.
4. Video frames are available to **any number of windows** in-process.
5. One **authoritative clock** for the game; everything else follows it.

---

## Building block: `MpvPlayer`

A thin, safe wrapper over libmpv (`mpv_create`, `mpv_set_option`, `mpv_command`, `mpv_observe_property`,
`mpv_render_context_*`). One `MpvPlayer` = one `mpv_handle` = one media pipeline.

```csharp
public interface IMediaPlayer : IAsyncDisposable
{
    Task LoadAsync(MediaSource source, MediaLoadOptions options, CancellationToken ct);
    void Play();
    void Pause();
    /// <summary>Stops and unloads the file; the player can be reused.</summary>
    void Unload();
    void Seek(TimeSpan position);
    TimeSpan Position { get; }        // read from "time-pos" (observed property, cached)
    TimeSpan? Duration { get; }
    double Volume { get; set; }       // 0..1 → mpv "volume" 0..100
    bool Muted { get; set; }
    string? AudioDevice { get; set; } // mpv "audio-device" id, null = auto
    MediaState State { get; }         // Idle, Loading, Buffering, Ready, Playing, Paused, Ended, Error
    double LevelRms { get; }          // 0..1 from astats filter, see Metering
    event Action<MediaState> StateChanged;
    event Action<string> ErrorOccurred;
    IFrameSource? Frames { get; }     // null when video disabled
}
```

`MediaSource` is a discriminated record: `LocalFile(path)`, `YouTube(videoId)`.
`MediaLoadOptions`: `Audio` (bool), `Video` (bool), `StartAt` (TimeSpan), `EndAt` (TimeSpan?), `MaxHeight` (int, default 720), `ExternalVideo` (MediaSource?).

### mpv options used (per instance)

| Purpose | Option / command |
|---|---|
| Output device | `audio-device=<id>`; device list from `audio-device-list` property |
| Video off (audio-only role) | `vid=no` |
| Audio off (visual-only role) | `aid=no` (no audio stream is downloaded for YouTube either) |
| YouTube | `ytdl=yes`, `ytdl-raw-options=no-js-runtimes=` (yt-dlp ignores a JavaScript runtime installed on the computer — with Homebrew's Deno it reached YouTube another way and every stream failed with 403; now every computer behaves the same), `script-opts=ytdl_hook-ytdl_path=<sidecar yt-dlp>` (only when the app's own lookup
is unavailable — see "YouTube lookups"), `ytdl-format=bestvideo[height<=720]+bestaudio/best[height<=720]` (or `bestaudio` when `Video=false`) |
| Hardware decode | `hwdec=auto-safe` |
| Range | `start=<sec>`, `end=<sec>` |
| External video for Case 2/3 | after load: `video-add <file-or-ytdl://ID>` then `vid=1`; plus `audio-delay` for `#VIDEOGAP` (see below) |
| Frame delivery | `mpv_render_context` with `MPV_RENDER_API_TYPE_SW` (software) rendering into our buffer |
| Buffering state | observe `paused-for-cache`, `demuxer-cache-duration`, `core-idle`, `eof-reached` |
| Metering | `af=@meter:lavfi=[astats=metadata=1:reset=1:measure_overall=none:measure_perchannel=RMS_level]`; read `af-metadata/meter` → `lavfi.astats.1.RMS_level` (dBFS) at ~20 Hz |
| Channel pair on multichannel device | `audio-channels=<n>` + `af=@route:lavfi=[pan=<n>c|c<k>=c0|c<k+1>=c1]` where *k* = channel offset |

Everything mpv-specific stays inside `MpvPlayer`. Nothing else in the solution knows mpv option names.

### Threading

libmpv delivers events on its own thread (`mpv_set_wakeup_callback`) and render updates on another.
`MpvPlayer` drains events on a dedicated task, updates cached properties with `Volatile`/`Interlocked`,
and raises .NET events **on a thread pool thread**. Callers marshal to the UI themselves. No mpv call
is made from a render/frame callback.

---

### YouTube lookups (`YouTubeResolver`, `YouTubeStreams`, tested)

YouTube counts the lookups (yt-dlp asking for a video's streams) and after too many from one connection pauses
("confirm you're not a bot") — a bar hit it after ~2 h (GitHub #5). So the app looks a song up **once** and keeps
the answer: `MpvPlayerFactory.YouTube`, shared by all players, runs `yt-dlp -J --no-playlist --no-js-runtimes
-f "bv*+ba/b/ba/bv*"` (the `-f` only so yt-dlp lists the streams instead of insisting on one file with both, which many
videos lack without ffmpeg) and keeps the answer until 15 minutes before its addresses expire (`expire=` in them,
~6 h). Preview, Game Player and a song sung again play from it: about one lookup per song instead of two or three.
`YouTubeStreams.Pick` makes the choice mpv's format rule made (avc1 video up to the height + the best audio, else
another codec, else one stream with both; picture strips and HLS playlists skipped); `MpvPlayer` opens the streams
directly — two joined as an EDL with UTF-8 byte lengths, since the addresses hold commas — with yt-dlp's headers
(`user-agent`, the rest appended one by one). A lookup waited for by preview and game at once runs once; a failed
one is not kept, its yt-dlp `ERROR:` line goes to `PlaybackError`. A refused kept address (the router got a new IP,
or it expired early) → `Forget` and the retry looks it up anew. Without yt-dlp, mpv's own `ytdl_hook` path remains.

**"Not a bot" pause.** After many lookups YouTube may answer "Sign in to confirm you're not a bot" for a while
(minutes to a few hours). The resolver then asks nothing for `BotPause` (5 min) — every YouTube load fails at once with
the same explanation, local songs play — and tries again with the next load after that. Not retried, never the song's
fault (not marked), no yt-dlp update hint (`PlaybackError.YouTubePaused`). The DJ gets one dialog ("YouTube is paused
for a while", local songs still work, it passes by itself), then for 30 minutes only a toast per further song
(`YtDlpService.ShowError`, the one place every load and playback error goes through).

**Soak test** (developer builds, `Diagnostics.SoakTest`): uses YouTube like a busy DJ for hours — a random YouTube
song into the preview every 30 s, every 3.5 min a song into the Game Player and played (every second time the one just
previewed). `caffeinate -dims env USDJ_SOAK=3 dotnet run --project src/UltrastarDJ.App` (hours; `caffeinate` keeps the
Mac awake while it runs). The log gets a `Soak:` line per step (ok/FAILED, ms, how often YouTube was asked), every
error dialog (then closed), the first "not a bot" pause with the lookup count, and a summary every 15 min.

**No YouTube login.** Tried in Sprint 37 and removed: with a browser's login yt-dlp acts as a logged-in browser,
whose addresses need a JavaScript runtime (Deno) to decode — without one only pictures; with one the lookup works but
YouTube refuses the streams themselves (its SABR delivery for logged-in users wants tokens that exist to stop
programs like this). Not worked around.

## Roles and channels

```mermaid
flowchart LR
  subgraph Game channel
    GA["GameAudio player<br/>audio authority<br/>audio-device = game device"]
    GV["GameVisual player<br/>aid=no, follows clock"]
  end
  subgraph Preview channel
    PV["Preview player<br/>audio+video<br/>audio-device = preview device"]
  end
  GA -->|time-pos| Clock[MediaGameClock]
  Clock --> Follower[ClockFollower] --> GV
  GA --> FB[FrameBus]
  GV --> FB
  PV --> PS[PreviewSurface]
```

| Role | Audio | Video | Device |
|---|---|---|---|
| **GameAudio** | yes | only when the same file/stream is also the visual (Cases 4, 6) | game |
| **GameVisual** | no | yes | — |
| **Preview** | yes | yes (small) | preview |

`MediaChannel` (`Game`, `Preview`) owns: its player(s), `OutputDevice` (device id + channel offset), `Gain`,
`Level`. Device/gain are persisted per channel. A channel is a long-lived service; players inside it
are re-created per song (a fresh `mpv_handle` per song is cheaper than fighting stale state).
When a local song has both `#VOCALS` and `#INSTRUMENTAL` stems, Game owns two audio players and follows the primary
player's clock to keep the second track aligned. Their independent 0–1 gains multiply the channel gain and can change live.
`#MP3` remains the full-mix fallback for charts without a `#VOCALS` stem.

---

## `MediaPlan` — mapping the six cases

`MediaSourceResolver.Resolve(Song) → MediaPlan` decides what each role plays. Pure function, unit-tested.

| Case | GameAudio source | GameAudio video? | GameVisual source | `#VIDEOGAP` mode |
|---|---|---|---|---|
| 1 MP3 + image | mp3 | no | — (image via UI) | — |
| 2 MP3 + local video | mp3 | no | local video, `aid=no` | A |
| 3 MP3 + YouTube | mp3 | no | `ytdl://ID`, `aid=no`, video-only format | A |
| 4 YouTube only | `ytdl://ID` (audio+video) | **yes** — same instance is the visual | — | B |
| 5 MP3 + cover | mp3 | no | — | — |
| 6 local video only | local video (audio+video) | **yes** | — | B |

Case 3 downloads **one video-only stream** (no audio track). Case 4 downloads **one audio+video stream**.
Compared to the prototype (3–4 full streams) this is the minimum possible.

### `#VIDEOGAP`

- **Mode A** (separate audio file): the visual must be at `T + videoGap` when game time is `T`.
  `ClockFollower` targets `clock.Position + videoGap`.
- **Mode B** (video *is* the audio): both start at `videoGap` inside the file; game time
  `T = player.Position − videoGap`. `MediaGameClock` subtracts it; `LoadAsync` uses `StartAt = videoGap`.

The clock always starts at **0 = game time 0**, so `#GAP`, lyrics and note timing never know about `#VIDEOGAP`.

### `#START` / `#END`

Applied to the GameAudio player (`start`, `end` options). `MediaGameClock` exposes `Position` relative to
`#START` so notes stay aligned to the file's own timeline — **check the UltraStar spec**: note beats are
relative to the file start, not to `#START`; the clock therefore reports *file position − videoGap* and
the UI simply begins at `#START`. Song end is detected by `eof-reached` or `Position ≥ End`.

---

## Clock and sync

```csharp
public interface IGameClock
{
    /// Seconds of game time (0 = audio start after #VIDEOGAP handling). Monotonic while playing.
    double PositionSec { get; }
    bool IsRunning { get; }
}
```

`MediaGameClock` reads `time-pos` from GameAudio (observed, ~updates every video frame or 50 ms) and
**interpolates** between updates with a `Stopwatch`, clamped so it can never run ahead by more than one
update interval. This is the prototype's `smoothTime` idea, now in-process and with real time-pos updates
instead of 16 ms IPC ticks.

`GameTicker` runs a 60 Hz loop (dedicated thread + `PeriodicTimer`) that publishes `GameTick(positionSec, beat)`
via the messenger. Beamer controls invalidate on the tick; scoring reads mic pipelines on the tick.

`ClockFollower` (GameVisual only), 20 Hz:
- `drift = visual.Position − (clock.Position + videoGap)`
- `|drift| > 0.35 s` → hard `Seek`
- `0.05 s < |drift| ≤ 0.35 s` → nudge `speed` to 0.98 / 1.02 until inside 0.02 s, then back to 1.0
- paused ↔ playing mirrored from the audio player.

---

## `FrameBus`

```csharp
public interface IFrameSource
{
    /// Latest decoded frame. BGRA32, top-down. Buffer is owned by the source; copy inside the callback.
    event Action<FrameRef> FrameReady;
    (int Width, int Height) Size { get; }
}
```

- `MpvPlayer` renders with the software render API into one `FrameBuffer` sized to the video (capped at
  1280×720). The first frame often comes at 1280×720 before mpv reports the video size, so the buffer is
  reallocated right after the start: the aligned block must be released with `AlignedFree` — the plain `Free`
  corrupted Windows' heap and killed the app a second after every video started (`FrameBufferTests`).
- `FrameBus` fan-outs `FrameReady` to subscribed **surfaces**. Each `VideoSurface` control owns a
  `WriteableBitmap`, copies the frame into it on the render thread, and calls `InvalidateVisual()` via the
  dispatcher. Copy cost at 720p BGRA ≈ 3.7 MB/frame — fine for 3 surfaces at 30 fps.
- Future optimisation (not now): OpenGL render API + shared texture. Keep `IFrameSource` stable so this is a
  drop-in.

The DJ window may show a small monitor of the game visual using the same bus. The preview player has its own
`IFrameSource` shown only in the preview widget.

---

## Readiness / buffering (replaces `canplaythrough`)

`PlaybackService` may enable **Play** only when:
- GameAudio `State == Ready`: file loaded and, for **network sources only**, `demuxer-cache-duration ≥ 2 s`
  (or the rest of the file is cached). mpv does not cache local files (`cache=auto`), so they are ready at
  `FILE_LOADED`. If a network cache never reaches the threshold, the player starts anyway after 8 s. No `FILE_LOADED`
  at all within 60 s (yt-dlp or the stream stuck on a slow connection) → the load gives up (`MpvPlayer.TooSlowMessage`,
  "took too long" — not a song problem, the song is not marked). A cancelled load (`CancellationToken`) stops mpv at
  once. The Game Player and the preview player show ✕ on the spinner; loading another song cancels the one still
  loading (`PlaybackService.LoadAsync`, `PreviewViewModel.LoadAsync`) — before, a stuck load blocked every song. Every
  way in (library, preview, queue, Details) is an `AllowConcurrentExecutions` command: a running one must not refuse
  the next song. While loading, title and artist show greyed (Game Player `TitlePending`, preview `Loading`).
- The device check (every 3 s) asks only each channel's idle probe player, never the song's: the song's player is
  destroyed on the UI thread whenever a song is cleared, and a query at that moment read freed memory (crash when a
  Bluetooth speaker switched itself off mid-load). `MpvPlayer.ListAudioDevices` also refuses once disposal began.
- GameVisual (if any) `State == Ready`,
- every open beamer has reported `BeamerReady` (window laid out, surfaces subscribed).

This gives YouTube a real readiness signal — the prototype had none.

### Lessons from the spike (keep)
- Shutdown order is strict: stop render thread → `mpv_render_context_free` → `quit` → wait for the event
  thread to see `MPV_EVENT_SHUTDOWN` → `mpv_terminate_destroy`. Calling terminate while another thread is in
  `mpv_wait_event` deadlocks.
- `af-metadata/<label>` does not reliably notify via `mpv_observe_property`; poll it (50 ms) from the event loop.
- The macOS libmpv comes from IINA (universal, macOS 11+). Its dylibs use `@rpath`, which IINA's executable supplies; `fetch-natives.sh` adds `@loader_path` as rpath to each and re-signs.

---

## Device routing

- Device list: union of mpv `audio-device-list` (for output names/ids mpv understands) and PortAudio outputs
  (for channel counts). Matched by name; expose `OutputDeviceInfo { Id, Name, MaxChannels }`. mpv lists every audio
  API it was built with, so `MpvPlayer.ListAudioDevices` keeps the native route only (drops `openal` — "Default
  (openal)" on Windows —, `avfoundation/…`, `sdl`, `jack`). **Linux:** mpv reaches each speaker through PulseAudio,
  PipeWire and a dozen ALSA names (`sysdefault`, `front`, `surround51`, `dmix` …); `MpvPlayer.Offered` (tested) keeps
  one route — `pulse/<sink>` (PipeWire serves it too, same sink names), else `pipewire/<sink>`, else ALSA's
  `sysdefault:` / `hdmi:` names — and drops its "Default (pulse)" (same as `auto`). Raw ALSA names would go around the
  sound server and hold the card. Each speaker appears once; the one the system plays on now is
  marked "(default)". "System default" is not offered next to it (it was the same speaker twice): older settings
  holding it are pinned to that speaker once it is known (`OutputsService.PinSystemDefault`); it stays only as the
  fallback while no speaker can be named.
- Multichannel devices are offered as pairs ("Device — Ch 1–2", "Ch 3–4", …). Selection stores `(deviceId, channelOffset)`.
- Hidden device name patterns: `blackhole`, `loopback`, `speaker audio recorder`, `screen recorder`, `stereo mix`
  (Windows' recording of the speakers — as a mic it would score the song itself).
- **Windows:** PortAudio lists each device once per host API (MME, DirectSound, WASAPI, WDM-KS) plus virtual
  "Sound Mapper" / "Primary Sound Driver" entries. `PortAudioBackend` keeps WASAPI's only, with WASAPI's own defaults:
  full names (MME cuts at 31 characters) that match mpv's `wasapi/…` list by name. Shared mode accepts only the
  device's mix rate, so streams open at `DefaultSampleRateHz`. macOS / Linux have one host API and are unfiltered.
- **Linux:** PortAudio talks to ALSA only: each card (`Logi USB Headset H340: Audio (hw:2,0)`) plus virtual names
  (`sysdefault`, `pipewire`, `default` …, with 64–128 channels). Audio Input offers the cards only (their own channels:
  a SingStar dongle's left and right stay apart). PipeWire / PulseAudio is one ALSA device on the default speaker, so
  an output on a chosen speaker is opened by sink name through the plugin's argument (`pipewire:NODE=<sink>`, else
  `pulse:DEVICE=<sink>`, `PortAudioBackend.SinkOutputId`; PortAudio opens it via `PaAlsaStreamInfo`).
- Hot-plug: poll `audio-device-list` every 3 s while a routing view is open; if the selected device vanishes → reset to default and notify.
- **Output hot-plug** (`OutputsService`): mpv's device list is checked every 3 s (it works while a song plays; PortAudio's
  refresh does not). A chosen output that is unplugged (or not there at start) is replaced for good by **the speaker
  the system plays on now**, chosen explicitly (`Core.Playback.OutputPresence.Replacement`, tested; asked from the OS
  via `Media.SystemDefaultOutput` — Windows' default endpoint, Linux's default sink (`pactl get-default-sink` →
  `pulse/<sink>`) — else PortAudio's default by name; neither known →
  System default). Not "System default" itself: the OS makes a returning Bluetooth speaker its default again and the
  game followed it. Warning toast naming both. When it is back, an info toast says so and the DJ chooses it again —
  it never switches back by itself (that happened mid-song and confused more than it helped).
  The game output lost mid-song stops the song (rewound, still loaded; displays stay open) —
  the default speakers would be out of sync. mpv's audio output dies with the device ("Could not open/initialize audio
  device -> no sound") and `ao-reload` has nothing to reload, so `MpvPlayer.AudioDevice` reselects the audio track when
  `current-ao` is empty — otherwise Play on the loaded song stayed silent until a new load. The Audio Output popup updates live.
- **The speaker the game really plays on** (`OutputsService.GameOutputKey`, the latency and calibration key): the
  chosen output, or for System default the device that is the default now (`SystemDefaultOutput`, else PortAudio's
  default output by name → mpv's id; only a present one counts, PortAudio's list is stale while a stream is open).
  macOS uses the PortAudio fallback for now (CoreAudio's default device uid would match `coreaudio/<uid>`). Shown as "System default ·
  Speakers (Realtek(R) Audio)". It changing (chosen, replaced, a new system default) raises `GameOutputChanged`.
- **Speaker kind** (`Media.OutputKinds`, tested): Bluetooth / display / other, for the latency estimate of an unmeasured
  speaker. Windows: the endpoint's registry entry (enumerator `BTH…` → Bluetooth, form factor 9 → display); macOS: a
  Bluetooth device's uid is its address; PulseAudio / PipeWire: `bluez` / `hdmi` in the sink name.
- Mic monitoring uses a **separate PortAudio output stream** on the game device (see `03-game-engine.md`). Two streams on one device are mixed by the OS; that is acceptable and much simpler than routing mpv PCM through our own mixer.
  `OutputsService.GamePortAudioDeviceId` finds it by name (mpv's description = PortAudio's name on macOS / Windows);
  on Linux by sink (`pulse/<sink>` → `pipewire:NODE=<sink>`), as no PortAudio name matches there.

### Known fallback
If `pan`-based channel-pair routing or `astats` metering proves unreliable on a platform, the fallback is to
decode audio ourselves (FFmpeg.AutoGen) into a `PortAudio` output stream and keep mpv for video only.
Do **not** start there — measure first.

---

## Preview channel specifics

- One `MpvPlayer` with audio + video, `audio-device` = preview device, small surface in the DJ window.
- For YouTube: `ytdl-format=best[height<=360]` — preview quality is irrelevant, bandwidth matters.
- Loading a song into the game while it is previewing: preview keeps playing (DJ may cue). Starting the game
  **does not** stop preview automatically; the DJ decides. (Prototype behaviour; revisit if annoying.)

---

## Failure handling

| Failure | Behaviour |
|---|---|
| yt-dlp missing / outdated | `SidecarLocator` finds it (app data `sidecars/` first, then the bundle); `YtDlpService` runs `yt-dlp --version` once at start (logs it, absorbs macOS's first-run scan) and checks GitHub for a newer release (toast). Settings → YouTube updates it: downloads the folder-build zip (`yt-dlp -U` cannot update folder builds) into `sidecars/yt-dlp/`; new players use it at once. Errors an update usually fixes get a hint in the dialog (`PlaybackError.YtDlpMayHelp`) |
| YouTube refuses the resolved stream (HTTP 403 / 5xx on googlevideo.com, intermittent) | `MpvPlayer.LoadAsync` loads again with a fresh yt-dlp run, up to 2 retries 0.5 s apart, staying "Loading"; only then the error is reported. Rule: `StreamRetry.IsRejectedStream` (tested) — also "[stream] Failed to open …googlevideo.com…", since ffmpeg logs globally and the 403 line can land in another player's log. Logged as "retry n/2". The error then carries this load's mpv lines (`MpvPlayer`, last 25), so `PlaybackError` says "YouTube refused this video right now …" and the details show the cause |
| YouTube video unavailable / geo-blocked | `ErrorOccurred` → `PlaybackService` stops, DJ sees dialog with mpv's message; on load, the song is marked in the library (`LoadFailureService`, cleared when it loads again or changes) |
| Output device disappears during song | mpv falls back to default automatically; we show a toast and reset the stored device |
| Local file unsupported | libmpv/FFmpeg decode nearly everything; if it fails the validator error dialog shows the mpv error |

---

## Acceptance test for the media spike (Sprint 1)

1. Play a YouTube ID in the game channel: audio on **device B**, video visible in DJ monitor **and two** beamer windows simultaneously, single download (verify with yt-dlp/mpv logs: one format request).
2. Simultaneously play a local mp3 in the preview channel on **device A** (headphones).
3. Case 3: mp3 + YouTube visual stays within 50 ms after 3 minutes (log drift).
4. Pause/resume/seek keep both roles aligned.
5. Switch the game device mid-song → audio moves, video continues.
6. Meter values move with the music on both channels.
7. Case 6 with `#VIDEOGAP:19.5` → game clock reads 0.0 when the file is at 19.5 s.
