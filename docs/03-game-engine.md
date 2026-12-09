# 03 — Game Engine: timing, microphones, pitch, scoring, rendering data

All of this was implemented and tuned in the prototype. Formulas and thresholds below are the
tested values — keep them unless a test proves otherwise.

---

## UltraStar timing essentials

| Tag | Unit | Meaning |
|---|---|---|
| `#BPM` | quarter-beats/min ×¼ | **Real beats per minute = BPM × 4.** `#BPM:120` → 480 beats/min |
| `#GAP` | **ms** | Audio time of beat 0 |
| `#VIDEOGAP` | **seconds** | See `02-media-engine.md` |
| `#START` / `#END` | seconds / ms (check parser) | Playback range |
| note `pitch` | semitones relative to C4 (=0) | 12 per octave; may be negative |
| note `startBeat`, `lengthBeats` | beats | may be **negative** (pre-GAP notes) — never clamp |

```csharp
static double BeatLengthSec(double bpm) => 60.0 / (bpm * 4);
static double BeatAt(double gameTimeSec, Song s) => (gameTimeSec - s.GapMs / 1000.0) / BeatLengthSec(s.Bpm);
static double MsToBeats(double bpm, double ms) => (ms / 1000.0) * (bpm / 60.0) * 4;
```

Note types: `:` normal, `*` golden, `F` freestyle, `R` rap, `G` rap-golden. `-` ends a phrase (line break),
`P1`/`P2` switch voice (duet → separate `NoteTrack`). Who sings a duet (`Core.Game.DuetVoices.Singers`): the DJ can assign multiple players to either voice (popup on load), else the first two players set up take one voice each; unassigned players sit out (no lane, no score, no mic). A single selected player sings both voices merged (where both sing at once, voice 1). Singer names: `#P1`/`#P2`, `#DUETSINGERP1/2`, or USDB's `p1=`/`p2=` inside `#VIDEO`. A lane shows a phrase from 3 s before it is sung (`NoteLaneGeometry.ActiveLine` lead-in) — a silent voice has an empty lane. `#RELATIVE:yes` is legacy — detect and warn, don't crash.
Syllable spacing: trailing/leading spaces in the note text are word boundaries — the parser **must not trim** them.

---

## Playback state machine

```mermaid
stateDiagram-v2
  [*] --> Idle
  Idle --> Loaded: Load(song)   [validate, resolve MediaPlan, players load, wait Ready]
  Loaded --> Preview: Get ready  [beamers show title/cover]
  Preview --> Loaded: Home
  Loaded --> Countdown: Play
  Preview --> Countdown: Play
  Countdown --> Playing: after 3-2-1 [start GameAudio, start mics, start ticker]
  Playing --> Paused: Pause
  Paused --> Playing: Resume
  Playing --> Score: end reached or Stop
  Paused --> Score: Stop
  Countdown --> Score: Stop
  Score --> Loaded: Home [rewound]
  Score --> Preview: Get ready [rewound]
  Score --> Countdown: Play [rewound — sing it again]
```

Owner: `PlaybackService` (App); which action is allowed when: `Core.Playback.PlaybackRules` (tested).
The Game Player card has four buttons (prototype): **Home** (beamers to the start view, song stays loaded),
**Get ready**, **Play/Pause** (one button: play → pause while playing → resume; shows play and is disabled during
the countdown) and **Stop** (score screen). Home is disabled while a song runs — Stop ends a song, never Home.
A song is only unloaded by loading another one.

Rules from the prototype:
- `Load` allowed only in `Idle`/`Loaded`/`Preview`/`Score`.
- `Play` allowed only when a beamer is open **and** media is `Ready`.
- Audio-config views are locked while `Countdown`/`Playing`/`Paused`.
- A beamer that closes while `Countdown`/`Playing`/`Paused` (by hand, Displays panel, failure) stops the song like Stop
  (score screen) with a warning toast; the DJ reopens it and presses Play.
- The countdown runs **on the beamer clock**: `BeamerWindow` shows 3-2-1 and reports `CountdownDone`; the first report starts the media (dedupe when two beamers report). This is what makes the visual countdown and audio start coincide.

---

## Microphone pipeline (per player)

