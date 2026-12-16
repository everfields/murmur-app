using System.Runtime.InteropServices;
using Murmur.Abstractions;

namespace Murmur.Core;

/// <summary>
/// Cuts a recording into segments at natural pauses while it is still being recorded, so each
/// phrase can be decoded and typed without waiting for the key to be released.
/// </summary>
/// <remarks>
/// <para>
/// Fed the capture chunks as they arrive. Pause detection is energy-based and uses
/// <see cref="AudioSegmenter"/>'s own measure — mean absolute amplitude over 20 ms windows — so
/// there is no second model and no new package: a window is speech when it stands clearly
/// above the noise floor, and a run of quiet windows after enough speech closes the segment.
/// </para>
/// <para>
/// The noise floor is tracked rather than fixed, because microphone gain and room noise vary
/// by an order of magnitude between machines. It falls immediately to any quieter window and
/// rises only slowly, so a pause pulls it down at once and a long stretch of speech cannot
/// drag it up to the level of the speech itself.
/// </para>
/// <para>
/// Every threshold is a named constant here, and nowhere else.
/// </para>
/// </remarks>
public sealed class LiveSegmenter
{
    /// <summary>Silence after speech that closes a segment.</summary>
    public const int PauseMilliseconds = 600;

    /// <summary>
    /// Speech a segment must hold before a pause may close it. Shorter phrases wait for the
    /// next pause, because a model decodes a lone word worse than the phrase around it.
    /// </summary>
    public const double MinSpeechSeconds = 1.5;

    /// <summary>
    /// Longest segment. Speech that runs this long without a pause is cut at the quietest
    /// point of the last <see cref="CutSearchSeconds"/>. The sherpa-onnx model card for this
    /// model family recommends 15–20 s chunks split at silences; whole-clip decoding of long
    /// audio degrades badly.
    /// </summary>
    public const int MaxSegmentSeconds = 15;

    /// <summary>How far back from <see cref="MaxSegmentSeconds"/> a forced cut looks for quiet.</summary>
    public const int CutSearchSeconds = 4;

    /// <summary>How far above the noise floor a window must be to count as speech (~9.5 dB).</summary>
    public const double SpeechToNoiseRatio = 3.0;

    /// <summary>
    /// Mean absolute amplitude below which nothing is speech (~−54 dBFS), so the dither of a
    /// silent device is not mistaken for a voice when the floor is near zero.
    /// </summary>
    public const double MinSpeechLevel = 0.002;

    /// <summary>
    /// Time constant of the noise floor's slow rise. Long enough that over 20 s of sound with no
    /// dip at all — far beyond <see cref="MaxSegmentSeconds"/> — still counts as speech; real
    /// speech dips between words and pulls the floor straight back down.
    /// </summary>
    public const double NoiseFloorRiseSeconds = 60;

    /// <summary>
    /// Mean absolute amplitude at or below which a window is digital silence (−120 dBFS) — exact
    /// zeros from a device starting up, muted or dropping out. No real microphone is this
    /// quiet: even a 24-bit converter's noise sits orders of magnitude higher.
    /// </summary>
    /// <remarks>
    /// Such a window counts as silence for the pause run but is not a noise measurement. If it
    /// fed the floor, the floor would fall to zero, the speech threshold would collapse to
    /// <see cref="MinSpeechLevel"/>, and in any room noisier than that every pause would read
    /// as speech for the rest of the dictation — only forced cuts, never a pause.
    /// </remarks>
    public const double DigitalSilenceLevel = 1e-6;

    private const int Window = AudioSegmenter.EnergyWindow;
    private const int PauseWindows = PauseMilliseconds * AudioChunk.SampleRate / 1000 / Window;
    private const int MinSpeechWindows = (int)(MinSpeechSeconds * AudioChunk.SampleRate) / Window;
    private const int MaxSegmentSamples = MaxSegmentSeconds * AudioChunk.SampleRate;
    private const int CutSearchSamples = CutSearchSeconds * AudioChunk.SampleRate;
    private const double FloorRise = (double)Window / AudioChunk.SampleRate / NoiseFloorRiseSeconds;

    private readonly List<float> _segment = [];

    /// <summary>Samples of <see cref="_segment"/> already classified; always whole windows.</summary>
    private int _classified;

    /// <summary>Samples at the start of <see cref="_segment"/> the floor has already seen.</summary>
    private int _floorSeen;

    private int _speechWindows;
    private int _silentRun;
    private double _floor = double.NaN;

    /// <summary>Appends captured audio and returns any segments it closed, oldest first.</summary>
    /// <param name="samples">16 kHz mono float, copied — the caller may reuse its buffer.</param>
    public IReadOnlyList<float[]> Add(ReadOnlySpan<float> samples)
    {
        _segment.AddRange(samples);

        List<float[]>? closed = null;

        while (_classified + Window <= _segment.Count)
        {
            Classify(CollectionsMarshal.AsSpan(_segment).Slice(_classified, Window));
            _classified += Window;

            if (_speechWindows >= MinSpeechWindows && _silentRun >= PauseWindows)
            {
                (closed ??= []).Add(CutAt(_classified));
            }
            else if (_classified >= MaxSegmentSamples)
            {
                var span = CollectionsMarshal.AsSpan(_segment);
                var cut = AudioSegmenter.FindQuietestPoint(span, _classified - CutSearchSamples, _classified);
                (closed ??= []).Add(CutAt(cut > 0 ? cut : _classified));
            }
        }

        return closed ?? [];
    }

    /// <summary>Returns whatever has not been closed yet, or null if nothing is left.</summary>
    /// <remarks>Called once recording stops. The segmenter is ready for reuse afterwards.</remarks>
    public float[]? Flush()
    {
        var tail = _segment.Count > 0 ? _segment.ToArray() : null;

        _segment.Clear();
        _classified = _floorSeen = _speechWindows = _silentRun = 0;
        _floor = double.NaN;
        return tail;
    }

    private void Classify(ReadOnlySpan<float> window)
    {
        var energy = AudioSegmenter.Energy(window);

        if (energy <= DigitalSilenceLevel)
        {
            _silentRun++;
            return;
        }

        // Windows carried over from before a forced cut were already counted into the floor.
        if (_classified >= _floorSeen)
        {
            _floor = double.IsNaN(_floor) || energy < _floor
                ? energy
                : _floor + ((energy - _floor) * FloorRise);
        }

        if (energy > Math.Max(MinSpeechLevel, _floor * SpeechToNoiseRatio))
        {
            _speechWindows++;
            _silentRun = 0;
        }
        else
        {
            _silentRun++;
        }
    }

    /// <summary>Closes the segment at <paramref name="cut"/> and re-reads what follows it.</summary>
    private float[] CutAt(int cut)
    {
        var segment = _segment.GetRange(0, cut).ToArray();
        _segment.RemoveRange(0, cut);

        // What follows the cut starts a new segment. It is re-classified from its own start so
        // the next segment's speech count is its own, without feeding the floor twice.
        _floorSeen = _classified - cut;
        _classified = _speechWindows = _silentRun = 0;
        return segment;
    }
}
