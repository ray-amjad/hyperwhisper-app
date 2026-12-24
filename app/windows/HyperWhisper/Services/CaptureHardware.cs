using System.Runtime.InteropServices;
using HyperWhisper.Models;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace HyperWhisper.Services;

/// <summary>
/// What <see cref="AudioRecorderService"/> needs from Windows audio. The app uses
/// <see cref="WindowsCaptureHardware"/>; the tests pass a fake, so they can unplug
/// microphones that do not exist.
/// </summary>
internal interface ICaptureHardware
{
    /// <summary>An input came, went or changed state. Debounced; raised on a background thread.</summary>
    event EventHandler? DevicesChanged;

    /// <summary>A capture on the WaveIn device, not started yet.</summary>
    IWaveIn Open(int deviceNumber);

    /// <summary>The WaveIn devices as numbered now: numbers shift on every plug and unplug.</summary>
    Result<List<AudioDeviceService.AudioDevice>> GetDevices();

    /// <summary>The Windows default input's row in <paramref name="devices"/>.</summary>
    AudioDeviceService.AudioDevice? GetDefault(IReadOnlyList<AudioDeviceService.AudioDevice> devices);

    /// <summary>A WaveIn device's name and Core Audio endpoint ID; null for what cannot be read.</summary>
    (string? Name, string? EndpointId) Identify(int deviceNumber);

    /// <summary>True only on positive evidence: a failed read is not a removal.</summary>
    bool IsEndpointGone(string endpointId);

    /// <summary>The endpoint whose volume belongs to a WaveIn device (-1 = system default).</summary>
    string ResolveVolumeEndpoint(int deviceNumber);

    float GetVolume(string endpointId);

    void SetVolume(string endpointId, float volume);
}

internal sealed class WindowsCaptureHardware(AudioDeviceService devices) : ICaptureHardware
{
    // mmddk.h, DRV_RESERVED (0x0800) + 17 and + 18: the documented way from a
    // waveIn device number to its Core Audio endpoint ID. NAudio does not wrap it.
    private const uint DrvQueryFunctionInstanceId = 0x0811;
    private const uint DrvQueryFunctionInstanceIdSize = 0x0812;
    private const int ErrorNotFound = unchecked((int)0x80070490);

    public event EventHandler? DevicesChanged
    {
        add => devices.DevicesChanged += value;
        remove => devices.DevicesChanged -= value;
    }

    // 16 kHz mono 16-bit PCM, as Whisper requires.
    public IWaveIn Open(int deviceNumber) => new WaveInEvent
    {
        DeviceNumber = deviceNumber,
        WaveFormat = new WaveFormat(16000, 16, 1),
        BufferMilliseconds = 100
    };

    public Result<List<AudioDeviceService.AudioDevice>> GetDevices() => devices.GetAvailableDevices();

    public AudioDeviceService.AudioDevice? GetDefault(IReadOnlyList<AudioDeviceService.AudioDevice> connected)
    {
        var endpoint = devices.GetDefaultCaptureEndpoint();
        return MicrophoneSelection.ResolveDefault(connected, endpoint?.FriendlyName, endpoint?.Ordinal ?? -1);
    }

    public (string? Name, string? EndpointId) Identify(int deviceNumber)
    {
        // -1 (WAVE_MAPPER) is not one device, so it has no identity to watch.
        if (deviceNumber < 0)
            return (null, null);

        string? name = null;
        string? endpointId = null;
        try
        {
            name = WaveInEvent.GetCapabilities(deviceNumber).ProductName;
            endpointId = ReadEndpointId(deviceNumber);
        }
        catch (Exception ex)
        {
            LoggingService.Debug($"WindowsCaptureHardware: could not identify device #{deviceNumber}: {ex.Message}");
        }

        return (name, endpointId);
    }

    private static string? ReadEndpointId(int deviceNumber)
    {
        if (waveInMessage(deviceNumber, DrvQueryFunctionInstanceIdSize, out var bytes, IntPtr.Zero) != 0 || bytes <= 2)
            return null;

        var buffer = Marshal.AllocHGlobal(bytes);
        try
        {
            return waveInMessage(deviceNumber, DrvQueryFunctionInstanceId, buffer, bytes) == 0
                ? Marshal.PtrToStringUni(buffer)
                : null;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    public bool IsEndpointGone(string endpointId)
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var device = enumerator.GetDevice(endpointId);
            return device.State != DeviceState.Active;
        }
        catch (Exception ex)
        {
            LoggingService.Debug($"WindowsCaptureHardware: could not read endpoint state: {ex.Message}");
            return ex.HResult == ErrorNotFound;
        }
    }

    public string ResolveVolumeEndpoint(int deviceNumber)
    {
        using var enumerator = new MMDeviceEnumerator();
        using var device = AudioRecorderService.ResolveCaptureDevice(enumerator, deviceNumber);
        return device.ID;
    }

    public float GetVolume(string endpointId)
    {
        using var enumerator = new MMDeviceEnumerator();
        using var device = enumerator.GetDevice(endpointId);
        return device.AudioEndpointVolume.MasterVolumeLevelScalar;
    }

    public void SetVolume(string endpointId, float volume)
    {
        using var enumerator = new MMDeviceEnumerator();
        using var device = enumerator.GetDevice(endpointId);
        device.AudioEndpointVolume.MasterVolumeLevelScalar = volume;
    }

    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern int waveInMessage(nint deviceNumber, uint message, out int size, nint unused);

    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern int waveInMessage(nint deviceNumber, uint message, nint buffer, nint bufferBytes);
}
