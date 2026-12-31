using System.IO;
using Concentus;
using Concentus.Oggfile;
using NAudio.Wave;
using NVorbis;

namespace HyperWhisper.Services;

/// <summary>
/// The samples of an .ogg or .opus file, Vorbis or Opus, as 32-bit float. Media Foundation decodes
/// neither in an unpackaged app. An Ogg file that holds anything else (FLAC, Speex, video)
/// throws <see cref="InvalidDataException"/>, which the user sees as an unreadable file.
/// </summary>
internal sealed class OggWaveStream : WaveStream
{
    /// <summary>Opus always decodes at this rate, whatever was recorded.</summary>
    private const int OpusSampleRate = 48000;

    private const int PageHeaderBytes = 27;

    private readonly ISource _source;
    private readonly WaveFormat _format;
    private float[] _samples = [];
    private long _position;

    public OggWaveStream(string path)
    {
        var file = File.OpenRead(path);
        try
        {
            _source = OpenSource(file);
        }
        catch (Exception ex)
        {
            file.Dispose();
            // A disk that fails keeps its own message.
            if (ex is InvalidDataException or IOException and not EndOfStreamException) throw;
            throw new InvalidDataException("The Ogg file cannot be decoded.", ex);
        }

        _format = WaveFormat.CreateIeeeFloatWaveFormat(_source.SampleRate, _source.Channels);
    }

    public override WaveFormat WaveFormat => _format;

    public override long Length => _source.Frames * _format.BlockAlign;

    public override long Position
    {
        get => _position;
        set
        {
            var frame = Math.Clamp(value, 0, Length) / _format.BlockAlign;
            _source.Seek(frame);
            _position = frame * _format.BlockAlign;
        }
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        var wanted = count / _format.BlockAlign * _format.Channels;
        if (wanted == 0) return 0;
        if (_samples.Length < wanted) _samples = new float[wanted];

        var read = _source.Read(_samples, wanted);
        Buffer.BlockCopy(_samples, 0, buffer, offset, read * sizeof(float));
        _position += read * sizeof(float);
        return read * sizeof(float);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _source.Dispose();
        base.Dispose(disposing);
    }

    /// <summary>The first packet of the first page names the codec.</summary>
    private static ISource OpenSource(FileStream file)
    {
        Span<byte> page = stackalloc byte[PageHeaderBytes + 255 + 19];
        var length = file.ReadAtLeast(page, page.Length, throwOnEndOfStream: false);
        file.Position = 0;
        page = page[..length];
        if (length >= PageHeaderBytes && page.StartsWith("OggS"u8))
        {
            var packet = page[Math.Min(length, PageHeaderBytes + page[PageHeaderBytes - 1])..];
            if (packet.StartsWith("\u0001vorbis"u8)) return new VorbisSource(file);
            // One or two channels; more need several decoders and a channel map.
            if (packet.StartsWith("OpusHead"u8) && packet.Length > 9 && packet[9] is 1 or 2)
                return new OpusSource(file, packet[9]);
        }

        throw new InvalidDataException("The file is not Ogg Vorbis or Ogg Opus.");
    }

    private interface ISource : IDisposable
    {
        int SampleRate { get; }
        int Channels { get; }
        long Frames { get; }

        /// <summary>Fills up to <paramref name="count"/> interleaved samples. 0 is the end.</summary>
        int Read(float[] buffer, int count);

        void Seek(long frame);
    }

    private sealed class VorbisSource(Stream file) : ISource
    {
        private readonly VorbisReader _reader = new(file, closeOnDispose: true);

        public int SampleRate => _reader.SampleRate;
        public int Channels => _reader.Channels;
        public long Frames => _reader.TotalSamples;

        public int Read(float[] buffer, int count) => _reader.ReadSamples(buffer, 0, count);

        public void Seek(long frame) => _reader.SeekTo(frame);

        public void Dispose() => _reader.Dispose();
    }

    private sealed class OpusSource : ISource
    {
        private readonly FileStream _file;
        private readonly IOpusDecoder _decoder;
        private OpusOggReadStream _reader;
        private short[] _packet = [];
        private int _used;

        static OpusSource()
        {
            // The managed decoder only. The app ships no Opus DLL and must not load a stray one.
            OpusCodecFactory.AttemptToUseNativeLibrary = false;
        }

        public OpusSource(FileStream file, int channels)
        {
            _file = file;
            Channels = channels;
            _decoder = OpusCodecFactory.CreateDecoder(OpusSampleRate, channels);
            _reader = new OpusOggReadStream(_decoder, file);
            Frames = (long)(_reader.TotalTime.TotalSeconds * OpusSampleRate);
        }

        public int SampleRate => OpusSampleRate;
        public int Channels { get; }
        public long Frames { get; }

        public int Read(float[] buffer, int count)
        {
            var written = 0;
            while (written < count)
            {
                if (_used == _packet.Length)
                {
                    if (!_reader.HasNextPacket) break;
                    // Null for a packet that is damaged or holds no audio: go on with the next.
                    _packet = _reader.DecodeNextPacket() ?? [];
                    _used = 0;
                    continue;
                }

                var take = Math.Min(count - written, _packet.Length - _used);
                for (var i = 0; i < take; i++) buffer[written + i] = _packet[_used + i] / 32768f;
                written += take;
                _used += take;
            }

            return written;
        }

        public void Seek(long frame)
        {
            // A new reader: the old one stays at its end once it got there.
            _file.Position = 0;
            _decoder.ResetState();
            _reader = new OpusOggReadStream(_decoder, _file);
            if (frame > 0) _reader.SeekTo(TimeSpan.FromSeconds((double)frame / OpusSampleRate));
            _packet = [];
            _used = 0;
        }

        public void Dispose()
        {
            _decoder.Dispose();
            _file.Dispose();
        }
    }
}