```
PortAudio input (device, channel L/R/mono)
  → inputGain (0–2)                      ← boosts quiet mics; applied first
  → noise gate (threshold 0–0.5, peak)   ← below → silence: no pitch, no monitor output
  → level meter (RMS, 20 Hz to UI)
  → hop buffer 2048 samples @ device rate (≈46 ms @ 44.1 kHz), hop 256
  → YIN → (frequencyHz, clarity)          ← reject clarity < 0.9 or hz outside 60–1200
  → midi = 69 + 12·log2(hz/440)  (float; UltraStar pitch = midi − 60)
  → PitchRingBuffer(5) median             ← rejects one-frame spikes; cleared on start/resume
  → PitchSample { PlayerId, MidiNote (−1 = silence), Level }
```

- One `MicPipeline` per **active** player = has a mic assigned, not disconnected, assigned to an **open** display.
- Runs entirely on the PortAudio callback thread + one worker; **no allocations** in the callback (preallocated buffers, `ArrayPool` never used there).
- `PortAudio` stream per **device**, demuxed to players by channel — two players on L/R of the same interface share one stream.
- **Windows:** inputs open in WASAPI **exclusive** mode, shared mode only when that is refused. Shared mode mixes a
  device down to its "Default Format" in the Sound settings — often mono for USB mics, so a SingStar dongle delivered
  mic 1 + mic 2 on both channels (measured: L/R identical in MME, DirectSound and WASAPI shared; separate in
  exclusive). While the app has a mic open no other program can use it. Outputs stay shared (mpv plays there too).
- Hot-plug: device list polled every 3 s; disappearance → `MicDisconnected(playerId)` message, pipeline stopped, UI toast; reappearance → `MicReconnected`, auto-restart if still assigned.

### Monitoring mix

`MonitorMixer` opens one PortAudio **output** stream on the game output device (respecting channel offset)
and sums each active player's gated mic × `mixGain` (0–1 = 0–100 %, new players 80 % like their input gain: mix only turns a mic down, boosting is the input gain's job; older
settings above 1 read as 1; muted → 0, fader position kept — the mute is for the song only, the Audio Input mic test always plays the mic). Starts when the
song starts, stops on `Score`/`Stop`. In the mic test it is on whenever at least one mic is tested, on the game
output — not a choice (it is where the mics are heard during a song and what they are calibrated for; it follows a
change of the game output). Each card names it in its calibration line.

The output stream opens only once a mic would be heard (not muted, mix above 0): its callback is managed code on
the device's IO thread, and on macOS mpv's output to the same device in this process runs on that thread too. Every
GC pause (about every 4 s during a song with a display open) held both up — the song clicked even with every mic
muted. Once open it stays open until the song ends (reopening would click as well).

Mic and output are separate devices: the mic writes in bursts (its block size, 256–1024 frames on USB), the
output reads in its own, and the two clocks drift apart slightly. Each mic's reader therefore keeps a lead behind
the writer covering both blocks (largest mic block, max 2048 + 1.5 × the largest output block so far + 128) and
nudges its read speed by at most ±0.3 % to hold it; each time it runs dry the lead grows by ~10 ms (up to ~50 ms) —
GC pauses hold the mic's callback up and the output asks first (live: one jump per gen1 GC until it learned); about to starve or far behind → jump back to the lead. A fixed 512-sample lead ran
dry — the reader overtook the writer and played gaps, heard as a metallic, robotic voice (tests drive both
callbacks interleaved in time, with drift). Crackling evidence in the log when a stream stops: each mic's jumps (ran dry /
fell behind, largest mic block) and the drop-outs PortAudio reported per device (input/output under- and overflows) —
counted in the callbacks, logged once.

### Practice speed

The Game Player's speed button (and the single-screen bar's) plays a song at 1× / 0.9× / 0.8× / 0.7×
(`PlaybackService.SetSpeed` → mpv `speed`, which keeps the pitch). Game time runs at the media's speed
(`MediaGameClock` advances by the player's speed; a following visual player is nudged around the clock's speed,
`ClockFollower`), so notes and lyrics stay with the music. The two delays below are real time, so they shrink with the
speed: display = clock − output latency × speed, sung beat = beat − mic delay × speed (`LatencyModel.DisplaySec`,
`GameSession.SungBeatAt`, tested). Every load resets the speed to 1× — the next singer never starts in slow motion.
The speed goes to mpv without waiting for its answer (`mpv_set_property_async`): mpv rebuilds its tempo filter, and a
busy player would otherwise hold the UI thread (the freeze seen once in Sprint 36). `Diagnostics.UiHangLog` writes
"UI not responding for … s" / "UI responding again after … s" when the UI thread stops answering for over 2 s.
Not 1×: "0.8×" next to the elapsed time on the displays, and "Sung at 0.8×" with the scores.

