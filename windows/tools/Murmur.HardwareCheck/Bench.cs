using System.Diagnostics;
using System.Globalization;
using Murmur.Abstractions;
using Murmur.Speech;

/// <summary>
/// Measures one installed model on WAV clips, through the app's own <see cref="ParakeetTranscriber"/>.
/// </summary>
/// <remarks>
/// <para>
/// Going through the app's transcriber rather than sherpa-onnx directly is the point: the
/// numbers are for the exact configuration, thread count and pinned native library the app
/// ships, so "it loads and it is this fast" means the app will load it and be this fast.
/// </para>
/// <para>
/// Run one process per model. Working set is a per-process figure, and a second model loaded
/// into the same process would be charged with the first one's memory.
/// </para>
/// <para>
/// Usage: <c>Murmur.HardwareCheck bench &lt;model-dir&gt; &lt;clip.wav&gt;...</c>. The clips are
/// resampled to 16 kHz here, because the app only ever hands the transcriber 16 kHz audio.
/// </para>
/// </remarks>
internal static class Bench
{
    /// <summary>Timed decodes per clip, after one untimed warm-up.</summary>
    private const int TimedRuns = 3;

    /// <summary>Silence placed between clips when they are joined into one longer clip.</summary>
    private const double JoinGapSeconds = 0.5;

    private const long Megabyte = 1024 * 1024;

    public static int Run(IReadOnlyList<string> args)
    {
        Console.WriteLine("== model bench ==");

        if (args.Count < 2)
        {
            Console.WriteLine("  usage: bench <model-dir> <clip.wav>...");
            return 1;
        }

        var directory = args[0];
        Console.WriteLine($"  model: {directory} ({ParakeetTranscriber.VariantOf(directory)?.Name ?? "unrecognised"})");
        Console.WriteLine($"  machine: {Environment.ProcessorCount} logical processors, {Environment.OSVersion}");

        var clips = args.Skip(1)
            .Select(path => (Name: Path.GetFileNameWithoutExtension(path), Samples: Wav.ReadMono16k(path)))
            .ToList();

        var gap = new float[(int)(JoinGapSeconds * AudioChunk.SampleRate)];
        var joined = clips.SelectMany(c => c.Samples.Concat(gap)).ToArray();
        clips.Add(("all-joined", joined));

        using var process = Process.GetCurrentProcess();
        var transcriber = new ParakeetTranscriber(directory);

        var load = Stopwatch.StartNew();
        var loaded = transcriber.LoadAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();
        load.Stop();
        process.Refresh();

        Console.WriteLine(Line($"  load: {load.ElapsedMilliseconds} ms, working set after load {process.WorkingSet64 / Megabyte} MB"));

        if (!loaded)
        {
            Console.WriteLine("  [FAIL] model loads");
            return 1;
        }

        var failures = 0;

        foreach (var (name, samples) in clips)
        {
            var seconds = (double)samples.Length / AudioChunk.SampleRate;

            // Warm-up, untimed: the first decode pays for allocator growth and lazy native setup.
            var text = transcriber.TranscribeAsync(samples, [], CancellationToken.None).AsTask().GetAwaiter().GetResult();

            var timings = new List<double>(TimedRuns);
            for (var run = 0; run < TimedRuns; run++)
            {
                var clock = Stopwatch.StartNew();
                transcriber.TranscribeAsync(samples, [], CancellationToken.None).AsTask().GetAwaiter().GetResult();
                timings.Add(clock.Elapsed.TotalMilliseconds);
            }

            timings.Sort();
            var best = timings[0];
            var median = timings[timings.Count / 2];

            Console.WriteLine(Line(
                $"  {name,-10} {seconds,6:0.00}s audio  best {best,6:0} ms ({seconds * 1000 / best,4:0.0}x)  median {median,6:0} ms ({seconds * 1000 / median,4:0.0}x)"));
            Console.WriteLine($"             \"{text}\"");

            if (string.IsNullOrWhiteSpace(text)) failures++;
        }

        process.Refresh();
        Console.WriteLine(Line($"  working set at end {process.WorkingSet64 / Megabyte} MB, peak {process.PeakWorkingSet64 / Megabyte} MB"));
        Console.WriteLine($"  [{(failures == 0 ? "ok" : "FAIL")}] every clip produced text");

        transcriber.DisposeAsync().AsTask().GetAwaiter().GetResult();
        return failures;
    }

