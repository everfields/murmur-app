namespace Murmur.Abstractions;

/// <summary>Coordinates repeated launches of the desktop app.</summary>
public interface IAppInstance : IDisposable
{
    /// <summary>Only the primary process may create the engine and register shortcuts.</summary>
    bool IsPrimary { get; }

    /// <summary>Asks the existing process to show its window.</summary>
    void ActivateExisting();

    /// <summary>Handles launch requests, including one received before the UI was ready.</summary>
    void ListenForActivation(Action showWindow);
}

/// <summary>
/// A block of captured audio: mono, 32-bit float, 16 kHz, samples in [-1, 1].
/// </summary>
/// <remarks>
/// The format is fixed at this boundary on purpose. Every speech model this app will use
/// wants 16 kHz mono float, and resampling is a device concern — so the platform layer deals
/// with whatever the hardware offers and nothing above it ever has to ask.
/// </remarks>
/// <param name="Samples">Owned by the receiver. The producer must not reuse the buffer.</param>
public readonly record struct AudioChunk(ReadOnlyMemory<float> Samples)
{
    /// <summary>The sample rate every implementation must deliver.</summary>
    public const int SampleRate = 16000;

    /// <summary>Duration of this chunk.</summary>
    public TimeSpan Duration => TimeSpan.FromSeconds((double)Samples.Length / SampleRate);

    /// <summary>
    /// Root-mean-square amplitude, 0…1. Drives the level meter.
    /// </summary>
    public float Rms()
    {
        var span = Samples.Span;
        if (span.Length == 0) return 0;

        double sum = 0;
        foreach (var sample in span) sum += (double)sample * sample;
        return (float)Math.Sqrt(sum / span.Length);
    }
}

/// <summary>Captures microphone audio.</summary>
/// <remarks>
/// Implementations must deliver <see cref="AudioChunk"/>s already converted to 16 kHz mono
/// float, and must hand over buffers they will not touch again — the single most common
/// audio bug on every platform is a capture callback reusing one array.
/// </remarks>
public interface IAudioCapture : IAsyncDisposable
{
    /// <summary>Whether capture is currently running.</summary>
    bool IsCapturing { get; }

    /// <summary>Starts capture and yields chunks until cancelled.</summary>
    IAsyncEnumerable<AudioChunk> CaptureAsync(CancellationToken cancellationToken);
}

/// <summary>A held key or a global shortcut that activates dictation.</summary>
public interface IHotkeySource : IDisposable
{
    /// <summary>Whether each activation toggles recording instead of requiring a held key.</summary>
    bool IsToggle => false;

    /// <summary>Why the shortcut could not be registered, if registration failed.</summary>
    string? RegistrationError => null;

    /// <summary>The held key went down or the toggle shortcut was activated.</summary>
    event EventHandler? Pressed;

    /// <summary>The held key was released. Toggle shortcuts do not need to raise this.</summary>
    event EventHandler? Released;

    /// <summary>Begins listening.</summary>
    /// <returns>False if the hook or shortcut could not be registered.</returns>
    bool Start();

    /// <summary>Stops listening.</summary>
    /// <remarks>Not named <c>Stop</c>: that is a reserved word in VB, which CA1716 flags
    /// on any interface member.</remarks>
    void StopListening();
}

/// <summary>Types text into whatever application currently has focus.</summary>
public interface ITextInjector
{
    /// <summary>Inserts <paramref name="text"/> at the caret of the focused control.</summary>
    /// <returns>False if the text could not be delivered.</returns>
    ValueTask<bool> InjectAsync(string text, CancellationToken cancellationToken);
}

/// <summary>Turns audio into text.</summary>
public interface ITranscriber : IAsyncDisposable
{
    /// <summary>Whether the model is loaded and ready.</summary>
    bool IsReady { get; }

    /// <summary>Loads the model. Slow — call once, at startup or first use.</summary>
    ValueTask<bool> LoadAsync(CancellationToken cancellationToken);

    /// <summary>Transcribes one utterance.</summary>
    /// <param name="samples">16 kHz mono float, in [-1, 1].</param>
    /// <param name="biasPhrases">
    /// Dictionary terms to bias the recogniser toward. May be ignored by engines that don't
    /// support it — the correction pass is what actually guarantees spelling.
    /// </param>
    /// <param name="cancellationToken">Cancels a transcription in flight.</param>
    ValueTask<string> TranscribeAsync(
        ReadOnlyMemory<float> samples,
        IReadOnlyList<string> biasPhrases,
        CancellationToken cancellationToken);
}

/// <summary>
/// A crash journal for the dictation in progress: what has been committed so far, on disk.
/// </summary>
/// <remarks>
/// Text is typed phrase by phrase while recording continues, so a crash mid-dictation must not
/// lose what was already said. Every committed piece is appended here before it is typed; a
/// normal finish removes the journal, so one that survives to the next start belongs to a
/// dictation that never finished.
/// </remarks>
public interface IDictationJournal
{
    /// <summary>
    /// Appends one committed piece, exactly as it will be typed (leading space included), and
    /// makes it durable before returning. The first append of a dictation starts the journal.
    /// </summary>
    /// <param name="startedAt">When the dictation started; recorded with its first piece.</param>
    /// <param name="piece">The text, as it will be handed to the injector.</param>
    void Append(DateTimeOffset startedAt, string piece);

    /// <summary>Marks the current dictation as finished, removing its journal.</summary>
    void Complete();

    /// <summary>
    /// Returns, and removes, the journal of a dictation that never finished — or null.
    /// </summary>
    JournalRecovery? Recover();
}

/// <summary>What survived of a dictation that never finished.</summary>
/// <param name="StartedAt">When it started.</param>
/// <param name="Text">Every piece that was committed, joined exactly as it was typed.</param>
public sealed record JournalRecovery(DateTimeOffset StartedAt, string Text);

/// <summary>
/// Wall-clock time, behind an interface so timing logic is testable.
/// </summary>
/// <remarks>
/// Anything that measures a duration takes one of these. A test that depends on the real
/// clock is a test that fails on a slow CI runner.
/// </remarks>
public interface IClock
{
    /// <summary>The current instant.</summary>
    DateTimeOffset Now { get; }
}

/// <inheritdoc cref="IClock"/>
public sealed class SystemClock : IClock
{
    /// <summary>The shared instance.</summary>
    public static SystemClock Instance { get; } = new();

    /// <inheritdoc />
    public DateTimeOffset Now => DateTimeOffset.Now;
}
