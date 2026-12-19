using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using HyperWhisper.Data.Entities;
using HyperWhisper.Localization;
using HyperWhisper.Models;
using HyperWhisper.Services;
using HyperWhisper.Utilities;
using HyperWhisper.Views.Pages.Settings;

namespace HyperWhisper.Views.Windows;

public partial class ModeEditorWindow : Window
{
    private readonly Mode _mode;
    private readonly bool _isCreateMode;
    private bool _isLoading;
    private bool _isUpdatingCloudModels;
    private bool _isUpdatingCloudTierModels;

    // Name-taken check (issue #2478). _storedName is the edited mode's name as
    // stored (null when creating); _otherModeNames is every OTHER mode's name.
    // Both are read on load and again at Save.
    private string? _storedName;
    private List<string> _otherModeNames = [];

    public ModeEditorWindow(Mode mode)
    {
        InitializeComponent();
        // 700 DIP is taller than a 1080p work area at 175%; the body scrolls (issue #1500).
        WindowWorkAreaFit.Attach(this);
        _mode = mode;
        _isCreateMode = false;
        _storedName = mode.Name;

        ApplyDefaultModeNameLock();
        Loaded += OnLoaded;
    }

    /// <summary>
    /// The default mode's name is fixed, and the field says so rather than just going
    /// grey (issue #494). Keyed on IsDefault - the mode's identity, not its label.
    ///
    /// Here and not in Loaded: it reads only _mode, which is fixed from construction,
    /// so a window that is never shown still applies the rule.
    /// </summary>
    private void ApplyDefaultModeNameLock()
    {
        ModeNameBox.IsEnabled = !_mode.IsDefault;
        ModeNameLockedHint.Visibility = _mode.IsDefault ? Visibility.Visible : Visibility.Collapsed;
        System.Windows.Automation.AutomationProperties.SetHelpText(
            ModeNameBox, _mode.IsDefault ? ModeNameLockedHint.Text : string.Empty);
    }

    public ModeEditorWindow(bool isCreateMode)
    {
        InitializeComponent();
        // 700 DIP is taller than a 1080p work area at 175%; the body scrolls (issue #1500).
        WindowWorkAreaFit.Attach(this);
        _isCreateMode = isCreateMode;

        // Create a new mode with sensible defaults
        var existingModes = ModeService.Instance.GetAllModes();
        _mode = new Mode
        {
            Id = Guid.NewGuid(),
            Name = "",
            Preset = "hyper",
            ProviderType = "cloud",
            Model = "cloud",
            ModelType = "base",
            CloudProvider = "hyperwhisper",
            CloudAccuracyTier = CloudAccuracyTier.ElevenLabsScribeV2.ToStorageValue(),
            Language = "auto",
            IsDefault = false,
            IsSystemProvided = false,
            SortOrder = existingModes.Count,
            Punctuation = true,
            Capitalization = true,
            PostProcessingMode = 1,
            PostProcessingProvider = PostProcessingProvider.HyperWhisperCloud.ToStringValue(),
            CloudPostProcessingModel = CloudPostProcessingModel.ClaudeHaiku.ToStorageValue(),
            // Seed the spelling variant from the system region so a brand-new
            // mode opens on the user's own variant instead of always American.
            EnglishSpelling = EnglishSpellingRegionDefault.ForCurrentRegion(),
            CreatedDate = DateTime.UtcNow,
            ModifiedDate = DateTime.UtcNow
        };

        // No ApplyDefaultModeNameLock() here: this constructor sets IsDefault = false
        // above, so the lock could only ever be a no-op, and the XAML already ships
        // the unlocked state.
        Loaded += OnLoaded;
    }

    private void ReloadOtherModeNames()
    {
        var modes = ModeService.Instance.GetAllModes();
        _otherModeNames = modes.Where(m => m.Id != _mode.Id).Select(m => m.Name).ToList();
        // The stored name too: the Local API can rename this mode while the
        // window is open, and a stale one would exempt a name it no longer has.
        var stored = modes.FirstOrDefault(m => m.Id == _mode.Id);
        if (!_isCreateMode && stored != null) _storedName = stored.Name;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        ReloadOtherModeNames();

        // Configure UI for ARM64 architecture before loading data
        ConfigureForArchitecture();

        LoadLocalModels();
        LoadLanguages();
        LoadPostProcessingProviders();
        // Note: Cloud models are loaded dynamically in LoadModeIntoEditor
        // based on the selected cloud provider
        LoadModeIntoEditor(_mode);

        // Configure UI for create vs edit mode
        if (_isCreateMode)
        {
            Title = Loc.S("mode.editor.title.create");
            DeleteModeButton.Visibility = Visibility.Collapsed;
            SaveModeButton.Content = Loc.S("modes.button.create");
        }

        // Update save button state based on name
        UpdateSaveButtonState();
    }

    /// <summary>
    /// Configures local provider availability for the current architecture.
    /// Local transcription remains visible when any native local engine is
    /// available, such as the ARM64 sherpa-onnx daemon.
    /// </summary>
    private void ConfigureForArchitecture()
    {
        if (!PlatformHelper.SupportsLocalTranscription)
        {
            // Show ARM64 info banner
            Arm64InfoBanner.Visibility = Visibility.Visible;

            // Hide the On-device source segment when no local engine can load.
            SourceOnDeviceSegment.Visibility = Visibility.Collapsed;

            // If the current mode uses an unavailable local engine, switch to cloud.
            if (!LocalModeModel.IsCloud(_mode) && !IsLocalEngineSupported(_mode.LocalEngine))
            {
                LocalModeModel.ApplyCloud(_mode);
                _mode.CloudProvider = "hyperwhisper"; // Default to HyperWhisper Cloud (no API key needed)
            }
        }
        else if (!LocalModeModel.IsCloud(_mode) && !IsLocalEngineSupported(_mode.LocalEngine))
        {
            LocalModeModel.ApplyCloud(_mode);
            _mode.CloudProvider = "hyperwhisper";
        }

        if (!PlatformHelper.SupportsLocalLlmPostProcessing)
        {
            // Hide the On-device post-processing segment and remove Local LLM from
            // the BYOK provider list.
            PpSourceOnDeviceSegment.Visibility = Visibility.Collapsed;

            var localLlmItem = PostProcessingProviderCombo.Items
                .OfType<ComboBoxItem>()
                .FirstOrDefault(i => i.Tag?.ToString() == PostProcessingProvider.LocalLlm.ToStringValue());
            if (localLlmItem != null)
            {
                PostProcessingProviderCombo.Items.Remove(localLlmItem);
            }

            if (_mode.PostProcessingProvider == PostProcessingProvider.LocalLlm.ToStringValue())
            {
                _mode.PostProcessingProvider = PostProcessingProvider.HyperWhisperCloud.ToStringValue();
                _mode.LocalPostProcessingModel = null;
            }
        }

        // The "Your provider" transcription list is BYOK-only — HyperWhisper Cloud is
        // reached via its own source segment. Azure/Google were never in the list.
        var hwTranscriptionItem = CloudProviderCombo.Items
            .OfType<ComboBoxItem>()
            .FirstOrDefault(i => i.Tag?.ToString() == "hyperwhisper");
        if (hwTranscriptionItem != null)
        {
            CloudProviderCombo.Items.Remove(hwTranscriptionItem);
        }

        // The BYOK post-processing list excludes HyperWhisper Cloud (its own segment)
        // and Local LLM (the On-device segment).
        var hwPpItem = PostProcessingProviderCombo.Items
            .OfType<ComboBoxItem>()
            .FirstOrDefault(i => i.Tag?.ToString() == "hyperwhispercloud");
        if (hwPpItem != null)
        {
            PostProcessingProviderCombo.Items.Remove(hwPpItem);
        }
        var localLlmByokItem = PostProcessingProviderCombo.Items
            .OfType<ComboBoxItem>()
            .FirstOrDefault(i => i.Tag?.ToString() == PostProcessingProvider.LocalLlm.ToStringValue());
        if (localLlmByokItem != null)
        {
            PostProcessingProviderCombo.Items.Remove(localLlmByokItem);
        }

        // Populate the HyperWhisper Cloud post-processing engine combo (Cerebras /
        // Anthropic / Grok). Anthropic is tagged "(Recommended)".
        LoadCloudPostProcessingEngines();

        // Build the HyperWhisper Cloud Provider dropdown from the shared catalog.
        LoadCloudTierProviders();
    }

    /// <summary>
    /// Populates <see cref="CloudAccuracyCombo"/> with one row per company, read
    /// from the shared catalog's vendor groups. The tag is the <c>vendor</c> key,
    /// NOT a tier id — a company that owns several tiers (Google: Chirp + Gemini)
    /// gets one row, and the tier is resolved from the selected model instead.
    /// The company owning the recommended engine is tagged "(Recommended)".
    /// </summary>
    private void LoadCloudTierProviders()
    {
        CloudAccuracyCombo.Items.Clear();

        foreach (var group in Services.AppClassification.CloudSttCatalog.Shared.CloudTierVendorGroups())
        {
            var isRecommended = group.Entries.Any(
                e => string.Equals(e.Id, RecommendedCloudTierId, StringComparison.OrdinalIgnoreCase));

            CloudAccuracyCombo.Items.Add(new ComboBoxItem
            {
                Content = isRecommended
                    ? Loc.S("mode.editor.engine.recommendedLabel", group.DisplayName)
                    : group.DisplayName,
                Tag = group.VendorKey
            });
        }

        if (CloudAccuracyCombo.Items.Count > 0) return;

        // The catalog loader deliberately returns an EMPTY catalog rather than
        // throwing (a TypeInitializationException would brick this window), so
        // a failed load must not leave the Provider dropdown empty and the whole
        // HyperWhisper Cloud path unselectable. Fall back to one row per
        // CloudAccuracyTier case — the same safety net the 11 static XAML
        // ComboBoxItems used to be. Without a catalog there is no vendor
        // grouping, so each row is tagged with the tier id itself (exactly what
        // the pre-catalog XAML tagged them with); SelectedCloudTierId reads that
        // tag back directly.
        //
        // The row draws the tier ID, not a name. A name is catalog data, and this
        // branch runs only when the catalog is gone — reading it from a .resx
        // instead would mean keeping 11 keys in 40 files alive for a path that
        // fires when the native core has failed to load and the rest of the
        // window is already degraded (#837).
        foreach (CloudAccuracyTier tier in Enum.GetValues<CloudAccuracyTier>())
        {
            var tierId = tier.ToStorageValue();
            CloudAccuracyCombo.Items.Add(new ComboBoxItem
            {
                Content = tierId,
                Tag = tierId
            });
        }
    }

    /// <summary>The engine recommended for HyperWhisper Cloud transcription.</summary>
    private const string RecommendedCloudTierId = "elevenLabsScribeV2";

