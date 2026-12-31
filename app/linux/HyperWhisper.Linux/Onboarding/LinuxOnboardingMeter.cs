using System.ComponentModel;
using HyperWhisper.PortableApplication.ViewModels;

namespace HyperWhisper.Linux;

/// <summary>
/// The live level of the microphone step. It is the microphone test of Settings, Sound, kept running
/// for as long as the step shows: that test ends itself after ten seconds, and this starts it again.
/// </summary>
internal sealed class LinuxOnboardingMeter
{
    private readonly Func<bool> _mayListen;
    private readonly Action<Action> _post;
    private bool _active;

    /// <param name="mayListen">False while a recording holds the microphone or nobody can see the window.</param>
    /// <param name="post">Runs an action later on the UI thread. The test reports its end from inside
    /// its own stop, and why it ended comes after that, so a restart must wait for both.</param>
    public LinuxOnboardingMeter(MicrophoneLevelTestViewModel test, Func<bool> mayListen, Action<Action> post)
    {
        Test = test;
        _mayListen = mayListen;
        _post = post;
        test.PropertyChanged += OnTestChanged;
    }

    /// <summary>The step binds the level and the error of this.</summary>
    public MicrophoneLevelTestViewModel Test { get; }

    public void SetActive(bool active)
    {
        if (_active == active) return;
        _active = active;
        if (active) Listen(); else Test.Stop();
    }

    /// <summary>Starts again after a device change, a recording, or the window coming back.</summary>
    public void Listen()
    {
        if (_active && !Test.IsTesting && _mayListen()) Test.Start();
    }

    private void OnTestChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(MicrophoneLevelTestViewModel.IsTesting) || Test.IsTesting || !_active) return;
        // A microphone that could not be read stays off with its message; opening it again at once
        // would only fail again.
        _post(() => { if (!Test.HasError) Listen(); });
    }
}
