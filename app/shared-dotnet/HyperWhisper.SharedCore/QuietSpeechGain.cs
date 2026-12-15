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
        if (!TryFindSamples(bytes, out var isFloat, out var start, out var length)) return null;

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

    private static bool TryFindSamples(byte[] bytes, out bool isFloat, out int start, out int length)
    {
        isFloat = false;
        start = length = 0;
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
