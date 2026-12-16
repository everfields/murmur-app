using System.Runtime.CompilerServices;
using Murmur.Abstractions;

namespace Murmur.Testing;

/// <summary>
/// Test doubles for the four platform interfaces.
/// </summary>
/// <remarks>
/// These are what make the Windows app's behaviour verifiable from a machine that is not
/// Windows. Everything interesting — the state machine, chunking, the correction pass, the
/// silence case — runs against these in milliseconds, on any platform, in CI.
/// </remarks>
public sealed class FakeAudioCapture : IAudioCapture
{
    private readonly float[] _samples;
    private readonly int _chunkSize;
    private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Replays a fixed buffer as a series of chunks.</summary>
    /// <param name="samples">16 kHz mono float.</param>
    /// <param name="chunkSize">Samples per chunk; defaults to 20 ms.</param>
    public FakeAudioCapture(float[] samples, int chunkSize = AudioChunk.SampleRate / 50)
    {
        _samples = samples;
        _chunkSize = Math.Max(1, chunkSize);
    }

    /// <summary>Generates <paramref name="seconds"/> of a steady tone at <paramref name="amplitude"/>.</summary>
    public static FakeAudioCapture Tone(double seconds, float amplitude = 0.5f)
    {
        var count = (int)(seconds * AudioChunk.SampleRate);
        var samples = new float[count];
        for (var i = 0; i < count; i++)
        {
            samples[i] = amplitude * MathF.Sin(2 * MathF.PI * 440 * i / AudioChunk.SampleRate);
        }
        return new FakeAudioCapture(samples);
    }

    /// <summary>Generates <paramref name="seconds"/> of digital silence.</summary>
    public static FakeAudioCapture Silence(double seconds) =>
        new(new float[(int)(seconds * AudioChunk.SampleRate)]);

    /// <summary>Plays <paramref name="parts"/> in sequence.</summary>
    public static FakeAudioCapture Pattern(params Sound[] parts) => new(PatternSamples(parts));

    /// <summary>The samples <see cref="Pattern"/> plays.</summary>
    public static float[] PatternSamples(params Sound[] parts)
    {
        ArgumentNullException.ThrowIfNull(parts);

        var samples = new List<float>();
        var noise = 0x2545F491u;
        foreach (var part in parts)
        {
            var count = (int)(part.Seconds * AudioChunk.SampleRate);
            for (var i = 0; i < count; i++)
            {
                switch (part.Kind)
                {
                    case SoundKind.Tone:
                        samples.Add(part.Level * MathF.Sin(2 * MathF.PI * 440 * i / AudioChunk.SampleRate));
                        break;
                    case SoundKind.Noise:
                        // Deterministic xorshift, uniform in [-2L, 2L]: mean absolute value L.
                        noise ^= noise << 13;
                        noise ^= noise >> 17;
                        noise ^= noise << 5;
                        samples.Add(part.Level * ((4f * noise / uint.MaxValue) - 2f));
                        break;
                    default:
                        samples.Add(0f);
                        break;
                }
            }
        }

        return [.. samples];
    }

    /// <inheritdoc />
    public bool IsCapturing { get; private set; }

    /// <summary>Completes once every sample has been handed over, the first time through.</summary>
    public Task Drained => _drained.Task;

    /// <inheritdoc />
    public async IAsyncEnumerable<AudioChunk> CaptureAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        IsCapturing = true;
        try
        {
            for (var offset = 0; offset < _samples.Length; offset += _chunkSize)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var length = Math.Min(_chunkSize, _samples.Length - offset);

                // A fresh array per chunk, deliberately: a fake that reuses one buffer would
                // hide the very aliasing bug real capture implementations are prone to.
                var chunk = new float[length];
                Array.Copy(_samples, offset, chunk, 0, length);
                yield return new AudioChunk(chunk);

                await Task.Yield();
            }

            _drained.TrySetResult();
        }
        finally
        {
            IsCapturing = false;
        }
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>What a stretch of fake audio sounds like.</summary>
public enum SoundKind
{
    /// <summary>Exact zeros, as a device delivers while starting, muted or dropping out.</summary>
    Zeros,

    /// <summary>A steady 440 Hz tone: speech, as far as an energy detector can tell.</summary>
    Tone,

    /// <summary>Broadband noise: a room with nobody speaking.</summary>
    Noise,
}

/// <summary>One stretch of fake audio.</summary>
/// <param name="Seconds">How long it lasts.</param>
/// <param name="Level">Peak amplitude for a tone; mean absolute amplitude for noise.</param>
/// <param name="Kind">What it sounds like.</param>
public readonly record struct Sound(double Seconds, float Level, SoundKind Kind)
{
    /// <summary>A tone at <paramref name="amplitude"/>.</summary>
    public static Sound Tone(double seconds, float amplitude) => new(seconds, amplitude, SoundKind.Tone);

    /// <summary>Room noise whose mean absolute amplitude is <paramref name="level"/>.</summary>
    public static Sound Noise(double seconds, float level) => new(seconds, level, SoundKind.Noise);

    /// <summary>Digital silence.</summary>
    public static Sound Zeros(double seconds) => new(seconds, 0f, SoundKind.Zeros);
}

/// <summary>A hotkey you press from a test.</summary>
public sealed class FakeHotkeySource : IHotkeySource
{
    /// <inheritdoc />
    public bool IsToggle { get; init; }