    /// <summary>
    /// The cloud tier the current picker selection routes to. The Provider row is
    /// a company, so the tier comes from the selected MODEL (each model item
    /// carries its owning tier id in <c>DataContext</c>). Falls back to the
    /// selected company's first tier before a model exists, and — when the
    /// catalog failed to load and <see cref="LoadCloudTierProviders"/> built its
    /// enum fallback rows — to the row's own tag, which is the tier id.
    /// </summary>
    private string? SelectedCloudTierId()
    {
        if ((CloudTierModelCombo.SelectedItem as ComboBoxItem)?.DataContext is string tierId
            && !string.IsNullOrEmpty(tierId))
        {
            return tierId;
        }

        var vendorKey = (CloudAccuracyCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        var group = Services.AppClassification.CloudSttCatalog.Shared.VendorGroupForVendorKey(vendorKey);
        if (group != null) return group.DefaultEntry.Id;

        // No vendor group for the tag: either nothing is selected (null) or the
        // catalog is empty and the tag is already a tier id. Returning it keeps
        // the save path writing a tier instead of silently skipping the field.
        return string.IsNullOrEmpty(vendorKey) ? null : vendorKey;
    }

    // =========================================================================
    // SOURCE SEGMENT HELPERS (3-way: On-device / HyperWhisper Cloud / Your provider)
    // =========================================================================

    /// <summary>
    /// The currently selected transcription source segment tag
    /// ("ondevice" / "hwcloud" / "yourprovider").
    /// </summary>
    private string SelectedTranscriptionSource()
    {
        if (SourceOnDeviceSegment.IsChecked == true) return "ondevice";
        if (SourceYourProviderSegment.IsChecked == true) return "yourprovider";
        return "hwcloud";
    }

    /// <summary>
    /// Legacy provider-type string ("local" / "cloud") derived from the selected
    /// transcription source segment. Methods that branch on local-vs-cloud use this
    /// in place of the removed ProviderTypeCombo.
    /// </summary>
    private string SelectedProviderType()
        => SelectedTranscriptionSource() == "ondevice" ? "local" : "cloud";

    /// <summary>Selects the transcription source segment for the given source tag.</summary>
    private void SetTranscriptionSourceSegment(string source)
    {
        switch (source)
        {
            case "ondevice": SourceOnDeviceSegment.IsChecked = true; break;
            case "yourprovider": SourceYourProviderSegment.IsChecked = true; break;
            default: SourceHwCloudSegment.IsChecked = true; break;
        }
    }

    /// <summary>The currently selected post-processing source segment tag.</summary>
    private string SelectedPostProcessingSource()
    {
        if (PpSourceOnDeviceSegment.IsChecked == true) return "ondevice";
        if (PpSourceYourProviderSegment.IsChecked == true) return "yourprovider";
        return "hwcloud";
    }

    /// <summary>Selects the post-processing source segment for the given source tag.</summary>
    private void SetPostProcessingSourceSegment(string source)
    {
        switch (source)
        {
            case "ondevice": PpSourceOnDeviceSegment.IsChecked = true; break;
            case "yourprovider": PpSourceYourProviderSegment.IsChecked = true; break;
            default: PpSourceHwCloudSegment.IsChecked = true; break;
        }
    }

    // =========================================================================
    // NAME VALIDATION
    // =========================================================================

    private void ModeNameBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isLoading) return;
        UpdateSaveButtonState();
    }

    private bool HasValidDictationLanguage()
    {
        if (SelectedProviderType() != "cloud") return true;
        ResolveEffectiveCloudProviderAndModel(out var provider, out var modelId);
        if (provider != CloudTranscriptionProvider.AssemblyAI || modelId != "dictation") return true;

        var language = (LanguageCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        var support = Services.SharedModelsCatalog.GetLanguageSupport("assemblyAI", CatalogKind.Voice, "dictation");
        return language != null && support.Codes.Contains(language);
    }

    /// <summary>
    /// Whether another mode already uses the typed name (issue #2478), by the
    /// rule the Local API's MODE_NAME_TAKEN and the macOS editor use.
    /// </summary>
    private bool IsModeNameTaken() =>
        ModeNameRules.IsTaken(ModeNameBox.Text, _storedName, _otherModeNames);

    /// <summary>
    /// Shows or hides the name-taken hint. A WPF LiveSetting alone announces
    /// nothing, so the peer raises LiveRegionChanged when it appears, and the
    /// hint becomes the box's HelpText like the default-mode lock hint.
    /// </summary>
    private void ShowModeNameTakenHint(bool show)
    {
        var wasShown = ModeNameTakenHint.Visibility == Visibility.Visible;
        ModeNameTakenHint.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (show == wasShown) return;

        System.Windows.Automation.AutomationProperties.SetHelpText(
            ModeNameBox, show ? ModeNameTakenHint.Text : string.Empty);
        if (show)
        {
            ModeNameTakenHint.UpdateLayout();
            System.Windows.Automation.Peers.UIElementAutomationPeer
                .CreatePeerForElement(ModeNameTakenHint)
                .RaiseAutomationEvent(System.Windows.Automation.Peers.AutomationEvents.LiveRegionChanged);
        }
    }

    private void UpdateSaveButtonState()
    {
        var nameTaken = IsModeNameTaken();
        ShowModeNameTakenHint(nameTaken);

        // Name is required, and no other mode may already use it
        if (string.IsNullOrWhiteSpace(ModeNameBox.Text) || nameTaken || !HasValidDictationLanguage())
        {
            SaveModeButton.IsEnabled = false;
            return;
        }

        // If local provider selected, check if the selected model is downloaded
        var providerType = SelectedProviderType();
        if (providerType == "local")
        {
            var tag = (LocalModelCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
            var (engine, modelId) = ParseModelTag(tag);

            if (engine == "parakeet")
            {
                var model = ParakeetModelInfo.AllModels.FirstOrDefault(m => m.Id == modelId);
                if (model != null)
                {
                    var modelService = new ParakeetModelService();
                    if (!modelService.IsModelDownloaded(model))
                    {
                        SaveModeButton.IsEnabled = false;
                        return;
                    }
                }
            }
            else
            {
                var model = WhisperModelInfo.AllModels.FirstOrDefault(m => m.Type == modelId);
                if (model != null)
                {
                    var modelService = new WhisperModelService();
                    if (!modelService.IsModelDownloaded(model))
                    {
                        SaveModeButton.IsEnabled = false;
                        return;
                    }
                }
            }
        }

        if (PostProcessingCheck.IsChecked == true &&
            IsLocalLlmPostProcessingSelected())
        {
            var modelId = (PostProcessingModelCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
            var localModel = LocalLlmModelInfo.GetById(modelId);
            if (localModel != null)
            {
                var modelService = new LocalLlmModelService();
                if (!modelService.IsModelDownloaded(localModel))
                {
                    SaveModeButton.IsEnabled = false;
                    return;
                }
            }
        }

        SaveModeButton.IsEnabled = true;
    }

    private bool IsLocalLlmPostProcessingSelected()
    {
        // Local LLM post-processing is now selected via the On-device source segment.
        return SelectedPostProcessingSource() == "ondevice";
    }

    // =========================================================================
    // TAG HELPERS
    // =========================================================================

    /// <summary>
    /// Parses a unified model combo tag like "whisper:base" or "parakeet:parakeet-v2"
    /// into (engine, modelId).
    /// </summary>
    private static (string engine, string modelId) ParseModelTag(string? tag)
    {
        if (string.IsNullOrEmpty(tag))
            return ("whisper", "base");

        var colonIndex = tag.IndexOf(':');
        if (colonIndex < 0)
            return ("whisper", tag);

        return (tag[..colonIndex], tag[(colonIndex + 1)..]);
    }

    // =========================================================================
    // DATA LOADING
    // =========================================================================

    private void LoadLocalModels()
    {
        LocalModelCombo.Items.Clear();

        // Whisper models (skip when the current architecture/runtime cannot load Whisper.net)
        if (PlatformHelper.SupportsWhisperTranscription)
        {
            var whisperService = new WhisperModelService();
            foreach (var model in WhisperModelInfo.AllModels)
            {
                var isDownloaded = whisperService.IsModelDownloaded(model);
                var item = new ComboBoxItem
                {
                    Content = $"{model.DisplayName} ({model.Size}){(isDownloaded ? "" : Loc.S("mode.editor.model.notDownloaded"))}",
                    Tag = $"whisper:{model.Type}"
                };
                LocalModelCombo.Items.Add(item);
            }
        }

        // Parakeet-family models (Parakeet, Qwen3 ASR, Nemotron) hosted by the sherpa-onnx daemon.
        if (PlatformHelper.SupportsParakeetTranscription)
        {
            var parakeetService = new ParakeetModelService();
            foreach (var model in ParakeetModelInfo.AllModels)
            {
                var isDownloaded = parakeetService.IsModelDownloaded(model);
                var langInfo = model.IsEnglishOnly ? "English" : "Multilingual";
                var item = new ComboBoxItem
                {
                    Content = $"{model.ProviderDisplayName} - {model.DisplayName} ({model.Size}, {langInfo}){(isDownloaded ? "" : Loc.S("mode.editor.parakeetModel.notDownloaded"))}",
                    Tag = $"parakeet:{model.Id}"
                };
                LocalModelCombo.Items.Add(item);
            }
        }
    }

    /// <summary>
    /// Loads cloud models for a specific provider into the CloudModelCombo dropdown.
    /// Called when the cloud provider selection changes.
    /// </summary>
    private void LoadCloudModels(CloudTranscriptionProvider provider, string? preferredModelId = null)
    {
        CloudModelCombo.Items.Clear();

        var allModels = CloudTranscriptionModels.GetModelsForProvider(provider);
        var canonicalPreferredModelId = !string.IsNullOrEmpty(preferredModelId)
            ? CloudTranscriptionModels.ResolveModelAlias(preferredModelId, provider)
            : preferredModelId;

        if (!string.IsNullOrEmpty(canonicalPreferredModelId) &&
            CloudModelShowAllCheck.IsChecked != true &&
            !CloudTranscriptionModels.GetPopularModelsForProvider(provider)
                .Any(model => model.Id.Equals(canonicalPreferredModelId, StringComparison.OrdinalIgnoreCase)))
        {
            SetCloudModelShowAll(true);
        }

        var showAll = CloudModelShowAllCheck.IsChecked == true;
        var selectableModels = (showAll ? allModels : CloudTranscriptionModels.GetPopularModelsForProvider(provider))
            .Where(m => m.IsAvailable)
            .ToList();

        // Retired/unavailable models (e.g. ElevenLabs Scribe v1) are excluded from the
        // "pick a new one" list above, but if the Mode's CURRENT selection is one of
        // them, keep it visible here rather than silently falling through to
        // SelectedIndex = 0 below and switching the user's mode to a different model
        // out from under them.
        if (!string.IsNullOrEmpty(canonicalPreferredModelId) &&
            !selectableModels.Any(m => m.Id.Equals(canonicalPreferredModelId, StringComparison.OrdinalIgnoreCase)))
        {
            var currentModel = allModels.FirstOrDefault(
                m => m.Id.Equals(canonicalPreferredModelId, StringComparison.OrdinalIgnoreCase));
            if (currentModel != null)
            {
                selectableModels.Add(currentModel);
            }
        }

        var models = selectableModels;
        foreach (var model in models)
        {
            var item = new ComboBoxItem
            {
                Content = showAll || !model.IsPopular
                    ? model.DisplayName
                    : Loc.S("mode.editor.cloudModel.popularLabel", model.DisplayName),
                Tag = model.Id
            };
            CloudModelCombo.Items.Add(item);
        }

        if (!string.IsNullOrEmpty(canonicalPreferredModelId))
        {
            foreach (ComboBoxItem item in CloudModelCombo.Items)
            {
                if (item.Tag?.ToString()?.Equals(canonicalPreferredModelId, StringComparison.OrdinalIgnoreCase) == true)
                {
                    CloudModelCombo.SelectedItem = item;
                    return;
                }
            }
        }

        if (CloudModelCombo.Items.Count > 0)
        {
            CloudModelCombo.SelectedIndex = 0;
        }
    }

    private void CloudModelShowAllCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_isLoading || _isUpdatingCloudModels) return;

        var providerTag = (CloudProviderCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        var provider = CloudTranscriptionProviderExtensions.FromIdentifier(providerTag);
        var selectedModelId = (CloudModelCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        LoadCloudModels(provider, selectedModelId);
    }

    private void SetCloudModelShowAll(bool showAll)
    {
        _isUpdatingCloudModels = true;
        try
        {
            CloudModelShowAllCheck.IsChecked = showAll;
        }
        finally
        {
            _isUpdatingCloudModels = false;
        }
    }

    /// <summary>
    /// Handles cloud model selection change to update description text.
    /// </summary>
    private void CloudModelCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CloudModelCombo.SelectedItem is ComboBoxItem selected)
        {
            var modelId = selected.Tag?.ToString();
            var providerTag = (CloudProviderCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
            var provider = CloudTranscriptionProviderExtensions.FromIdentifier(providerTag);
            var model = CloudTranscriptionModels.GetById(modelId, provider);

            // Show description with pricing if available
            if (model != null)
            {
                var description = model.Description;
                if (model.PricePerMinute.HasValue)
                {
                    if (provider == CloudTranscriptionProvider.AssemblyAI
                        && model.Id.EndsWith("-medical", StringComparison.Ordinal))
                    {
                        description += $" - base ${model.PricePerMinute:F4}/min + separate Medical Mode add-on";
                    }
                    else
                    {
                        description += $" - ${model.PricePerMinute:F4}/min";
                    }
                }
                CloudModelDescText.Text = description;
            }
            else
            {
                CloudModelDescText.Text = "";
            }
        }
        else
        {
            CloudModelDescText.Text = "";
        }

        if (!_isLoading)
        {
            AutoSelectEnglishForModel();
            UpdateLanguagesForSelectedModel();
            UpdateAllWarnings();
        }
    }

    /// <summary>
    /// Handles cloud provider selection change.
    /// Updates the model dropdown, accuracy tier panel, and API key warning for the new provider.
    /// </summary>
    private void CloudProviderCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoading) return;

        ApplySelectedCloudProviderPanels();
        UpdateLanguagesForSelectedModel();
        UpdateAllWarnings();
    }

    private static bool IsLocalEngineSupported(string? localEngine)
    {
        return string.Equals(localEngine, "parakeet", StringComparison.OrdinalIgnoreCase)
            ? PlatformHelper.SupportsParakeetTranscription
            : PlatformHelper.SupportsWhisperTranscription;
    }

    /// <summary>
    /// Resolves the effective routed STT provider + model id from the current
    /// cloud picker selection. HyperWhisper Cloud is a tier wrapper: the outer
    /// provider is "hyperwhisper", but the real upstream provider is the selected
    /// accuracy tier's X-STT-Provider value and the model is the selected tier
    /// model (CloudTierModelCombo). For every other (BYOK) provider the model is
    /// the CloudModelCombo selection. The tier's X-STT-Provider value is mapped
    /// through <see cref="CloudTranscriptionProviderExtensions.FromCatalogSttProvider"/>,
    /// which is the only function that knows the catalog-only spellings
    /// (<c>azure-mai</c>, <c>gemini-transcribe</c>); a tier the catalog does not
    /// name still resolves to <see cref="CloudTranscriptionProvider.None"/>, so
    /// callers fall through to their default (full language list) branch.
    /// <paramref name="modelId"/> is
    /// never null (empty string when unselected, matching the X-STT-Model
    /// "provider default" convention).
    /// </summary>
    private void ResolveEffectiveCloudProviderAndModel(out CloudTranscriptionProvider provider, out string modelId)
    {
        // HyperWhisper Cloud is now its own source segment (not a CloudProviderCombo
        // entry): resolve the upstream provider + model from the accuracy tier and
        // tier model combo. Otherwise it's a BYOK provider from CloudProviderCombo.
        if (SelectedTranscriptionSource() == "hwcloud")
        {
            var tierId = SelectedCloudTierId();
            var sttProvider = Services.AppClassification.CloudSttCatalog.Shared.SttProviderForId(tierId);
            // FromCatalogSttProvider, NOT FromIdentifier: the catalog's
            // `sttProvider` is the backend dispatch key, a different namespace
            // from the identifiers we persist. `azure-mai` and
            // `gemini-transcribe` have no spelling in that other namespace, so
            // FromIdentifier answered None and every provider-keyed branch below
            // was skipped for those two tiers.
            provider = CloudTranscriptionProviderExtensions.FromCatalogSttProvider(sttProvider);
            modelId = (CloudTierModelCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? string.Empty;
            return;
        }

        var providerTag = (CloudProviderCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        provider = CloudTranscriptionProviderExtensions.FromIdentifier(providerTag);
        modelId = (CloudModelCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? string.Empty;
    }

    /// <summary>
    /// Shows the HyperWhisper Cloud transcription panels: the Engine (accuracy tier)
    /// picker + the per-tier Model picker. Used by the "HyperWhisper Cloud" source
    /// segment. The BYOK provider/model panels and the Gemini prompt are hidden.
    /// </summary>
    private void ApplyHwCloudTranscriptionPanels()
    {
        CloudProviderPanel.Visibility = Visibility.Collapsed;
        CloudModelPanel.Visibility = Visibility.Collapsed;
        GeminiCustomPromptPanel.Visibility = Visibility.Collapsed;

        CloudAccuracyPanel.Visibility = Visibility.Visible;

        var vendorKey = (CloudAccuracyCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();

        // Toggling the Source segment away and back must NOT reseed the tier model
        // or clear the domain — the user's prior HW Cloud selection is still held in
        // the (hidden) combos. Preserve and restore the current model + medical-domain
        // state so a non-default cloud model/domain isn't silently lost on a round-trip.
        // Only seed the catalog default when there was genuinely no prior selection.
        var preservedModelId = (CloudTierModelCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        var preservedTierId = SelectedCloudTierId();
        var preservedMedicalChecked = MedicalDomainCheck.IsChecked == true;

        LoadCloudTierModels(vendorKey, preferredModelId: preservedModelId, persistedTierId: preservedTierId);

        var tierId = SelectedCloudTierId();
        ApplyMedicalDomainVisibility(tierId, isCheckedFromStorage: preservedMedicalChecked);
        MedicalDomainCheck.IsChecked = preservedMedicalChecked
            && string.Equals(tierId, "assemblyAI", StringComparison.OrdinalIgnoreCase);
        UpdateCloudAccuracyDescription();

        // HyperWhisper Cloud needs no BYOK API key.
        UpdateApiKeyWarning("cloud", CloudTranscriptionProvider.HyperWhisperCloud);
    }

    /// <summary>
    /// Shows the BYOK ("Your provider") transcription panels for the provider selected
    /// in <see cref="CloudProviderCombo"/> (HyperWhisper Cloud is excluded from that
    /// list — it has its own source segment).
    /// </summary>
    private void ApplySelectedCloudProviderPanels()
    {
        CloudAccuracyPanel.Visibility = Visibility.Collapsed;

        if (CloudProviderCombo.SelectedItem is ComboBoxItem selected)
        {
            var providerTag = selected.Tag?.ToString();
            var provider = CloudTranscriptionProviderExtensions.FromIdentifier(providerTag);

            // Every provider shows the model row, including Grok, whose single
            // implicit model is listed as the one entry.
            CloudModelPanel.Visibility = Visibility.Visible;
            SetCloudModelShowAll(false);
            LoadCloudModels(provider);

            // Show Gemini custom prompt panel only for Gemini provider
            GeminiCustomPromptPanel.Visibility = provider == CloudTranscriptionProvider.Gemini
                ? Visibility.Visible : Visibility.Collapsed;

            UpdateApiKeyWarning("cloud", provider);
        }
    }

    /// <summary>
    /// Handles cloud accuracy tier selection change.
    /// Updates the description text for the selected tier.
    /// </summary>
    private void CloudAccuracyCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoading) return;

        // Switching company resets the model to that company's default and clears
        // any domain (medical) selection — they're tier-specific.
        var vendorKey = (CloudAccuracyCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        LoadCloudTierModels(vendorKey, preferredModelId: null, persistedTierId: null);
        RefreshCloudTierDependentUi();
    }

    /// <summary>
    /// Everything downstream of "which cloud tier + model is selected". Both the
    /// Provider and the Model combo can change the resolved tier (under a merged
    /// company row the MODEL decides it), so both handlers end here rather than
    /// each replaying the same tail — which is how the medical-domain refresh
    /// went missing from the model handler in the first place.
    /// </summary>
    private void RefreshCloudTierDependentUi()
    {
        // A domain (medical) is tier-specific, so it follows the resolved tier.
        ApplyMedicalDomainVisibility(SelectedCloudTierId(), isCheckedFromStorage: false);
        UpdateCloudTierModelDescription();
        // The credits caption and description are per-model.
        UpdateCloudAccuracyDescription();
        // Tier/model can flip catalog vocab support (Deepgram → Chirp 3 hides the
        // field; Scribe v2 → Scribe v1 likewise). Refresh the warning so the user
        // doesn't enter terms that the send-path gate will drop.
        UpdateAllWarnings();
        // The routed upstream provider (and the model within it) changes the
        // supported-language set, so re-filter the language picker.
        UpdateLanguagesForSelectedModel();
    }

    /// <summary>
    /// Populates <see cref="CloudTierModelCombo"/> with every model the selected
    /// COMPANY offers — spanning all of that company's tiers, so the merged
    /// "Google" row lists Chirp and Gemini models together. Preview and
    /// no-custom-vocabulary models get an inline hint. The combo stays an enabled
    /// dropdown even with one item, so the row never changes shape. Tag carries
    /// the X-STT-Model id;
    /// DataContext carries the owning tier id, which is the X-STT-Provider source.
    ///
    /// <paramref name="persistedTierId"/> is the tier the mode was SAVED with. It
    /// is authoritative when the saved model is missing or no longer in the
    /// catalog: without it a merged company row would seed the vendor group's
    /// first tier instead (Google → Chirp 3), silently re-tiering a stored
    /// <c>gemini</c> mode on the next save — different X-STT-Provider, different
    /// billing, custom vocabulary off. Pass null when the user is actively
    /// switching company, where landing on the group default IS the intent.
    /// </summary>
    private void LoadCloudTierModels(string? vendorKey, string? preferredModelId, string? persistedTierId)
    {
        _isUpdatingCloudTierModels = true;
        try
        {
            CloudTierModelCombo.Items.Clear();

            var catalog = Services.AppClassification.CloudSttCatalog.Shared;
            var models = catalog.ModelsForVendorKey(vendorKey);
            if (models.Count == 0)
            {
                CloudTierModelPanel.Visibility = Visibility.Collapsed;
                CloudTierModelDescText.Text = "";
                return;
            }

            CloudTierModelPanel.Visibility = Visibility.Visible;

            foreach (var entry in models)
            {
                var model = entry.Model;
                var label = model.DisplayName;
                if (model.PreviewStatus)
                    label = Loc.S("mode.editor.cloudModel.previewLabel", label);
                if (!model.SupportsCustomVocabulary)
                    label = Loc.S("mode.editor.cloudModel.noVocabularyLabel", label);

                CloudTierModelCombo.Items.Add(new ComboBoxItem
                {
                    Content = label,
                    // Empty-string ids (Grok) are preserved via Tag = "".
                    Tag = model.Id,
                    DataContext = entry.TierId
                });
            }

            // The tier to fall back on when there's no usable saved model: the
            // PERSISTED tier if it's still one of this company's tiers, else the
            // company's first tier. Resolving the persisted tier first is what
            // keeps a stored `gemini` mode on Gemini instead of re-tiering it to
            // the group default (Google Chirp 3).
            var group = catalog.VendorGroupForVendorKey(vendorKey);
            var fallbackTierId = group?.Entries
                .FirstOrDefault(e => string.Equals(e.Id, persistedTierId, StringComparison.OrdinalIgnoreCase))?.Id
                ?? group?.DefaultEntry.Id;

            // Select preferred (saved) model, else the fallback tier's default model.
            var targetId = !string.IsNullOrEmpty(preferredModelId)
                ? preferredModelId
                : catalog.DefaultModelIdForId(fallbackTierId);

            var match = FindCloudTierModelItem(targetId);
            if (match == null && !string.IsNullOrEmpty(preferredModelId))
            {
                // A saved id that left the lineup opens on its successor, never the
                // tier default: `nova-2-medical` must land on `nova-3-medical`, or
                // opening and saving the mode drops medical (Codex review, #3217).
                // The successor counts only when the SAVED tier lists it, and only that
                // tier's row is selected: an alias into a sibling tier (`gemini-2.0-flash`
                // under geminiTranscribe -> `gemini-3.8-flash` of tier gemini) would
                // change the route on Save, so it falls back to the tier default below.
                var successor = global::HyperWhisper.SharedCore.SharedCoreBridge
                    .CloudTierModelForSavedId(persistedTierId, preferredModelId);
                if (successor != null)
                    match = FindCloudTierModelItem(successor, persistedTierId);
            }
            if (match == null && !string.IsNullOrEmpty(preferredModelId))
            {
                // The saved model isn't offered by this company any more (retired
                // id, or a BYOK leftover). Land on the fallback tier's default
                // rather than the first item in the list, which for a merged row
                // would belong to a different tier than the one that was saved.
                match = FindCloudTierModelItem(catalog.DefaultModelIdForId(fallbackTierId));
            }

            CloudTierModelCombo.SelectedItem = match ?? (CloudTierModelCombo.Items.Count > 0
                ? (ComboBoxItem)CloudTierModelCombo.Items[0]
                : null);
        }
        finally
        {
            _isUpdatingCloudTierModels = false;
        }

        UpdateCloudTierModelDescription();
    }

    /// <summary>
    /// The model combo item whose Tag is <paramref name="modelId"/>, or null.
    /// Tag and id are compared as "" when null, so a mode that recorded no model
    /// still matches an item rather than throwing on the null.
    /// </summary>
    private ComboBoxItem? FindCloudTierModelItem(string? modelId, string? tierId)
    {
        foreach (ComboBoxItem item in CloudTierModelCombo.Items)
        {
            if (string.Equals(item.Tag?.ToString() ?? "", modelId ?? "", StringComparison.OrdinalIgnoreCase)
                && string.Equals(item.DataContext as string, tierId, StringComparison.OrdinalIgnoreCase))
                return item;
        }
        return null;
    }

    private ComboBoxItem? FindCloudTierModelItem(string? modelId)
    {
        foreach (ComboBoxItem item in CloudTierModelCombo.Items)
        {
            if (string.Equals(item.Tag?.ToString() ?? "", modelId ?? "", StringComparison.OrdinalIgnoreCase))
                return item;
        }
        return null;
    }

    private void CloudTierModelCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoading || _isUpdatingCloudTierModels) return;

        // Under a merged company row the model also decides the tier (Chirp vs
        // Gemini), so everything keyed on the tier has to follow the model.
        RefreshCloudTierDependentUi();
    }

    /// <summary>Updates the per-model description line under the tier model combo.</summary>
    private void UpdateCloudTierModelDescription()
    {
        var tierId = SelectedCloudTierId();
        var modelId = (CloudTierModelCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        var model = Services.AppClassification.CloudSttCatalog.Shared.GetModel(tierId, modelId);

        if (model == null)
        {
            CloudTierModelDescText.Text = "";
            return;
        }

        var parts = new List<string>();
        if (model.PreviewStatus) parts.Add(Loc.S("mode.editor.cloudModel.previewHint"));
        if (!model.SupportsCustomVocabulary) parts.Add(Loc.S("mode.editor.cloudModel.noVocabularyHint"));
        CloudTierModelDescText.Text = string.Join(" · ", parts);
    }

    /// <summary>
    /// Shows the medical-domain checkbox only for the AssemblyAI tier (Deepgram
    /// medical is a model choice, not a domain). When switching INTO AssemblyAI
    /// the checkbox is reset unless <paramref name="isCheckedFromStorage"/> says
    /// to honour a saved value.
    /// </summary>
    private void ApplyMedicalDomainVisibility(string? tierId, bool isCheckedFromStorage)
    {
        var isAssemblyAI = string.Equals(tierId, "assemblyAI", StringComparison.OrdinalIgnoreCase)
            && (CloudTierModelCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() != "dictation";
        MedicalDomainCheck.Visibility = isAssemblyAI ? Visibility.Visible : Visibility.Collapsed;
        if (!isAssemblyAI && (!isCheckedFromStorage || (CloudTierModelCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() == "dictation"))
        {
            // Leaving the only domain-capable tier clears the domain.
            MedicalDomainCheck.IsChecked = false;
        }
    }

    private void MedicalDomainCheck_Changed(object sender, RoutedEventArgs e)
    {
        // Persisted in SaveModeButton_Click. Toggling medical narrows the AssemblyAI
        // tier's supported languages to EN/ES/DE/FR (and restores them when cleared),
        // so re-filter the language picker.
        if (_isLoading) return;
        UpdateLanguagesForSelectedModel();
    }

    /// <summary>
    /// Updates the description text + credits/min caption for the selected cloud
    /// accuracy tier. The description falls back to the catalog display name when
    /// no localized string is present; credits reflect the SELECTED model.
    /// Credits sourced from <c>shared-app-classification/cloud-stt-catalog.json</c>.
    /// </summary>
    private void UpdateCloudAccuracyDescription()
    {
        if (CloudAccuracyCombo.SelectedItem is not ComboBoxItem)
        {
            CloudAccuracyCreditsPanel.Visibility = Visibility.Collapsed;
            CloudAccuracyDescText.Text = "";
            return;
        }

        var catalog = Services.AppClassification.CloudSttCatalog.Shared;
        // The description and credits describe the tier the selected MODEL routes
        // to, not the company row.
        var tier = SelectedCloudTierId();

        // Prefer a localized description; fall back to the catalog display name
        // so the 6 new tiers render even before translation strings land.
        // (Loc.S returns the key verbatim when missing, so detect that.)
        var descKey = $"modes.cloudAccuracy.{tier}.description";
        var desc = Loc.S(descKey);
        if (desc == descKey)
        {
            desc = catalog.GetById(tier)?.DisplayName ?? "";
        }
        CloudAccuracyDescText.Text = desc;

        // Credits caption reflects the currently selected model within the tier.
        var modelId = (CloudTierModelCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        var credits = catalog.CreditsPerMinuteForModel(tier, modelId);
        if (credits > 0)
        {
            CloudAccuracyCreditsText.Text = Services.AppClassification.CloudSttCatalog
                .FormatCreditsPerMinute(credits, Loc.S("modes.cloudAccuracy.creditsPerMinute"));
            CloudAccuracyCreditsPanel.Visibility = Visibility.Visible;
        }
        else
        {
            CloudAccuracyCreditsPanel.Visibility = Visibility.Collapsed;
        }
    }

    // =========================================================================
    // HYPERWHISPER CLOUD POST-PROCESSING ENGINE + MODEL
    // =========================================================================

    /// <summary>
    /// Populates the HyperWhisper Cloud post-processing Engine combo from the shared
    /// catalog (<c>CloudPpCatalog</c>), in catalog order, enabled engines only. The
    /// catalog's recommended engine (Anthropic today) is tagged "(Recommended)". The
    /// engine tag is the catalog engine id (the storage-key prefix). Mirrors macOS
    /// <c>CloudPostProcessingEngine.allCases</c> + <c>postProcessingEngineLabel</c>.
    /// </summary>
    private void LoadCloudPostProcessingEngines()
    {
        CloudPostProcessingEngineCombo.Items.Clear();
        foreach (var engine in CloudPostProcessingEngine.AllCases())
        {
            var label = engine.IsRecommended
                ? Loc.S("mode.editor.engine.recommendedLabel", engine.DisplayName)
                : engine.DisplayName;

            CloudPostProcessingEngineCombo.Items.Add(new ComboBoxItem
            {
                Content = label,
                Tag = engine.Id
            });
        }
    }

    /// <summary>The engine selected in the Engine combo (falls back to the catalog default).</summary>
    private CloudPostProcessingEngine SelectedCloudPostProcessingEngine()
    {
        var engineId = (CloudPostProcessingEngineCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        if (!string.IsNullOrEmpty(engineId))
            return new CloudPostProcessingEngine(engineId);

        var engines = CloudPostProcessingEngine.AllCases();
        return engines.FirstOrDefault(e => e.IsRecommended)
            ?? engines.FirstOrDefault()
            ?? CloudPostProcessingEngine.EngineFor(CloudPostProcessingModel.Fallback);
    }

    /// <summary>
    /// Repopulates the per-engine Model combo from the selected engine's enabled models
    /// (catalog order). The recommended engine's default model is tagged "(Recommended)".
    /// Each model tag is the provider-qualified storage value (the unit saved). Tries to
    /// preserve <paramref name="preferredModelId"/> (the engine-relative model id), else
    /// selects the engine's default. Mirrors macOS <c>postProcessingModelLabel</c>.
    /// </summary>
    private void LoadCloudPostProcessingModelsForEngine(string? preferredModelId = null)
    {
        CloudPostProcessingModelCombo.Items.Clear();

        var engine = SelectedCloudPostProcessingEngine();
        var models = engine.Models;
        if (models.Count == 0)
            return;

        foreach (var model in models)
        {
            var label = engine.IsRecommendedModel(model)
                ? Loc.S("mode.editor.engine.recommendedLabel", model.DisplayName)
                : model.DisplayName;

            CloudPostProcessingModelCombo.Items.Add(new ComboBoxItem
            {
                Content = label,
                Tag = model.StorageValue
            });
        }

        // Select the preferred model id within this engine, else the engine default.
        var target = !string.IsNullOrEmpty(preferredModelId)
            ? new CloudPostProcessingModel(engine.Id, preferredModelId!).StorageValue
            : engine.DefaultModel.StorageValue;

        ComboBoxItem? match = null;
        foreach (ComboBoxItem item in CloudPostProcessingModelCombo.Items)
        {
            if (item.Tag?.ToString() == target)
            {
                match = item;
                break;
            }
        }
        CloudPostProcessingModelCombo.SelectedItem = match
            ?? (CloudPostProcessingModelCombo.Items.Count > 0
                ? (ComboBoxItem)CloudPostProcessingModelCombo.Items[0]
                : null);
    }

    private void CloudPostProcessingEngineCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoading) return;
        // Switching engine seeds the model combo to that engine's default model.
        LoadCloudPostProcessingModelsForEngine();
    }

    /// <summary>
    /// Resolves the effective CloudPostProcessingModel from the current engine/model
    /// selection (model combo wins; falls back to the engine's default).
    /// </summary>
    private CloudPostProcessingModel SelectedCloudPostProcessingModel()
    {
        var modelTag = (CloudPostProcessingModelCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        if (!string.IsNullOrEmpty(modelTag))
            return CloudPostProcessingModelExtensions.FromString(modelTag);

        return SelectedCloudPostProcessingEngine().DefaultModel;
    }

    /// <summary>
    /// Selects the Engine + Model combos to match a stored CloudPostProcessingModel.
    /// Coerces a stored engine that's hidden (<c>enabled:false</c>) or unknown to the
    /// recommended (or first) engine's default, mirroring the macOS
    /// <c>ensureValidCloudPostProcessingModel()</c> guard so the combos can't blank.
    /// </summary>
    private void SelectCloudPostProcessingModel(CloudPostProcessingModel model)
    {
        var engines = CloudPostProcessingEngine.AllCases();

        // Engine no longer offered (hidden/unknown) → reset to the recommended
        // (or first) engine's default model.
        if (!engines.Any(e => e.Id == model.EngineId))
        {
            var fallbackEngine = engines.FirstOrDefault(e => e.IsRecommended) ?? engines.FirstOrDefault();
            model = fallbackEngine?.DefaultModel ?? CloudPostProcessingModel.Fallback;
        }

        foreach (ComboBoxItem item in CloudPostProcessingEngineCombo.Items)
        {
            if (item.Tag?.ToString() == model.EngineId)
            {
                CloudPostProcessingEngineCombo.SelectedItem = item;
                break;
            }
        }
        if (CloudPostProcessingEngineCombo.SelectedIndex == -1 && CloudPostProcessingEngineCombo.Items.Count > 0)
            CloudPostProcessingEngineCombo.SelectedIndex = 0;

        // Preserve the stored model id within the engine (falls back to the engine
        // default if that model is hidden/unknown).
        LoadCloudPostProcessingModelsForEngine(model.ModelId);
    }

    private void LoadLanguages()
    {
        LanguageCombo.Items.Clear();

        foreach (var lang in LanguageInfo.AllLanguages)
        {
            var item = new ComboBoxItem
            {
                Content = lang.DisplayName,
                Tag = lang.Code
            };
            LanguageCombo.Items.Add(item);
        }
    }

    // =========================================================================
    // EVENT HANDLERS
    // =========================================================================

    private void SourceSegment_Checked(object sender, RoutedEventArgs e)
    {
        if (_isLoading) return;

        var source = SelectedTranscriptionSource();
        // UpdateSourcePanels sets the API-key warning with the correct provider for
        // each source (HW Cloud → no key; BYOK → the combo provider; local → cleared).
        UpdateSourcePanels(source);
        // The Language row's visibility follows the SOURCE as well as the local
        // model: leaving an English-only local model (Parakeet v2, Whisper *.en)
        // for a cloud source must bring the picker back, and returning to one must
        // hide it and force English again (#1641). Runs before the list filter, in
        // the same order as LocalModelCombo_SelectionChanged, so the filter sees
        // the forced "en" and keeps it selected.
        AutoSelectEnglishForModel();
        UpdateLanguagesForSelectedModel();
        UpdateAllWarnings();
        UpdateSaveButtonState();
    }

    /// <summary>
    /// Shows the transcription model controls for the selected source segment:
    /// On-device → local model picker; HyperWhisper Cloud → Engine (tier) + Model;
    /// Your provider → BYOK provider + model. When switching INTO a cloud source,
    /// the CloudProvider context is set so downstream resolvers behave correctly.
    /// </summary>
    private void UpdateSourcePanels(string source)
    {
        switch (source)
        {
            case "ondevice":
                LocalModelPanel.Visibility = Visibility.Visible;
                CloudProviderPanel.Visibility = Visibility.Collapsed;
                CloudModelPanel.Visibility = Visibility.Collapsed;
                CloudAccuracyPanel.Visibility = Visibility.Collapsed;
                GeminiCustomPromptPanel.Visibility = Visibility.Collapsed;
                UpdateApiKeyWarning("local");
                break;

            case "hwcloud":
                LocalModelPanel.Visibility = Visibility.Collapsed;
                ParakeetLanguageWarning.Visibility = Visibility.Collapsed;
                CloudProviderPanel.Visibility = Visibility.Collapsed;
                ApplyHwCloudTranscriptionPanels();
                break;

            default: // "yourprovider"
                LocalModelPanel.Visibility = Visibility.Collapsed;
                ParakeetLanguageWarning.Visibility = Visibility.Collapsed;
                CloudProviderPanel.Visibility = Visibility.Visible;
                // Ensure a BYOK provider is selected (HyperWhisper was removed).
                if (CloudProviderCombo.SelectedIndex == -1 && CloudProviderCombo.Items.Count > 0)
                    CloudProviderCombo.SelectedIndex = 0;
                ApplySelectedCloudProviderPanels();
                break;
        }
    }

    private void UpdateLocalModelStatus()
    {
        if (LocalModelCombo.SelectedItem is not ComboBoxItem selected) return;

        var (engine, modelId) = ParseModelTag(selected.Tag?.ToString());

        if (engine == "parakeet")
        {
            var model = ParakeetModelInfo.AllModels.FirstOrDefault(m => m.Id == modelId);
            if (model != null)
            {
                var modelService = new ParakeetModelService();
                var isDownloaded = modelService.IsModelDownloaded(model);
                LocalModelStatusText.Text = isDownloaded
                    ? ReadyTextForParakeetFamily(model)
                    : "Model not downloaded. Go to Model Library to download.";
            }
        }
        else
        {
            var model = WhisperModelInfo.AllModels.FirstOrDefault(m => m.Type == modelId);
            if (model != null)
            {
                var modelService = new WhisperModelService();
                var isDownloaded = modelService.IsModelDownloaded(model);
                LocalModelStatusText.Text = isDownloaded
                    ? $"Ready - {model.RecommendedVramDisplay} VRAM"
                    : "Model not downloaded. Go to Home to download.";
            }
        }
    }

    private void LocalModelCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoading) return;

        UpdateLocalModelStatus();
        AutoSelectEnglishForModel();
        UpdateLanguagesForSelectedModel();
        UpdateAllWarnings();
        UpdateSaveButtonState();
    }

    private void UpdateParakeetLanguageWarning()
    {
        var tag = (LocalModelCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        var (engine, modelId) = ParseModelTag(tag);

        if (engine != "parakeet")
        {
            ParakeetLanguageWarning.Visibility = Visibility.Collapsed;
            return;
        }

        var model = ParakeetModelInfo.AllModels.FirstOrDefault(m => m.Id == modelId);
        var language = (LanguageCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();

        if (model == null)
        {
            ParakeetLanguageWarning.Visibility = Visibility.Collapsed;
            return;
        }

        if (model.IsEnglishOnly && language != "en")
        {
            ParakeetLanguageWarningText.Text = $"{model.DisplayName} supports English only. Language will be set to English.";
            ParakeetLanguageWarning.Visibility = Visibility.Visible;
        }
        else if (!model.IsEnglishOnly && !string.IsNullOrEmpty(language) && language != "auto" && !model.IsLanguageSupported(language))
        {
            ParakeetLanguageWarningText.Text = $"{model.DisplayName} does not support this language. Choose another local model or a cloud provider.";
            ParakeetLanguageWarning.Visibility = Visibility.Visible;
        }
        else
        {
            ParakeetLanguageWarning.Visibility = Visibility.Collapsed;
        }
    }

    private static string ReadyTextForParakeetFamily(ParakeetModelInfo model)
    {
        return model.Engine switch
        {
            ParakeetEngine.Qwen3 => "Ready - CPU inference",
            ParakeetEngine.NemotronMl => "Ready - CPU streaming",
            _ => PlatformHelper.IsArm64
                ? "Ready - CPU inference"
                : "Ready - DirectML acceleration with CPU fallback"
        };
    }

    // =========================================================================
    // PRESET HANDLING
    // =========================================================================

    private void PresetCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoading) return;

        if (PresetCombo.SelectedItem is ComboBoxItem selected)
        {
            var presetTag = selected.Tag?.ToString();
            PresetDescText.Text = PresetTypeExtensions.FromString(presetTag ?? "hyper").ToDescription();

            // Show/hide custom instructions panel
            CustomInstructionsPanel.Visibility = presetTag == "custom" ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    // =========================================================================
    // LANGUAGE HANDLING
    // =========================================================================

    private void LanguageCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoading) return;
        UpdateEnglishSpellingVisibility();
        UpdateNova3Warning();
        UpdateSaveButtonState();
    }

    /// <summary>
    /// Selects the English spelling item for a mode. A mode that has no stored
    /// value falls back to the system region's variant, so a new mode opens on
    /// the user's own spelling instead of always American.
    /// </summary>
    private void SelectEnglishSpelling(string? storedValue)
    {
        if (EnglishSpellingCombo.Items.Count == 0)
        {
            return;
        }

        var value = string.IsNullOrWhiteSpace(storedValue)
            ? EnglishSpellingRegionDefault.ForCurrentRegion()
            : storedValue;

        if (!TrySelectEnglishSpellingItem(value))
        {
            // Unrecognised stored value — fall back to the region default, then
            // to the first item so the combo is never left unselected.
            if (!TrySelectEnglishSpellingItem(EnglishSpellingRegionDefault.ForCurrentRegion()))
            {
                EnglishSpellingCombo.SelectedIndex = 0;
            }
        }
    }

    private bool TrySelectEnglishSpellingItem(string value)
    {
        foreach (ComboBoxItem item in EnglishSpellingCombo.Items)
        {
            if (item.Tag?.ToString() == value)
            {
                EnglishSpellingCombo.SelectedItem = item;
                return true;
            }
        }
        return false;
    }

    private void UpdateEnglishSpellingVisibility()
    {
        if (LanguageCombo.SelectedItem is ComboBoxItem selected)
        {
            var lang = selected.Tag?.ToString();
            // Show English spelling only for English or Auto-detect
            var isEnglishRelated = lang == "en" || lang == "auto" || string.IsNullOrEmpty(lang);
            var isPostProcessingEnabled = PostProcessingCheck.IsChecked == true;

            EnglishSpellingPanel.Visibility = (isEnglishRelated && isPostProcessingEnabled)
                ? Visibility.Visible
                : Visibility.Collapsed;
        }
    }

    // =========================================================================
    // PUNCTUATION / REMOVE TRAILING PERIOD HANDLING
    // =========================================================================

    private void PunctuationCheck_CheckedChanged(object sender, RoutedEventArgs e)
    {
        if (_isLoading) return;

        bool punctuationEnabled = PunctuationCheck.IsChecked == true;

        // Only toggle RemoveTrailingPeriod visibility when post-processing is enabled
        // (when post-processing is off, RemoveTrailingPeriod is always visible standalone)
        if (PostProcessingCheck.IsChecked == true)
        {
            RemoveTrailingPeriodCheck.Visibility = punctuationEnabled ? Visibility.Visible : Visibility.Collapsed;
        }

        if (!punctuationEnabled)
        {
            RemoveTrailingPeriodCheck.IsChecked = false;
        }
    }

    // =========================================================================
    // USER SYSTEM PROMPT HANDLING
    // =========================================================================

    private void UserPromptCheck_CheckedChanged(object sender, RoutedEventArgs e)
    {
        if (_isLoading) return;

        UserPromptPanel.Visibility = UserPromptCheck.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;

        if (UserPromptCheck.IsChecked != true)
        {
            UserPromptBox.Text = "";
        }
    }

    private void ClearPromptButton_Click(object sender, RoutedEventArgs e)
    {
        UserPromptBox.Text = "";
    }

    private void UserPromptBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        UserPromptCharCount.Text = $"{UserPromptBox.Text.Length}/8000";
    }

    private void GeminiCustomPromptBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        GeminiCustomPromptCharCount.Text = $"{GeminiCustomPromptBox.Text.Length}/2000";
        GeminiCustomPromptPlaceholder.Visibility = string.IsNullOrEmpty(GeminiCustomPromptBox.Text)
            ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// Updates the API key warning based on provider type and selected cloud provider.
    /// Shows a warning if the required API key is not configured.
    /// </summary>
    private void UpdateApiKeyWarning(string providerType, CloudTranscriptionProvider? cloudProvider = null)
    {
        if (providerType != "cloud")
        {
            ApiKeyWarning.Visibility = Visibility.Collapsed;
            return;
        }

        // Get selected cloud provider if not passed
        if (cloudProvider == null)
        {
            var selectedItem = CloudProviderCombo.SelectedItem as ComboBoxItem;
            var providerTag = selectedItem?.Tag?.ToString();
            cloudProvider = CloudTranscriptionProviderExtensions.FromIdentifier(providerTag);
        }

        // HyperWhisper Cloud and the HW-Cloud-routed providers (Azure MAI,
        // Google Chirp) don't require an API key.
        if (cloudProvider.HasValue && !cloudProvider.Value.RequiresApiKey())
        {
            ApiKeyWarning.Visibility = Visibility.Collapsed;
            return;
        }

        // Check if API key is configured for this provider (the shared key
        // map, issue #1220: shared post-processing key or own slot).
        bool hasKey = cloudProvider is { } provider && ApiKeyService.Instance.HasApiKey(provider);

        if (!hasKey)
        {
            var providerName = cloudProvider?.GetDisplayName() ?? "Cloud";
            ApiKeyWarning.Visibility = Visibility.Visible;
            ApiKeyWarningText.Text = $"{providerName} API key not configured. Add it in the Model Library API keys manager before using this provider.";
        }
        else
        {
            ApiKeyWarning.Visibility = Visibility.Collapsed;
        }
    }

    private void PostProcessingCheck_CheckedChanged(object sender, RoutedEventArgs e)
    {
        if (_isLoading) return;

        var ppEnabled = PostProcessingCheck.IsChecked == true;
        PostProcessingSettingsPanel.Visibility = ppEnabled ? Visibility.Visible : Visibility.Collapsed;

        if (ppEnabled)
        {
            if (PresetCombo.SelectedIndex == -1 && PresetCombo.Items.Count > 0)
                PresetCombo.SelectedIndex = 0;
            // Show the controls for the currently selected post-processing source.
            ApplyPostProcessingSourcePanels();
        }

        // Punctuation & capitalization are LLM instructions — hide when post-processing is off
        PunctuationCheck.Visibility = ppEnabled ? Visibility.Visible : Visibility.Collapsed;
        CapitalizationCheck.Visibility = ppEnabled ? Visibility.Visible : Visibility.Collapsed;

        if (!ppEnabled)
        {
            // Show remove trailing period standalone when post-processing is off
            RemoveTrailingPeriodCheck.Visibility = Visibility.Visible;
            PunctuationCheck.IsChecked = false;
            CapitalizationCheck.IsChecked = false;
            ScreenOCRCheck.IsChecked = false;
        }
        else
        {
            // When post-processing is on, remove trailing period follows punctuation toggle
            RemoveTrailingPeriodCheck.Visibility = PunctuationCheck.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        }

        // Update English spelling visibility when post-processing toggle changes
        UpdateEnglishSpellingVisibility();
        UpdateSaveButtonState();
    }

    /// <summary>
    /// Drives the post-processing model controls from the selected source segment:
    /// On-device → Local LLM model picker; HyperWhisper Cloud → Engine + Model;
    /// Your provider → BYOK provider + model. The PostProcessingProvider context is
    /// set here so the save path and warnings resolve correctly.
    /// </summary>
    private void PpSourceSegment_Checked(object sender, RoutedEventArgs e)
    {
        if (_isLoading) return;
        ApplyPostProcessingSourcePanels();
        UpdateSaveButtonState();
    }

    private void ApplyPostProcessingSourcePanels()
    {
        var source = SelectedPostProcessingSource();
        switch (source)
        {
            case "ondevice":
                // Local LLM: hide BYOK provider + HW-Cloud engine; show the model
                // picker populated with on-device GGUF models.
                PostProcessingProviderPanel.Visibility = Visibility.Collapsed;
                CloudPostProcessingModelPanel.Visibility = Visibility.Collapsed;
                PostProcessingModelPanel.Visibility = Visibility.Visible;
                LoadPostProcessingModels(PostProcessingProvider.LocalLlm);
                break;

            case "hwcloud":
                PostProcessingProviderPanel.Visibility = Visibility.Collapsed;
                PostProcessingModelPanel.Visibility = Visibility.Collapsed;
                LocalLlmOpenModelsSettingsButton.Visibility = Visibility.Collapsed;
                CloudPostProcessingModelPanel.Visibility = Visibility.Visible;
                break;

            default: // "yourprovider"
                CloudPostProcessingModelPanel.Visibility = Visibility.Collapsed;
                PostProcessingProviderPanel.Visibility = Visibility.Visible;
                if (PostProcessingProviderCombo.SelectedIndex == -1 && PostProcessingProviderCombo.Items.Count > 0)
                    PostProcessingProviderCombo.SelectedIndex = 0;
                ApplySelectedPostProcessingProviderPanels();
                break;
        }
    }

    private void PostProcessingProviderCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoading) return;
        // Only relevant for the "Your provider" source — the BYOK list excludes
        // HyperWhisper Cloud and Local LLM (both reached via source segments).
        if (SelectedPostProcessingSource() == "yourprovider")
        {
            ApplySelectedPostProcessingProviderPanels();
        }
        UpdateSaveButtonState();
    }

    /// <summary>
    /// Shows/populates the BYOK post-processing model picker for the provider selected
    /// in <see cref="PostProcessingProviderCombo"/>. Custom endpoints carry their model
    /// in the endpoint config, so the picker is hidden for them.
    /// </summary>
    private void ApplySelectedPostProcessingProviderPanels()
    {
        if (PostProcessingProviderCombo.SelectedItem is not ComboBoxItem selected) return;

        var providerStr = selected.Tag?.ToString();

        // Hide model selection for custom endpoints (model is in endpoint config)
        if (CustomPostProcessingEndpoint.IsCustomProviderString(providerStr))
        {
            PostProcessingModelPanel.Visibility = Visibility.Collapsed;
            LocalLlmOpenModelsSettingsButton.Visibility = Visibility.Collapsed;
        }
        else
        {
            PostProcessingModelPanel.Visibility = Visibility.Visible;
            var provider = PostProcessingProviderExtensions.FromString(providerStr ?? "");
            LoadPostProcessingModels(provider);
        }
    }

    /// <summary>
    /// Populates the post-processing provider ComboBox dynamically,
    /// including custom endpoints after a separator.
    /// </summary>
    private void LoadPostProcessingProviders()
    {
        _isLoading = true;

        // Keep the static XAML items (they are already in the ComboBox)
        // Just append custom endpoints after them

        // Remove any previously added custom endpoint items (separator + items)
        var itemsToRemove = new List<object>();
        bool foundSeparator = false;
        foreach (var item in PostProcessingProviderCombo.Items)
        {
            if (item is Separator)
            {
                foundSeparator = true;
                itemsToRemove.Add(item);
            }
            else if (foundSeparator)
            {
                itemsToRemove.Add(item);
            }
        }
        foreach (var item in itemsToRemove)
        {
            PostProcessingProviderCombo.Items.Remove(item);
        }

        // Add custom endpoints if any exist
        var customEndpoints = CustomEndpointManager.Instance.GetAllEndpoints();
        if (customEndpoints.Count > 0)
        {
            PostProcessingProviderCombo.Items.Add(new Separator());
            foreach (var endpoint in customEndpoints)
            {
                PostProcessingProviderCombo.Items.Add(new ComboBoxItem
                {
                    Content = endpoint.Name,
                    Tag = endpoint.ProviderString
                });
            }
        }

        _isLoading = false;
    }

    private void LoadPostProcessingModels(PostProcessingProvider provider)
    {
        PostProcessingModelCombo.Items.Clear();
        
        var models = LanguageModelInfo.GetModelsForProvider(provider);
        foreach (var model in models)
        {
            var content = model.DisplayName;
            if (provider == PostProcessingProvider.LocalLlm)
            {
                var localModel = LocalLlmModelInfo.GetById(model.Id);
                if (localModel != null)
                {
                    var modelService = new LocalLlmModelService();
                    var isDownloaded = modelService.IsModelDownloaded(localModel);
                    // Plan-aware: drops "(Recommended)" on machines whose local-LLM plan is CPU-only.
                    content = $"{LocalLlmGpuHelper.DisplayNameFor(localModel)} ({localModel.Size}){(isDownloaded ? "" : Loc.S("settings.models.localLlm.notDownloadedSuffix"))}";
                }
            }

            var item = new ComboBoxItem
            {
                Content = content,
                Tag = model.Id
            };
            PostProcessingModelCombo.Items.Add(item);
        }

        if (PostProcessingModelCombo.Items.Count > 0)
        {
            PostProcessingModelCombo.SelectedIndex = 0;
        }
    }

    private void PostProcessingModelCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (PostProcessingModelCombo.SelectedItem is ComboBoxItem selected)
        {
            var modelId = selected.Tag?.ToString();
            var model = LanguageModelInfo.GetById(modelId);
            // Local LLM is selected via the On-device source segment, not a provider-combo
            // item (ConfigureForArchitecture removes "local_llm" from the combo). Detect it
            // the same way as IsLocalLlmPostProcessingSelected() so the download-required
            // description + Open Models Settings button render for an undownloaded GGUF model.
            if (IsLocalLlmPostProcessingSelected())
            {
                var localModel = LocalLlmModelInfo.GetById(modelId);
                if (localModel != null)
                {
                    var modelService = new LocalLlmModelService();
                    var isDownloaded = modelService.IsModelDownloaded(localModel);
                    PostProcessingModelDescText.Text = isDownloaded
                        ? Loc.S("mode.editor.localLlm.readyDescription", localModel.Description)
                        : Loc.S("mode.editor.localLlm.downloadDescription", localModel.Description);
                    LocalLlmOpenModelsSettingsButton.Visibility = isDownloaded ? Visibility.Collapsed : Visibility.Visible;
                    UpdateSaveButtonState();
                    return;
                }
            }

            PostProcessingModelDescText.Text = model?.Description ?? "";
            LocalLlmOpenModelsSettingsButton.Visibility = Visibility.Collapsed;
            UpdateSaveButtonState();
        }
        else
        {
            PostProcessingModelDescText.Text = "";
            LocalLlmOpenModelsSettingsButton.Visibility = Visibility.Collapsed;
            UpdateSaveButtonState();
        }
    }

    private void LocalLlmOpenModelsSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        var selectedModelId = (PostProcessingModelCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        var settingsWindow = new Window
        {
            Title = Loc.S("settings.section.models"),
            Width = 720,
            Height = 760,
            Owner = this,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new ModelsSettingsPage()
        };

        // 760 DIP is taller than a 1080p work area at 175% (issue #1500).
        WindowWorkAreaFit.Attach(settingsWindow);
        settingsWindow.ShowDialog();

        LoadPostProcessingModels(PostProcessingProvider.LocalLlm);
        if (!string.IsNullOrEmpty(selectedModelId))
        {
            foreach (ComboBoxItem item in PostProcessingModelCombo.Items)
            {
                if (item.Tag?.ToString() == selectedModelId)
                {
                    PostProcessingModelCombo.SelectedItem = item;
                    break;
                }
            }
        }
        UpdateSaveButtonState();
    }

    private void SaveModeButton_Click(object sender, RoutedEventArgs e)
    {
        if (!HasValidDictationLanguage())
        {
            LanguageCombo.Focus();
            return;
        }

        // Re-read: the Local API can add a mode while this window is open.
        ReloadOtherModeNames();
        if (IsModeNameTaken())
        {
            UpdateSaveButtonState();
            ModeNameBox.Focus();
            return;
        }

        _mode.Name = ModeNameBox.Text.Trim();

        // Save preset
        if (PresetCombo.SelectedItem is ComboBoxItem presetItem)
        {
            _mode.Preset = presetItem.Tag?.ToString() ?? "hyper";
        }
        else if (string.IsNullOrEmpty(_mode.Preset) || _mode.Preset == "voiceToText")
        {
            _mode.Preset = "hyper";
        }

        // Save custom instructions (only relevant for Custom preset, but always save)
        _mode.CustomInstructions = CustomInstructionsBox.Text.Trim();

        var transcriptionSource = SelectedTranscriptionSource();
        _mode.ProviderType = transcriptionSource == "ondevice" ? "local" : "cloud";

        if (_mode.ProviderType == "cloud")
        {
            // The On-device arm below writes a local id into Model; put the cloud
            // sentinel back so macOS does not restore this mode as local (#1477).
            LocalModeModel.ApplyCloud(_mode);

            // HyperWhisper Cloud is its own source segment; "Your provider" is BYOK.
            if (transcriptionSource == "hwcloud")
            {
                _mode.CloudProvider = "hyperwhisper";
            }
            else if (CloudProviderCombo.SelectedItem is ComboBoxItem providerComboItem)
            {
                _mode.CloudProvider = providerComboItem.Tag?.ToString() ?? "openai";
            }

            if (_mode.CloudProvider == "hyperwhisper")
            {
                // HyperWhisper Cloud: the model axis is the per-tier model combo
                // (X-STT-Model) and the domain is the medical checkbox
                // (X-STT-Domain). The BYOK CloudModelCombo is hidden here.
                _mode.CloudTranscriptionModel = (CloudTierModelCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "";

                _mode.CloudTranscriptionDomain =
                    (MedicalDomainCheck.Visibility == Visibility.Visible && MedicalDomainCheck.IsChecked == true)
                        ? "medical"
                        : null;
            }
            // Grok stored an empty sentinel here until 2026-09-19, because an xAI
            // request named no model. Grok Voice Transcribe 2.0 gave `/v1/stt` a
            // `model` parameter, so grok takes the ordinary BYOK combo path below
            // and its one model is stored like every other vendor's.
            else if (CloudModelCombo.SelectedItem is ComboBoxItem cloudItem)
            {
                _mode.CloudTranscriptionModel = cloudItem.Tag?.ToString() ?? "gpt-transcribe";
                _mode.CloudTranscriptionDomain = null;
            }
            else
            {
                _mode.CloudTranscriptionDomain = null;
            }

            // Save the cloud accuracy tier (for HyperWhisper Cloud). The Provider
            // row is a company, so the tier comes from the selected model. The
            // Provider combo always has rows (LoadCloudTierProviders falls back to
            // the CloudAccuracyTier cases when the catalog is empty), so this
            // resolves for any selection; the guard only skips the "nothing
            // selected at all" case, where keeping the stored tier beats
            // overwriting it with FromString's Deepgram default.
            var selectedTierId = SelectedCloudTierId();
            if (!string.IsNullOrEmpty(selectedTierId))
            {
                _mode.CloudAccuracyTier = CloudAccuracyTierExtensions.FromString(selectedTierId).ToStorageValue();
            }

            // Save Gemini custom prompt
            var geminiPromptText = GeminiCustomPromptBox.Text?.Trim() ?? "";
            _mode.GeminiCustomPrompt = string.IsNullOrEmpty(geminiPromptText) ? null : geminiPromptText;
        }
        else
        {
            var tag = (LocalModelCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
            var (engine, modelId) = ParseModelTag(tag);
            _mode.LocalEngine = engine;

            if (engine == "parakeet")
            {
                _mode.LocalParakeetModel = modelId;
            }
            else
            {
                _mode.ModelType = modelId;
            }

            // A new mode is seeded Model = "cloud" / CloudProvider = "hyperwhisper"
            // (constructor above). Rewrite both so the row stops saying "cloud":
            // macOS and Linux route on those two fields when a backup crosses (#1477).
            LocalModeModel.ApplyOnDevice(_mode);
        }

        if (LanguageCombo.SelectedItem is ComboBoxItem langItem)
        {
            _mode.Language = langItem.Tag?.ToString() ?? "auto";
        }

        // Save text processing toggles (always save, regardless of post-processing state)
        _mode.Punctuation = PunctuationCheck.IsChecked == true;
        _mode.Capitalization = CapitalizationCheck.IsChecked == true;
        _mode.ProfanityFilter = ProfanityFilterCheck.IsChecked == true;
        _mode.EnableScreenOCR = ScreenOCRCheck.IsChecked == true;
        _mode.RemoveTrailingPeriod = RemoveTrailingPeriodCheck.IsChecked == true;

        // Save English spelling
        if (EnglishSpellingCombo.SelectedItem is ComboBoxItem spellingItem)
        {
            _mode.EnglishSpelling = spellingItem.Tag?.ToString() ?? "american";
        }

        // Save user system prompt
        _mode.UserSystemPrompt = UserPromptCheck.IsChecked == true ? UserPromptBox.Text.Trim() : "";

        // Always persist the HyperWhisper Cloud post-processing engine/model choice
        // so it survives switching the PP source segment away and back.
        _mode.CloudPostProcessingModel = SelectedCloudPostProcessingModel().ToStorageValue();

        if (PostProcessingCheck.IsChecked == true)
        {
            // The post-processing provider is driven by the source segment, not a
            // visible "HyperWhisper Cloud" combo item: On-device → Local LLM,
            // HyperWhisper Cloud → hyperwhispercloud, Your provider → BYOK combo.
            var ppSource = SelectedPostProcessingSource();
            if (ppSource == "ondevice")
            {
                _mode.PostProcessingProvider = PostProcessingProvider.LocalLlm.ToStringValue();
            }
            else if (ppSource == "hwcloud")
            {
                _mode.PostProcessingProvider = PostProcessingProvider.HyperWhisperCloud.ToStringValue();
            }
            else if (PostProcessingProviderCombo.SelectedItem is ComboBoxItem ppProviderItem)
            {
                _mode.PostProcessingProvider = ppProviderItem.Tag?.ToString();
            }

            _mode.PostProcessingMode = _mode.PostProcessingProvider == PostProcessingProvider.LocalLlm.ToStringValue()
                ? 2
                : 1;

            // Save language model (only meaningful for On-device + BYOK; HyperWhisper
            // Cloud uses CloudPostProcessingModel above). Keep the existing value when
            // the HW-Cloud source is active so switching providers preserves it.
            if (ppSource != "hwcloud" && PostProcessingModelCombo.SelectedItem is ComboBoxItem ppModelItem)
            {
                if (ppSource == "ondevice")
                {
                    _mode.LocalPostProcessingModel = ppModelItem.Tag?.ToString();
                }
                else
                {
                    _mode.LanguageModel = ppModelItem.Tag?.ToString();
                }
            }
        }
        else
        {
            _mode.PostProcessingMode = 0;
            _mode.EnableScreenOCR = false;
        }

        _mode.ModifiedDate = DateTime.UtcNow;

        if (_isCreateMode)
        {
            ModeService.Instance.SaveMode(_mode);
        }
        else
        {
            ModeService.Instance.UpdateMode(_mode);
        }

        DialogResult = true;
        Close();
    }

    private void DeleteModeButton_Click(object sender, RoutedEventArgs e)
    {
        var result = WpfMessageBox.Show(
            Loc.S("mode.editor.delete.confirm.message", _mode.Name),
            Loc.S("mode.editor.delete.confirm.title"),
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (result != MessageBoxResult.Yes) return;

        var deleted = ModeService.Instance.DeleteMode(_mode.Id);

        if (!deleted)
        {
            WpfMessageBox.Show(
                Loc.S("mode.editor.delete.cannotDelete.message"),
                Loc.S("mode.editor.delete.cannotDelete.title"),
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        DialogResult = true; // Treating delete as a successful "change" that requires parent refresh
        Close();
    }

    // =========================================================================
    // VOCABULARY & MODEL WARNINGS
    // =========================================================================

    /// <summary>
    /// Updates vocabulary warning visibility based on selected provider/model.
    /// Shows warning for providers that don't support custom vocabulary.
    /// </summary>
    private void UpdateVocabularyWarning()
    {
        bool showWarning = false;
        string warningText = Loc.S("mode.editor.warning.vocabularyUnsupported");

        var providerType = SelectedProviderType();

        if (providerType == "local")
        {
            var tag = (LocalModelCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
            var (engine, _) = ParseModelTag(tag);
            if (engine == "parakeet")
            {
                showWarning = true;
                warningText = Loc.S("mode.editor.warning.vocabularyUnsupported.parakeet");
            }
        }
        else if (providerType == "cloud")
        {
            // HyperWhisper Cloud is detected from the SOURCE segment, not the BYOK
            // provider combo — that combo no longer carries a "hyperwhisper" entry
            // (HW Cloud has its own source segment). When the HW Cloud source is
            // active the BYOK combo is irrelevant, so don't read it.
            var isHyperWhisperCloud = SelectedTranscriptionSource() == "hwcloud";
            var cloudProvider = isHyperWhisperCloud
                ? "hyperwhisper"
                : (CloudProviderCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
            var cloudModel = (CloudModelCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
            var cloudAccuracyTier = SelectedCloudTierId();

            // HW Cloud accuracy tiers: catalog flags whether the chosen tier +
            // model supports custom vocabulary (ElevenLabs Scribe v1 doesn't
            // while Scribe v2 does). Prefer the
            // per-model flag so the warning matches the send-path gate. If the
            // tier string is null/empty (initial render, catalog load failure)
            // suppress the warning rather than guess.
            var hwCloudModelId = (CloudTierModelCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
            var hwCatalog = Services.AppClassification.CloudSttCatalog.Shared;
            var hwModelKnown = isHyperWhisperCloud
                && !string.IsNullOrEmpty(cloudAccuracyTier)
                && !string.IsNullOrEmpty(hwCloudModelId)
                && hwCatalog.GetModel(cloudAccuracyTier, hwCloudModelId) != null;
            var cloudTierUnsupported = isHyperWhisperCloud
                && !string.IsNullOrEmpty(cloudAccuracyTier)
                && (hwModelKnown
                    ? !hwCatalog.ModelSupportsCustomVocabulary(cloudAccuracyTier, hwCloudModelId)
                    : !hwCatalog.SupportsCustomVocabulary(cloudAccuracyTier));
            if (cloudTierUnsupported)
            {
                showWarning = true;
            }
            // Your own provider (BYOK): the shared models catalog says per model
            // (#681). The generic warning text applies.
            else if (!isHyperWhisperCloud
                && ByokVocabularyUnsupported(
                    CloudTranscriptionProviderExtensions.FromIdentifier(cloudProvider), cloudModel))
            {
                showWarning = true;
            }
        }

        VocabularyWarning.Visibility = showWarning ? Visibility.Visible : Visibility.Collapsed;
        VocabularyWarningText.Text = warningText;
    }

    /// <summary>
    /// Whether a BYOK (your own provider) transcription model does NOT support
    /// custom vocabulary, read from <c>shared-models/models-catalog.json</c> (#681).
    ///
    /// True only when the catalog HAS a voice row for (provider, model) and that
    /// row says vocabulary is unsupported. <see cref="SharedModelsCatalog.SupportsCustomVocabulary"/>
    /// answers false on a catalog MISS, so asking it alone would warn on an empty
    /// or uncatalogued id; this suppresses the warning instead of guessing, the
    /// same rule the HyperWhisper Cloud branch follows. Row existence is read
    /// through <see cref="SharedModelsCatalog.DisplayName"/>, which is null only
    /// when the row is not catalogued (every cloud voice row carries a name, and
    /// SmokeTests asserts that for every registry row) or the core cannot answer.
    /// HyperWhisper Cloud and <see cref="CloudTranscriptionProvider.None"/> are
    /// never BYOK and always answer false.
    ///
    /// Static so SmokeTests can check it against the catalog without a window.
    /// </summary>
    internal static bool ByokVocabularyUnsupported(CloudTranscriptionProvider provider, string? modelId)
    {
        if (provider is CloudTranscriptionProvider.None or CloudTranscriptionProvider.HyperWhisperCloud)
            return false;
        if (string.IsNullOrEmpty(modelId))
            return false;

        var key = SharedModelsCatalog.CatalogKey(provider);
        if (SharedModelsCatalog.DisplayName(key, CatalogKind.Voice, modelId) is null)
            return false;
        return !SharedModelsCatalog.SupportsCustomVocabulary(key, CatalogKind.Voice, modelId);
    }

    /// <summary>
    /// Updates Nova-3 auto-detect warning visibility.
    /// Shows warning when using Deepgram Nova models with auto-detect language.
    /// </summary>
    private void UpdateNova3Warning()
    {
        var providerType = SelectedProviderType();
        // HyperWhisper Cloud is detected from the SOURCE segment, not the BYOK
        // provider combo — that combo no longer carries a "hyperwhisper" entry,
        // so the Nova-3 tier check below would never fire if read from it.
        var isHyperWhisperCloud = SelectedTranscriptionSource() == "hwcloud";
        var cloudProvider = isHyperWhisperCloud
            ? "hyperwhisper"
            : (CloudProviderCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        var cloudModel = (CloudModelCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        var language = (LanguageCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();

        bool show = providerType == "cloud"
            && ((cloudProvider == "deepgram" && cloudModel?.Contains("nova") == true)
                || (isHyperWhisperCloud && SelectedCloudTierId() == "deepgramNova3"))
            && (language == "auto" || string.IsNullOrEmpty(language));

        Nova3Warning.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// Updates all provider/model warnings.
    /// </summary>
    private void UpdateAllWarnings()
    {
        UpdateVocabularyWarning();
        UpdateParakeetLanguageWarning();
        UpdateNova3Warning();
    }

    /// <summary>
    /// Auto-selects English language for English-only local models and hides the
    /// language row; shows and enables it again for every other model and source.
    /// Every handler that can change the source or the local model must call this
    /// (#1641: the source segment did not, so the row stayed hidden on Cloud).
    /// </summary>
    private void AutoSelectEnglishForModel()
    {
        var providerType = SelectedProviderType();
        bool isEnglishOnly = false;

        if (providerType == "local")
        {
            var tag = (LocalModelCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
            var (engine, modelId) = ParseModelTag(tag);

            if (engine == "parakeet")
            {
                var model = ParakeetModelInfo.AllModels.FirstOrDefault(m => m.Id == modelId);
                if (model?.IsEnglishOnly == true)
                    isEnglishOnly = true;
            }
            else if (modelId?.EndsWith(".en") == true)
            {
                isEnglishOnly = true;
            }
        }

        if (isEnglishOnly)
        {
            SelectLanguage("en");
            LanguageCombo.IsEnabled = false;
            LanguagePanel.Visibility = Visibility.Collapsed;
        }
        else
        {
            LanguageCombo.IsEnabled = true;
            LanguagePanel.Visibility = Visibility.Visible;
        }
    }

    private void ReplaceLanguageItems(IEnumerable<LanguageInfo> languages)
    {
        var currentLang = (LanguageCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();

        LanguageCombo.Items.Clear();
        foreach (var lang in languages)
        {
            LanguageCombo.Items.Add(new ComboBoxItem { Content = lang.DisplayName, Tag = lang.Code });
        }

        bool found = false;
        if (!string.IsNullOrEmpty(currentLang))
        {
            foreach (ComboBoxItem item in LanguageCombo.Items)
            {
                if (item.Tag?.ToString() == currentLang) { LanguageCombo.SelectedItem = item; found = true; break; }
            }
        }
        if (!found) SelectLanguage("auto");
    }

    /// <summary>
    /// Filters the language dropdown based on the selected model.
    /// Parakeet v3 shows only its supported languages + Automatic.
    /// Whisper / Cloud restores the full 126-language list.
    /// English-only models are handled separately by AutoSelectEnglishForModel.
    /// </summary>
    private void UpdateLanguagesForSelectedModel()
    {
        var providerType = SelectedProviderType();

        if (providerType == "local")
        {
            var tag = (LocalModelCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
            var (engine, modelId) = ParseModelTag(tag);

            if (engine == "parakeet")
            {
                var model = ParakeetModelInfo.AllModels.FirstOrDefault(m => m.Id == modelId);
                if (model != null && !model.IsEnglishOnly)
                {
                    // Multilingual Parakeet: filter to supported languages
                    var supportedCodes = model.SupportedLanguages;
                    var filteredLanguages = LanguageInfo.AllLanguages.Where(lang =>
                        lang.Code == "auto" || supportedCodes.Contains(lang.Code, StringComparer.OrdinalIgnoreCase));
                    ReplaceLanguageItems(filteredLanguages);
                    return;
                }
                // English-only Parakeet: language picker is disabled by AutoSelectEnglishForModel,
                // but keep the full list so switching back to a multilingual model works
            }
        }

        if (providerType == "cloud")
        {
            // HyperWhisper Cloud is a tier wrapper: resolve the routed upstream
            // provider + model so the same per-provider language filtering the
            // BYOK branches use also runs for the cloud tier; otherwise the picker
            // shows the full list and lets the user save a language the routed
            // model can't handle. `isHyperWhisperCloud` selects the catalog-driven
            // fallback filter below for tiers without a dedicated branch here.
            // HyperWhisper Cloud is detected from the SOURCE segment, not the BYOK
            // provider combo — that combo no longer carries a "hyperwhisper" entry
            // (HW Cloud has its own source segment), so reading its tag would always
            // miss and skip every tier-specific filter below.
            var isHyperWhisperCloud = SelectedTranscriptionSource() == "hwcloud";
            ResolveEffectiveCloudProviderAndModel(out var cloudProvider, out var effectiveModelId);

            if (cloudProvider == CloudTranscriptionProvider.Soniox)
            {
                var supportedCodes = new HashSet<string>(LanguageInfo.SonioxAsyncLanguageCodes, StringComparer.OrdinalIgnoreCase);
                var filteredLanguages = LanguageInfo.AllLanguages.Where(lang => supportedCodes.Contains(lang.Code));
                ReplaceLanguageItems(filteredLanguages);
                return;
            }

            if (cloudProvider == CloudTranscriptionProvider.AssemblyAI)
            {
                var modelId = effectiveModelId;
                if (modelId == "dictation")
                {
                    var support = Services.SharedModelsCatalog.GetLanguageSupport("assemblyAI", CatalogKind.Voice, "dictation");
                    ReplaceLanguageItems(support.Codes.Select(code => new LanguageInfo(code, LanguageInfo.GetDisplayName(code))));
                    return;
                }

                // For the HyperWhisper Cloud AssemblyAI tier, Medical Mode is the
                // separate MedicalDomainCheck (X-STT-Domain), not a "-medical"
                // model id like the BYOK variants. Fold the checked domain into the
                // effective model id so the medical-language restriction below fires
                // for both encodings. Gate on isHyperWhisperCloud (mirrors macOS's
                // currentCloudProvider == .hyperwhisper guard): the checkbox state
                // leaks when the outer provider is switched to BYOK "assemblyai"
                // (the BYOK panel collapses but doesn't hide/uncheck it), so without
                // this gate BYOK AssemblyAI would be wrongly clamped to the 5
                // medical languages.
                if (isHyperWhisperCloud
                    && MedicalDomainCheck.Visibility == Visibility.Visible
                    && MedicalDomainCheck.IsChecked == true
                    && !modelId.EndsWith("-medical", StringComparison.Ordinal))
                {
                    modelId += "-medical";
                }

                string[]? filteredCodes = null;

                // Medical Mode add-on only supports EN/ES/DE/FR — for other
                // languages AssemblyAI silently skips the domain correction.
                if (modelId.EndsWith("-medical", StringComparison.Ordinal))
                {
                    filteredCodes = new[] { "auto", "en", "es", "de", "fr" };
                }
                if (filteredCodes != null)
                {
                    var supportedCodes = new HashSet<string>(filteredCodes, StringComparer.OrdinalIgnoreCase);
                    var filteredLanguages = LanguageInfo.AllLanguages.Where(lang => supportedCodes.Contains(lang.Code));
                    ReplaceLanguageItems(filteredLanguages);
                    return;
                }
            }

            if (cloudProvider == CloudTranscriptionProvider.Grok)
            {
                var filteredLanguages = LanguageInfo.AllLanguages.Where(lang =>
                    lang.Code == "auto" || GrokSttService.TryGetSupportedFormattingLanguageCode(lang.Code, out _));
                ReplaceLanguageItems(filteredLanguages);
                return;
            }

            // HyperWhisper Cloud Deepgram tier: the medical models
            // (nova-3-medical) are ENGLISH-ONLY (vendor-confirmed),
            // unlike the broad language set of the general models. The catalog-codes
            // fallback below keys on the TIER, not the model, so restrict to English
            // here before it runs. Gated on isHyperWhisperCloud (mirrors the
            // AssemblyAI-medical branch) so a leaked picker state can't clamp a BYOK
            // Deepgram selection.
            if (isHyperWhisperCloud
                && cloudProvider == CloudTranscriptionProvider.Deepgram
                && effectiveModelId.EndsWith("-medical", StringComparison.Ordinal))
            {
                var allowedMedical = new HashSet<string>(new[] { "auto", "en" }, StringComparer.OrdinalIgnoreCase);
                var filteredLanguages = LanguageInfo.AllLanguages.Where(lang => allowedMedical.Contains(lang.Code));
                ReplaceLanguageItems(filteredLanguages);
                return;
            }

            // HyperWhisper Cloud Azure MAI tier: the two models do NOT share a
            // language set. mai-transcribe-2.5 documents 65 locales, v2 60,
            // and `cloud-stt-catalog.json`'s provider-level `languages.codes` is
            // their UNION — so the tier-keyed fallback below would offer a v2
            // user the 5 codes only 2.5 has, and Azure would silently fall back
            // to auto-detect on each of them. The per-model split lives in
            // `shared-models/models-catalog.json` (`supportedLanguages`), which
            // is the same data macOS reads through STTLanguageTemplates; reading
            // it over the FFI here keeps the two heads on one source rather than
            // retyping the list.
            //
            // Mistral is the same shape: the tier list is the union of its rows'
            // `supportedLanguages`, so a per-model read keeps a future narrower row
            // narrow. (Both Voxtral 3 rows carry the same 52-code list today.)
            //
            // Deliberately scoped to these two. The tier branch below is NOT
            // generalised to per-model for every provider: nova-3-medical's
            // English-only clamp already sits above with its own vendor-confirmed
            // reasoning, and no other tier's per-model `supportedLanguages` rows
            // have been validated against these branches.
            if (isHyperWhisperCloud
                && cloudProvider is CloudTranscriptionProvider.MicrosoftAzureSpeech
                    or CloudTranscriptionProvider.Mistral)
            {
                // No tier model picked yet means the tier default runs.
                var perModelId = string.IsNullOrEmpty(effectiveModelId)
                    ? Services.AppClassification.CloudSttCatalog.Shared.DefaultModelIdForId(SelectedCloudTierId()) ?? string.Empty
                    : effectiveModelId;
                var perModelSupport = Services.SharedModelsCatalog.GetLanguageSupport(
                    Services.SharedModelsCatalog.CatalogKey(cloudProvider),
                    CatalogKind.Voice,
                    perModelId);

                // SupportsAll means the catalog does not carry this id — a stale
                // saved model, say. Fall through to the tier branch, which is
                // today's behaviour, so the picker degrades rather than empties.
                if (!perModelSupport.SupportsAll && perModelSupport.Codes.Count > 0)
                {
                    var allowedPerModel = new HashSet<string>(perModelSupport.Codes, StringComparer.OrdinalIgnoreCase)
                    {
                        "auto",
                    };

                    var filteredPerModel = LanguageInfo.AllLanguages
                        .Where(lang => allowedPerModel.Contains(lang.Code))
                        .ToList();

                    // Same safety net as the tier branch: never show a near-empty
                    // picker, fall through to the full list instead.
                    if (filteredPerModel.Count > 2)
                    {
                        ReplaceLanguageItems(filteredPerModel);
                        return;
                    }
                }
            }

            // HyperWhisper Cloud tiers without a dedicated branch above
            // (Deepgram, OpenAI, ElevenLabs, …): filter to the routed tier's
            // catalog-declared languages. The catalog stores upstream-native codes
            // in mixed formats (BCP-47 en-AU, ISO-639-2/3 eng, region variants
            // ar-AE), so we normalize to the picker's two-letter base via
            // PickerLanguageCodesForId before intersecting — intersecting the raw
            // codes would collapse e.g. ElevenLabs/Chirp to a 2-item list. Unknown
            // ("unverified") sets return null and fall through to the full list.
            if (isHyperWhisperCloud)
            {
                var tierId = SelectedCloudTierId();
                var allowed = Services.AppClassification.CloudSttCatalog.Shared.PickerLanguageCodesForId(tierId);
                if (allowed is { Count: > 0 })
                {
                    var filtered = LanguageInfo.AllLanguages
                        .Where(lang => allowed.Contains(lang.Code))
                        .ToList();

                    // Safety net: never show a near-empty picker. If normalization
                    // collapsed the set to ~just "auto" (a malformed/unmappable
                    // catalog entry), fall through to the full list — matching the
                    // macOS "miss → full list" semantics — rather than regress.
                    if (filtered.Count > 2)
                    {
                        ReplaceLanguageItems(filtered);
                        return;
                    }
                }
            }
        }

        // Whisper or Cloud: restore full language list if it was filtered
        if (LanguageCombo.Items.Count < LanguageInfo.AllLanguages.Length)
        {
            ReplaceLanguageItems(LanguageInfo.AllLanguages);
        }
    }

    private void SelectLanguage(string languageCode)
    {
        foreach (ComboBoxItem item in LanguageCombo.Items)
        {
            if (item.Tag?.ToString() == languageCode)
            {
                LanguageCombo.SelectedItem = item;
                break;
            }
        }
    }
}