### Latency and sync

`Core.Timing.LatencyModel` (tested). Two measured quantities, after USDX / Tune Perfect:

- **Output latency** per game output (device + stereo pair, `OutputsService`, 0–800 ms): the app plays a sound →
  the audience hears it (cable ~15 ms, TV/HDMI 50–150 ms, Bluetooth 150–300 ms). The beamers and the scorer use
  `display = clock − latency`, so lyrics and notes appear when the audience hears the song. Set in Audio Output →
  Game → **Lyrics ahead of the music?** (a closed row showing the value; opened it holds **LATENCY** and
  **Test sync** — most speakers never need it, the mic calibration sets the scoring either way): a click every second on the game output (`Audio.Monitor.SyncClicks`,
  sample-exact) and a disc on every open beamer at first click + k s + latency (`SyncTestService`,
  `Controls.SyncFlash`, per display frame). Flash and click together ⇔ the value is right; the flash goes through
  the same render path and projector as the lyrics. Needs an open beamer and no running song. Replaces the old
  Settings → Lyrics offset (migrated once: latency = −offset).
- **Calibrated total** per player **and game output** (Audio Input → **Calibrate**, `LatencyTest`): an A4 tone on the
  game output → speaker → air → mic → USB → the game's own pitch analysis (`MicPipeline`, every 33 ms) → A4
  recognised. 5 trials, median. Kept per speaker (`PlayerConfig.Calibrations`, key = `GameOutputKey`): Bluetooth adds
  hundreds of ms, so a calibration is only valid for the speaker it was measured on; switching back finds it again.
  Settings with the older single calibration move it to its output once (`PlayerConfig.Migrated`, on load).

The player's **mic delay** on the game output (`LatencyModel.MicDelay`, `OutputsService.MicDelayFor`): calibrated
there → total − that output's latency (never below 0). Not → an **estimate**: 140 ms (USDX's default mic) plus, while
the output's latency is not set either, a typical speaker of its kind (Bluetooth 200 ms, display 80 ms, other 0 —
`Media.OutputKinds`). Each Audio Input card shows it live for the game output now, below a divider under the faders:
"Mic delay 368 ms" (or "Mic delay 340 ms — estimated") beside **Calibrate**, and under both, full width, green
"Calibrated for JBL Charge 5" or red "Not calibrated for Speakers (Realtek)". When the game output changes and players with a mic are
not calibrated there, a warning toast names them with **[Calibrate]** (opens Audio Input) and **[Later]**.

Scoring compares at `display − mic delay` (`GameSession.SungBeatAt`, USDX `MidBeatD`): it is not applied as an audio
delay, it shifts the beat a heard pitch is matched against. The sung fill therefore lags the lyrics by the mic delay
— correct and expected. `display − mic delay = clock − total`, so the output latency only moves the lyrics: scoring
does not change if it is set before or after calibrating (test `Scoring_IsIndependentOfWhenTheLatencyWasSet`).

The pitch analysis alone takes ≈ 60 ms from a tone onset to a stable note (YIN window 2048 at 48 kHz, analysis
every 33 ms, median of 5; measured by `PitchPathDelayTests`). The old calibration detected the beep in the raw
signal and missed it; the tone-through-analysis calibration includes it.

---

## Smooth note fill and clock

- **Clock** (`Media.MediaGameClock`, tested): after USDX `TLyricsState.Synchronize` — an own high-resolution timer
  drives song time; mpv's `time-pos` only corrects it (averaged difference; timer behind > 10 ms → jump forward,
  ahead > 10 ms → hold until the audio catches up; > 250 ms off = seek → follow at once; paused = audio position).
  Never runs backwards.
