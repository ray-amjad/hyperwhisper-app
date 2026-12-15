using System.Buffers.Binary;

namespace HyperWhisper.SharedCore;

/// <summary>
/// Raises a very quiet recording to speech level before an on-device engine
/// reads it (issue #3199). The Parakeet daemon's Silero VAD (threshold 0.5)
/// triggers late or not at all on speech peaking far below full scale, and
/// Qwen3 then drops every segment under its RMS floor (1e-3) as silence. On the
/// PC (RTX 4060, 1.16.0 daemon) 20 FLEURS English clips peaking at -28 to -50
/// dBFS scored Parakeet v3 19.7-20.3% WER and Qwen3 50.5% with 8 "no speech",
/// on CPU and DirectML alike; the same clips raised to -1 dBFS scored 5.8% and
/// 6.5% with none. Audio that already peaks above <see cref="QuietPeak"/> and
/// digital silence are left alone.
///
/// Only a file that holds voiced (pitched) sound is raised. Both models invent
/// words on breath at speech level ("Yeah.", "A system."), and raising a quiet
/// breath-only recording put it there: generated breath bursts at -30 to -70 dBFS
/// peak came back empty as they were and as words once raised, at every target
/// from -1 to -26 dBFS. Hiss, room tone, fan hum, key clicks and thumps stayed
/// empty either way. Speech is voiced whatever its level (the 15 quiet FLEURS
/// clips held 2.3 s or more of voiced frames, breath and hiss under 0.4 s), so a
/// file with less than <see cref="MinVoicedSeconds"/> is sent as it is.
/// </summary>
public static class QuietSpeechGain
{
    /// <summary>-1 dBFS: where a raised copy peaks.</summary>
    public const float TargetPeak = 0.891f;

    /// <summary>-20 dBFS: a file whose peak reaches this is loud enough and is never touched.</summary>
    public const float QuietPeak = 0.1f;

    /// <summary>-80 dBFS: zeros and dither. A muted mic is never raised.</summary>
    public const float SilencePeak = 1e-4f;

    /// <summary>60 dB: the most a file is raised.</summary>
    public const float MaxGain = 1000f;

    /// <summary>A quiet file is raised only when it holds this much voiced sound.</summary>
    public const double MinVoicedSeconds = 0.5;

    /// <summary>The gain for a file that peaks at <paramref name="peak"/> (full scale 1.0); 1 means leave it.</summary>
    public static float GainFor(float peak)
    {
        if (!(peak >= SilencePeak) || peak >= QuietPeak) return 1f;
        return Math.Min(MaxGain, TargetPeak / peak);
    }