    /// <summary>Whether registering this fake shortcut should succeed.</summary>
    public bool CanStart { get; init; } = true;

    /// <inheritdoc />
    public string? RegistrationError => CanStart ? null : "Shortcut is already in use.";

    /// <inheritdoc />
    public event EventHandler? Pressed;

    /// <inheritdoc />
    public event EventHandler? Released;

    /// <summary>Whether <see cref="Start"/> has been called.</summary>
    public bool IsRunning { get; private set; }

    /// <inheritdoc />
    public bool Start() { IsRunning = CanStart; return CanStart; }

    /// <inheritdoc />
    public void StopListening() => IsRunning = false;

    /// <summary>Raises <see cref="Pressed"/>.</summary>
    public void Press() => Pressed?.Invoke(this, EventArgs.Empty);

    /// <summary>Raises <see cref="Released"/>.</summary>
    public void Release() => Released?.Invoke(this, EventArgs.Empty);

    /// <inheritdoc />
    public void Dispose() => StopListening();
}

/// <summary>Returns canned transcripts and records what it was asked to transcribe.</summary>
public sealed class FakeTranscriber : ITranscriber
{
    private readonly Queue<string> _responses;
    private int _calls;

    /// <summary>Each call returns the next response; the last repeats once exhausted.</summary>
    public FakeTranscriber(params string[] responses) => _responses = new Queue<string>(responses);

    /// <summary>How many segments were submitted. Reveals chunking behaviour.</summary>
    public List<int> SegmentLengths { get; } = [];

    /// <summary>The bias list handed over on the most recent call.</summary>
    public IReadOnlyList<string> LastBias { get; private set; } = [];

    /// <summary>Zero-based call numbers that throw instead of answering.</summary>
    /// <remarks>A failing call still consumes its response, as a real decode of that audio would.</remarks>
    public ISet<int> FailOnCalls { get; } = new HashSet<int>();

    /// <summary>
    /// When set, every call waits for one release of this semaphore before answering — the way
    /// to make decoding fall behind capture on purpose.
    /// </summary>
    public SemaphoreSlim? Gate { get; set; }

    /// <summary>How many calls have finished, including failed ones.</summary>
    public int Calls => Volatile.Read(ref _calls);

    /// <inheritdoc />
    public bool IsReady { get; private set; }

    /// <inheritdoc />
    public ValueTask<bool> LoadAsync(CancellationToken cancellationToken)
    {
        IsReady = true;
        return ValueTask.FromResult(true);
    }

    /// <inheritdoc />
    public async ValueTask<string> TranscribeAsync(
        ReadOnlyMemory<float> samples,
        IReadOnlyList<string> biasPhrases,
        CancellationToken cancellationToken)
    {
        // Mirrors the real engines: an unloaded transcriber returns empty text rather than
        // throwing. The fake used to transcribe regardless, which is exactly why nothing caught
        // the app never calling LoadAsync at all — every test passed against a model that, in
        // production, was not there.
        if (!IsReady) return string.Empty;

        if (Gate is not null) await Gate.WaitAsync(cancellationToken).ConfigureAwait(false);

        SegmentLengths.Add(samples.Length);
        LastBias = biasPhrases;
        var text = _responses.Count > 1 ? _responses.Dequeue() : _responses.Peek();
        var call = Interlocked.Increment(ref _calls) - 1;

        if (FailOnCalls.Contains(call)) throw new InvalidOperationException($"decode {call} failed on purpose");
        return text;
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>
/// Records what would have been typed.
/// </summary>
/// <remarks>
/// Asserting on intent rather than on an OS effect is deliberate: whether a keystroke really
/// lands in another application's text field is the one thing CI cannot observe, because
/// runners cannot take the foreground.
/// </remarks>
public sealed class RecordingTextInjector : ITextInjector
{
    /// <summary>Everything injected, in order.</summary>
    public List<string> Injected { get; } = [];

    /// <inheritdoc />
    public ValueTask<bool> InjectAsync(string text, CancellationToken cancellationToken)
    {
        Injected.Add(text);
        return ValueTask.FromResult(true);
    }
}

/// <summary>Records what the engine journaled, in memory.</summary>
public sealed class FakeDictationJournal : IDictationJournal
{
    /// <summary>Every piece appended, in order. Kept after <see cref="Complete"/> so tests can read it.</summary>
    public List<string> Pieces { get; } = [];

    /// <summary>How many times a dictation was marked finished.</summary>
    public int Completions { get; private set; }

    /// <summary>Called with each piece just before it is recorded — to observe ordering.</summary>
    public Action<string>? Appending { get; set; }

    /// <summary>What <see cref="Recover"/> hands back, once.</summary>
    public JournalRecovery? Orphan { get; set; }

    /// <inheritdoc />
    public void Append(DateTimeOffset startedAt, string piece)
    {
        Appending?.Invoke(piece);
        Pieces.Add(piece);
    }

    /// <inheritdoc />
    public void Complete()
    {
        Completions++;
    }

    /// <inheritdoc />
    public JournalRecovery? Recover()
    {
        var orphan = Orphan;
        Orphan = null;
        return orphan;
    }
}

/// <summary>A clock you advance by hand.</summary>
public sealed class FakeClock : IClock
{
    /// <inheritdoc />
    public DateTimeOffset Now { get; private set; } = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    /// <summary>Moves time forward.</summary>
    public void Advance(TimeSpan by) => Now += by;
}
