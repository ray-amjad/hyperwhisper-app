using System.Collections.ObjectModel;
using System.Security.Cryptography;
using System.Windows.Input;
using HyperWhisper.PortableApplication.Persistence;
using HyperWhisper.Data.Entities;
using HyperWhisper.Platform.Abstractions;
using HyperWhisper.ModelManagement;
using HyperWhisper.ModelReadiness;
using HyperWhisper.SharedCore;

namespace HyperWhisper.PortableApplication.ViewModels;

public sealed partial class ModesViewModel : ViewModelBase
{
    private readonly ModeRepository _repository;
    private readonly PortableSettingsService? _settings;
    private readonly ICredentialStore? _credentials;
    private Mode? _selected;
    public ModesViewModel(
        ModeRepository repository,
        PortableSettingsService? settings = null,
        ICredentialStore? credentials = null,
        ModelReadinessService? readiness = null)
    {
        _repository = repository;
        _settings = settings;
        _credentials = credentials;
        _readiness = readiness;
        SaveCommand = new AsyncCommand(_ => SaveAsync());
        NewCommand = new AsyncCommand(_ =>
        {
            // Deliberately does NOT touch Selected: Windows' create dialog leaves the active
            // mode alone. IsCreating is what makes Save insert instead of overwrite.
            IsCreating = true;
            // With an account, or with no model here, the seed values are Windows' own create-mode defaults (ModeEditorWindow.xaml.cs:
            // 41-58): a new mode opens on HyperWhisper Cloud with auto language and cloud
            // post-processing already on, NOT on a local Whisper model with post-processing off.
            // Linux used to seed the latter, so the create dialog opened on a different segment
            // and a different card state than the same click gives on Windows.
            Name = string.Empty;
            Language = "auto";
            LocalPostProcessingEnabled = false;
            _localLlmModels = null;
            LocalPostProcessingModel = string.Empty;
            UserSystemPrompt = string.Empty;
            ProviderType = "cloud"; LocalEngine = "whisper"; TranscriptionModel = "base";
            CloudProvider = "hyperwhisper"; CloudAccuracyTier = "elevenLabsScribeV2"; CloudDomain = string.Empty;
            GeminiPrompt = string.Empty; CustomVocabulary = string.Empty; EnableScreenOcr = false;
            PostProcessingMode = "cloud"; PostProcessingProvider = "hyperwhispercloud";
            PostProcessingModel = "gpt-5.6-luna"; HyperWhisperCloudModel = "anthropic:claude-haiku-5-5";
            CustomInstructions = string.Empty; Punctuation = true; Capitalization = true;
            ProfanityFilter = false; RemoveTrailingPeriod = false;
            // Seed the spelling variant from the system region, as Windows (ModeEditorWindow.xaml.cs)
            // and macOS do and as the first-install seed already does here, so a brand-new mode opens
            // on the user's own variant instead of a blank combo that sends no spelling instruction.
            EnglishSpelling = PortableModeDefaults.EnglishSpellingForCurrentRegion();
            Preset = "hyper"; UserPromptEnabled = false;
            ClearCustomEndpointEditor();
            RefreshPostProcessingProviders();
            // Without a working account key HyperWhisper Cloud would refuse the new mode, so it runs
            // on this computer as soon as a model is here (macOS ModeEditorDefaults.initialProvider).
            if (Environment is { HasCloudAccount: false } environment
                && environment.InstalledVoiceModels() is [var installed, ..])
            {
                PostProcessingMode = "off";
                ProviderType = "local"; LocalEngine = EngineOf(installed); TranscriptionModel = installed.Id;
            }
            NotifyEditorReveals();
            return Task.CompletedTask;
        });
        DeleteCommand = new AsyncCommand(_ => DeleteAsync());
        PropertyChanged += (_, e) =>
        {
            if (!_loadingEditor && e.PropertyName is { } name && EditorFieldNames.Contains(name))
                ClearStaleSuccessStatus();
            if (!_loadingEditor && e.PropertyName is { } changed && KeyNoticeFieldNames.Contains(changed))
                RefreshKeyNotices();
        };
    }

