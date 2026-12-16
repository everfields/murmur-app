using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Murmur.Abstractions;

namespace Murmur.Core;

/// <summary>
/// The crash journal on disk: one small file holding the dictation in progress.
/// </summary>
/// <remarks>
/// <para>
/// One line per entry, each a JSON string: the dictation's start time first, then every
/// committed piece exactly as it is typed. JSON strings rather than raw text so a newline in a
/// transcript cannot be mistaken for the end of a piece, and so a line torn by a crash
/// mid-write fails to parse and is skipped instead of corrupting the rest.
/// </para>
/// <para>
/// Written with <c>JsonDocument</c> and <c>JsonEncodedText</c>, not the serializer: no
/// reflection and no source-generated context needed, so trimming and single-file publishing
/// cannot break it.
/// </para>
/// <para>
/// Each piece is flushed through to the disk before <see cref="Append"/> returns, because the
/// whole point is to survive the process dying on the very next line.
/// </para>
/// </remarks>
/// <param name="path">The journal file. Its directory is created on first use.</param>
public sealed class DictationJournal(string path) : IDictationJournal
{
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    private bool _started;

    /// <summary>The default location, beside the settings and the history.</summary>
    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Murmur", "dictation.journal");

    /// <inheritdoc />
    public void Append(DateTimeOffset startedAt, string piece)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);

        // Create on the first piece of a dictation: anything left in the file by then is a
        // journal Recover already had its chance at.
        using var stream = new FileStream(
            path, _started ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.Read);

        var text = new StringBuilder();
        if (!_started) text.Append(Encode(startedAt.ToString("o", CultureInfo.InvariantCulture))).Append('\n');
        text.Append(Encode(piece)).Append('\n');

        stream.Write(Utf8.GetBytes(text.ToString()));
        stream.Flush(flushToDisk: true);
        _started = true;
    }

    /// <inheritdoc />
    public void Complete()
    {
        _started = false;
        if (File.Exists(path)) File.Delete(path);
    }

    /// <inheritdoc />
    public JournalRecovery? Recover()
    {
        if (!File.Exists(path)) return null;

        string[] lines;
        try
        {
            lines = File.ReadAllLines(path, Utf8);
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Left in place: an unreadable journal may still be readable on the next start.
            return null;
        }

        _started = false;

        if (lines.Length == 0) return null;

        var startedAt = DateTimeOffset.TryParse(
            Decode(lines[0]), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
            ? parsed
            : DateTimeOffset.Now;

        var text = string.Concat(lines.Skip(1).Select(Decode)).Trim();
        return text.Length == 0 ? null : new JournalRecovery(startedAt, text);
    }

    /// <summary>
    /// Moves an orphaned journal into the history as a recovered record.
    /// </summary>
    /// <param name="journal">Where an unfinished dictation may have been left.</param>
    /// <param name="history">Where it goes.</param>
    /// <param name="keepHistory">
    /// The user's history setting. When it is off the orphan is discarded rather than written —
    /// the journal exists to protect text, not to keep a history the user turned off.
    /// </param>
    /// <returns>The record written, or null if there was nothing to recover.</returns>
    public static TranscriptRecord? RecoverInto(IDictationJournal journal, TranscriptStore history, bool keepHistory)
    {
        ArgumentNullException.ThrowIfNull(journal);
        ArgumentNullException.ThrowIfNull(history);

        var orphan = journal.Recover();
        if (orphan is null || !keepHistory) return null;

        var record = new TranscriptRecord { At = orphan.StartedAt, Text = orphan.Text, Recovered = true };
        history.Add(record);
        return record;
    }

    private static string Encode(string text) =>
        "\"" + JsonEncodedText.Encode(text, JavaScriptEncoder.UnsafeRelaxedJsonEscaping).Value + "\"";

    /// <summary>Reads one line back, or nothing if a crash tore it.</summary>
    private static string Decode(string line)
    {
        try
        {
            using var document = JsonDocument.Parse(line);
            return document.RootElement.ValueKind == JsonValueKind.String
                ? document.RootElement.GetString() ?? string.Empty
                : string.Empty;
        }
        catch (JsonException)
        {
            return string.Empty;
        }
    }
}
