using System.Diagnostics;
using Murmur.Abstractions;
using Murmur.Core;
using Murmur.Dictionary;
using Murmur.Testing;
using Shouldly;
using Xunit;

namespace Murmur.CoreTests;

/// <summary>
/// Live segments: text typed phrase by phrase while recording continues.
/// </summary>
/// <remarks>
/// The fake audio is built from tone and low-noise stretches, the way a real room sounds: a
/// microphone never delivers exact zeros between words, and exact zeros are deliberately not a
/// noise measurement for the segmenter. Every pattern opens with a little room noise.
/// </remarks>
public sealed class LiveSegmentTests
{
    /// <summary>A quiet room: mean absolute amplitude ~−60 dBFS.</summary>
    internal const float Hiss = 0.001f;

    private static readonly Sound Lead = Sound.Noise(0.2, Hiss);
    private static readonly Sound Phrase = Sound.Tone(2.0, 0.5f);
    private static readonly Sound Pause = Sound.Noise(0.8, Hiss);
    private static readonly Sound Short = Sound.Tone(1.0, 0.5f);

    private static DictationEngine Build(
        IAudioCapture capture,
        FakeHotkeySource hotkey,
        ITranscriber transcriber,
        RecordingTextInjector injector,
        IDictationJournal? journal = null,
        params DictionaryEntry[] dictionary) =>
        new(capture, hotkey, transcriber, injector, () => dictionary, new FakeClock(), journal: journal);

