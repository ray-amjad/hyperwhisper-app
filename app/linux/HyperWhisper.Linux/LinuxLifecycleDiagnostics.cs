using HyperWhisper.Diagnostics;

namespace HyperWhisper.Linux;

internal sealed class LinuxLifecycleDiagnostics
{
    private readonly Func<bool> _enabled;
    private readonly Func<DiagnosticEvent, CancellationToken, Task<DiagnosticWriteResult>> _write;

    private readonly DiagnosticTextLog? _text;

    internal LinuxLifecycleDiagnostics(PrivacySafeRotatingLogger logger, Func<bool> enabled, DiagnosticTextLog text)
        : this(enabled, logger.WriteAsync, text) { }

    internal LinuxLifecycleDiagnostics(
        Func<bool> enabled,
        Func<DiagnosticEvent, CancellationToken, Task<DiagnosticWriteResult>> write,
        DiagnosticTextLog? text = null)
    {
        _enabled = enabled ?? throw new ArgumentNullException(nameof(enabled));
        _write = write ?? throw new ArgumentNullException(nameof(write));
        _text = text;
    }

    /// <summary>A line in the readable log on this computer, which the error-reports switch does not cover.</summary>
    internal void Note(DiagnosticSeverity severity, string area, string message) => _text?.Write(severity, area, message);

    internal async Task ReportAsync(DiagnosticComponent component, DiagnosticOutcome outcome)
    {
        var severity = outcome switch
        {
            DiagnosticOutcome.Failed => DiagnosticSeverity.Error,
            DiagnosticOutcome.Degraded or DiagnosticOutcome.Unavailable or DiagnosticOutcome.Unverified => DiagnosticSeverity.Warning,
            _ => DiagnosticSeverity.Information,
        };
        Note(severity, component.ToString(), outcome.ToString());
        if (!_enabled()) return;
        try
        {
            _ = await _write(new DiagnosticEvent(DateTimeOffset.UtcNow, severity, component, outcome),
                CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // Diagnostics are best-effort and must never affect transcription.
        }
    }
}
