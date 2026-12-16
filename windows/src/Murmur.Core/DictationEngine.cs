using System.Text;
using System.Threading.Channels;
using Murmur.Abstractions;
using Murmur.Dictionary;

namespace Murmur.Core;

/// <summary>What the engine is doing right now.</summary>
public enum DictationState
{
    /// <summary>Waiting for the hotkey.</summary>
    Idle,

    /// <summary>Audio is being captured; finished phrases are decoded and typed meanwhile.</summary>
    Recording,

    /// <summary>Recording has stopped; the last phrase is being transcribed and typed.</summary>
    Transcribing,
}

/// <summary>One completed dictation.</summary>
public sealed record DictationResult(
    DateTimeOffset At,
    TimeSpan AudioDuration,
    TimeSpan ProcessingTime,
    string Text,
    IReadOnlyList<AppliedCorrection> Corrections);

/// <summary>One phrase of a dictation in progress, decoded and corrected.</summary>
/// <param name="Index">Its position among the dictation's non-empty phrases, from 0.</param>
/// <param name="Text">The corrected text, without the space that separates it from the last one.</param>
public sealed record CommittedSegment(int Index, string Text);

/// <summary>
/// The whole dictation flow: start, capture, cut at pauses, transcribe, correct, inject.
/// </summary>
/// <remarks>
/// <para>
/// Deliberately platform-neutral. It targets plain <c>net10.0</c>, so <c>CA1416</c> turns any
/// accidental Windows API call in here into a build error. Everything platform-specific
/// arrives through the interfaces it is constructed with.
/// </para>
/// <para>
/// <b>Live segments.</b> While recording, <see cref="LiveSegmenter"/> cuts the audio at natural
/// pauses. Each closed segment goes to one sequential decode worker, off the capture path, which
/// transcribes it with the same offline model, corrects it, journals it and types it — so text
/// arrives phrase by phrase, at final quality, while the user is still speaking. Stopping
/// flushes the remaining tail the same way. Typing is append-only: one space before every
/// phrase after the first, and nothing for a phrase that decoded to nothing.
/// </para>
/// <para>
/// That is what makes the interesting behaviour testable without Windows: hand it fakes and
/// the entire path — segmenting, ordering, the correction pass and the "nothing was said"
/// case — runs on any machine, in milliseconds.
/// </para>
/// </remarks>
public sealed class DictationEngine : IAsyncDisposable
{
    /// <summary>How long disposal waits for a phrase being decoded before releasing the model.</summary>
    private static readonly TimeSpan DisposeGrace = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How long stopping waits for the capture loop to end after cancellation. Capture is the
    /// one piece CI cannot exercise: a device whose enumerator ignores cancellation must cost a
    /// trace line, not leave the engine in <see cref="DictationState.Transcribing"/> forever.
    /// </summary>
    private static readonly TimeSpan CaptureStopGrace = TimeSpan.FromSeconds(2);

    private readonly IAudioCapture _capture;
    private IHotkeySource _hotkey;
    private readonly ITranscriber _transcriber;
    private readonly ITextInjector _injector;
    private readonly IClock _clock;
    private readonly Func<IReadOnlyList<DictionaryEntry>> _dictionary;
    private readonly IDictationJournal? _journal;
    private readonly Action<string>? _trace;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private Session? _session;

    /// <summary>Current state.</summary>
    public DictationState State { get; private set; } = DictationState.Idle;

    /// <summary>Most recent input level, 0…1. Drives the meter.</summary>
    public float Level { get; private set; }

    /// <summary>Registration failure to display to the user, or null when available.</summary>
    public string? HotkeyError { get; private set; }

    /// <summary>
    /// Whether phrases are typed as soon as they are decoded. Off, the whole dictation is typed
    /// once, at the end, as before live segments existed. Read when a recording starts.
    /// </summary>
    public bool LiveTyping { get; set; } = true;

    /// <summary>Raised once per dictation, at the end, with exactly the text that was typed.</summary>
    public event EventHandler<DictationResult>? Completed;

    /// <summary>
    /// Raised for each non-empty phrase as it is committed, on the decode worker's thread.
    /// Subscribers that touch UI must marshal to their own thread.
    /// </summary>
    public event EventHandler<CommittedSegment>? SegmentCommitted;

    /// <summary>Raised whenever <see cref="State"/> or <see cref="Level"/> changes.</summary>
    public event EventHandler? Changed;