- **Sung beat** (`GameSession.SungBeatAt`, tested): song beat − the player's mic delay (USDX `MidBeatD`, per player).
  The scorer evaluates it; the beamer's fill grows up to it.
- **Fill edge**: the beat being sung right now ends at the continuous sung beat instead of its whole-beat end
  (USDX `SingDrawPlayerLine`: right − (1 − frac(MidBeatD))). Tune Perfect does the same with its delayed beat.
- **Redraw**: `GameOverlayControl` redraws once per display refresh (`TopLevel.RequestAnimationFrame`).
- Not adopted: USDX's mid-beat sampling (−0.5 beat). USDX samples each beat once; we sample it at 60 Hz and keep
  the best result, so shifting would only add delay.
- Latency: everything above reads `display = clock − output latency`; see "Latency and sync".

## Note bars (beamer)

Prototype NoteLane.svelte, drawn in `GameOverlayControl`: ≤ 2 players on a beamer → 16 rows, bars ≥ 40 px, radius 8;
3–4 players → 12 rows, ≥ 28 px, radius 4 (bar = max(80 % row, minimum)). Settings → **Note bar style**: White
(white 18 % fill, white 35 % border) or Black (black 45 %, white 55 %; the default — reads on bright and dark video); border mixed 55 % with the player colour,
2 px, soft glow. Glows are the prototype's CSS `box-shadow` numbers drawn as two Avalonia shadows (a tight bright one
and a wide soft one, `GlowOf`) — one shadow with the same numbers was nearly invisible; outline-only shapes get a
transparent fill, since Avalonia draws no shadow for an unfilled shape (the correct-note glow never showed).