    private static async Task WaitUntil(Func<bool> condition, string what)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.Elapsed > TimeSpan.FromSeconds(10)) throw new TimeoutException($"timed out waiting for {what}");
            await Task.Delay(2);
        }
    }

    private static Task WaitForIdle(DictationEngine engine) =>
        WaitUntil(() => engine.State == DictationState.Idle, "the engine to return to idle");

    [Fact]
    public async Task Phrases_are_typed_in_order_while_recording_continues()
    {
        var key = new FakeHotkeySource { IsToggle = true };
        var injector = new RecordingTextInjector();
        await using var engine = Build(
            FakeAudioCapture.Pattern(Lead, Phrase, Pause, Phrase, Pause, Phrase, Pause),
            key, new FakeTranscriber("one", "two", "three", ""), injector);

        DictationResult? completed = null;
        engine.Completed += (_, r) => completed = r;

        key.Press();
        await WaitUntil(() => injector.Injected.Count == 3, "three phrases to be typed");
        engine.State.ShouldBe(DictationState.Recording, "the phrases arrived before recording stopped");

        key.Press();
        await WaitForIdle(engine);

        injector.Injected.ShouldBe(["one", " two", " three"]);
        completed.ShouldNotBeNull().Text.ShouldBe("one two three");
    }

    [Fact]
    public async Task Typing_is_append_only_with_one_space_between_phrases()
    {
        var key = new FakeHotkeySource { IsToggle = true };
        var injector = new RecordingTextInjector();
        await using var engine = Build(
            FakeAudioCapture.Pattern(Lead, Phrase, Pause, Phrase, Pause, Phrase, Pause),
            key, new FakeTranscriber("Hola.", "¿Qué tal?", "Bien.", ""), injector);

        key.Press();
        await WaitUntil(() => injector.Injected.Count == 3, "three phrases");
        key.Press();
        await WaitForIdle(engine);

        injector.Injected[0].ShouldBe("Hola.");
        foreach (var piece in injector.Injected.Skip(1))
        {
            piece.ShouldStartWith(" ");
            piece.ShouldNotStartWith("  ");
        }

        // Never a correction keystroke: nothing already typed is revised.
        injector.Injected.ShouldAllBe(p => !p.Contains('\b', StringComparison.Ordinal));
        string.Concat(injector.Injected).ShouldBe("Hola. ¿Qué tal? Bien.");
    }

    [Fact]
    public async Task Stopping_flushes_the_tail()
    {
        var key = new FakeHotkeySource { IsToggle = true };
        var injector = new RecordingTextInjector();
        var capture = FakeAudioCapture.Pattern(Lead, Phrase, Pause, Short);
        await using var engine = Build(capture, key, new FakeTranscriber("one", "tail"), injector);

        key.Press();
        await capture.Drained;
        await WaitUntil(() => injector.Injected.Count == 1, "the first phrase");
        await Task.Delay(50);
        injector.Injected.ShouldBe(["one"], "a phrase shorter than the minimum waits for the stop");

        key.Press();
        await WaitForIdle(engine);

        injector.Injected.ShouldBe(["one", " tail"]);
    }

    [Fact]
    public async Task Stopping_while_phrases_are_queued_types_all_of_them_in_order()
    {
        var key = new FakeHotkeySource { IsToggle = true };
        var injector = new RecordingTextInjector();
        var capture = FakeAudioCapture.Pattern(Lead, Phrase, Pause, Phrase, Pause, Phrase, Pause, Short);
        using var gate = new SemaphoreSlim(0);
        var transcriber = new FakeTranscriber("one", "two", "three", "four") { Gate = gate };
        await using var engine = Build(capture, key, transcriber, injector);

        key.Press();
        await capture.Drained;
        injector.Injected.ShouldBeEmpty("decoding is held back, so every phrase is still queued");

        key.Press();
        await WaitUntil(() => engine.State == DictationState.Transcribing, "recording to stop");

        gate.Release(4);
        await WaitForIdle(engine);

        injector.Injected.ShouldBe(["one", " two", " three", " four"]);
    }

    [Fact]
    public async Task An_empty_phrase_types_nothing_and_no_stray_space()
    {
        var key = new FakeHotkeySource { IsToggle = true };
        var injector = new RecordingTextInjector();
        var capture = FakeAudioCapture.Pattern(Lead, Phrase, Pause, Phrase, Pause, Phrase, Pause);
        await using var engine = Build(capture, key, new FakeTranscriber("", "two", "  ", "four"), injector);

        DictationResult? completed = null;
        engine.Completed += (_, r) => completed = r;

        key.Press();
        await capture.Drained;
        await WaitUntil(() => injector.Injected.Count == 1, "the first non-empty phrase");
        key.Press();
        await WaitForIdle(engine);

        // The first non-empty phrase gets no leading space even though it was not the first.
        injector.Injected.ShouldBe(["two", " four"]);
        completed.ShouldNotBeNull().Text.ShouldBe("two four");
    }

    [Fact]
    public async Task A_failed_decode_loses_one_phrase_and_neither_the_others_nor_the_engine()
    {
        var key = new FakeHotkeySource { IsToggle = true };
        var injector = new RecordingTextInjector();
        var transcriber = new FakeTranscriber("one", "two", "three", "");
        transcriber.FailOnCalls.Add(1);
        await using var engine = Build(
            FakeAudioCapture.Pattern(Lead, Phrase, Pause, Phrase, Pause, Phrase, Pause),
            key, transcriber, injector);

        key.Press();
        await WaitUntil(() => injector.Injected.Count == 2, "the phrases either side of the failure");
        key.Press();
        await WaitForIdle(engine);

        injector.Injected.ShouldBe(["one", " three"]);

        // Not wedged: the next dictation starts, decodes and finishes.
        var calls = transcriber.Calls;
        key.Press();
        engine.State.ShouldBe(DictationState.Recording);
        await WaitUntil(() => transcriber.Calls > calls, "the second dictation to decode");
        key.Press();
        await WaitForIdle(engine);
    }

    [Fact]
    public async Task With_a_held_key_phrases_are_journaled_live_but_typed_only_after_release()
    {
        var key = new FakeHotkeySource();
        var injector = new RecordingTextInjector();
        var journal = new FakeDictationJournal();
        var capture = FakeAudioCapture.Pattern(Lead, Phrase, Pause, Phrase, Pause, Short);
        await using var engine = Build(capture, key, new FakeTranscriber("one", "two", "three"), injector, journal);

        DictationResult? completed = null;
        engine.Completed += (_, r) => completed = r;

        key.Press();
        await WaitUntil(() => journal.Pieces.Count == 2, "two phrases committed during the hold");
        await capture.Drained;

        engine.State.ShouldBe(DictationState.Recording);
        injector.Injected.ShouldBeEmpty("typing while the key is down would arrive as key+characters");

        key.Release();
        await WaitForIdle(engine);

        string.Concat(injector.Injected).ShouldBe("one two three");
        completed.ShouldNotBeNull().Text.ShouldBe(string.Concat(injector.Injected));
        journal.Pieces.ShouldBe(["one", " two", " three"]);
    }

    [Fact]
    public async Task With_live_typing_off_the_whole_dictation_is_typed_once_at_the_end()
    {
        var key = new FakeHotkeySource { IsToggle = true };
        var injector = new RecordingTextInjector();
        var journal = new FakeDictationJournal();
        await using var engine = Build(
            FakeAudioCapture.Pattern(Lead, Phrase, Pause, Phrase, Pause, Phrase, Pause),
            key, new FakeTranscriber("one", "two", "three", ""), injector, journal);
        engine.LiveTyping = false;

        key.Press();
        await WaitUntil(() => journal.Pieces.Count == 3, "three phrases committed");
        injector.Injected.ShouldBeEmpty();

        key.Press();
        await WaitForIdle(engine);

        injector.Injected.ShouldBe(["one two three"]);
    }

    [Fact]
    public async Task Each_phrase_is_journaled_before_it_is_typed_and_the_journal_is_cleared_after()
    {
        var key = new FakeHotkeySource { IsToggle = true };
        var injector = new RecordingTextInjector();
        var journal = new FakeDictationJournal();
        var typedAtAppend = new List<int>();
        journal.Appending = _ => typedAtAppend.Add(injector.Injected.Count);

        await using var engine = Build(
            FakeAudioCapture.Pattern(Lead, Phrase, Pause, Phrase, Pause, Phrase, Pause),
            key, new FakeTranscriber("one", "two", "three", ""), injector, journal);

        key.Press();
        await WaitUntil(() => injector.Injected.Count == 3, "three phrases");
        journal.Completions.ShouldBe(0, "the dictation is still going");

        key.Press();
        await WaitForIdle(engine);

        // When piece n was journaled, only the n pieces before it had been typed.
        typedAtAppend.ShouldBe([0, 1, 2]);
        journal.Pieces.ShouldBe(injector.Injected);
        journal.Completions.ShouldBe(1);
    }

    [Fact]
    public async Task A_finished_dictation_leaves_no_journal_on_disk()
    {
        var directory = Directory.CreateTempSubdirectory("murmur-journal-");
        try
        {
            var path = Path.Combine(directory.FullName, "dictation.journal");
            var key = new FakeHotkeySource { IsToggle = true };
            var injector = new RecordingTextInjector();
            await using var engine = Build(
                FakeAudioCapture.Pattern(Lead, Phrase, Pause, Phrase, Pause),
                key, new FakeTranscriber("one", "two", ""), injector, new DictationJournal(path));

            key.Press();
            // At least one: both phrases may already be typed by the time this looks.
            await WaitUntil(() => injector.Injected.Count >= 1, "a phrase typed");
            File.Exists(path).ShouldBeTrue("the journal exists while the dictation is in progress");

            key.Press();
            await WaitForIdle(engine);

            File.Exists(path).ShouldBeFalse();
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Speech_without_a_pause_is_cut_at_the_segment_limit()
    {
        var key = new FakeHotkeySource { IsToggle = true };
        var transcriber = new FakeTranscriber("words");
        var capture = FakeAudioCapture.Pattern(Lead, Sound.Tone(32.0, 0.5f));
        await using var engine = Build(capture, key, transcriber, new RecordingTextInjector());

        key.Press();
        await WaitUntil(() => transcriber.Calls >= 2, "two forced cuts during recording");
        key.Press();
        await WaitForIdle(engine);

        transcriber.SegmentLengths.Count.ShouldBeGreaterThanOrEqualTo(3);
        transcriber.SegmentLengths.ShouldAllBe(n => n <= LiveSegmenter.MaxSegmentSeconds * AudioChunk.SampleRate);
        transcriber.SegmentLengths.Sum().ShouldBe((int)(32.2 * AudioChunk.SampleRate), "no audio is lost at a cut");
    }

    [Fact]
    public async Task Corrections_apply_to_each_phrase_and_are_reported_once()
    {
        var key = new FakeHotkeySource { IsToggle = true };
        var injector = new RecordingTextInjector();
        await using var engine = Build(
            FakeAudioCapture.Pattern(Lead, Phrase, Pause, Phrase, Pause),
            key, new FakeTranscriber("I use cloud code", "cloud code again", ""), injector, null,
            DictionaryEntry.Correction("cloud code", "Claude Code"));

        DictationResult? completed = null;
        engine.Completed += (_, r) => completed = r;

        key.Press();
        await WaitUntil(() => injector.Injected.Count == 2, "two phrases");
        key.Press();
        await WaitForIdle(engine);

        injector.Injected.ShouldBe(["I use Claude Code", " Claude Code again"]);
        var correction = completed.ShouldNotBeNull().Corrections.ShouldHaveSingleItem();
        correction.To.ShouldBe("Claude Code");
        correction.Count.ShouldBe(2);
    }

    [Fact]
    public async Task A_capture_that_ignores_cancellation_cannot_hold_the_engine()
    {
        var key = new FakeHotkeySource { IsToggle = true };
        var injector = new RecordingTextInjector();
        var capture = new StubbornCapture(FakeAudioCapture.PatternSamples(Lead, Phrase, Pause, Short));
        await using var engine = Build(capture, key, new FakeTranscriber("one", "tail", "late"), injector);

        key.Press();
        await capture.Drained.Task;
        await WaitUntil(() => injector.Injected.Count == 1, "the first phrase");

        key.Press();
        await WaitForIdle(engine);
        injector.Injected.ShouldBe(["one", " tail"], "the tail is typed even though capture never ended");

        // The stuck device finally delivers one more chunk of speech. It belongs to a dictation
        // that is over: it must not be segmented, decoded, typed, or move the meter.
        capture.Release.SetResult();
        await capture.LateDelivered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(100);

        injector.Injected.ShouldBe(["one", " tail"]);
        engine.State.ShouldBe(DictationState.Idle);

        // And the next dictation is its own.
        key.Press();
        engine.State.ShouldBe(DictationState.Recording);
        key.Press();
        await WaitForIdle(engine);
    }

    /// <summary>Plays its samples, then ignores cancellation until released.</summary>
    private sealed class StubbornCapture(float[] samples) : IAudioCapture
    {
        private int _runs;

        public TaskCompletionSource Drained { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource LateDelivered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool IsCapturing => false;

        public async IAsyncEnumerable<AudioChunk> CaptureAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            // Only the first dictation gets the stubborn device; later ones end on cancellation.
            if (Interlocked.Increment(ref _runs) > 1)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
                yield break;
            }

            for (var offset = 0; offset < samples.Length; offset += 160)
            {
                yield return new AudioChunk(samples.AsMemory(offset, Math.Min(160, samples.Length - offset)).ToArray());
                await Task.Yield();
            }

            Drained.TrySetResult();

            // Deliberately not observing the token: this is the device being tested for.
            await Release.Task;

            try
            {
                yield return new AudioChunk(FakeAudioCapture.PatternSamples(Sound.Tone(2.0, 0.5f)));
            }
            finally
            {
                // Runs whether the engine reads on or breaks off and disposes the enumerator.
                LateDelivered.TrySetResult();
            }
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task Each_committed_phrase_is_announced_with_its_index()
    {
        var key = new FakeHotkeySource { IsToggle = true };
        var announced = new List<CommittedSegment>();
        var capture = FakeAudioCapture.Pattern(Lead, Phrase, Pause, Phrase, Pause);
        await using var engine = Build(capture, key, new FakeTranscriber("", "one", "two"), new RecordingTextInjector());
        engine.SegmentCommitted += (_, s) => { lock (announced) announced.Add(s); };

        key.Press();
        await capture.Drained;
        key.Press();
        await WaitForIdle(engine);

        announced.ShouldBe([new CommittedSegment(0, "one"), new CommittedSegment(1, "two")]);
    }
}

/// <summary>Where the live segmenter cuts.</summary>
public sealed class LiveSegmenterTests
{
    private const float Hiss = LiveSegmentTests.Hiss;

    /// <summary>A room noisier than <see cref="LiveSegmenter.MinSpeechLevel"/> (~−48 dBFS).</summary>
    private const float NoisyRoom = 0.004f;
    private static int Samples(double seconds) => (int)(seconds * AudioChunk.SampleRate);

    /// <summary>Feeds in 10 ms chunks, the way capture does.</summary>
    private static (List<float[]> Closed, float[]? Tail) Run(float[] audio)
    {
        var segmenter = new LiveSegmenter();
        var closed = new List<float[]>();
        for (var offset = 0; offset < audio.Length; offset += 160)
        {
            closed.AddRange(segmenter.Add(audio.AsSpan(offset, Math.Min(160, audio.Length - offset))));
        }

        return (closed, segmenter.Flush());
    }

    [Fact]
    public void A_pause_after_enough_speech_closes_a_segment_at_the_end_of_the_pause()
    {
        var (closed, _) = Run(FakeAudioCapture.PatternSamples(Sound.Noise(0.2, Hiss), Sound.Tone(2.0, 0.5f), Sound.Noise(0.7, Hiss)));

        closed.ShouldHaveSingleItem().Length.ShouldBe(
            Samples(0.2 + 2.0) + Samples(LiveSegmenter.PauseMilliseconds / 1000.0));
    }

    [Fact]
    public void Too_little_speech_never_closes_on_a_pause()
    {
        var (closed, tail) = Run(FakeAudioCapture.PatternSamples(Sound.Noise(0.2, Hiss), Sound.Tone(1.0, 0.5f), Sound.Noise(2.0, Hiss)));

        closed.ShouldBeEmpty();
        tail.ShouldNotBeNull().Length.ShouldBe(Samples(3.2));
    }

    [Fact]
    public void A_short_breath_does_not_close_a_segment()
    {
        var (closed, _) = Run(FakeAudioCapture.PatternSamples(Sound.Noise(0.2, Hiss), Sound.Tone(2.0, 0.5f), Sound.Noise(0.3, Hiss), Sound.Tone(2.0, 0.5f)));

        closed.ShouldBeEmpty();
    }

    [Fact]
    public void Long_speech_is_cut_at_the_quietest_point_before_the_limit()
    {
        // A 100 ms dip at 12.2 s — too short to be a pause, but the quietest place to cut.
        var (closed, _) = Run(FakeAudioCapture.PatternSamples(Sound.Noise(0.2, Hiss), Sound.Tone(12.0, 0.5f), Sound.Zeros(0.1), Sound.Tone(8.0, 0.5f)));

        var first = closed.ShouldHaveSingleItem().Length;
        first.ShouldBeGreaterThanOrEqualTo(Samples(12.2));
        first.ShouldBeLessThanOrEqualTo(Samples(12.3));
    }

    /// <summary>Two phrases in a noisy room, each followed by a noise-only pause.</summary>
    private static Sound[] NoisyRoomPhrases(params Sound[] before) =>
    [
        .. before,
        Sound.Noise(0.3, NoisyRoom), Sound.Tone(2.0, 0.5f),
        Sound.Noise(0.7, NoisyRoom), Sound.Tone(2.0, 0.5f),
        Sound.Noise(0.7, NoisyRoom),
    ];

    [Fact]
    public void Leading_digital_silence_does_not_pin_the_noise_floor_at_zero()
    {
        // Exact zeros first, as WASAPI delivers while the device starts. Were they a noise
        // measurement, the floor would sit at zero, the room's noise would pass for speech, and
        // neither pause would ever close a segment.
        var (closed, tail) = Run(FakeAudioCapture.PatternSamples(NoisyRoomPhrases(Sound.Zeros(0.5))));

        closed.Select(c => c.Length).ShouldBe([Samples(0.5 + 0.3 + 2.0 + 0.6), Samples(0.1 + 2.0 + 0.6)]);
        tail.ShouldNotBeNull().Length.ShouldBe(Samples(0.1));
    }

    [Fact]
    public void Without_leading_zeros_the_same_room_cuts_at_the_same_pauses()
    {
        var (closed, tail) = Run(FakeAudioCapture.PatternSamples(NoisyRoomPhrases()));

        closed.Select(c => c.Length).ShouldBe([Samples(0.3 + 2.0 + 0.6), Samples(0.1 + 2.0 + 0.6)]);
        tail.ShouldNotBeNull().Length.ShouldBe(Samples(0.1));
    }

    [Fact]
    public void Digital_silence_still_counts_towards_a_pause()
    {
        // A device that drops out mid-dictation: the zeros are silence, just not a measurement.
        var (closed, _) = Run(FakeAudioCapture.PatternSamples(
            Sound.Noise(0.2, NoisyRoom), Sound.Tone(2.0, 0.5f), Sound.Zeros(0.7)));

        closed.ShouldHaveSingleItem().Length.ShouldBe(Samples(0.2 + 2.0 + 0.6));
    }

    [Fact]
    public void Cutting_loses_no_samples()
    {
        var audio = FakeAudioCapture.PatternSamples(
            Sound.Noise(0.2, Hiss), Sound.Tone(2.0, 0.5f), Sound.Noise(0.8, Hiss), Sound.Tone(20.0, 0.5f), Sound.Noise(0.9, Hiss), Sound.Tone(1.7, 0.5f), Sound.Noise(0.4, Hiss));
        var (closed, tail) = Run(audio);

        closed.Count.ShouldBeGreaterThanOrEqualTo(3);
        (closed.Sum(s => s.Length) + (tail?.Length ?? 0)).ShouldBe(audio.Length);
        closed.ShouldAllBe(s => s.Length <= LiveSegmenter.MaxSegmentSeconds * AudioChunk.SampleRate);
    }
}

/// <summary>The crash journal on disk.</summary>
public sealed class DictationJournalTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("murmur-journal-");

    private string JournalPath => Path.Combine(_directory.FullName, "dictation.journal");

    private TranscriptStore History() => new(Path.Combine(_directory.FullName, "transcripts.jsonl"));

    public void Dispose() => _directory.Delete(recursive: true);

    [Fact]
    public void An_orphaned_journal_is_recovered_into_the_history_on_start()
    {
        var startedAt = new DateTimeOffset(2026, 12, 16, 9, 30, 0, TimeSpan.FromHours(1));
        var journal = new DictationJournal(JournalPath);
        journal.Append(startedAt, "Primera frase, con acentos: ñ, á.");
        journal.Append(startedAt, " Segunda \"frase\"\ncon salto.");

        // The process died here: no Complete, and the next write was torn half-way.
        File.AppendAllText(JournalPath, "\" Tercera fra");

        var record = DictationJournal.RecoverInto(new DictationJournal(JournalPath), History(), keepHistory: true);

        record.ShouldNotBeNull();
        record.Recovered.ShouldBeTrue();
        record.At.ShouldBe(startedAt);
        record.Text.ShouldBe("Primera frase, con acentos: ñ, á. Segunda \"frase\"\ncon salto.");

        File.Exists(JournalPath).ShouldBeFalse("recovering consumes the journal");
        var reopened = History().Records.ShouldHaveSingleItem();
        reopened.Recovered.ShouldBeTrue();
        reopened.Text.ShouldBe(record.Text);

        DictationJournal.RecoverInto(new DictationJournal(JournalPath), History(), keepHistory: true).ShouldBeNull();
    }

    [Fact]
    public void A_completed_dictation_leaves_nothing_to_recover()
    {
        var journal = new DictationJournal(JournalPath);
        journal.Append(DateTimeOffset.Now, "hola");
        journal.Complete();

        File.Exists(JournalPath).ShouldBeFalse();
        new DictationJournal(JournalPath).Recover().ShouldBeNull();
    }

    [Fact]
    public void With_history_off_an_orphan_is_discarded_not_written()
    {
        new DictationJournal(JournalPath).Append(DateTimeOffset.Now, "privado");

        DictationJournal.RecoverInto(new DictationJournal(JournalPath), History(), keepHistory: false).ShouldBeNull();

        History().Records.ShouldBeEmpty();
        File.Exists(JournalPath).ShouldBeFalse();
    }

    [Fact]
    public void A_new_dictation_starts_a_fresh_journal()
    {
        var journal = new DictationJournal(JournalPath);
        journal.Append(DateTimeOffset.Now, "first");
        journal.Complete();
        journal.Append(DateTimeOffset.Now, "second");

        new DictationJournal(JournalPath).Recover().ShouldNotBeNull().Text.ShouldBe("second");
    }

    [Fact]
    public void Ordinary_records_do_not_carry_the_recovered_flag_on_disk()
    {
        History().Add(new TranscriptRecord { At = DateTimeOffset.Now, Text = "normal" });

        File.ReadAllText(Path.Combine(_directory.FullName, "transcripts.jsonl"))
            .ShouldNotContain("Recovered");
    }
}
