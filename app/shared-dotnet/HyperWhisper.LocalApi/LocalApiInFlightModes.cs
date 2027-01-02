using System.Collections.Concurrent;
using HyperWhisper.Data.Entities;

namespace HyperWhisper.LocalApi;

/// <summary>
/// The modes of the Local API requests running a model right now. The Model Library reads it
/// before a delete, because a request's mode can name a model no saved mode uses. The macOS
/// counterpart is <c>LocalAPITransientMode.inFlightModes</c>.
/// </summary>
public sealed class LocalApiInFlightModes
{
    private readonly ConcurrentDictionary<Registration, Mode> _modes = new();

    public IReadOnlyList<Mode> Current => [.. _modes.Values];

    /// <summary>
    /// Registers a request until the result is disposed. A null mode (no mode is saved) runs the
    /// local default model, which is what an empty local mode resolves to.
    /// </summary>
    public IDisposable Begin(Mode? mode)
    {
        var registration = new Registration(this);
        _modes[registration] = mode ?? new Mode { ProviderType = "local" };
        return registration;
    }

    private sealed class Registration(LocalApiInFlightModes owner) : IDisposable
    {
        public void Dispose() => owner._modes.TryRemove(this, out _);
    }
}
