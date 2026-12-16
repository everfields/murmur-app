# Getting the speech model on Windows

Windows has **no equivalent to Apple's `SpeechAnalyzer`**. On macOS that framework ships with
the OS, manages its own model assets, and needs no download. There is nothing comparable on
Windows — so Parakeet is not the optional upgrade it is on macOS, it is the *only* engine.
The app cannot transcribe until these files are on disk.

This page is written to be followed by a person **or handed to a coding agent verbatim**.

---

## What you are downloading

**Parakeet Ultra** — [Moondream's](https://huggingface.co/moondream/parakeet-ultra)
post-training of NVIDIA's Parakeet TDT 0.6B v3 — converted to ONNX and quantized to int8 by
the sherpa-onnx project, run through [sherpa-onnx](https://github.com/k2-fsa/sherpa-onnx).

| | |
|---|---|
| Working set once loaded | **~725 MB** — see [Memory](#memory) |
| Model load | **7.5–10 s** on a Core Ultra 7 165H (v3), **2.9–3.9 s** on a Core i9-11900K desktop (both), 1.6–1.8 s on a CI runner (both), once per process launch — see [Speed](#speed) |
| Speed | **~6–8× real time** on a Core Ultra 7 165H (v3), **~13–15×** on a Core i9-11900K desktop (both); Ultra and v3 measure the same on the desktop and on a CI runner — see [Speed](#speed) |
| Network | Needed **once**, for the download. Transcription is fully offline. |
| Licence | Model weights **CC-BY-4.0**; sherpa-onnx **Apache-2.0**. Commercial use permitted with attribution — see [Licence](#licence). |

Three variants, in the order the app prefers them:

| Folder | Repo | Languages | `tokens.txt` | Download |
|---|---|---|---|---|
| `parakeet-ultra` | `csukuangfj/sherpa-onnx-nemo-parakeet-tdt-0.6b-ultra-int8` | **25 European languages**, Spanish among them | 8193 entries | **~670 MB** |
| `parakeet-v3` | `csukuangfj/sherpa-onnx-nemo-parakeet-tdt-0.6b-v3-int8` | **25 European languages** | 8193 entries | **~670 MB** |
| `parakeet-v2` | `csukuangfj/sherpa-onnx-nemo-parakeet-tdt-0.6b-v2-int8` | **English only** | 1025 entries | **~661 MB** |

**Take Ultra.** It is v3 with better weights and nothing else changed: the same ONNX graph,
the same `tokens.txt` (byte-for-byte — the SHA-256 matches v3's), the same 25 languages and
exactly the same configuration in the app. What changes is the error rate:

| Word error rate, % | Ultra | v3 | Source |
|---|---|---|---|
| Spanish | **3.40** | 3.71 | Open ASR Leaderboard, as of 2026-12-15 |
| English | **6.56** | 7.04 | Open ASR Leaderboard, as of 2026-12-15 |
| Spanish (FLEURS, 300 clips) | **3.81** | 4.55 | sherpa-onnx's own harness, from the package README |
| German (FLEURS, 300 clips) | **5.20** | 6.84 | same |
| French (FLEURS, 300 clips) | **7.48** | 8.69 | same |

In that same sherpa-onnx harness the English-only v2 still beats both on English (6.48 against
Ultra's 8.51), so someone who will only ever dictate English may prefer v2 — but the app
prefers a multilingual model, and the search order below gives Ultra precedence wherever it is
installed. v3 stays supported as a fallback, and a machine that already has it needs no change.

**Verified on sherpa-onnx 1.13.5, the version the app pins:** Ultra loads and transcribes
through the app's own `ParakeetTranscriber` on a Windows x64 runner and on the owner's
Core i9-11900K desktop — see [Speed](#speed) for the measurements and the environments.

The encoder — where nearly all the compute and nearly all the bytes go — is the same size in
every variant. What the bigger vocabulary costs is the two small files:

| File | Ultra | v3 | v2 |
|---|---|---|---|
| `encoder.int8.onnx` | 652 MB | 652 MB | 652 MB |
| `decoder.int8.onnx` | **11.8 MB** | **11.8 MB** | 7.3 MB |
| `joiner.int8.onnx` | **6.4 MB** | **6.4 MB** | 1.7 MB |
| `tokens.txt` | 94 KB | 94 KB | 9 KB |

That difference matters in exactly one place — the size check below, which has to know which
variant you chose or it will call a perfectly good multilingual download corrupt.

### There is no language setting

You will go looking for one. There isn't one, in this app or in sherpa-onnx: the
configuration for Ultra and v3 is identical to the one for v2 — same `nemo_transducer` model
type, same `FeatureDim = 128`, no language or locale field anywhere. **The model identifies
the spoken language itself.** Switching models means switching folders, and nothing else. If
Spanish comes out as English-sounding nonsense, you are running v2.

Verified on this hardware (Core Ultra 7 165H, Windows 11 26100) with the v3 model and the
exact configuration below: the Spanish, French, German and English clips shipped in the
model's own `test_wavs/` all transcribed correctly, with no configuration change of any kind
between them. The Spanish clip came back as

> No preguntes que puede hacer tu país por ti, pregunta qué puedes hacer tú por tu país.

with the accented characters correct as code points (U+00ED, U+00E9), not merely correct on
screen — a console that mangles the rendering will make a correct transcript look broken, so
check the bytes before concluding the model is at fault.

---

## Where the files go

```
%LOCALAPPDATA%\Murmur\models\parakeet-ultra\
    encoder.int8.onnx     ~652 MB
    decoder.int8.onnx     ~11.8 MB
    joiner.int8.onnx      ~6.4 MB
    tokens.txt            ~94 KB
```

Four files, flat in the folder. No subdirectories, no renaming.

Search order is **variant-major** — every location for one variant before any location for
the next:

1. `%LOCALAPPDATA%\Murmur\models\parakeet-ultra\`
2. `<app>\models\parakeet-ultra\` (`AppContext.BaseDirectory`)
3. `%LOCALAPPDATA%\Murmur\models\parakeet-v3\`
4. `<app>\models\parakeet-v3\`
5. `%LOCALAPPDATA%\Murmur\models\parakeet-v2\`
6. `<app>\models\parakeet-v2\`

That order is deliberate: an older copy sitting next to the executable — a v3, or a stale
English-only v2 — must not shadow a better one you just installed under `%LOCALAPPDATA%`.
Installing Ultra beside an existing v3 is enough: the app picks Ultra up at its next start and
v3 can stay as it is. Settings → Model shows
the resolved path, which variant it recognised, and whether the files were found.

> **Do not put these inside the app folder if you install to `Program Files`.** That location
> needs administrator rights to write, so the app cannot download or update the model itself.

---

## Pick a download route

> **If your network blocks `huggingface.co`, go straight to
> [Option B — GitHub mirror](#option-b).** On a corporate network the Hugging Face domain is
> a common target for web filtering; observed on one such network, the download did not fail
> outright but returned a **302 redirect to a `globalservs.com` block page**, so `curl` cheerfully
> wrote an HTML error page into `encoder.int8.onnx`. `github.com` was allowed on the same
> network, and the sherpa-onnx project publishes the identical models there.

Options A, C and D use Hugging Face and are the shortest path on an unfiltered network.

---

## Option A — PowerShell, no extra tools *(recommended)*

Nothing to install. Paste this into PowerShell:

```powershell
$dir  = "$env:LOCALAPPDATA\Murmur\models\parakeet-ultra"
$base = "https://huggingface.co/csukuangfj/sherpa-onnx-nemo-parakeet-tdt-0.6b-ultra-int8/resolve/main"

New-Item -ItemType Directory -Force $dir | Out-Null

foreach ($f in "encoder.int8.onnx","decoder.int8.onnx","joiner.int8.onnx","tokens.txt") {
    Write-Host "Downloading $f ..."
    curl.exe -L --fail --progress-bar -o "$dir\$f" "$base/$f"
}

Get-ChildItem $dir | Select-Object Name, @{n='MB';e={[math]::Round($_.Length/1MB,1)}}
```

For v3, change `parakeet-ultra` → `parakeet-v3` and `...-ultra-int8` → `...-v3-int8`; for
the English-only v2, the same with `v2`.

> **`curl.exe`, with the `.exe`.** Bare `curl` in PowerShell is an alias for
> `Invoke-WebRequest`, which is a different program. And if you do use
> `Invoke-WebRequest`, you **must** pass `-OutFile` — without it PowerShell buffers the
> whole 650 MB in memory.

Expected output (PowerShell's `MB` is mebibytes, so the numbers run a few percent below the
decimal sizes quoted above):

```
Name                MB
----                --
decoder.int8.onnx    11.3
encoder.int8.onnx   622.0
joiner.int8.onnx      6.1
tokens.txt            0.1
```

`--fail` makes `curl` exit non-zero on an HTTP error rather than writing the error body into
the file. It does not save you from a filter that answers with a *successful* block page —
that is the 302 case above, and it is why the size check below exists.

---

## <a id="option-b"></a>Option B — GitHub mirror *(use this if Hugging Face is blocked)*

The sherpa-onnx project publishes the same models as **GitHub release assets**, one archive
per model, under the `asr-models` release tag:

```powershell
$tmp = "$env:TEMP\parakeet"
$dir = "$env:LOCALAPPDATA\Murmur\models\parakeet-ultra"
$url = "https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/sherpa-onnx-nemo-parakeet-tdt-0.6b-ultra-int8.tar.bz2"

New-Item -ItemType Directory -Force $tmp, $dir | Out-Null

curl.exe -L --fail --progress-bar -o "$tmp\model.tar.bz2" $url    # 487,134,290 bytes

tar -xjf "$tmp\model.tar.bz2" -C $tmp

$src = "$tmp\sherpa-onnx-nemo-parakeet-tdt-0.6b-ultra-int8"
foreach ($f in "encoder.int8.onnx","decoder.int8.onnx","joiner.int8.onnx","tokens.txt") {
    Move-Item -Force "$src\$f" "$dir\$f"
}

Get-ChildItem $dir | Select-Object Name, @{n='MB';e={[math]::Round($_.Length/1MB,1)}}
```

The v3 and v2 archives are the same URL with `ultra` → `v3` or `v2`.

Four things worth knowing:

- **`tar` is built into Windows 11** and handles `.tar.bz2` with `-xjf`. No 7-Zip, no WinRAR,
  nothing to install. The archive is ~487 MB compressed, against ~670 MB extracted.
- **The archive does not extract into the layout the app wants.** It produces a folder named
  after the model containing the four files *plus* a `test_wavs/` directory. The four files
  have to be moved into `%LOCALAPPDATA%\Murmur\models\parakeet-ultra\`.
- **Keep `test_wavs/`.** It holds `en.wav`, `es.wav`, `fr.wav` and `de.wav`, and it is the
  fastest way to prove an install works without saying a word — see
  [Prove it transcribes](#prove).
- **`curl.exe` may fail with `schannel: CRYPT_E_NO_REVOCATION_CHECK`** behind a
  TLS-inspecting proxy. See below.

### `CRYPT_E_NO_REVOCATION_CHECK`

A TLS-inspecting proxy re-signs traffic with its own certificate, and that certificate
usually carries no reachable CRL or OCSP responder. Schannel cannot confirm the certificate
has not been revoked, and `curl.exe` treats "cannot check" as fatal. The workaround is:

```powershell
curl.exe -L --fail --ssl-no-revoke --progress-bar -o "$tmp\model.tar.bz2" $url
```

**Understand what you are giving up.** `--ssl-no-revoke` disables the *revocation* check
only — the certificate chain is still validated against the trust store, so this is not
`--insecure` and it does not accept an untrusted issuer. What it stops detecting is a
certificate that was issued legitimately and later revoked. On a link you already know is
being inspected by your own employer's proxy, that is a small, bounded loss. Do not carry the
flag over into scripts that talk to anything else.

---

## Option C — Hugging Face CLI

The command is **`hf`**. `huggingface-cli` is deprecated.

```powershell
pip install -U "huggingface_hub[cli]"

hf download csukuangfj/sherpa-onnx-nemo-parakeet-tdt-0.6b-ultra-int8 `
  --include "encoder.int8.onnx" "decoder.int8.onnx" "joiner.int8.onnx" "tokens.txt" `
  --local-dir "$env:LOCALAPPDATA\Murmur\models\parakeet-ultra"
```

**No Hugging Face token is required.** These repositories are public. If you are prompted to
log in, you have a typo in the repo name.

---

## Option D — git

```powershell
git lfs install
git clone https://huggingface.co/csukuangfj/sherpa-onnx-nemo-parakeet-tdt-0.6b-ultra-int8
```

Clones extra files you don't need (fp32 weights, test audio) — roughly 3 GB. Fine if you
already have `git-lfs`; otherwise use Option A. Note this still goes to `huggingface.co`, so
it is no help if that domain is filtered.

---

## Verifying it worked

**Set `$variant` to the one you actually downloaded.** The multilingual decoder and joiner are
several times the size of v2's, so a table hardcoded to one variant reports another as corrupt.

```powershell
$variant = "ultra"              # "ultra" or "v3" (multilingual), or "v2" (English only)
$dir     = "$env:LOCALAPPDATA\Murmur\models\parakeet-$variant"

$sizes = @{
  ultra = @{                    # exact bytes, as downloaded
    "encoder.int8.onnx" = 652282345
    "decoder.int8.onnx" = 11845274
    "joiner.int8.onnx"  =  6355277
    "tokens.txt"        =    93939
  }
  v3 = @{                       # exact bytes, as downloaded
    "encoder.int8.onnx" = 652184281
    "decoder.int8.onnx" = 11845275
    "joiner.int8.onnx"  =  6355277
    "tokens.txt"        =    93939
  }
  v2 = @{
    "encoder.int8.onnx" = 652183000    # approximate, ±1 MB
    "decoder.int8.onnx" =   7257753
    "joiner.int8.onnx"  =   1739080
    "tokens.txt"        =      9384
  }
}
$expect = $sizes[$variant]

foreach ($k in $expect.Keys) {
    $p = Join-Path $dir $k
    if (-not (Test-Path $p)) { Write-Host "MISSING  $k" -ForegroundColor Red; continue }
    $got = (Get-Item $p).Length
    $ok = [math]::Abs($got - $expect[$k]) -lt 2MB
    Write-Host ("{0,-20} {1,12:N0} bytes  {2}" -f $k, $got, $(if($ok){"OK"}else{"SIZE MISMATCH"}))
}
```

The ±2 MB tolerance exists for the v2 encoder figure, which is approximate. It is wide enough
to pass a file that is *slightly* wrong and narrow enough to catch every failure actually seen
— truncation, and a block page written in place of the model.

**A truncated download is the most common failure and it does not announce itself** — a
partial `encoder.int8.onnx` fails at model-load time with an opaque protobuf parse error.
Check the sizes before reporting a bug.

`tokens.txt` should be plain text, one `token id` pair per line, starting:

```
<unk> 0
▁t 1
▁th 2
```

It is also the fastest way to tell v2 apart if you have lost track: **8193 lines is Ultra or
v3, 1025 is v2.** Ultra and v3 share the identical file, so only the folder tells them apart.

```powershell
(Get-Content "$dir\tokens.txt").Count
```

If it opens as HTML, your download was intercepted by a proxy — see
[Option B](#option-b).

### <a id="prove"></a>Prove it transcribes, without speaking

The GitHub tarball ([Option B](#option-b)) ships a `test_wavs/` directory alongside the four
model files: `en.wav`, `es.wav`, `fr.wav`, `de.wav`. Feeding those through the recogniser is
the fastest end-to-end check there is — it exercises the model, the tokens file and your
sherpa-onnx native libraries, and it needs no microphone, no permissions and no hotkey.

All four transcribed correctly here on the v3 model with the configuration in
[For a coding agent](#for-a-coding-agent), unchanged between languages. On a CI runner, through
`Murmur.HardwareCheck bench`, Ultra got all four right too; on the same resampled clips v3 dropped
one word of the Spanish ("…qué puedes hacer ~~tú~~ por tu país"). On the Core i9-11900K desktop
(16 Dec 2026, Ultra's own `test_wavs/`) both models got all four, and the only difference was
one accent in the Spanish: Ultra wrote "No preguntes **qué** puede hacer…", v3 "**que**", in
both rounds. One clip is an anecdote, not
an accuracy measurement — the word error rates above are. If English comes back clean and
Spanish does not, you have the v2 model in a multilingual model's folder.

Two of those clips are **not** 16 kHz — `es.wav` is 22050 Hz and `en.wav` is 24000 Hz — and
they still work: sherpa-onnx logs that it built a resampler and transcribes normally. Do not
"fix" a sample-rate mismatch you see in a log line; it is the library telling you it handled
it.

---

## <a id="memory"></a>Memory

**Measured here, v3 int8 on a Core Ultra 7 165H: 725 MB resident once the model is loaded,
808 MB peak across several dictation-length utterances.** That is the int8 weights plus the
inference runtime's memory arena — the model is resident for as long as the app is, by
design, because reloading it costs the better part of ten seconds.

**Ultra costs the same.** Measured side by side on a CI runner (environment under
[Ultra against v3](#ultra-vs-v3)): 727–728 MB after load for Ultra, 728–729 MB for v3, and a
peak of 1,166–1,172 MB for both after decoding an 18.9 s clip. Same graph, same footprint.
On the Core i9-11900K desktop (16 Dec 2026) the resident figure matched again — 729 MB after load
for Ultra, 728 MB for v3 — but the peak after the 18.9 s clip did not: **1,170 MB for Ultra
against 988–989 MB for v3**, the same in both rounds. Ultra's transcript of that clip was also
much longer (see [Ultra against v3](#ultra-vs-v3)); that it explains the gap is a guess, not a
measurement.

An earlier figure of ~2 GB for a short utterance circulated in this document. It was not
reproduced on this machine and has been replaced by the numbers above.

| Audio | Peak RAM | |
|---|---|---|
| Dictation-length utterances | **808 MB** | measured, v3, Core Ultra 7 165H |
| One 18.9 s clip | **989 MB** v3, **1,170 MB** Ultra | measured, Core i9-11900K desktop |
| 60 s | 2.5 GB | **not re-measured** on this hardware |
| 300 s | 4.3 GB | **not re-measured** on this hardware |

The two longer-clip rows are carried over from earlier measurements on other hardware and
possibly the other variant. Treat them only as evidence that the footprint grows with clip
length, not as figures for v3. The direction is what matters: dictation is cheap, an hour-long
recording is not.

**At ~800 MB an 8 GB machine is fine.** The app is an ordinary desktop-application tenant,
not a special case.

### The 400-second ceiling

The exported encoder carries a fixed relative-position table sized for **5000 frames**. At
80 ms per frame that is **400 seconds**, and beyond it inference *fails* rather than
degrading:

```
Non-zero status code returned while running Add node.
Attempting to broadcast an axis by a dimension other than 1. 126 by 5126
```

The app splits audio into 30–60 second segments on silence boundaries, so you will not hit
this dictating normally. It matters if you ever point the app at a long recording.

---

## <a id="speed"></a>Speed, hardware and acceleration

All figures below, until [Ultra against v3](#ultra-vs-v3), were measured on **one machine** — Lenovo ThinkPad, Intel Core Ultra 7 165H
(16 cores / 22 logical), 32 GB RAM, Windows 11 26100, x64 — with the v3 int8 model. Your
numbers will differ; the shape of the results is the transferable part.

**Transcription: ~6–8× real time.** With the shipped 4-thread setting, warm runs on a 5.33 s
clip took **747–874 ms**, i.e. 6.2–7.1× real time. For dictation that is the number that
matters: a five-second utterance is back in well under a second.

> An earlier "~40× real time" claim appeared in this document and in code comments. It is not
> what this hardware does. If you see 40× quoted anywhere in this repo, it is stale.

**Model load: 7.5–10.3 s, once per process.** 10.3 s on a cold file cache, 7.5–8.1 s on
later process starts. This is why the first transcription after launching the app feels
broken and the rest do not.

### Threads

Measured on `es.wav`, warm, best of three:

| Threads | Real-time factor |
|---|---|
| 2 | 5.1× |
| 4 | 7.1× |
| 6 | 7.6× |
| 8 | **8.0×** |
| 12 | 4.4× |
| 16 | 3.1× |

**4 to 8 is a plateau; past 8 it falls off a cliff.** This is a hybrid CPU — oversubscribing
spills work onto the efficiency cores, and the fast cores then wait on the slow ones. The app
ships **4 threads**, the bottom of the plateau: it gives up a few percent against 8 on a
machine like this one and cannot oversubscribe a smaller CPU, which is the right trade for a
setting nobody will tune.

Note that this replaces an earlier claim that eight threads measured *slower* than four. On
this CPU eight was the fastest configuration tested.

### <a id="ultra-vs-v3"></a>Ultra against v3

Measured with `Murmur.HardwareCheck bench` — the app's own `ParakeetTranscriber`, its exact
configuration, 4 threads, and the pinned **sherpa-onnx 1.13.5** — on two machines.

**The owner's desktop, 16 Dec 2026: ASUS desktop, Intel Core i9-11900K (8 cores / 16
logical), 64 GB RAM, Windows 11 build 26300, x64, .NET SDK 10.0.401.** This is a different machine from
the ThinkPad above. `Murmur.HardwareCheck` built in Release, run directly, the same procedure
as the workflow below: two alternating rounds (v3 then Ultra), one process per model per round,
Ultra's own `test_wavs/` resampled to 16 kHz, median of three warm runs after one warm-up,
real-time factor:

| Clip | Ultra, round 1 / 2 | v3, round 1 / 2 |
|---|---|---|
| `en` 3.85 s | 13.7× / 13.4× | 13.6× / 13.9× |
| `es` 5.33 s | 14.0× / 14.2× | 14.5× / 14.6× |
| `fr` 4.97 s | 13.9× / 13.7× | 14.3× / 14.6× |
| `de` 2.75 s | 14.0× / 13.0× | 13.9× / 13.2× |
| all four joined, 18.89 s | 14.2× / 14.7× | 14.7× / 14.8× |
| Model load | 3.09 s / 3.05 s | 3.22 s / 2.92 s |
| Working set after load | 729 MB / 729 MB | 728 MB / 728 MB |
| Peak working set | 1,170 MB / 1,170 MB | 989 MB / 988 MB |

**Same speed: about 13–15× real time for both**, and the round-to-round spread is as large as
the gap between the models. A five-second phrase decodes in under 0.4 s. The model files had
been read moments earlier, so these loads are from a warm file cache. The first Ultra load of the
session, from `Murmur.HardwareCheck model`, took 3.9 s with a 720 MB working set. All four
single-language clips came back correct from both models. The one difference was the accent
on "qué" in the Spanish, which Ultra got and v3 did not. On the joined clip v3 returned only
the English sentence, and Ultra returned the second English half plus the Spanish and French.

This was the first local run on this desktop. Until 16 Dec 2026, Smart App Control was on
here and blocked every locally built binary with `0x800711C7`, so the earlier bench ran in CI.
The owner turned Smart App Control off on 16 Dec 2026.

**A CI runner, earlier**, by the
[Model bench workflow](../.github/workflows/model-bench.yml). **Environment: a GitHub Actions
`windows-latest` runner — AMD EPYC 9V45, 2 cores / 4 logical processors, 16 GB RAM, Windows
10.0.26100, x64** — not the ThinkPad above, so compare these with each other, not with the
table above. Two alternating rounds, one process per model per round, the v3 package's four
`test_wavs` resampled to 16 kHz; median of three warm runs, real-time factor:

| Clip | Ultra, round 1 / 2 | v3, round 1 / 2 |
|---|---|---|
| `en` 3.85 s | 12.0× / 13.4× | 8.2× / 15.8× |
| `es` 5.33 s | 15.1× / 14.5× | 9.1× / 19.2× |
| `fr` 4.97 s | 14.4× / 12.9× | 9.0× / 17.9× |
| `de` 2.75 s | 12.1× / 11.0× | 11.0× / 13.4× |
| Model load | 1.68 s / 1.85 s | 1.68 s / 1.63 s |

**The difference is runner noise, not the model**: v3's two rounds disagree with each other by
more than either disagrees with Ultra, and Ultra is the same ONNX graph with different weights,
so it does the same arithmetic. Load time on the runner is far below the ThinkPad's 7.5–10 s,
almost certainly because the files were already in the runner's cache. It was not re-measured
on the ThinkPad for Ultra; the desktop figures above are the first Ultra numbers on a physical
machine.

The bench also decodes the four clips joined into one 18.9 s, four-language clip. Both models
drop whole languages from it — a code-switching artefact of the test, not a dictation case —
which is one more reason the app decodes phrase by phrase rather than whole recordings.

### No GPU

**CPU only. This is deliberate, not a limitation we forgot to lift.**

- sherpa-onnx ships **no GPU package**. Setting a CUDA provider silently falls back to CPU.
- The DirectML runtime is five minor versions behind mainline, forbids parallel inference,
  and wants fixed tensor shapes — which this model, with its variable-length audio input,
  cannot provide.
- CUDA would force every user to install a matching CUDA toolkit.

At sub-second latency for a dictation-length utterance, none of it is worth the dependency.

**ARM64 Windows:** install the ARM64 build of the app. The x64 build runs under emulation
and transcription will be dramatically slower.

---

## Troubleshooting

| Symptom | Cause |
|---|---|
| "Model not found" | Files are in the wrong folder. Settings → Model shows the exact path being checked. |
| Protobuf / parse error on load | Truncated download. Re-run the size check above. |
| Download redirects to a block page (a `globalservs.com` or similar 302) | Your network filters `huggingface.co`. Use the GitHub mirror, [Option B](#option-b). |
| `curl` fails with `schannel: CRYPT_E_NO_REVOCATION_CHECK` | A TLS-inspecting proxy whose certificate has no reachable revocation endpoint. Retry with `--ssl-no-revoke` — [what that costs](#option-b). |
| `SIZE MISMATCH` on `decoder.int8.onnx` / `joiner.int8.onnx` only | The size check is set to the wrong variant. Ultra's and v3's are 11.8 MB / 6.4 MB, v2's 7.3 MB / 1.7 MB. |
| Spanish (or any non-English) comes out as English-sounding nonsense | You are running v2, which is English-only. Install Ultra; there is no language setting to change. |
| Installed Ultra while Murmur was running | Settings shows the new model at once, but the engine keeps the one it loaded at start-up. Quit Murmur from the tray and start it again. |
| Loads, but every transcript is empty | Windows is blocking microphone access. Settings → Privacy & security → Microphone → **Let desktop apps access your microphone**. WASAPI returns *silence*, not an error, when this is off. |
| First transcription after launch takes ten seconds | Model load: **7.5–10 s** measured, cold file cache at the high end. Once per process launch, not once per utterance. |
| Consistently slow | You may be running the x64 build on an ARM64 machine — or have raised the thread count past 8, which measured *worse* than 4. See [Speed](#speed). |
| Log line about a resampler / a sample rate that isn't 16 kHz | Normal. sherpa-onnx resamples for you; verified with a 22050 Hz and a 24000 Hz clip. |
| Fails on audio over ~7 minutes | The 400-second ceiling above. |

---

## <a id="licence"></a>Licence and attribution

**Model weights: CC-BY-4.0.** Commercial use is permitted. If you redistribute the model
inside a product you must:

1. **Credit the authors and name the model.** For **Parakeet Ultra**, the model the app
   prefers: the weights were trained by **Moondream** as a post-training of **NVIDIA's
   `parakeet-tdt-0.6b-v3`**, reusing its architecture and tokenizer — credit both, link
   <https://huggingface.co/moondream/parakeet-ultra> and
   <https://huggingface.co/nvidia/parakeet-tdt-0.6b-v3>. For the fallbacks, credit NVIDIA and
   name `parakeet-tdt-0.6b-v3` / `parakeet-tdt-0.6b-v2`. In every case link
   <https://creativecommons.org/licenses/by/4.0/>.
2. **State that it was modified** — the int8 quantization and the ONNX export, done by the
   sherpa-onnx project, are modifications.
3. **Add no further restrictions.** If your EULA forbids extracting bundled files, it must
   carve out the model weights.

Neither NVIDIA nor Moondream endorses this app or the sherpa-onnx packages.

A `THIRD-PARTY-NOTICES.txt` plus a line in the About box satisfies this.

**sherpa-onnx** is Apache-2.0. **ONNX Runtime** is MIT.

> Not legal advice. CC-BY-4.0 is a content licence rather than a software one and carries no
> patent grant. If you are shipping this commercially, have counsel confirm.

---

## For a coding agent

Minimum to reproduce a working setup:

```
Repo:    csukuangfj/sherpa-onnx-nemo-parakeet-tdt-0.6b-ultra-int8   (HuggingFace, public, no token)
Mirror:  https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/
             sherpa-onnx-nemo-parakeet-tdt-0.6b-ultra-int8.tar.bz2   (if HF is filtered; 487,134,290 bytes)
Files:   encoder.int8.onnx, decoder.int8.onnx, joiner.int8.onnx, tokens.txt
Target:  %LOCALAPPDATA%\Murmur\models\parakeet-ultra\
NuGet:   org.k2fsa.sherpa.onnx 1.13.5
         org.k2fsa.sherpa.onnx.runtime.win-x64 1.13.5   (or .win-arm64)
```

Substitute `v3` (multilingual) or `v2` (English-only) for `ultra` throughout to get the
fallbacks. **The configuration below is identical for all three** — the variant is a choice of
folder, nothing more. Ultra on 1.13.5 is verified, not inferred: the bench above loaded and
decoded it through this exact configuration.

Config that actually works — every field verified against running transcriptions, and this
exact configuration produced correct English, Spanish, French and German output from the v3
model on real Windows hardware:

```csharp
var cfg = new OfflineRecognizerConfig();
cfg.FeatConfig.SampleRate  = 16000;
cfg.FeatConfig.FeatureDim  = 128;                  // NOT the default 80
cfg.ModelConfig.Transducer.Encoder = $"{dir}/encoder.int8.onnx";
cfg.ModelConfig.Transducer.Decoder = $"{dir}/decoder.int8.onnx";
cfg.ModelConfig.Transducer.Joiner  = $"{dir}/joiner.int8.onnx";
cfg.ModelConfig.Tokens     = $"{dir}/tokens.txt";
cfg.ModelConfig.ModelType  = "nemo_transducer";    // REQUIRED — omit it and loading fails
cfg.ModelConfig.NumThreads = 4;
cfg.ModelConfig.Provider   = "cpu";
cfg.DecodingMethod         = "greedy_search";
```

Five things that will cost an hour each if missed:

1. **`ModelType = "nemo_transducer"` is mandatory.** Without it the model will not load.
2. **`FeatureDim = 128`**, not the default 80. Same for v3 — do not go looking for a
   multilingual-specific feature config, or for a language field. Neither exists.
3. **Set a `RuntimeIdentifier`** (`-r win-x64`). Without one, native libraries land in
   `runtimes/<rid>/native/` and you get `DllNotFoundException` at runtime.
4. **`WaveReader` is not in the NuGet package** — it's an example helper. Write your own WAV
   parsing, or feed `float[]` samples in `[-1, 1]` directly.
5. **The mirror archive does not extract into the target layout.** `.tar.bz2` gives you a
   folder named after the model, containing the four files and a `test_wavs/` directory. Move
   the four files up into `models\parakeet-ultra\`; pointing the app at the extracted folder
   works too, but then the app cannot tell which variant it is and says nothing about
   languages.

Feed **16 kHz mono float32**. That is what the app captures — WASAPI shared mode will
resample for you if you request that format before opening the device — and it avoids a
second resampling pass. It is not a hard requirement: `AcceptWaveform` takes the sample rate
as an argument and sherpa-onnx builds a resampler when it differs, verified here with the
model's own 22050 Hz and 24000 Hz test clips.
