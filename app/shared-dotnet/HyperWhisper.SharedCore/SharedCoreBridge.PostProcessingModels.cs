using uniffi.hyperwhisper_core;

namespace HyperWhisper.SharedCore;

/// <summary>
/// One BYOK post-processing model picker row, as the asking head shows it.
/// <see cref="Provider"/> is the macOS <c>PostProcessingProvider</c> raw value
/// (<c>openai</c>, <c>local_llm</c>, ...). <see cref="Description"/> is empty on Linux.
/// </summary>
public sealed record PostProcessingModelRow(string Provider, string Id, string DisplayName, string Description);

/// <summary>What one line of a streamed (SSE) post-processing reply means.</summary>
public enum LlmStreamLineKind
{
    /// <summary>Skip it: a comment, a blank line, an <c>event:</c> line, or no usable chunk.</summary>
    Ignore,
    /// <summary><c>data: [DONE]</c>: the stream is over.</summary>
    Done,
    /// <summary>A chat-completions chunk; <c>Content</c> or <c>FinishReason</c> (or both) is set.</summary>
    Chunk,
}

/// <summary>
/// One parsed SSE line. Append <see cref="Content"/> before acting on
/// <see cref="FinishReason"/>: one chunk can carry both.
/// </summary>
public readonly record struct LlmStreamLine(LlmStreamLineKind Kind, string? Content, string? FinishReason);

public static partial class SharedCoreBridge
{
    /// <summary>
    /// Every post-processing model picker row <paramref name="head"/> shows, in its picker
    /// order. The rows are the core's (<c>hw_catalog::pp_model_list</c>), read from
    /// <c>shared-conformance/pp-model-list.json</c>; macOS asks the same function.
    /// </summary>
    public static IReadOnlyList<PostProcessingModelRow> PostProcessingModelRows(PostProcessingRedirectHead head) =>
        HyperwhisperCoreMethods.PpModelRows(ToHwPlatform(head))
            .Select(row => new PostProcessingModelRow(row.@provider, row.@id, row.@displayName, row.@description))
            .ToList();

    /// <summary>
    /// The default model of <paramref name="provider"/> (the macOS raw value) on
    /// <paramref name="head"/>: its first row in the shared list. Null when that head shows
    /// no row of the provider.
    /// </summary>
    public static string? PostProcessingDefaultModelId(PostProcessingRedirectHead head, string provider) =>
        HyperwhisperCoreMethods.PpDefaultModelId(ToHwPlatform(head), provider);

    /// <summary>
    /// Parses one line (without its line break) of an OpenAI-compatible chat-completions SSE
    /// stream (<c>hw_net::llm_stream</c>, pinned by <c>shared-conformance/llm-stream-vectors.json</c>).
    /// </summary>
    public static LlmStreamLine ParseLlmStreamLine(string line) =>
        HyperwhisperCoreMethods.LlmParseStreamLine(line) switch
        {
            HwLlmStreamLine.Done => new LlmStreamLine(LlmStreamLineKind.Done, null, null),
            HwLlmStreamLine.Chunk chunk => new LlmStreamLine(LlmStreamLineKind.Chunk, chunk.@content, chunk.@finishReason),
            _ => new LlmStreamLine(LlmStreamLineKind.Ignore, null, null),
        };
}
