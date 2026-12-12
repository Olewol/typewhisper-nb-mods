using System.Buffers.Binary;

namespace TypeWhisper.Plugin.PianissimoLocal;

/// <summary>WAV decoding and quiet-point chunking for long recordings (same cut rule as Klang's transcribe_long).</summary>
internal static class PianissimoAudio
{
    internal const int SampleRate = 16000;
    private const int MaxChunkSeconds = 30;
    private const int SearchSeconds = 7;

    internal static float[] DecodeWav(byte[] wav)
    {
        var data = wav.AsSpan();
        if (data.Length < 12 || !data[..4].SequenceEqual("RIFF"u8) || !data.Slice(8, 4).SequenceEqual("WAVE"u8))
        {
            throw new ArgumentException("Expected a mono 16 kHz WAV file.", nameof(wav));
        }

        int? format = null;
        int? channels = null;
        int? rate = null;
        int? bits = null;
        float[]? samples = null;
        var position = 12;
        while (position + 8 <= data.Length)
        {
            var id = data.Slice(position, 4);
            var size = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(position + 4, 4));
            if (size < 0 || size > data.Length - position - 8)
            {
                throw new ArgumentException("Truncated WAV chunk.", nameof(wav));
            }

            var chunk = data.Slice(position + 8, size);
            if (id.SequenceEqual("fmt "u8) && size >= 16)
            {
                format = BinaryPrimitives.ReadInt16LittleEndian(chunk);
                channels = BinaryPrimitives.ReadInt16LittleEndian(chunk[2..]);
                rate = BinaryPrimitives.ReadInt32LittleEndian(chunk[4..]);
                bits = BinaryPrimitives.ReadInt16LittleEndian(chunk[14..]);
            }
            else if (id.SequenceEqual("data"u8))
            {
                if (channels != 1 || rate != SampleRate)
                {
                    throw new ArgumentException("Expected mono audio sampled at 16 kHz.", nameof(wav));
                }

                if (format == 1 && bits == 16)
                {
                    if (size % 2 != 0)
                    {
                        throw new ArgumentException("Invalid WAV sample data.", nameof(wav));
                    }

                    samples = new float[size / 2];
                    for (var i = 0; i < samples.Length; i++)
                    {
                        samples[i] = BinaryPrimitives.ReadInt16LittleEndian(chunk[(2 * i)..]) / 32768f;
                    }
                }
                else if (format == 3 && bits == 32)
                {
                    if (size % 4 != 0)
                    {
                        throw new ArgumentException("Invalid WAV sample data.", nameof(wav));
                    }

                    samples = new float[size / 4];
                    for (var i = 0; i < samples.Length; i++)
                    {
                        samples[i] = BinaryPrimitives.ReadSingleLittleEndian(chunk[(4 * i)..]);
                    }
                }
                else
                {
                    throw new ArgumentException("Expected 16-bit PCM or 32-bit float WAV audio.", nameof(wav));
                }
            }

            position = checked(position + 8 + size + (size % 2));
        }

        return samples ?? throw new ArgumentException("Missing WAV data chunk.", nameof(wav));
    }

    /// <summary>
    /// Sample ranges covering the audio, each at most 30 seconds and ending at the quietest
    /// 300 ms window in the last 7 seconds before the limit (mean-square energy over 50 ms frames).
    /// </summary>
    internal static List<(int Start, int Length)> QuietCuts(ReadOnlySpan<float> samples)
    {
        var cuts = new List<(int, int)>();
        var total = samples.Length;
        var limit = MaxChunkSeconds * SampleRate;
        if (total <= limit)
        {
            cuts.Add((0, total));
            return cuts;
        }

        var frame = SampleRate / 20;
        var frames = total / frame;
        var energy = new float[frames];
        for (var f = 0; f < frames; f++)
        {
            var sum = 0.0;
            for (var i = f * frame; i < (f + 1) * frame; i++)
            {
                var value = samples[i];
                sum += (double)value * value;
            }

            energy[f] = (float)(sum / frame);
        }

        var smooth = new float[frames];
        for (var f = 0; f < frames; f++)
        {
            var sum = 0f;
            var count = 0;
            for (var k = -2; k <= 3; k++)
            {
                var index = f + k;
                if (index >= 0 && index < frames)
                {
                    sum += energy[index];
                    count++;
                }
            }

            smooth[f] = count == 0 ? 0 : sum / count;
        }

        var start = 0;
        while (total - start > limit)
        {
            var lo = (start + limit - SearchSeconds * SampleRate) / frame;
            var hi = (start + limit) / frame;
            var quietest = lo;
            for (var f = lo + 1; f < hi; f++)
            {
                if (smooth[f] < smooth[quietest])
                {
                    quietest = f;
                }
            }

            var cut = quietest * frame + frame / 2;
            cuts.Add((start, cut - start));
            start = cut;
        }

        cuts.Add((start, total - start));
        return cuts;
    }
}
