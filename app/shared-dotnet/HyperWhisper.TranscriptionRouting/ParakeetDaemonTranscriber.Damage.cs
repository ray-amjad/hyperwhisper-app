using System.Text;

namespace HyperWhisper.TranscriptionRouting;

/// <summary>Tells a damaged model from a daemon that could not start for another reason.</summary>
public sealed partial class ParakeetDaemonTranscriber
{
    /// <summary>
    /// What sherpa-onnx and ONNX Runtime write about a model file they cannot read, as in the
    /// Windows head (ParakeetTranscriptionService.StartFailure, #1598).
    /// </summary>
    private static readonly string[] ModelFaultMarkers =
    [
        "does not exist", "Protobuf parsing failed", "INVALID_PROTOBUF", "INVALID_GRAPH",
        "No graph was found in the protobuf", "Load model from",
    ];

    /// <summary>
    /// True when a line names both the model's folder and a fault in a file. A missing library, too
    /// little memory or a bad argument names no model file, and a new download would not help.
    /// </summary>
    internal static bool IsModelFault(IEnumerable<string> stderrLines, string modelDirectory) =>
        stderrLines.Any(line => line.Contains(modelDirectory, StringComparison.Ordinal)
            && ModelFaultMarkers.Any(marker => line.Contains(marker, StringComparison.OrdinalIgnoreCase)));

    /// <summary>Keeps the daemon's stderr flowing and remembers its last lines, in memory only.</summary>
    private sealed class StderrTail
    {
        private const int Kept = 100;
        private readonly Queue<string> _lines = new();

        public IReadOnlyList<string> Lines { get { lock (_lines) return _lines.ToArray(); } }

        public async Task ReadAsync(Stream stream)
        {
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
            while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
                lock (_lines)
                {
                    _lines.Enqueue(line);
                    if (_lines.Count > Kept) _lines.Dequeue();
                }
        }
    }
}