    /// <summary>Wires the engine to its platform implementations.</summary>
    /// <param name="capture">Microphone source.</param>
    /// <param name="hotkey">Push-to-talk source.</param>
    /// <param name="transcriber">Speech engine.</param>
    /// <param name="injector">Where finished text goes.</param>
    /// <param name="dictionary">
    /// Read fresh at the start of every dictation rather than captured once, so edits take
    /// effect without a restart.
    /// </param>
    /// <param name="clock">Time source; defaults to the system clock.</param>
    /// <param name="trace">
    /// Optional diagnostic sink, called with one line per stage of a dictation.
    /// </param>
    /// <param name="journal">
    /// Crash journal. Every committed phrase is written here before it is typed; null keeps none.
    /// </param>
    /// <remarks>
    /// <para>
    /// <paramref name="trace"/> exists because this class is reached through fire-and-forget
    /// calls, so a dictation can fail — or quietly produce nothing — while every visible signal
    /// in the UI stays perfectly correct. Without it, the only way to tell "heard nothing" from
    /// "heard you and decoded nothing" from "decoded and failed to type" is to rebuild the app.
    /// </para>
    /// </remarks>
    public DictationEngine(
        IAudioCapture capture,
        IHotkeySource hotkey,
        ITranscriber transcriber,
        ITextInjector injector,
        Func<IReadOnlyList<DictionaryEntry>> dictionary,
        IClock? clock = null,
        Action<string>? trace = null,
        IDictationJournal? journal = null)
    {
        _trace = trace;
        _capture = capture;
        _hotkey = hotkey;
        _transcriber = transcriber;
        _injector = injector;
        _dictionary = dictionary;
        _journal = journal;
        _clock = clock ?? SystemClock.Instance;

        _hotkey.Pressed += OnPressed;
        _hotkey.Released += OnReleased;
    }

    /// <summary>Arms the hotkey.</summary>
    /// <returns>False if the hook could not be installed.</returns>
    public bool Start()
    {
        var started = _hotkey.Start();
        HotkeyError = started ? null : _hotkey.RegistrationError ?? "The dictation shortcut could not be activated.";
        _trace?.Invoke(started ? "hotkey: registered" : $"hotkey: {HotkeyError}");
        Changed?.Invoke(this, EventArgs.Empty);
        return started;
    }

    /// <summary>Applies a shortcut change immediately, finishing any current recording.</summary>
    public void ChangeHotkey(IHotkeySource hotkey)
    {
        ArgumentNullException.ThrowIfNull(hotkey);
        if (ReferenceEquals(_hotkey, hotkey)) return;
        _hotkey.Pressed -= OnPressed;
        _hotkey.Released -= OnReleased;
        _hotkey.Dispose();
        if (State == DictationState.Recording) _ = EndAsync();
        _hotkey = hotkey;
        _hotkey.Pressed += OnPressed;
        _hotkey.Released += OnReleased;
        Start();
    }

    /// <summary>
    /// Starts or stops recording from a button rather than the hotkey.
    /// </summary>
    /// <remarks>
    /// Routed through the same state machine as the hotkey, deliberately. Two independent
    /// paths into recording would eventually disagree about whether it is running.
    /// </remarks>
    public void TogglePushToTalk()
    {
        if (State == DictationState.Idle) _ = BeginAsync(heldKey: false);
        else if (State == DictationState.Recording) _ = EndAsync();
    }

    private void OnPressed(object? sender, EventArgs e)
    {
        if (_hotkey.IsToggle) TogglePushToTalk();
        else _ = BeginAsync(heldKey: true);
    }

    private void OnReleased(object? sender, EventArgs e)
    {
        if (!_hotkey.IsToggle) _ = EndAsync();
    }

    /// <summary>
    /// Loads the speech model if it is not loaded already.
    /// </summary>
    /// <remarks>
    /// Idempotent and safe to call early. Worth calling at startup rather than leaving to the
    /// first utterance, because loading Parakeet takes 7–10 seconds and that would otherwise be
    /// charged to the user's first dictation.
    /// </remarks>
    public ValueTask<bool> PrepareAsync(CancellationToken cancellationToken) =>
        _transcriber.LoadAsync(cancellationToken);