    // The persisted editor fields — the same set ModeEditorSnapshot carries. A user edit to any of
    // them makes the form dirty.
    private static readonly HashSet<string> EditorFieldNames =
    [
        nameof(Name), nameof(Language), nameof(Preset), nameof(LocalPostProcessingEnabled),
        nameof(LocalPostProcessingModel), nameof(UserSystemPrompt), nameof(UserPromptEnabled),
        nameof(ProviderType), nameof(LocalEngine), nameof(TranscriptionModel), nameof(CloudProvider),
        nameof(CloudAccuracyTier), nameof(CloudDomain), nameof(GeminiPrompt), nameof(CustomVocabulary),
        nameof(EnableScreenOcr), nameof(PostProcessingMode), nameof(PostProcessingProvider),
        nameof(PostProcessingModel), nameof(HyperWhisperCloudModel), nameof(CustomInstructions),
        nameof(Punctuation), nameof(Capitalization), nameof(ProfanityFilter), nameof(RemoveTrailingPeriod),
        nameof(EnglishSpelling), nameof(CustomEndpointName), nameof(CustomEndpointUrl),
        nameof(CustomEndpointModel), nameof(CustomEndpointApiKey),
    ];

    /// <summary>
    /// Issue #632: the editor footer binds <see cref="Status"/>, which is shared with the page and
    /// outlives the dialog. A `Mode saved` left by the previous save read as confirmation of an
    /// edit that is still pending. A success line describes state the form no longer shows once a
    /// field changes, so it goes; an error stays, because it names what the user is fixing.
    /// </summary>
    private void ClearStaleSuccessStatus()
    {
        if (!Status.HasError && !Status.IsBusy && Status.Message.Length > 0) Status.Clear();
    }

    // A dialog has its own fields and selection. A tray switch or a Local API refresh can
    // then update the page without redirecting the dialog's Save or Delete to another mode.
    private bool _isEditDialog;

    public ModesViewModel CreateEditor(Mode? target)
    {
        var editor = new ModesViewModel(_repository, _settings, _credentials, _readiness)
        {
            _isEditDialog = target is not null,
            Environment = Environment,
        };
        var copy = target is null ? null : CopyModeValues(target, new Mode());
        foreach (var item in Items)
            editor.Items.Add(copy is not null && item.Id == copy.Id ? copy : item);
        if (copy is null) editor.NewCommand.Execute(null);
        else editor.Selected = copy;
        return editor;
    }

    /// <summary>Clear a previous success line, keeping any error that still needs attention.</summary>
    public void BeginEditorSession()
    {
        if (!Status.HasError) Status.Clear();
        _keyNoticesActive = true;
        if (_environment is not null)
        {
            _environment.Refresh();
            _localLlmModels = null;
            _environment.InstalledModelsChanged -= OnInstalledModelsChanged;
            _environment.InstalledModelsChanged += OnInstalledModelsChanged;
        }
        RefreshKeyNotices();
    }

    /// <summary>
    /// Called when the mode editor is discarded (Cancel, Esc or the title bar), BEFORE the
    /// pre-dialog state is restored. A validation error names a field of the form being thrown
    /// away, so it must not greet the next dialog; a failure the restore itself raises still shows.
    /// </summary>
    public void EndEditorSession() => Status.Clear();
    public ObservableCollection<Mode> Items { get; } = new();
    public Mode? Selected
    {
        get => _selected;
        set
        {
            if (!Set(ref _selected, value) || value is null) return;
            PersistSelectedMode(value.Id);
            IsCreating = false;
            LoadEditorFrom(value);
            Notify(nameof(IsDefaultModeSelected));
        }
    }

    /// <summary>
    /// Copies a mode's persisted state into the editor fields. Split out of the
    /// <see cref="Selected"/> setter so the mode editor can reload the same mode after a Cancel:
    /// the setter short-circuits when the value has not changed, which is exactly why abandoned
    /// edits used to survive re-opening the dialog on the same mode.
    /// </summary>
    public void ReloadSelected()
    {
        IsCreating = false;
        if (_selected is { } mode) LoadEditorFrom(mode);
    }


    public UiStatus Status { get; } = new();
    public ICommand SaveCommand { get; }
    public ICommand NewCommand { get; }
    public ICommand DeleteCommand { get; }

