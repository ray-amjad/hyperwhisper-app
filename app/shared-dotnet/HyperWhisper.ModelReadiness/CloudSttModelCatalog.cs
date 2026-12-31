using HyperWhisper.SharedCore;
using uniffi.hyperwhisper_core;

namespace HyperWhisper.ModelReadiness;

/// <summary>
/// The bring-your-own-key transcription models a vendor offers, as a stored id and the label to
/// draw beside it.
///
/// Windows fills its CloudModelCombo from CloudTranscriptionModels, a hand-maintained Windows
/// class, and draws model.DisplayName while keeping model.Id in the Tag
/// (ModeEditorWindow.xaml.cs:453-502). The shared view model has no access to that class and must
/// not grow a copy of it, so this reads the same cloud STT catalog the model library reads.
/// </summary>
public static class CloudSttModelCatalog
{
    /// <summary>A model id with its display name.</summary>
    public readonly record struct Entry(string Value, string Label);

    private static IReadOnlyDictionary<string, IReadOnlyList<Entry>>? _byProvider;
    private static IReadOnlyDictionary<string, string>? _labels;

    /// <summary>
    /// Every pre-recorded model the given BYOK vendor offers, in catalog order. Live-only
    /// (WebSocket) ids are left out; see <see cref="ByProvider"/>.
    /// </summary>
    public static IReadOnlyList<Entry> ForProvider(string sttProvider)
        => ByProvider().TryGetValue(sttProvider, out var entries) ? entries : [];

    /// <summary>
    /// A model id to its display name, across every vendor. First vendor wins a tie.
    ///
    /// A retired id the catalog no longer lists (Grok <c>grok-voice-transcribe-1.0</c>, #1908) is
    /// named by its successor, the model the editor shows and the request sends, through the one
    /// alias table in the core (<see cref="SharedCoreBridge.ResolveCloudSttModelAlias"/>).
    /// <paramref name="providerIdentifier"/> is the mode's stored <c>cloudProvider</c>; null lets
    /// the core chain every table. An id that is neither listed nor aliased comes back unchanged.
    /// </summary>
    public static string Label(string modelId, string? providerIdentifier = null)
    {
        var labels = Labels();
        if (labels.TryGetValue(modelId, out var label)) return label;
        string resolved;
        try
        {
            resolved = SharedCoreBridge.ResolveCloudSttModelAlias(modelId, providerIdentifier);
        }
        catch (Exception)
        {
            // A core fault draws the stored id rather than taking the caller down.
            return modelId;
        }
        return labels.TryGetValue(resolved, out var aliased) ? aliased : modelId;
    }

    private static IReadOnlyDictionary<string, IReadOnlyList<Entry>> ByProvider()
    {
        if (_byProvider is not null) return _byProvider;
        var byProvider = new Dictionary<string, IReadOnlyList<Entry>>(StringComparer.OrdinalIgnoreCase);
        var labels = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            foreach (var provider in HyperwhisperCoreMethods.CloudSttEntries())
            {
                var sttProvider = provider.@sttProvider;
                if (string.IsNullOrWhiteSpace(sttProvider)) continue;
                // Only a vendor a user can actually point their own key at belongs here; the
                // HyperWhisper Cloud tier is chosen on a different control.
                if (provider.@access is null || !provider.@access.@byokEligible) continue;
                var entries = new List<Entry>();
                foreach (var model in provider.@models)
                {
                    var modelId = model.@id;
                    if (string.IsNullOrEmpty(modelId)) continue;
                    var label = string.IsNullOrWhiteSpace(model.@displayName) ? modelId : model.@displayName;
                    // The label stays known, so a mode that already stores a live-only id still
                    // draws its name, but the id is not offered: this picker feeds the
                    // pre-recorded dictation route, and a live-only model
                    // (shared-conformance/live-only-models.json: gpt-live-transcribe,
                    // gemini-3.5-transcribe-live) fails every request there. macOS and Windows
                    // filter it the same way (SharedCoreBridge.CloudSttVendorGroups, Windows
                    // CloudSttCatalog.IsLiveOnlyModel).
                    labels.TryAdd(modelId, label);
                    if (SharedCoreBridge.IsLiveOnlyCloudSttModel(modelId)) continue;
                    entries.Add(new Entry(modelId, label));
                }
                if (entries.Count > 0) byProvider[sttProvider] = entries;
            }
        }
        catch (Exception)
        {
            // A catalog fault leaves the pickers empty rather than taking the editor down.
        }
        _labels = labels;
        return _byProvider = byProvider;
    }

    private static IReadOnlyDictionary<string, string> Labels()
    {
        ByProvider();
        return _labels ?? new Dictionary<string, string>(StringComparer.Ordinal);
    }
}