    private static string Line(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
}

/// <summary>Just enough WAV reading for test clips: PCM 16-bit or float 32-bit, any channel count.</summary>
internal static class Wav
{
    /// <summary>Reads <paramref name="path"/>, mixes it to mono and resamples it to 16 kHz.</summary>
    public static float[] ReadMono16k(string path)
    {
        using var reader = new BinaryReader(File.OpenRead(path));

        if (new string(reader.ReadChars(4)) != "RIFF") throw new InvalidDataException($"{path}: not RIFF");
        reader.ReadInt32();
        if (new string(reader.ReadChars(4)) != "WAVE") throw new InvalidDataException($"{path}: not WAVE");

        int format = 0, channels = 0, rate = 0, bits = 0;

        while (reader.BaseStream.Position < reader.BaseStream.Length)
        {
            var id = new string(reader.ReadChars(4));
            var size = reader.ReadInt32();

            if (id == "fmt ")
            {
                format = reader.ReadInt16();
                channels = reader.ReadInt16();
                rate = reader.ReadInt32();
                reader.ReadInt32();
                reader.ReadInt16();
                bits = reader.ReadInt16();
                reader.BaseStream.Seek(size - 16, SeekOrigin.Current);
            }
            else if (id == "data")
            {
                var frames = size / (bits / 8) / channels;
                var mono = new float[frames];

                for (var i = 0; i < frames; i++)
                {
                    double sum = 0;
                    for (var c = 0; c < channels; c++)
                    {
                        sum += (format, bits) switch
                        {
                            (1, 16) => reader.ReadInt16() / 32768.0,
                            (3, 32) => reader.ReadSingle(),
                            _ => throw new InvalidDataException($"{path}: format {format}/{bits}-bit not supported"),
                        };
                    }

                    mono[i] = (float)(sum / channels);
                }

                return Resample(mono, rate, AudioChunk.SampleRate);
            }
            else
            {
                reader.BaseStream.Seek(size + (size & 1), SeekOrigin.Current);
            }
        }

        throw new InvalidDataException($"{path}: no data chunk");
    }

    /// <summary>Windowed-sinc resampling, low-passed below the target Nyquist.</summary>
    /// <remarks>
    /// Not linear interpolation: going from 22 or 24 kHz down to 16 kHz, linear interpolation
    /// folds the 8–12 kHz band back into the speech band, and a measurement of model accuracy
    /// should not be measuring the resampler.
    /// </remarks>
    private static float[] Resample(float[] input, int from, int to)
    {
        if (from == to) return input;

        const int Taps = 24;
        var ratio = (double)to / from;
        var cutoff = Math.Min(1.0, ratio) * 0.95;
        var radius = Taps / cutoff;
        var output = new float[(int)(input.Length * ratio)];

        for (var n = 0; n < output.Length; n++)
        {
            var center = n / ratio;
            var first = Math.Max(0, (int)Math.Ceiling(center - radius));
            var last = Math.Min(input.Length - 1, (int)Math.Floor(center + radius));

            double sum = 0, weights = 0;
            for (var k = first; k <= last; k++)
            {
                var x = k - center;
                var sinc = Math.Abs(x) < 1e-9 ? 1.0 : Math.Sin(Math.PI * cutoff * x) / (Math.PI * cutoff * x);
                var window = 0.5 + (0.5 * Math.Cos(Math.PI * x / radius));
                sum += input[k] * sinc * window;
                weights += sinc * window;
            }

            output[n] = weights == 0 ? 0 : (float)(sum / weights);
        }

        return output;
    }
}