    /// <param name="heldKey">
    /// Started by holding a push-to-talk key. Typing while that key is down would reach the
    /// focused app as key+characters, so in this mode phrases are decoded and journaled live
    /// but typed only once the key is released, in order.
    /// </param>
    private async Task BeginAsync(bool heldKey)
    {
        Session session;

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (State != DictationState.Idle) return;

            session = new Session(_clock.Now, heldKey, LiveTyping, _dictionary());
            session.Worker = Task.Run(() => DecodeAsync(session));
            _session = session;
            SetState(DictationState.Recording);
            _trace?.Invoke($"begin: recording ({(heldKey ? "held key" : "toggle")}, live typing {(session.LiveTyping ? "on" : "off")})");
        }
        finally
        {
            _gate.Release();
        }

        await CaptureAsync(session).ConfigureAwait(false);
    }

    private async Task CaptureAsync(Session session)
    {
        var chunks = 0;

        try
        {
            await foreach (var chunk in _capture.CaptureAsync(session.Recording.Token).ConfigureAwait(false))
            {
                chunks++;
                // Stop consuming the moment recording ends. Cancellation is cooperative, so
                // chunks already queued still arrive after EndAsync has moved on — and
                // without this guard one of them sets Level back to a reading that has
                // already been zeroed.
                if (session.Stopped) break;

                // Cheap — an energy sum per 20 ms — so capture never waits on decoding: closed
                // segments go to the worker's queue, which is unbounded, and this returns.
                // Refused once the tail has been flushed: a late chunk must not start a segment
                // nothing will ever decode.
                if (!session.TrySegment(chunk.Samples.Span, out var closed)) break;

                session.Samples += chunk.Samples.Length;
                foreach (var segment in closed)
                {
                    session.Segments.Writer.TryWrite(segment);
                }

                Level = chunk.Rms();
                Changed?.Invoke(this, EventArgs.Empty);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal: recording was stopped.
        }
        catch (Exception e)
        {
            // Capture runs on a fire-and-forget task too, so this would otherwise vanish.
            _trace?.Invoke($"begin: capture FAILED {e.GetType().Name}: {e.Message}");
        }
        finally
        {
            _trace?.Invoke($"begin: capture loop ended after {chunks} chunk(s)");

            // Authoritative: this runs only once the capture loop has genuinely finished, so
            // nothing can raise the level afterwards and leave the meter stuck. A loop that
            // outlived its dictation leaves the level to whichever one is running now.
            if (_session is null || ReferenceEquals(_session, session))
            {
                Level = 0;
                Changed?.Invoke(this, EventArgs.Empty);
            }

            session.CaptureDone.TrySetResult();
        }
    }

    private async Task EndAsync()
    {
        Session session;

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (State != DictationState.Recording || _session is null) return;

            session = _session;
            session.Stopped = true;
            session.StoppedAt = _clock.Now;
            await session.Recording.CancelAsync().ConfigureAwait(false);
            Level = 0;
            SetState(DictationState.Transcribing);
        }
        finally
        {
            _gate.Release();
        }

        try
        {
            // The tail is taken once nothing else will feed the segmenter — or, if the capture
            // loop has not ended within the grace period, anyway: the flush closes the segmenter
            // under its lock, so a chunk that arrives later is refused, not lost into a segment
            // that is never decoded or carried into the next dictation.
            try
            {
                await session.CaptureDone.Task.WaitAsync(CaptureStopGrace).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                _trace?.Invoke($"end: capture still running {CaptureStopGrace.TotalSeconds:0}s after stop; flushing without it");
            }

            var tail = session.FlushSegmenter();
            _trace?.Invoke($"end: {session.Samples} samples captured ({session.Samples / (double)AudioChunk.SampleRate:0.00}s), tail {tail?.Length ?? 0}");
            if (tail is not null) session.Segments.Writer.TryWrite(tail);
            session.Segments.Writer.TryComplete();

            await session.Worker.ConfigureAwait(false);
            Finish(session);
        }
        catch (Exception e)
        {
            // The caller is `_ = EndAsync()`, so without this the failure disappears entirely
            // and the app simply looks like it dictated nothing.
            _trace?.Invoke($"process: FAILED {e.GetType().Name}: {e.Message}");
        }
        finally
        {
            // A capture loop still running holds this session's token; its source is left for
            // the collector rather than disposed underneath it.
            if (session.CaptureDone.Task.IsCompleted) session.Dispose();
            _session = null;
            SetState(DictationState.Idle);
        }
    }

    /// <summary>
    /// The one decode worker: transcribes, corrects, journals and types each segment, strictly
    /// in order, until the queue is completed.
    /// </summary>
    private async Task DecodeAsync(Session session)
    {
        var bias = DictionaryCorrector.BiasPhrases(session.Entries);
        var corrector = new DictionaryCorrector(session.Entries);

        // Nothing else guarantees this, and a transcriber that was never loaded does not
        // complain — it returns empty text, so every dictation silently produces nothing while
        // the hotkey, the meter and the whole UI behave perfectly. Load is idempotent.
        var ready = _transcriber.IsReady;
        if (!ready)
        {
            try
            {
                ready = await _transcriber.LoadAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                _trace?.Invoke($"process: model load FAILED {e.GetType().Name}: {e.Message}");
            }

            if (!ready) _trace?.Invoke("process: the speech model could not be loaded");
        }

        var number = 0;
        await foreach (var segment in session.Segments.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            number++;
            if (!ready || session.Abandoned) continue;

            string text;
            try
            {
                text = await TranscribeAsync(segment, bias).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                // One phrase lost, not the dictation: the next segment decodes as normal.
                _trace?.Invoke($"segment {number}: decode FAILED {e.GetType().Name}: {e.Message}");
                continue;
            }

            if (text.Length == 0)
            {
                _trace?.Invoke($"segment {number}: {segment.Length / (double)AudioChunk.SampleRate:0.00}s decoded to nothing");
                continue;
            }

            // Per phrase, by design: a multi-word trigger split across a pause will not fire.
            var (corrected, applied) = corrector.Apply(text);
            corrected = corrected.Trim();
            if (corrected.Length == 0) continue;

            var piece = session.Typed.Count == 0 ? corrected : " " + corrected;
            session.Typed.Add(piece);
            session.Corrections.AddRange(applied);
            _trace?.Invoke($"segment {number}: {segment.Length / (double)AudioChunk.SampleRate:0.00}s committed {corrected.Length} chars");

            // Before typing, always: a crash then loses at most the phrase being spoken.
            try
            {
                _journal?.Append(session.StartedAt, piece);
            }
            catch (Exception e)
            {
                _trace?.Invoke($"journal: append FAILED {e.GetType().Name}: {e.Message}");
            }

            try
            {
                SegmentCommitted?.Invoke(this, new CommittedSegment(session.Typed.Count - 1, corrected));
            }
            catch (Exception e)
            {
                _trace?.Invoke($"segment {number}: a SegmentCommitted subscriber threw {e.GetType().Name}: {e.Message}");
            }

            session.Pending.Append(piece);
            if (session.CanTypeNow) await InjectPendingAsync(session).ConfigureAwait(false);
        }

        if (!session.Abandoned) await InjectPendingAsync(session).ConfigureAwait(false);
    }

    private async Task<string> TranscribeAsync(float[] segment, IReadOnlyList<string> bias)
    {
        // Segments are already far below the encoder's ceiling; this keeps the guarantee in
        // one place should that ever stop being true.
        var parts = new List<string>();
        foreach (var piece in AudioSegmenter.Split(segment))
        {
            var text = await _transcriber.TranscribeAsync(piece, bias, CancellationToken.None).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(text)) parts.Add(text.Trim());
        }

        return string.Join(' ', parts);
    }

    /// <summary>Types everything committed but not yet typed, as one piece of text.</summary>
    private async Task InjectPendingAsync(Session session)
    {
        if (session.Pending.Length == 0) return;

        var text = session.Pending.ToString();
        session.Pending.Clear();

        try
        {
            var injected = await _injector.InjectAsync(text, CancellationToken.None).ConfigureAwait(false);
            _trace?.Invoke($"process: injected={injected} text=\"{text}\"");
        }
        catch (Exception e)
        {
            _trace?.Invoke($"process: inject FAILED {e.GetType().Name}: {e.Message}");
        }
    }

    private void Finish(Session session)
    {
        var text = string.Concat(session.Typed);
        _trace?.Invoke($"process: {session.Typed.Count} phrase(s), {text.Length} chars");

        if (text.Length == 0)
        {
            _trace?.Invoke("process: decoded nothing — silence, or the wrong microphone");
        }
        else
        {
            var result = new DictationResult(
                At: session.StoppedAt,
                AudioDuration: TimeSpan.FromSeconds((double)session.Samples / AudioChunk.SampleRate),
                // From stop to the last character typed: the wait actually felt.
                ProcessingTime: _clock.Now - session.StoppedAt,
                Text: text,
                Corrections: Merge(session.Corrections));

            // Isolated on purpose. Subscribers do UI and disk work, and one of them throwing
            // must not take the journal clean-up — or anything else — down with it.
            try
            {
                Completed?.Invoke(this, result);
            }
            catch (Exception e)
            {
                _trace?.Invoke($"process: a Completed subscriber threw {e.GetType().Name}: {e.Message}");
            }
        }

        try
        {
            _journal?.Complete();
        }
        catch (Exception e)
        {
            _trace?.Invoke($"journal: complete FAILED {e.GetType().Name}: {e.Message}");
        }
    }

    /// <summary>One entry per correction across all phrases, counts summed.</summary>
    private static List<AppliedCorrection> Merge(List<AppliedCorrection> corrections) =>
        corrections
            .GroupBy(c => (c.From, c.To))
            .Select(g => new AppliedCorrection(g.Key.From, g.Key.To, g.Sum(c => c.Count)))
            .ToList();

    private void SetState(DictationState state)
    {
        State = state;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        _hotkey.Pressed -= OnPressed;
        _hotkey.Released -= OnReleased;
        _hotkey.Dispose();

        if (_session is { } session)
        {
            // Quitting mid-dictation: stop typing, let a decode in flight finish before the
            // model is released, and leave the journal in place — the next start recovers what
            // was committed into the history.
            session.Abandoned = true;
            session.Stopped = true;
            await session.Recording.CancelAsync().ConfigureAwait(false);
            session.Segments.Writer.TryComplete();

            try
            {
                await session.Worker.WaitAsync(DisposeGrace).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                _trace?.Invoke("dispose: a phrase was still decoding");
            }
        }

        await _capture.DisposeAsync().ConfigureAwait(false);
        await _transcriber.DisposeAsync().ConfigureAwait(false);
        _gate.Dispose();
    }

    /// <summary>Everything belonging to one dictation, from start to finish.</summary>
    private sealed class Session(
        DateTimeOffset startedAt, bool heldKey, bool liveTyping, IReadOnlyList<DictionaryEntry> entries) : IDisposable
    {
        private readonly LiveSegmenter _segmenter = new();
        private readonly Lock _segmenterLock = new();
        private bool _flushed;
        private volatile bool _stopped;
        private volatile bool _abandoned;

        public DateTimeOffset StartedAt { get; } = startedAt;

        public bool LiveTyping { get; } = liveTyping;

        public IReadOnlyList<DictionaryEntry> Entries { get; } = entries;

        public CancellationTokenSource Recording { get; } = new();

        public TaskCompletionSource CaptureDone { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Channel<float[]> Segments { get; } =
            Channel.CreateUnbounded<float[]>(new UnboundedChannelOptions { SingleReader = true });

        public Task Worker { get; set; } = Task.CompletedTask;

        public long Samples { get; set; }

        public DateTimeOffset StoppedAt { get; set; }

        /// <summary>Recording has stopped — for a held key, the key is up.</summary>
        public bool Stopped
        {
            get => _stopped;
            set => _stopped = value;
        }

        /// <summary>The engine is being disposed mid-dictation.</summary>
        public bool Abandoned
        {
            get => _abandoned;
            set => _abandoned = value;
        }

        /// <summary>Every committed piece, as typed (or to be typed), in order.</summary>
        public List<string> Typed { get; } = [];

        /// <summary>Committed, journaled, not typed yet.</summary>
        public StringBuilder Pending { get; } = new();

        public List<AppliedCorrection> Corrections { get; } = [];

        /// <summary>Whether a committed phrase may be typed the moment it is ready.</summary>
        public bool CanTypeNow => LiveTyping && (!heldKey || Stopped) && !Abandoned;

        /// <summary>Feeds the segmenter, unless the tail has already been flushed.</summary>
        public bool TrySegment(ReadOnlySpan<float> samples, out IReadOnlyList<float[]> closed)
        {
            lock (_segmenterLock)
            {
                closed = _flushed ? [] : _segmenter.Add(samples);
                return !_flushed;
            }
        }

        /// <summary>Takes the tail and closes the segmenter for good.</summary>
        public float[]? FlushSegmenter()
        {
            lock (_segmenterLock)
            {
                _flushed = true;
                return _segmenter.Flush();
            }
        }

        public void Dispose() => Recording.Dispose();
    }
}