    /// <summary>
    /// Writes a raised copy of <paramref name="wavPath"/> into <paramref name="directory"/>
    /// and returns its path, or returns null when the file needs no gain or is not
    /// a WAV this reads (16-bit PCM or 32-bit float, plain or WAVE_FORMAT_EXTENSIBLE,
    /// any rate and channel count). Everything but the sample values is copied as is.
    /// </summary>
    public static string? WriteRaisedCopy(string wavPath, string directory)
    {
        var bytes = File.ReadAllBytes(wavPath);
        if (!TryFindSamples(bytes, out var isFloat, out var start, out var length, out var channels, out var sampleRate)) return null;

        float peak = 0;
        if (isFloat)
        {
            for (var i = start; i + 4 <= start + length; i += 4)
            {
                var value = Math.Abs(BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(i)));
                if (float.IsFinite(value) && value > peak) peak = value;
            }
        }
        else
        {
            for (var i = start; i + 2 <= start + length; i += 2)
            {
                peak = Math.Max(peak, Math.Abs(BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(i)) / 32768f));
            }
        }

        var gain = GainFor(peak);
        if (gain == 1f) return null;
        if (!HasVoicedSound(bytes, isFloat, start, length, channels, sampleRate)) return null;

        if (isFloat)
        {
            for (var i = start; i + 4 <= start + length; i += 4)
            {
                var value = BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(i));
                var raised = float.IsFinite(value) ? Math.Clamp(value * gain, -1f, 1f) : 0f;
                BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(i), raised);
            }
        }
        else
        {
            for (var i = start; i + 2 <= start + length; i += 2)
            {
                var value = BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(i)) * gain;
                BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(i), (short)Math.Clamp(Math.Round(value), short.MinValue, short.MaxValue));
            }
        }

        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"hw-quiet-gain-{Guid.NewGuid():N}.wav");
        File.WriteAllBytes(path, bytes);
        return path;
    }

    /// <summary>
    /// Whether <paramref name="samples"/> (mono) hold at least <see cref="MinVoicedSeconds"/>
    /// of voiced sound. See <see cref="HasVoicedSound(int, int, Func{int, float})"/>.
    /// </summary>
    public static bool HasVoicedSound(float[] samples, int sampleRate) =>
        HasVoicedSound(samples.Length, sampleRate, i => samples[i]);

    /// <summary>
    /// Whether a mono signal of <paramref name="length"/> samples, read one at a time
    /// through <paramref name="sampleAt"/>, holds at least <see cref="MinVoicedSeconds"/> of
    /// voiced sound: 30 ms frames every 10 ms whose autocorrelation, once it has dipped
    /// below zero, peaks over 0.6 at a pitch of 70-400 Hz. Level does not matter. Above
    /// 16 kHz the signal is averaged down by a whole factor first. Memory is a few
    /// numbers per 10 ms, never a copy of the audio, and only the 1,000 loudest frames
    /// (10 s) get the pitch test, so a long recording costs little more than a short one.
    /// </summary>
    public static bool HasVoicedSound(int length, int sampleRate, Func<int, float> sampleAt)
    {
        if (sampleRate <= 0 || length <= 0) return false;
        var factor = Math.Max(1, sampleRate / 16_000);
        var rate = sampleRate / factor;
        var count = length / factor;
        float At(int i)
        {
            if (factor == 1) return sampleAt(i);
            float sum = 0;
            for (var k = 0; k < factor; k++) sum += sampleAt(i * factor + k);
            return sum / factor;
        }

        var hop = rate / 100;
        var frame = 3 * hop;
        var minLag = rate / 400;
        var maxLag = rate / 70;
        if (hop <= 0 || count < frame || maxLag >= frame) return false;

        // Sum and sum of squares per 10 ms block; a frame is three blocks.
        var blocks = count / hop;
        var blockSum = new double[blocks];
        var blockSquares = new double[blocks];
        for (var blk = 0; blk < blocks; blk++)
        {
            double sum = 0, squares = 0;
            for (var i = blk * hop; i < (blk + 1) * hop; i++)
            {
                double v = At(i);
                sum += v;
                squares += v * v;
            }
            blockSum[blk] = sum;
            blockSquares[blk] = squares;
        }
        var frames = blocks - 2;
        var energy = new double[frames];
        var index = new int[frames];
        for (var f = 0; f < frames; f++)
        {
            var sum = blockSum[f] + blockSum[f + 1] + blockSum[f + 2];
            var squares = blockSquares[f] + blockSquares[f + 1] + blockSquares[f + 2];
            // Negated so Sort puts the loudest first; a rounding sliver below zero is silence.
            energy[f] = -Math.Max(0, squares - sum * sum / frame);
            index[f] = f;
        }
        Array.Sort(energy, index);

        var needed = (int)Math.Ceiling(MinVoicedSeconds / 0.01);
        var voiced = 0;
        var x = new double[frame];
        var prefix = new double[frame + 1];
        for (var n = 0; n < Math.Min(frames, 1_000); n++)
        {
            if (energy[n] >= 0) break; // the rest are silent
            var at = index[n] * hop;
            double mean = 0;
            for (var i = 0; i < frame; i++) mean += x[i] = At(at + i);
            mean /= frame;
            for (var i = 0; i < frame; i++)
            {
                x[i] -= mean;
                prefix[i + 1] = prefix[i] + x[i] * x[i];
            }

            var dipped = false;
            double best = 0;
            for (var lag = 1; lag <= maxLag; lag++)
            {
                double dot = 0;
                for (var i = 0; i + lag < frame; i++) dot += x[i] * x[i + lag];
                var norm = Math.Sqrt(prefix[frame - lag] * (prefix[frame] - prefix[lag]));
                var r = norm > 0 ? dot / norm : 0;
                if (r < 0) dipped = true;
                if (dipped && lag >= minLag && r > best) best = r;
            }
            if (best > 0.6 && ++voiced >= needed) return true;
        }
        return false;
    }

    /// <summary>Every channel averaged, as the daemon hears the file (main.cpp, #1541).</summary>
    private static bool HasVoicedSound(byte[] bytes, bool isFloat, int start, int length, int channels, int sampleRate)
    {
        var width = isFloat ? 4 : 2;
        channels = Math.Max(1, channels);
        var stride = width * channels;
        float At(int i)
        {
            float sum = 0;
            for (var c = 0; c < channels; c++)
            {
                var span = bytes.AsSpan(start + i * stride + c * width);
                var value = isFloat ? BinaryPrimitives.ReadSingleLittleEndian(span) : BinaryPrimitives.ReadInt16LittleEndian(span) / 32768f;
                sum += float.IsFinite(value) ? value : 0f;
            }
            return sum / channels;
        }
        return HasVoicedSound(length / stride, sampleRate, At);
    }

    private static bool TryFindSamples(byte[] bytes, out bool isFloat, out int start, out int length, out int channels, out int sampleRate)
    {
        isFloat = false;
        start = length = channels = sampleRate = 0;
        if (bytes.Length < 12
            || !bytes.AsSpan(0, 4).SequenceEqual("RIFF"u8)
            || !bytes.AsSpan(8, 4).SequenceEqual("WAVE"u8))
        {
            return false;
        }

        int? bits = null;
        var offset = 12;
        while (offset + 8 <= bytes.Length)
        {
            var id = bytes.AsSpan(offset, 4);
            var size = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset + 4));
            var body = offset + 8;
            if (id.SequenceEqual("fmt "u8) && size >= 16 && body + 16 <= bytes.Length)
            {
                var tag = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(body));
                channels = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(body + 2));
                sampleRate = (int)Math.Min(int.MaxValue, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(body + 4)));
                bits = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(body + 14));
                if (tag == 0xFFFE && size >= 40 && body + 26 <= bytes.Length)
                {
                    // WAVE_FORMAT_EXTENSIBLE: the real tag is the sub-format GUID's first two bytes.
                    tag = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(body + 24));
                }
                if (!((tag == 1 && bits == 16) || (tag == 3 && bits == 32))) return false;
                isFloat = tag == 3;
            }
            else if (id.SequenceEqual("data"u8))
            {
                if (bits is null) return false;
                start = body;
                length = (int)Math.Min(size, (uint)(bytes.Length - body));
                return length > 0;
            }
            offset = body + (int)Math.Min(size + (size & 1), (uint)bytes.Length);
        }
        return false;
    }
}
