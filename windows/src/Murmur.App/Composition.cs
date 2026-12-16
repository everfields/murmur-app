using System.Globalization;
using Murmur.Abstractions;
using Murmur.Core;
using Murmur.Dictionary;
using Murmur.Speech;

namespace Murmur.App;

/// <summary>
/// Wires the app together: settings, storage, the platform layer, and the engine.
/// </summary>
/// <remarks>
/// <para>
/// The only place that knows about every layer at once. Views take what they need; nothing
/// else reaches across.
/// </para>
/// <para>
/// The platform implementations are resolved by reflection rather than referenced directly,
/// so <c>Murmur.App</c> can target plain <c>net10.0</c> and therefore be built, run and
/// headless-tested on macOS — which is the entire reason Avalonia was chosen over WPF. On any
/// non-Windows machine the lookup simply finds nothing and the app runs with inert stand-ins,
/// which is exactly what a UI test wants.
/// </para>
/// </remarks>
public sealed class Composition : IAsyncDisposable
{
    private (int Key, bool Toggle) _hotkeySettings;

    private Composition(
        AppSettings settings,
        DictionaryFile dictionary,
        TranscriptStore transcripts,
        DictationEngine? engine,
        bool platformAvailable)
    {
        Settings = settings;
        Dictionary = dictionary;
        Transcripts = transcripts;
        Engine = engine;
        IsPlatformAvailable = platformAvailable;
        _hotkeySettings = (settings.Data.PushToTalkKey, settings.Data.UseToggleShortcut);
        Settings.Changed += OnSettingsChanged;
    }

    /// <summary>User preferences.</summary>
    public AppSettings Settings { get; }

    /// <summary>The correction dictionary.</summary>
    public DictionaryFile Dictionary { get; }

    /// <summary>Transcript history.</summary>
    public TranscriptStore Transcripts { get; }

    /// <summary>The dictation engine, or null when no platform layer is available.</summary>
    public DictationEngine? Engine { get; }

    /// <summary>Whether real audio and hotkey support were found.</summary>
    public bool IsPlatformAvailable { get; }

    /// <summary>Whether the speech model is present on disk.</summary>
    public static bool IsModelInstalled => ParakeetTranscriber.Locate() is not null;

    /// <summary>Builds the object graph.</summary>
    public static Composition Create()
    {
        var settings = new AppSettings(AppSettings.DefaultPath);
        var dictionary = new DictionaryFile(DictionaryFile.DefaultPath);
        var transcripts = new TranscriptStore(TranscriptStore.DefaultPath);

        var capture = PlatformFactory.CreateAudioCapture();
        var hotkey = PlatformFactory.CreateHotkeySource(settings.Data.PushToTalkKey, settings.Data.UseToggleShortcut);
        var injector = PlatformFactory.CreateTextInjector();

        DictationEngine? engine = null;
        var available = capture is not null && hotkey is not null && injector is not null;

        if (available)
        {
            var modelDirectory = settings.Data.ModelDirectory ?? ParakeetTranscriber.Locate();

            ITranscriber transcriber = modelDirectory is not null
                ? new ParakeetTranscriber(modelDirectory)
                : new UnavailableTranscriber();

            // Before the engine exists, so a dictation that died with the last process is in
            // the history by the time the window opens — and before this run's first phrase
            // could overwrite its journal.
            var journal = new DictationJournal(DictationJournal.DefaultPath);
            try
            {
                if (DictationJournal.RecoverInto(journal, transcripts, settings.Data.KeepHistory) is { } recovered)
                {
                    Trace($"journal: recovered an unfinished dictation of {recovered.Text.Length} chars into the history");
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Trace($"journal: recovery FAILED {e.GetType().Name}: {e.Message}");
            }

            engine = new DictationEngine(
                capture!, hotkey!, transcriber, injector!,
                () => dictionary.Entries,
                clock: null,
                trace: Trace,
                journal: journal)
            {
                LiveTyping = settings.Data.LiveTyping,
            };

            // Warm the model now rather than on the first keypress: loading Parakeet takes
            // 7-10 seconds, and charging that to the user's first dictation reads as a hang.
            // Deliberately not awaited — the window must appear immediately — and failure is
            // not fatal here, because ProcessAsync loads again if this did not finish or did
            // not work. Settings is where a missing model gets reported.
            _ = Task.Run(async () =>
            {
                try
                {
                    await engine.PrepareAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception e) when (e is IOException or InvalidOperationException)
                {
                    // Nothing useful to do on a background thread; the next dictation retries.
                }
            });

            engine.Completed += (_, result) =>
            {
                if (!settings.Data.KeepHistory) return;

                transcripts.Add(new TranscriptRecord
                {
                    At = result.At,
                    AudioSeconds = result.AudioDuration.TotalSeconds,
                    ProcessingSeconds = result.ProcessingTime.TotalSeconds,
                    Text = result.Text,
                    Corrections = result.Corrections.Count > 0 ? result.Corrections : null,
                });
            };
        }

        return new Composition(settings, dictionary, transcripts, engine, available);
    }

    private void OnSettingsChanged(object? sender, EventArgs e)
    {
        // Read by the engine when a recording starts, so a change never splits one dictation.
        if (Engine is not null) Engine.LiveTyping = Settings.Data.LiveTyping;

        var selected = (Settings.Data.PushToTalkKey, Settings.Data.UseToggleShortcut);
        if (_hotkeySettings == selected || Engine is null) return;
        _hotkeySettings = selected;
        var source = PlatformFactory.CreateHotkeySource(selected.PushToTalkKey, selected.UseToggleShortcut);
        if (source is not null) Engine.ChangeHotkey(source);
    }

    /// <summary>Where the dictation log is written.</summary>
    public static string LogPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Murmur", "murmur.log");

    /// <summary>
    /// Appends one diagnostic line, and never lets logging break a dictation.
    /// </summary>
    /// <remarks>
    /// The whole dictation path is reached through a fire-and-forget call, so a failure in it
    /// leaves no trace anywhere while the UI carries on looking healthy. This file is the only
    /// way to tell, after the fact, whether the microphone heard nothing, the model decoded
    /// nothing, or the text was produced and simply never typed.
    /// </remarks>
    private static void Trace(string message)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
            File.AppendAllText(
                LogPath,
                string.Create(CultureInfo.InvariantCulture, $"{DateTimeOffset.Now:HH:mm:ss} {message}{Environment.NewLine}"));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Diagnostics must never be the reason dictation fails.
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        Settings.Changed -= OnSettingsChanged;
        if (Engine is not null) await Engine.DisposeAsync().ConfigureAwait(false);
    }
}

/// <summary>
/// A transcriber that reports the model is missing rather than throwing.
/// </summary>
/// <remarks>
/// A fresh Windows install has no model, and that has to be a readable message in Settings
/// rather than a crash on first press.
/// </remarks>
internal sealed class UnavailableTranscriber : ITranscriber
{
    public bool IsReady => false;

    public ValueTask<bool> LoadAsync(CancellationToken cancellationToken) => ValueTask.FromResult(false);

    public ValueTask<string> TranscribeAsync(
        ReadOnlyMemory<float> samples,
        IReadOnlyList<string> biasPhrases,
        CancellationToken cancellationToken) => ValueTask.FromResult(string.Empty);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