**Reduce effects** (Settings, for slow computers; off by default): no glows, no stars on perfect notes, no golden
sparkles, no 100 % star burst, no golden shimmer, no star shower on the score screen. Hits still show by their border
(white, gold, magenta, the player's colour); countdown, lyrics, fills, the phrase rating, the count-up and trophies
stay. Never switched on by itself: each display reports the time between its frames (`Game.FrameMonitor`); after a
song in which at least one frame in twenty took over 50 ms (at least 300 frames drawn), the DJ window shows once per
run a 10 s hint "The displays stuttered during this song" with **Open Settings** and **Ignore**. Every song logs its
frame counts. Golden: gold tint + border, glow, shimmer (1.4 s). Rap and freestyle use hues no player has (players blue/red/green/yellow, golden gold), each a 12 % tint
with a 2 px dashed border over a dark 3 px underlay so it reads on bright video. Rap: magenta `#E040FB`, never filled; hit (any voice) → solid
with a magenta glow that flares (peak at 40 % of 0.5 s) and settles, like the correct pulse, badge R (★ golden rap). Freestyle: teal `#2DD4BF`; once the player is heard on it, a solid border in their
colour with a glow, badge F, never filled. ≥ 50 % correct → border pulse (white; gold for golden) peaking at 40 % of 0.5 s, then a lasting glow.
Correct fill = player colour 85 % inside the bar (golden: gold); wrong = player colour 50 % on the sung row.
Grid lines (Settings → **Grid lines**, default on, live): a stave as in USDX — a semitone is half a line spacing, so one
faint line runs through the middle of every second row (8 or 6 lines); notes sit alternately on a line and between two.
Bar height is unaffected.
Scoring effects (`App.Game.ScoreEffects`, after USDX UGraphicClasses / USingScores, allocation-free): a perfect
note (every beat right) gets three twinkling stars at its top-right corner once sung through; golden notes sparkle on
the sung part with a twinkle at the fill edge while hit; at the end of each phrase (when the mic has delivered its
last beat) `Core.Game.PhraseRating` rates it — round(share of the phrase's points × 8) — and GREAT! (6), AWESOME! (7)
or PERFECT! (8, ≈ 94 %+) pops up in the lane (0.35 s pop, 0.55 s rise to 70 %, 0.2 s fade); USDX's lower words
(awful … good) are not shown. A 100 % phrase also bursts stars in the player's colour. On the score screen, once the count-up has finished, stars in the
winner's colour twinkle and drift upwards for 5 s (`Controls.StarShower`).

## Score screen

One row per player: trophy for the first three (gold, silver, bronze — `Core.Game.Podium`, tested: equal scores
share a place and the next is skipped, 1-1-3; no points, no trophy), name, a 36 px bar in the player's colour, the percentage in that colour and
the score; bar, percentage and score count up together (1.8 s). The percentage is the score as a share of the points
possible — the whole song (`MaxScore`), or after an early stop what was possible until each player's sung beat
(`PlayerScorer.MaxScoreUntil`: scorable beats before it plus the bonus of finished lines). An early stop adds the note
"Stopped at m:ss — percentages of the points possible until then". The trophies stay hidden while the bars count
(who won stays open) and fade in afterwards one place at a time, 0.7 s apart: bronze, silver, gold last — then stars
in the winner's colour.

## Mic meter (beamer)

Five bars in the player's colour before the name and score (after them they moved with every wider score), as tall as the name's capitals: shows the singer their mic
works. Loudness above the player's noise gate (`Core.Players.MicActivity`: 0 at the gate, 1 at +30 dB, logarithmic)
read per frame from the mic pipeline; each bar follows it with its own slow wobble (not a real spectrum — no FFT on
the audio thread), rises at once and falls at 2.5 heights per second. Silent or gated: dots.

## Elapsed / remaining (beamer)

`Core.Timing.SongTimeline` (tested) is the playing span in game time (0 = audio start; `#VIDEOGAP` already taken
out when the video is the audio): **start** = `#START`; **end** = earlier of `#END` and the media length minus `#VIDEOGAP` (video-is-audio cases), where
the app stops by itself — the whole song plays, outro included, as in UltraStar Deluxe; Stop or Esc leads to the score
sooner. Only with neither known (a stream without a length): last note + 4 s.
Elapsed = clock − start, remaining = end − clock, progress = elapsed / (end − start), all clamped. Built once in
`PlaybackService.StartSong` (media length known); the auto-stop uses the same end. The beamer shows it in the bottom strip:
the progress bar flush with the bottom edge (first player's colour, lead-in blue without players), elapsed /
remaining pills just above it at the sides, and the lyrics anchored to the bar (the next phrase ends just above it).
The strip is as high as its content; font sizes follow the screen height. Uses the display time (clock − output latency), like the lyrics.

## Mic plug / unplug

Rule: **a player only has a mic while it is plugged in.** Device ids are device names; `AudioInputService` tracks
presence, the rules are in `Core.Players.MicPresence` (tested).

- **Detection:** PortAudio can only re-enumerate with no stream open. Idle (no mic test, no song, no monitor): the
  device list is re-read every 3 s. With streams open, a dying stream reports its device (`MicEngine.DeviceLost`).
  Opening a stream (`Pa_OpenStream`) and re-enumerating share one lock in `PortAudioBackend`.
- **Unplugged** (idle, during a mic test, or at start for a saved mic that is not there): the mic is **unassigned**
  (dropdown shows "— no microphone —"), a toast names the players. `DisplayService` takes a player without a mic off
  its beamer; that card's mic test stops. Nothing is restored automatically.
- **Plugged in:** toast "Microphone connected — assign it under Audio Input"; the device lists update by themselves.
- **Mid-song loss** (`GameMicLost`): the song **stops** (rewound, still loaded), **both beamers close**, a warning
  toast in the DJ window explains: plug in, assign, start again.
- **Device does not answer** (switched-off wireless mic, or an app that changes sound or microphones holding the
  device — seen on macOS with a SingStar dongle and a volume-mixer app: CoreAudio's start never returned and the app
  froze). Starting and stopping a stream run under `DeviceWatchdog` (tested): the caller waits at most 4 s (start) /
  3 s (stop), the driver call goes on in the background. Until it returns the device is **stuck**: opening it fails at
  once (`AudioDeviceNotRespondingException`). A start that returns late is closed at once; then the next try works.
  The mic **stays assigned**; one toast "Mic doesn't answer" names the players (in a song: "the song plays without
  it"); Calibrate shows the same in its status line. Only the native open (`Pa_OpenStream`) holds the backend lock,
  so a stuck mic never blocks the monitor output or other mics. The device list is not re-read while the call hangs.
- **Mic test is per player card** (Test / Stop); tested mics are one set opened together (L/R of one dongle share a
  stream); the monitor follows the tested mics. Closing the Audio Input panel (any way) stops all tests.

## DJ mic

For announcements (GitHub #7): one input, heard on the game output while **no song runs** — idle, loaded, "Get
ready", score screen (`PlaybackRules.DjMicAllowed`, tested). For small setups; with a mixing desk the DJ's mic goes
into the desk as usual.

- **Setup:** Audio Input, "DJ mic" card below the players: any input (also one a player sings on — never open at the
  same time), GAIN + GATE and MIX as on a player card (`DjMicConfig`, settings `dj-mic`). A USB headset is ideal:
  close to the mouth, so the speaker does not howl back.
- **Use:** under the preview player's fader, once a DJ mic is chosen: mic button (red while live, spinner while
  connecting) and the volume fader, its meter showing what the speaker gets. The card's Test / Stop is the same
  switch; a mic switched on by Test goes off with the panel, one already on from the DJ window stays on.
- **Always starts off**: at app start, and a song (from the countdown) switches it off; it stays off afterwards.
- `DjMicService` has its own `MicEngine` + `MonitorMixer` (player slot 0), so the singers' streams are untouched.
  Open only while on (an open stream stops the plug/unplug poll), opened off the UI thread (a slow device answers
  after seconds — "Mic plug / unplug"). Not answering, cannot open, game output missing or the mic lost: a toast,
  and it is off. Another game output switches it off.

## Scoring (`Core.ScoreEngine`)

Runs on the 60 Hz `GameTick` (throttle beat evaluation to **once per beat**, not per tick — at 480 beats/min
a beat is 125 ms; ticks between beats re-use the last result).

**Octave-invariant match**

```csharp
static bool Matches(double sungMidi, int targetUsPitch, double tolerance)
{
    double sungUs = sungMidi - 60;                       // UltraStar pitch space
    double diff = Math.Abs(sungUs - targetUsPitch) % 12;
    double distance = diff > 6 ? 12 - diff : diff;       // fold to [0, 6]
    return distance <= tolerance;
}
```

| Difficulty | tolerance (semitones) |
|---|---|
| Easy | 2 |
| Medium | 1 |
| Hard | 0.5 |

**Per beat**

| Note type | Correct when | Points |
|---|---|---|
| normal | match | 1 × pointsPerBeat |
| golden | match | 2 × pointsPerBeat |
| rap / rap-golden | any sound above gate | 1× / 2× |
| freestyle | always "correct", no points | 0 |

`pointsPerBeat = 10_000 / totalScorableBeats` (golden counted ×2 in the denominator so the max is exactly 10 000).
Phrase bonus (all beats of a phrase correct): +1 000 → clamp final to 10 000. *(Confirm against USDX if we
want parity; the prototype used a simpler variant.)*

**Per-note state** (used by the beamer): `correctBeats`, `isFullyCorrect = correctBeats * 2 >= lengthBeats`
(50 % threshold — accounts for beat skipping at high BPM), `firstSungRow` for the wrong-fill row.

**Output**: `ScoreEngine` publishes `PitchTick` messages ~20 Hz:

```csharp
record PitchTick(int PlayerId, double Beat, double MidiNote, bool Correct, bool IsFirstInNote,
                 NoteType NoteType, int RowPitch, int Score, int MaxScore);
```

Beamers keep their own incremental note-fill state from these ticks (no history replay).

---

## Beamer rendering data model

Each `BeamerWindow` shows, for **its assigned players only**, one `NoteLane` each (stacked), plus one shared
lyrics bar and a progress bar. Everything is driven by `GameTick` + `PitchTick` — the beamer never asks the
engine for state.

### Active phrase

```
activeLine = the LyricLine whose [firstNote.startBeat, lastNote.end] contains currentBeat,
             else the next upcoming line.            (use firstNote.startBeat, not line.startBeat)
activeLine is extended by min(micDelayBeats + 100 ms, gapToNextPhrase) so late mic data still lands in it.
```

The extension is per player (their own mic delay; 100 ms for the pitch smoothing). It never runs past the next
phrase's first note — the singer must see a note before singing it. Measured on the library with a 340 ms Bluetooth
delay: the old cap (250 ms, at most half the pause) turned every page before its last note was filled (median
190 ms missing); with this one 46 % of phrase ends are complete, the rest are phrases that follow without a pause.
The scorer is not affected either way — it judges every beat, shown or not. Each page turn logs
"Page turn P1: … ms of the last note not shown" (Debug) for measuring.

### Note lane geometry (per phrase, recomputed only on phrase change)

```
rowCount     = players on this beamer ≤ 2 ? 16 : 12
phraseStart  = notes[0].startBeat ; phraseBeats = lastNote.end − phraseStart
x (0..1)     = (note.startBeat − phraseStart) / phraseBeats
w (0..1)     = note.lengthBeats / phraseBeats
row          = PitchToRow(note.pitch, avgPhrasePitch, rowCount)   // octave-wrapped
y (0..1)     = (row − 1) / rowCount ; h = 1 / rowCount
```

```csharp
static int PitchToRow(int pitch, double avg, int rowCount)
{
    int p = pitch;
    int min = (int)Math.Floor(avg - rowCount / 2.0);
    int max = min + rowCount - 1;
    while (p > max) p -= 12;
    while (p < min) p += 12;
    double offset = p - avg;
    return Math.Abs((int)Math.Ceiling(rowCount / 2.0 + offset) - rowCount) - 1;
}
```

Styles: normal = white/black bar (setting), golden = gold with pulsing glow, rap = dashed border,
freestyle = dashed border (rap magenta, freestyle teal); syllable text centred inside when `lengthBeats ≥ 2`. Bars have min height
(readability floor) and rounded corners (8 px for ≤ 2 players, 4 px for 3–4).

### Sung fill

- Per note: fill grows **beat by beat** from the note's left edge as `PitchTick`s arrive (bridge gaps ≤ 2
  beats caused by tick skipping).
- Correct → drawn **inside the note bar** in player colour.
- Wrong → drawn at the **sung row** (fixed at the first wrong beat of the segment — no vibrato jitter), dimmed.
- Fully-correct note → glow; all notes of the phrase correct → "PERFECT" flash (also checked at phrase switch).

### Playhead

Vertical line at `x = (positionSec − phraseStartSec) / phraseDurSec` — recomputed every tick from the clock,
not animated independently. (The prototype used a CSS animation to escape JS jank; with Skia + our own
60 Hz tick a direct draw is simpler and correct.)

### Lyrics bar

Current phrase large, next phrase smaller/dimmed; per-syllable **sweep** = horizontal gradient at
`(currentBeat − note.startBeat) / note.lengthBeats`; 3-second **lead-in bar** shrinking right→left before a
phrase starts after a gap; `white-space: pre` semantics (syllable spaces preserved).

### Screens

`Idle` (logo), `Preview` (cover, artist, title, assigned player badges), `Countdown` (3-2-1 over the
background), `Playing`/`Paused`, `Score` (all players, sorted by id, animated count-up 1.8 s ease-out,
winner highlighted).

---

## Rendering implementation guidance (see `04-ui.md`)

- One custom `GameOverlayControl : Control` per beamer draws lanes, fills, playhead, lyrics with
  `DrawingContext` on each `GameTick` (`InvalidateVisual` from the UI thread). Static geometry per phrase is
  cached; per-tick work is only the fill and playhead. No per-tick allocations of brushes/pens — cache them.
- The video `VideoSurface` sits underneath; the overlay is transparent.
- Target: 60 fps on a 1080p beamer with 2 lanes on a 2020-class laptop.

---

## Test cases to port (Core.Tests / Audio.Tests)

- Parser: `,` decimals; `#MP3` vs `#AUDIO`; `#VIDEO` URL → youtubeId; negative beats; pre-GAP notes; duet `P1/P2`; `#RELATIVE` warning; syllable spacing preserved.
- BeatMath: quadrupled BPM; `MsToBeats(120, 125) == 1`.
- Matching: octave folding (sung 72 vs target 0 → match), tolerance per difficulty, rap = any sound.
- Score: max exactly 10 000 for a perfect run incl. golden; freestyle contributes 0.
- PitchToRow: wrap cases from the prototype.
- RingBuffer: median rejects single spike; cleared on start.
- Determinism: identical `PitchSample` sequence → identical score (see `05-conventions.md`, non-determinism lesson).