    /// <summary>
    /// True while <see cref="RefreshAsync"/> runs. The list is cleared and refilled once
    /// the repository answers, so an observer that mirrors <see cref="Items"/> elsewhere
    /// (the Linux tray's Select Mode menu) waits for this to drop instead of
    /// publishing the transient empty list.
    /// </summary>
    public bool IsRefreshing
    {
        get => _isRefreshing;
        private set
        {
            if (_isRefreshing == value) return;
            _isRefreshing = value;
            Notify(nameof(IsRefreshing));
        }
    }
    private bool _isRefreshing;

    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        IsRefreshing = true;
        try
        {
            // Read BEFORE clearing: a failed read (a busy database during a reload after a Local API
            // write, #3000) keeps the list the page already shows instead of leaving it empty.
            var loaded = await _repository.ListAsync(cancellationToken);
            Items.Clear();
            foreach (var item in loaded) Items.Add(item);
            var selectedId = _settings?.Get<string>("selectedModeId");
            Selected = Guid.TryParse(selectedId, out var id)
                ? Items.FirstOrDefault(item => item.Id == id) ?? FallbackSelection()
                : FallbackSelection();
            Status.Success(Plural.Count(Items.Count, "mode", "modes"));
        }
        catch (Exception) { Status.Failure("modes.load_failed", "Could not load modes."); }
        finally { IsRefreshing = false; }
    }
    private Mode? FallbackSelection() => Items.FirstOrDefault(item => item.IsDefault)
        ?? Items.OrderBy(item => item.SortOrder).FirstOrDefault();
    private void PersistSelectedMode(Guid id)
    {
        // Editing an existing card never activates it. Creating a mode still selects it on Save.
        if (_isEditDialog || _settings is null) return;
        _settings.Set("selectedModeId", id.ToString("D"));
        var saved = _settings.Save();
        if (saved.IsFailure) Status.Failure(saved.Error!.Code, "The selected mode could not be remembered on this device.");
    }
    public async Task SaveAsync(CancellationToken cancellationToken = default)
    {
        if (!ValidateEditor()) return;
        var customEndpointId = PostProcessingMode == "cloud" && UsesCustomEndpoint
            ? _customEndpointId ?? Guid.NewGuid()
            : (Guid?)null;
        // A create dialog must insert even though Selected still points at the mode the user had
        // active — Windows keeps that selection while the create window is open.
        var updating = !_isCreating && Selected is not null;
        var mode = (updating ? Selected : null) ?? new Mode { SortOrder = Items.Count };
        // ApplyEditorTo writes onto the live Mode that Items and Selected hold. Keep its stored
        // values, so a refused or failed save does not leave a name that never saved in the list.
        var storedValues = Items.Contains(mode) ? CopyModeValues(mode, new Mode()) : null;
        ApplyEditorTo(mode, customEndpointId);
        IReadOnlyDictionary<string, System.Text.Json.JsonElement>? settingsSnapshot = null;
        byte[]? previousCredential = null;
        var writesCredential = customEndpointId is not null && !string.IsNullOrWhiteSpace(CustomEndpointApiKey);
        // Set only once the stored key has been read (issue #2236). A failed read leaves it false,
        // so the rollback does not take "nothing read" for "nothing stored" and delete the key.
        var credentialTouched = false;
        try
        {
            if (customEndpointId is { } id)
            {
                settingsSnapshot = _settings!.Snapshot();
                if (writesCredential)
                {
                    var previous = _credentials!.Read("HyperWhisper", $"CustomEndpoint_{id:D}");
                    if (previous.IsFailure) throw new InvalidOperationException(previous.Error!.Message);
                    previousCredential = previous.Value;
                    credentialTouched = true;
                }
                PersistCustomEndpoint(id);
            }
            // An update never re-inserts a mode another writer deleted; the repository refuses it as
            // modes.not_found (issue #2748).
            if (updating) await _repository.UpdateSafelyAsync(mode, cancellationToken);
            else await _repository.CreateSafelyAsync(mode, cancellationToken);
            CommitSavedMode(mode, customEndpointId);
        }
        catch (Exception exception)
        {
            RollBackFailedSave(settingsSnapshot, customEndpointId, credentialTouched, previousCredential);
            if (storedValues is not null) CopyModeValues(storedValues, mode);
            // A rule the repository enforces (issue #2551) says which one, not "could not save".
            if (exception is ModeRuleViolationException rule)
            {
                // The mode was deleted by another writer (issue #2748): drop its card, as a refused
                // delete does (#2667), or every later Save fails the same way. Reload first, then
                // report, so the refusal is what the user reads.
                if (rule.Code == "modes.not_found") await ReloadItemsAfterRefusalAsync(cancellationToken);
                Status.Failure(rule.Code, rule.Message);
            }
            else Status.Failure("modes.save_failed", "Could not save the mode or its secure endpoint configuration.");
        }
        finally
        {
            if (previousCredential is not null) CryptographicOperations.ZeroMemory(previousCredential);
        }
    }

    /// <summary>
    /// The checks <see cref="SaveAsync"/> runs before it writes anything. Each failure is reported on
    /// <see cref="Status"/> and answers false. A legacy cloud provider is folded here (issue #601), as
    /// before, so the allow-list check that follows sees the folded value.
    /// </summary>
    private bool ValidateEditor()
    {
        if (IsDictation && (!DictationLanguages.Contains(Language) || !string.IsNullOrWhiteSpace(CloudDomain)))
        {
            Status.Failure("modes.dictation_selection", "Dictation needs an explicit supported language and no Medical domain.");
            return false;
        }
        if (string.IsNullOrWhiteSpace(Name)) { Status.Failure("modes.name_required", "Enter a mode name."); return false; }
        if (PostProcessingMode == "local"
            && (string.IsNullOrWhiteSpace(LocalPostProcessingModel)
                || LocalPostProcessingModel != Path.GetFileName(LocalPostProcessingModel)
                || LocalPostProcessingModel.Contains('\\')
                || !LocalPostProcessingModel.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)))
        {
            Status.Failure("modes.local_llm_model_required", "Enter a GGUF model filename from the local LLM models directory.");
            return false;
        }
        // Only a ticked prompt is saved (#2932), so a hidden one cannot refuse the Save.
        if (UserPromptEnabled && UserSystemPrompt.Length > UserSystemPromptLimit)
        {
            Status.Failure("modes.prompt_too_long", "The system prompt cannot exceed 8000 characters.");
            return false;
        }
        if (CustomInstructions.Length > 4000)
        { Status.Failure("modes.instructions_too_long", "Custom instructions cannot exceed 4000 characters."); return false; }
        if (PostProcessingMode == "cloud" && !PostProcessingProviders.Contains(PostProcessingProvider, StringComparer.Ordinal))
        { Status.Failure("modes.postprocessing_provider_invalid", "Select a supported post-processing provider."); return false; }
        if (PostProcessingMode == "cloud" && UsesCustomEndpoint && !ValidateCustomEndpoint()) return false;
        if (GeminiPrompt.Length > 2000) { Status.Failure("modes.gemini_prompt_too_long", "The Gemini prompt cannot exceed 2000 characters."); return false; }
        // Issue #601: run the provider through the shared storage fold BEFORE the allow-list check,
        // as #598 does for the Local API's ApplyModeDocument. A legacy alias set on this view
        // model by any path other than the (folded) load becomes HyperWhisper Cloud, with its tier
        // only if the current one is blank or the old default; it is never written verbatim.
        if (ProviderType == "cloud"
            && LegacyCloudProviderFold.TryFold(CloudProvider, CloudAccuracyTier, out var savedProvider, out var savedTier))
        {
            CloudProvider = savedProvider;
            CloudAccuracyTier = savedTier ?? CloudAccuracyTier;
        }
        if (ProviderType == "cloud" && !CloudProviders.Contains(CloudProvider, StringComparer.Ordinal))
        { Status.Failure("modes.cloud_provider_required", "Select a supported cloud provider."); return false; }
        if (ProviderType != "cloud")
        {
            var kind = LocalEngine == "parakeet" ? ManagedModelKind.Parakeet : ManagedModelKind.Whisper;
            if (!PortableModelCatalog.All.Any(model => model.Kind == kind && string.Equals(model.Id, TranscriptionModel, StringComparison.Ordinal)))
            { Status.Failure("modes.local_model_invalid", "Select a model ID from the local model catalog."); return false; }
        }
        return true;
    }

    /// <summary>Copies the editor fields onto <paramref name="mode"/>, the row Save upserts.</summary>
    private void ApplyEditorTo(Mode mode, Guid? customEndpointId)
    {
        mode.Name = Name.Trim();
        mode.Preset = string.IsNullOrWhiteSpace(Preset) ? "hyper" : Preset;
        // A mode saved before its model became English-only may still hold another language.
        mode.Language = IsEnglishOnlyModel ? ModeLanguages.English
            : string.IsNullOrWhiteSpace(Language) ? "auto" : Language.Trim();
        mode.ProviderType = ProviderType == "cloud" ? "cloud" : "local";
        mode.LocalEngine = LocalEngine == "parakeet" ? "parakeet" : "whisper";
        if (mode.ProviderType == "cloud")
        {
            mode.CloudProvider = CloudProvider;
            // A LOCAL model id must never reach the cloud column. TranscriptionModel is shared by
            // the on-device picker and the BYOK picker, and it starts at the on-device default
            // "base". The ProviderType setter drops a local id on the way to cloud, but that runs
            // only when the type actually CHANGES, so a mode that is already cloud — every mode
            // created from the HyperWhisper Cloud segment — kept "base" and was saved with
            // CloudTranscriptionModel="base". The mode card then printed a Whisper id on a cloud
            // mode, and ModeUsingModel matched it against the local catalog. A real cloud model id
            // such as "mai-1.5" is unaffected and still persists.
            var cloudModel = TranscriptionModel.Trim();
            mode.CloudTranscriptionModel = cloudModel.Length == 0 || IsLocalTranscriptionModelId(cloudModel)
                ? null : cloudModel;
            // Canonicalise BEFORE the allow-list check. The list holds catalog ids
            // only, and the comparison is ordinal, so a legacy alias (`googleChirp3`,
            // `chirp_3`, `high`, …) would otherwise miss every entry and be silently
            // rewritten to elevenLabsScribeV2 — a different vendor at different
            // credits, with no error shown.
            var canonicalTier = SharedCoreBridge.CanonicalCloudSttTier(CloudAccuracyTier);
            mode.CloudAccuracyTier = CloudAccuracyTiers.Contains(canonicalTier, StringComparer.Ordinal) ? canonicalTier : "elevenLabsScribeV2";
            mode.CloudTranscriptionDomain = CloudDomain == "medical" ? "medical" : null;
            mode.GeminiCustomPrompt = string.IsNullOrWhiteSpace(GeminiPrompt) ? null : GeminiPrompt.Trim();
        }
        else if (mode.LocalEngine == "parakeet") { mode.LocalParakeetModel = TranscriptionModel.Trim(); mode.Model = mode.LocalParakeetModel; }
        else { mode.Model = string.IsNullOrWhiteSpace(TranscriptionModel) ? "base" : TranscriptionModel.Trim(); mode.ModelType = mode.Model; }
        mode.PostProcessingMode = PostProcessingMode switch { "cloud" => 1, "local" => 2, _ => 0 };
        mode.PostProcessingProvider = mode.PostProcessingMode switch
        {
            2 => "local_llm",
            1 when customEndpointId is { } id => $"custom:{id:D}",
            1 => PostProcessingProvider,
            _ => "none",
        };
        mode.LocalPostProcessingModel = string.IsNullOrWhiteSpace(LocalPostProcessingModel)
            ? null
            : LocalPostProcessingModel.Trim();
        mode.LanguageModel = string.IsNullOrWhiteSpace(PostProcessingModel) ? null : PostProcessingModel.Trim();
        mode.CloudPostProcessingModel = string.IsNullOrWhiteSpace(HyperWhisperCloudModel)
            ? "anthropic:claude-haiku-5-5" : HyperWhisperCloudModel.Trim();
        // Unticking Persistent Instructions clears the prompt sent to post-processing (#2932).
        mode.UserSystemPrompt = !UserPromptEnabled || string.IsNullOrWhiteSpace(UserSystemPrompt)
            ? null : UserSystemPrompt.Trim();
        mode.CustomInstructions = string.IsNullOrWhiteSpace(CustomInstructions) ? null : CustomInstructions.Trim();
        mode.Punctuation = Punctuation; mode.Capitalization = Capitalization;
        mode.ProfanityFilter = ProfanityFilter; mode.RemoveTrailingPeriod = RemoveTrailingPeriod;
        mode.EnglishSpelling = string.IsNullOrWhiteSpace(EnglishSpelling) ? null : EnglishSpelling.Trim();
        mode.CustomVocabulary = CustomVocabulary.Split([',', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(1000).ToList();
        mode.EnableScreenOCR = EnableScreenOcr;
        mode.ModifiedDate = DateTime.UtcNow;
    }

    private static Mode CopyModeValues(Mode source, Mode target)
    {
        foreach (var property in typeof(Mode).GetProperties())
            if (property.CanRead && property.CanWrite) property.SetValue(target, property.GetValue(source));
        return target;
    }

    /// <summary>The in-memory half of a save that reached the database: the list, the selection, the endpoint id.</summary>
    private void CommitSavedMode(Mode mode, Guid? customEndpointId)
    {
        var existingIndex = Items.IndexOf(mode);
        if (existingIndex < 0) Items.Add(mode);
        else Items[existingIndex] = mode;
        IsCreating = false;
        Selected = mode;
        if (customEndpointId is { } savedId)
        {
            _customEndpointId = savedId;
            CustomEndpointApiKey = string.Empty;
            // A new endpoint is now a saved one, so the picker names it.
            _loadingEditor = true;
            try
            {
                RefreshPostProcessingProviders();
                PostProcessingProvider = EndpointProvider(savedId);
            }
            finally { _loadingEditor = false; }
        }
        // Saving the same instance skips a reload. Re-ticking must not restore the old prompt.
        if (!UserPromptEnabled) UserSystemPrompt = string.Empty;
        Status.Success("Mode saved", "modes.saved");
    }

    /// <summary>
    /// Undoes a failed save: puts the settings snapshot back and restores, or removes, the endpoint
    /// credential. <see cref="SaveAsync"/> still zeroes <paramref name="previousCredential"/> in its
    /// own finally, so the bytes are cleared on every path.
    /// </summary>
    private void RollBackFailedSave(
        IReadOnlyDictionary<string, System.Text.Json.JsonElement>? settingsSnapshot,
        Guid? customEndpointId, bool credentialTouched, byte[]? previousCredential)
    {
        if (settingsSnapshot is not null)
        {
            _settings!.Replace(settingsSnapshot);
            _ = _settings.Save();
        }
        if (customEndpointId is { } id && credentialTouched)
        {
            if (previousCredential is { Length: > 0 })
                _ = _credentials!.Write("HyperWhisper", $"CustomEndpoint_{id:D}", previousCredential);
            else
                _ = _credentials!.Delete("HyperWhisper", $"CustomEndpoint_{id:D}");
        }
    }

    public async Task DeleteAsync(CancellationToken cancellationToken = default)
    {
        if (Selected == null) { Status.Failure("modes.no_selection", "Select a mode to delete."); return; }
        var selected = Selected;
        bool deleted;
        try { deleted = await _repository.DeleteSafelyAsync(selected.Id, cancellationToken); }
        // Only the repository's own rule says "last mode"; an EF or storage fault is a failed delete (issue #2561).
        catch (ModeRuleViolationException rule)
        {
            // A refusal means the rows are not what Items shows: another writer removed a mode
            // (issue #2667). Reload first, then report, so the refusal is what the user reads.
            await ReloadItemsAfterRefusalAsync(cancellationToken);
            Status.Failure(rule.Code, rule.Message);
            return;
        }
        catch (Exception) { Status.Failure("modes.delete_failed", "Could not delete the mode."); return; }
        if (deleted) { Items.Remove(selected); Selected = FallbackSelection(); Status.Success("Mode deleted", "modes.deleted"); return; }
        await ReloadItemsAfterRefusalAsync(cancellationToken);
        Status.Failure("modes.not_found", "The mode no longer exists.");
    }

    /// <summary>
    /// Issue #2667: puts <see cref="Items"/> back in line with the repository after a delete it
    /// refused, or a save refused because the mode is gone (issue #2748), so the page drops cards
    /// whose rows another writer removed. The selected mode keeps
    /// its instance (its stored values are copied onto it): the Linux editor's Cancel restores
    /// <see cref="Selected"/> by reference, and an instance missing from Items would make the next
    /// save add the mode a second time. A selected mode that is gone falls back as after a delete.
    /// A failed reload leaves the list alone; the caller still reports its own failure.
    /// </summary>
    private async Task ReloadItemsAfterRefusalAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<Mode> rows;
        try { rows = await _repository.ListAsync(cancellationToken); }
        catch (Exception) { return; }
        // Read before Clear: a list bound to Selected can null it while its items go.
        var current = _selected;
        Items.Clear();
        foreach (var row in rows)
            Items.Add(current is not null && current.Id == row.Id ? CopyModeValues(row, current) : row);
        if (current is not null && Items.Contains(current))
        {
            // Backing field, not the setter: the setter would reload every editor field from disk
            // and discard what the open editor still shows.
            if (!ReferenceEquals(_selected, current)) { _selected = current; Notify(nameof(Selected)); }
            // The stored values just copied onto it can differ from the ones it held: another
            // writer that removed the default moved the flag here. IsDefaultModeSelected is the one
            // property derived from them (the editor locks the name field on it), and skipping the
            // setter skipped its notification.
            Notify(nameof(IsDefaultModeSelected));
        }
        else Selected = FallbackSelection();
    }
}
