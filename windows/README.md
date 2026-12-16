# Murmur for Windows

The Windows port of Murmur — push-to-talk dictation, on-device.

> **Status: dictated with on real Windows hardware.** On a Lenovo ThinkPad — Core Ultra 7
> 165H, 32 GB RAM, Windows 11 build 26100, x64 — the full solution *including*
> `Murmur.Platform.Windows` built at zero warnings with `-warnaserror`, the tests and
> `--selftest` passed, `Murmur.HardwareCheck` proved the hook, the microphone and `SendInput`,
> and on 29 Sep 2026 the owner dictated four Spanish passages (6.6 s to 79.4 s), on his
> Core i9-11900K desktop, that were decoded and typed. Since then the app prefers **Parakeet
> Ultra** and types **phrase by phrase while you speak** ([Live segments](#live-segments)). On
> 16 Dec 2026 that build passed 149 tests, the build gate and all 15 self-test checks on the
> desktop, and Ultra transcribed the test clips there. Neither Ultra nor live segments has yet
> been tried by a person speaking. See [Honesty](#honesty).

---

## Why this is a rewrite, not a port

Almost every layer of the macOS app is Apple-specific:

| Layer | macOS | Windows |
|---|---|---|
| UI | SwiftUI | Avalonia |
| Audio capture | `AVAudioEngine` | WASAPI via NAudio |
| **Default speech engine** | `SpeechAnalyzer` (ships with macOS 26) | **nothing equivalent exists** |
| Parakeet | FluidAudio → CoreML | sherpa-onnx → ONNX Runtime |
| Hotkey | `CGEventTap` | `SetWindowsHookEx(WH_KEYBOARD_LL)` |
| Text injection | Accessibility API | `SendInput` |

The consequence that shapes everything: **Windows has no counterpart to Apple's
`SpeechAnalyzer`.** On macOS, Parakeet is the optional upgrade. On Windows it is the only
engine, and the app cannot transcribe until the model is downloaded —
see [`docs/PARAKEET-WINDOWS.md`](../docs/PARAKEET-WINDOWS.md).

The app prefers **Parakeet Ultra** — Moondream's post-training of NVIDIA's multilingual v3,
same graph and same 25 European languages, lower error rates — then falls back to **v3** and
finally the English-only **v2**: it searches `models\parakeet-ultra\`, then
`models\parakeet-v3\`, then `models\parakeet-v2\`, each in `%LOCALAPPDATA%\Murmur\` before
beside the executable. There is no language setting to choose — the model identifies the
spoken language itself. Download routes, sizes, measurements and the corporate-proxy
workarounds are all in that document.

What *is* genuinely shared is the dictionary's behaviour, and it is shared as a contract
rather than as code: [`shared/dictionary-test-vectors.json`](../shared/dictionary-test-vectors.json).
Both implementations run those vectors in CI. Changing correction semantics starts there.

---

## Decisions, and why

**Avalonia, not WPF or WinUI 3.** WPF cannot be run or UI-tested on macOS, so every mistake
would cost a full CI round-trip. Avalonia's headless test platform runs on macOS in ~100 ms,
including simulated keyboard input and real pixel capture. Win32 interop is unaffected —
hooks, `SendInput` and WASAPI are P/Invoke, not UI-framework code. WinUI 3 was rejected
outright: Microsoft's own docs contradict each other on whether unpackaged single-file
publishing works, with open bugs reporting an exe that won't launch.

**.NET 10, not .NET 8.** .NET 8 reaches end-of-life on **2026-11-10**.

**There is no default push-to-talk key — dictation is started from the app.** Right Shift was
offered, and using it for a day settled the question: it is a primary typing key, so dictation
armed itself on every capital letter and interrupted the work it was meant to serve. The
answer is not to shuffle the problem onto the next key. Push-to-talk ships **off**; RECORD in
the window (or the tray) starts and stops a dictation, and a key gets chosen when there is a
reason to prefer a particular one. `PushToTalkKeys.Sanitize` turns a stored Right Shift into
"off" on load, because the setting outlives the release that offered it — otherwise removing
the option from the UI would leave existing users still firing on capitals with no control
left to stop it.

Off means *no hook at all*, not a hook bound to nothing: `WH_KEYBOARD_LL` sits on the critical
path of every keystroke on the machine, so the honest way to be off is to be out of the chain.

**If you do pick a key, not Right Alt.** Right Alt is AltGr on German, Polish, UK, Nordic and
most Latin-American layouts — it is how those users type `@`, `€`, `\`, `|`. Binding
push-to-talk there would break basic typing for a large fraction of users. Right Ctrl is the
best of the real keys: it produces no character on any layout.

**The hotkey is observed, never swallowed.** The macOS build consumes Right Option because
on macOS that key types characters. On Windows, suppression buys nothing and risks a much
worse failure: if the key-down is swallowed but the key-up escapes — a hook that timed out
mid-gesture, or focus crossing into an elevated window — the target app believes Ctrl is
held down forever.

**CPU-only inference.** sherpa-onnx ships no GPU package; DirectML is five versions behind
and forbids the variable tensor shapes this model requires; CUDA would force every user to
install a toolkit. Measured on a Core Ultra 7 165H with int8 weights and the shipped 4
threads: **6–8× real time**, ~750–875 ms for a 5.3 s clip, ~725 MB resident. Sub-second for a
dictation-length utterance is enough; a GPU dependency is not worth buying more.

**Four inference threads, not more.** Measured on that CPU, 4–8 threads is a flat plateau
(7.1× to 8.0×) and past 8 it collapses — 12 threads 4.4×, 16 threads 3.1× — because
oversubscribing a hybrid CPU spills work onto the efficiency cores. 4 sits at the bottom of
the plateau and cannot oversubscribe a smaller machine, which is the right default for a knob
nobody will turn.

**Three pinned versions that would break at "latest":**

| Package | Pinned | Why |
|---|---|---|
| `NAudio` | **2.3.0** | 3.x targets .NET 9+ and will not restore |
| `Avalonia.Headless.XUnit` | **11.3.20** | 12.x requires xUnit **v3**, a different package line |
| `org.k2fsa.sherpa.onnx` | 1.13.5 | Bundles ONNX Runtime; never also reference `Microsoft.ML.OnnxRuntime` |

---

## Layout

```
windows/
├─ Directory.Build.props          strict analysis, applied to every project
├─ Directory.Packages.props       central version pinning
├─ global.json                    SDK pin
├─ src/
│  ├─ Murmur.Dictionary/          corrections + biasing          net10.0
│  ├─ Murmur.Abstractions/        the four platform interfaces   net10.0
│  ├─ Murmur.Core/                engine, segmenter, storage     net10.0
│  ├─ Murmur.Speech/              Parakeet via sherpa-onnx       net10.0
│  ├─ Murmur.Testing/             fakes for the interfaces       net10.0
│  ├─ Murmur.App/                 Avalonia UI                    net10.0
│  └─ Murmur.Platform.Windows/    the ONLY Win32 code            net10.0-windows
├─ tests/
│  ├─ Murmur.Dictionary.Tests/    the shared vectors             52 tests
│  ├─ Murmur.Core.Tests/          engine, segments, storage      71 tests
│  └─ Murmur.App.Tests/           headless Avalonia UI           22 tests
└─ tools/
   └─ Murmur.HardwareCheck/       hook, mic, injection           net10.0-windows
```

**Two projects target `-windows`:** the platform layer, and the hardware check that exercises
it. Everything else is platform-neutral, so `CA1416`
turns an accidental Win32 call into a build error — and, more usefully, the whole app
builds, runs and tests on macOS.

`Murmur.App` loads the platform layer **by reflection** rather than referencing it. A direct
reference would drag the UI onto `net10.0-windows` and destroy the local loop. The published
self-test verifies that reflection works from inside the single-file bundle, because that is
where the arrangement would otherwise fail — silently, at the moment the user first pressed
the key.

Keeping the platform layer logic-free is deliberate: anything that lives there is code CI
cannot exercise. Retries, debouncing, device-change handling all belong in the neutral
projects, behind an interface.

---

## Building

**On Windows** — everything, including the platform layer:

```bash
cd windows
dotnet build Murmur.sln --no-incremental -warnaserror   # 0 warnings
dotnet test  Murmur.sln                                 # 149 passed, 0 failed (CI and the owner's desktop)
```

Then `Murmur.App --selftest` — 15 checks, and the only way to exercise the reflection-loaded
platform layer without a keyboard and a microphone.

**On macOS or Linux** — use the solution filter. `Murmur.Platform.Windows` targets
`net10.0-windows` and cannot compile off Windows; the filter omits it and everything else
builds and tests normally, including the full UI suite:

```bash
cd windows
dotnet test Murmur.CrossPlatform.slnf -c Release      # every test in Murmur.sln
```

`--no-incremental` is not optional in CI. Roslyn does not re-emit analyzer warnings on an
incremental build, so `-warnaserror` would pass on cached results and prove nothing.

---

## <a id="live-segments"></a>Live segments: text appears while you speak

Dictating into a terminal, one dump at the end is a long silence followed by a wall of text —
and a crash before the end loses all of it. So while recording, Murmur cuts the audio at
natural pauses, decodes each phrase with the same model, and types it straight away:

- **A pause is ~600 ms of quiet after at least ~1.5 s of speech.** Quiet is judged by energy
  against a noise floor that adapts to the room — the measure `AudioSegmenter` already used —
  so there is no second model and no new package. Exact zeros — a device starting up, muted
  or dropping out — count as quiet but never as the room's noise level. Shorter phrases wait
  for the next pause, because a lone word decodes worse than the phrase around it.
- **Speech that runs 15 s without a pause is cut at its quietest point** in the last 4 s; the
  model's own guidance is 15–20 s chunks split at silences.
- **Each phrase is final.** It is not a word-by-word preview: one offline model, final
  quality, typed once. Typing is **append-only** — no backspaces, nothing revised — with one
  space before every phrase after the first. A phrase that decodes to nothing types nothing.
- **Stopping flushes the rest** the same way, so the last phrase arrives right after you stop.
  It waits at most 2 s for the microphone to let go; a device that ignores the stop costs a
  log line, and anything it delivers afterwards is discarded, never typed.
- **One decode worker, strictly in order.** Capture never waits on it; if decoding falls
  behind, phrases queue and still arrive in order, including those still queued at stop.
- **Crash journal.** Each phrase is written to `%LOCALAPPDATA%\Murmur\dictation.journal`
  before it is typed; finishing deletes it. If Murmur dies mid-dictation, the next start puts
  what was committed into the history marked RECOVERED. A crash loses at most the phrase
  being spoken.
- **A held push-to-talk key defers typing to its release**, because typing while a key is
  held reaches the focused app as key+characters. Phrases are still decoded and journaled as
  you speak. Win + Shift + D and RECORD type live.
- **Settings → Behaviour → "Type each phrase at the pause"** (`LiveTyping`, on by default).
  Off, the whole dictation is typed once, when recording stops, as before.
- The main window shows the running text, **TYPED SO FAR**, while a dictation is in progress.

**Limits.** The dictionary runs on each phrase separately, so a multi-word trigger that you
happen to split with a pause will not fire. The thresholds are named constants in
`LiveSegmenter` and were chosen from the design, not tuned on a real voice yet: how they cut
real speech in a real room is the thing still to be tried.

## Installing it, with a shortcut

### Dictation shortcut: Win + Shift + D

In **Settings → Dictation shortcut**, select **WIN + SHIFT + D**. Press and release
the combination once to start recording, then again to stop, transcribe and type into
the focused app. You can also stop with RECORD/STOP in the window. Holding the chord
does not repeat the action. Activations during transcription are ignored.

Windows registers the combination globally with `RegisterHotKey` and `MOD_NOREPEAT`.
If another app has already registered it, the main window reports the conflict and
RECORD remains available. This detects registered global shortcuts; it cannot enumerate
every app-specific key binding. OFF and the existing hold-to-talk keys remain available.
Changing the selection applies immediately and finishes any recording in progress.
Existing installs keep their choice; new installs still default to OFF.

Murmur runs once per Windows user/session. Opening its Desktop or Start Menu shortcut
again restores the existing window, including when it is hidden in the tray. It does
not load another model or compete with itself for Win + Shift + D. The published
`--selftest` remains independent and can run while the app is open.

Check registration, repeat suppression, release handling and cleanup on Windows with:

```powershell
dotnet run --project tools/Murmur.HardwareCheck -c Release -- shortcut
```

Close Murmur before this check so it does not own the shortcut. The check uses synthetic
key events, captures no microphone audio and injects no text.

`dotnet run --project tools/Murmur.HardwareCheck -c Release -- instance` checks duplicate
launch detection, activation during startup, repeat activation, and recovery after exit
or abandoned ownership. It uses an isolated instance name and can run while Murmur is open.

### Desktop and Start Menu shortcuts

`dotnet run` is fine for development, but nobody dictates from a terminal. This publishes the
app and puts it in the Start Menu and on the Desktop:

```bash
cd windows
powershell -ExecutionPolicy Bypass -File tools/install-shortcut.ps1
# -NoDesktop / -NoStartMenu   just one of the two
# -SkipPublish                re-point the shortcuts at what is already installed
# -Uninstall                  remove both shortcuts and the install directory
```

**Per-user, no administrator rights.** The app lands in `%LOCALAPPDATA%\Murmur\app`, beside
the `models\`, `settings.json` and `murmur.log` it already keeps in `%LOCALAPPDATA%\Murmur` —
so uninstalling the app leaves the model (~670 MB for Ultra), the settings and the transcripts
untouched.
It publishes with the same switches CI uses, so the exe on the Desktop is the artifact that
gets smoke-tested on every push.

Two details that are easy to get wrong here:

- **Install the whole publish directory, not just the exe.** The platform layer and NAudio are
  resolved at run time rather than referenced, so what the publish step arranges beside the exe
  has to travel with it. `Murmur.App.exe --selftest` is the check that catches a platform layer
  that did not come along — it fails loudly instead of the app starting to a window whose hotkey
  never fires.
- **The shortcut's icon is `Murmur.ico`, copied in next to the exe.** The project sets no
  `ApplicationIcon`, so the exe carries no embedded icon and Windows would otherwise draw the
  generic one. Pointing the shortcut at a copy of `Assets\tray.ico` keeps the fix out of the
  build, which stays on plain `net10.0` for the macOS loop.

The script is ASCII-only on purpose: Windows PowerShell 5.1 reads `.ps1` as ANSI, and an em dash
in the description string arrives in the shortcut's tooltip as mojibake.

---

## <a id="honesty"></a>Honesty about what is verified

**Verified on real Windows hardware** — Lenovo ThinkPad, Core Ultra 7 165H, 32 GB RAM,
Windows 11 build 26100, x64, .NET SDK 10.0.204:

- `dotnet build Murmur.sln --no-incremental -warnaserror` succeeds for the whole solution at
  **zero warnings**, `Murmur.Platform.Windows` included — the one project no macOS or Linux
  machine can compile.
- `dotnet test Murmur.sln` reports **112 passed, 0 failed** (52 dictionary, 42 core, 18 UI).
- `Murmur.App --selftest` reports **all 11 checks ok** against the real platform layer:
  the Windows platform assembly loads from the bundle, audio capture constructs, the text
  injector constructs, the hotkey source constructs on Right Ctrl, and the model resolves as
  `…\AppData\Local\Murmur\models\parakeet-v3 (Parakeet v3)`.
- **Parakeet transcribes.** The v3 model's own `test_wavs/` — English, Spanish, French,
  German — all came back correct, accents included, with no configuration change between
  languages.

**Verified by `Murmur.HardwareCheck`**, on the same machine. This is the tool that closed most
of the gap below, and it needs nobody at the keyboard — it synthesises keystrokes through the
same `SendInput` path Windows uses for physical keys, and injects into a window it owns:

```bash
cd windows
dotnet run --project tools/Murmur.HardwareCheck -c Release        # or: ... -- hook|audio|inject|model
```

- **The low-level keyboard hook fires on real key events.** Press and release both arrive, a
  held key counts as one press rather than a stream of auto-repeats, and Left Ctrl — which
  shares a scan code with Right Ctrl and differs only by the extended flag — correctly does not
  trigger dictation.
- **WASAPI opens the real microphone** and delivers non-silent 16 kHz mono audio, with the
  blocked-microphone heuristic agreeing that the device is live.
- **`SendInput` delivers Spanish byte-for-byte** into a real foreground window:
  `¿Cómo estás, Andrés? «Sí» — año, niño, Ñu, ¡vale!` arrives exactly as sent. A 299-character
  multi-line transcript also arrives intact, which exercises the other branch of `InjectAsync`.

That is the "never run on real hardware" gap closed for *build, tests, process startup, the
model, the hook, the microphone and injection*. What remains is the one link no synthetic input
can stand in for — see below.

**One measured problem, not yet fixed.** Capture opens the audio device inside `CaptureAsync`,
which runs on key-down, and the first chunk arrives **430–743 ms later**. That is roughly the
first word of every utterance, lost. Fixing it means holding the device open and discarding
samples while idle, which trades a permanently-lit microphone indicator and some battery for
those words — a product decision, so it is recorded here rather than silently taken.

**Verified in CI, every push:** the same test suite, plus a self-contained ~116 MB
single-file executable that CI publishes and then **runs**, with the binary reporting back
that the dictionary works, the source-generated JSON round-trips, and the Windows platform
layer loads and constructs out of the bundle.

**Verified on macOS, in ~0.5s:** the same tests, via the solution filter. The UI genuinely
runs headless here, which is why bugs like a `Render` method mutating a property get caught
while writing them rather than three CI round-trips later.

**Known divergences between the two regex engines**, measured across 30 cases — 9 differed.
The two that affect this code are both handled: culture-sensitive case-insensitive matching
(fixed by `CultureInvariant`) and NFC/NFD mismatch (fixed by normalizing both sides). Two
that are *not* fixable are simply avoided: ICU folds `ß` to `ss` and .NET does not, and
.NET's `.` splits surrogate pairs. Neither is reachable from the patterns this code builds.

**Verified with a person, on the owner's desktop** (ASUS, Core i9-11900K, 64 GB RAM). On
29 Sep 2026 `%LOCALAPPDATA%\Murmur\murmur.log` recorded four spoken Spanish dictations — 6.6 s,
13.3 s, 25.6 s and 79.4 s — each decoded by Parakeet v3 and handed to `SendInput` with
`injected=True`; the texts are in `transcripts.jsonl`. Real voice, real microphone, real
injection: the link this section used to call missing. Earlier versions of this page said the
ThinkPad; the log is on the desktop.

**Verified on the owner's desktop, 16 Dec 2026** — ASUS, Core i9-11900K (8 cores / 16 logical),
64 GB RAM, Windows 11 build 26300, x64, .NET SDK 10.0.401, `main` with Parakeet Ultra, live
segments and the crash journal:

- `dotnet build Murmur.sln -warnaserror --no-incremental`: **0 warnings, 0 errors**.
- `dotnet test Murmur.sln`: **149 passed, 0 failed** (52 dictionary, 75 core, 22 UI).
- `tools/install-shortcut.ps1` published and installed the app to `%LOCALAPPDATA%\Murmur\app`.
- The installed `Murmur.App.exe --selftest`: **all 15 checks ok**. These include "crash journal
  recovers an unfinished dictation", and the model resolved as
  `…\AppData\Local\Murmur\models\parakeet-ultra (Parakeet Ultra)`.
- `Murmur.HardwareCheck model`: Ultra loads (3.9 s, 720 MB) and decodes. `bench`: Ultra and v3
  both run at about 13–15× real time on the four test clips and transcribe all four correctly
  ([numbers](../docs/PARAKEET-WINDOWS.md#ultra-vs-v3)).

Before that date Smart App Control on this desktop blocked every locally built binary with
`0x800711C7`. The owner turned it off on 16 Dec 2026.

**Verified in CI.** Parakeet Ultra loads and transcribes on the pinned sherpa-onnx 1.13.5
through the app's own transcriber, on a `windows-latest` runner (see
[the model doc](../docs/PARAKEET-WINDOWS.md#ultra-vs-v3)). Live segments are covered by tests
with fake audio: ordering, spacing, the tail, a queue at stop, a failed decode, held-key
deferral, `LiveTyping` off, the journal and its recovery, forced cuts.

**Still unverified — it needs a person.** Live segments with a real voice in a real room:
whether the pause thresholds cut where a listener would, and how phrase-by-phrase typing feels
in a terminal. Dictating with Ultra. Held-key deferral with a physical key. The OS
microphone-privacy block, a device unplugged mid-capture, and recovery after a real crash.
Acoustic loopback does not stand in for a voice: capture requests `Role.Communications`, whose
echo cancellation removes the speaker's own signal (a peak of 0.011 against 0.163 for room noise
when the model's `es.wav` was played through the speakers).

**The next step is a few spoken sentences, with pauses, into a terminal.**
