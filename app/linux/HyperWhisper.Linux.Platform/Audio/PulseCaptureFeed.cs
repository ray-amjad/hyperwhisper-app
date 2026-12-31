using System.Collections.Concurrent;
using HyperWhisper.Platform.Abstractions;

namespace HyperWhisper.Linux.Platform.Audio;

/// <summary>
/// Opens one record stream and reads it on a thread of its own. libpulse can block in an open or a read
/// for as long as the sound server is silent, and the recorder must still be able to stop, or to change
/// to another microphone. The session is freed on the reading thread, never under a read.
/// </summary>
internal sealed class PulseCaptureFeed
{
    /// <summary>A fragment of audio, or the reason there are no more. Neither is a normal end.</summary>
    internal readonly record struct Item(byte[]? Audio, PlatformError? Error);

    private readonly BlockingCollection<Item> _items = new();
    private readonly Func<PlatformResult<IPulseAudioRecordSession>> _open;
    private readonly int _fragmentBytes;
    private readonly Thread _reader;
    private volatile bool _closed;

    public PulseCaptureFeed(Func<PlatformResult<IPulseAudioRecordSession>> open, int fragmentBytes)
    {
        _open = open;
        _fragmentBytes = fragmentBytes;
        _reader = new Thread(Read) { IsBackground = true, Name = "HyperWhisper capture" };
        _reader.Start();
    }

    public bool TryTake(TimeSpan timeout, out Item item) => _items.TryTake(out item, timeout);

    /// <summary>Ends the reading. A read that hangs past <paramref name="wait"/> frees its session when it returns.</summary>
    public void Close(TimeSpan wait)
    {
        _closed = true;
        _reader.Join(wait);
    }

    private void Read()
    {
        IPulseAudioRecordSession? session = null;
        var last = default(Item);
        try
        {
            var opened = _open();
            if (opened.IsFailure)
            {
                last = new(null, opened.Error);
                return;
            }
            session = opened.Value!;
            while (!_closed)
            {
                var buffer = new byte[_fragmentBytes];
                var read = session.Read(buffer);
                if (read.IsFailure)
                {
                    last = new(null, read.Error);
                    return;
                }
                if (read.Value <= 0) return;
                _items.Add(new(read.Value == buffer.Length ? buffer : buffer[..read.Value], null));
            }
        }
        catch (Exception)
        {
            last = new(null, new PlatformError("audio_capture_failed", "PulseAudio capture stopped unexpectedly."));
        }
        finally
        {
            try { session?.Dispose(); } catch { }
            _items.Add(last);
        }
    }
}
