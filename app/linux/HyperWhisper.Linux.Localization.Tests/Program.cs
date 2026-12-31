using System.ComponentModel;
using System.Globalization;
using Avalonia.Media;
using HyperWhisper.Localization;
using HyperWhisper.Linux.Localization;
using System.Text.RegularExpressions;
using System.Xml.Linq;

var tests = new (string Name, Action Run)[]
{
    ("en de ar and zh-Hans resolve", SmokeCulturesResolve),
    ("missing culture and key fall back safely", MissingCultureAndKeyFallBack),
    ("runtime culture switch updates bindings", RuntimeCultureSwitchUpdatesBindings),
    ("RTL maps to Avalonia flow direction", RtlFlowDirectionMaps),
    ("format arguments are validated", FormatArgumentsAreValidated),
    ("cleanup counts agree with both nouns", CleanupCounts),
    ("provider and model identifiers remain opaque", IdentifiersRemainOpaque),
    ("disposed resources detach and clear notifications", DisposedResourcesDetach),
    ("disposed bridge releases subscribers", DisposedBridgeReleasesSubscribers),
    ("compacting subscriptions raises one notification no binding reads", CompactSubscriptionsRaisesOneUnboundNotification),
    ("UI status codes have translations and keep validation details", StatusTranslations),
    ("every Linux key falls back in every supported locale", LinuxCatalogFallbacks),
    ("every supported locale translates all Linux status and reusable keys", LinuxSatelliteCompleteness),
    ("every Linux translation keeps the English placeholders", LinuxTranslationsKeepPlaceholders),
    ("a Linux text without a translation falls back to English", LinuxSpecificFallbackIsExplicit),
    ("every Linux-only text a window or the tray shows is translated", VisibleLinuxTextsAreTranslated),
    ("production XAML contains no localizable literals", ProductionXamlHasNoLocalizableLiterals),
    ("production code uses catalogued user feedback", ProductionCodeUsesCataloguedFeedback),
    ("settings pages carry no Windows-only control or copy", SettingsPagesMatchWindowsSurface),
    ("the Local API preferred port is wired to commit once, on every path", LocalApiPortCommitWiringIsIntact),
    ("the main window asks for no frame and carries its own resize, maximise and caption controls", MainWindowHasNoWindowManagerFrame),
    ("confirm and notice button labels are centred", ConfirmButtonLabelsAreCentred),
    ("modal dialogs request keyboard focus when opened", DialogsActivateOnOpen),
    ("tray labels are catalogued with RTL metadata", TrayLabelsAreCatalogued),
    ("startup culture selection is bounded", StartupCultureSelectionIsBounded),
};

var failures = 0;
foreach (var test in tests)
{
    try
    {
        test.Run();
        Console.WriteLine($"PASS {test.Name}");
    }
    catch (Exception exception)
    {
        failures++;
        Console.WriteLine($"FAIL {test.Name}: {exception.Message}");
    }
}

Console.WriteLine($"{tests.Length - failures}/{tests.Length} tests passed");
return failures == 0 ? 0 : 1;

static void SmokeCulturesResolve()
{
    using var bridge = new AvaloniaLocalizationBridge(CultureInfo.GetCultureInfo("en"));
    Equal("Cancel", bridge.GetRequired("common.cancel"), "English");
    foreach (var cultureName in new[] { "de", "ar", "zh-Hans" })
    {
        bridge.SetCulture(CultureInfo.GetCultureInfo(cultureName));
        NotBlank(bridge.GetRequired("common.cancel"), cultureName);
        NotEqual("Cancel", bridge.GetRequired("common.cancel"), cultureName);
    }
}

static void MissingCultureAndKeyFallBack()
{
    using var bridge = new AvaloniaLocalizationBridge(CultureInfo.GetCultureInfo("en-NZ"));
    Equal("General", bridge.GetRequired("settings.nav.general"), "unsupported regional culture");
    Equal("linux.missing.key", bridge["linux.missing.key"], "dynamic missing key");
    Throws<KeyNotFoundException>(() => bridge.GetRequired("linux.missing.key"));
    Throws<KeyNotFoundException>(() => bridge.Bind("linux.missing.key"));
}

static void RuntimeCultureSwitchUpdatesBindings()
{
    using var bridge = new AvaloniaLocalizationBridge(CultureInfo.GetCultureInfo("en"));
    using var resource = bridge.Bind("common.cancel");
    var before = resource.Value;
    var resourceChanges = 0;
    var bridgeChanges = new List<string?>();
    resource.PropertyChanged += (_, args) =>
    {
        if (args.PropertyName == nameof(LocalizedResource.Value)) resourceChanges++;
    };
    bridge.PropertyChanged += (_, args) => bridgeChanges.Add(args.PropertyName);

    bridge.SetCulture(CultureInfo.GetCultureInfo("de"));

    NotEqual(before, resource.Value, "bound value");
    Equal(1, resourceChanges, "resource notification count");
    True(bridgeChanges.Contains(nameof(AvaloniaLocalizationBridge.Culture)), "culture notification");
    True(bridgeChanges.Contains(nameof(AvaloniaLocalizationBridge.FlowDirection)), "flow notification");
    True(bridgeChanges.Contains("Item[]"), "indexer notification");

    bridge.SetCulture(CultureInfo.GetCultureInfo("de"));
    Equal(1, resourceChanges, "unchanged culture does not notify");
}

static void RtlFlowDirectionMaps()
{
    using var bridge = new AvaloniaLocalizationBridge(CultureInfo.GetCultureInfo("de"));
    Equal(FlowDirection.LeftToRight, bridge.FlowDirection, "German");
    bridge.SetCulture(CultureInfo.GetCultureInfo("ar"));
    Equal(FlowDirection.RightToLeft, bridge.FlowDirection, "Arabic");
    bridge.SetCulture(CultureInfo.GetCultureInfo("zh-Hans"));
    Equal(FlowDirection.LeftToRight, bridge.FlowDirection, "Simplified Chinese");
}

static void CleanupCounts()
{
    using var bridge = new AvaloniaLocalizationBridge(CultureInfo.GetCultureInfo("en"));
    foreach (var (rows, files, expected) in new[]
    {
        (1, 0, "1 transcript and 0 audio files"),
        (1, 1, "1 transcript and 1 audio file"),
        (0, 1, "0 transcripts and 1 audio file"),
        (2, 3, "2 transcripts and 3 audio files"),
    })
        Contains($"; {expected} removed.", bridge.FormatLastCleanup(DateTime.Now, rows, files), "last cleanup");
}

static void FormatArgumentsAreValidated()
{
    using var bridge = new AvaloniaLocalizationBridge(CultureInfo.GetCultureInfo("de"));
    using var resource = bridge.BindFormat("settings.models.empty.filtered", "Vulkan");
    Contains("Vulkan", resource.Value, "formatted binding");
    Throws<LocalizationFormatException>(() => bridge.Format("settings.models.empty.filtered"));
    Throws<LocalizationFormatException>(() => bridge.BindFormat("settings.models.empty.filtered", "one", "two"));
}

static void IdentifiersRemainOpaque()
{
    Equal("openai", AvaloniaLocalizationBridge.ProviderIdentifier("openai"), "provider");
    Equal("whisper-1", AvaloniaLocalizationBridge.ModelIdentifier("whisper-1"), "model");
    Throws<ArgumentException>(() => AvaloniaLocalizationBridge.ProviderIdentifier(" "));
}

static void DisposedResourcesDetach()
{
    using var bridge = new AvaloniaLocalizationBridge(CultureInfo.GetCultureInfo("en"));
    var resource = bridge.Bind("common.cancel");
    var notifications = 0;
    resource.PropertyChanged += OnChanged;
    resource.Dispose();
    resource.Dispose();

    bridge.SetCulture(CultureInfo.GetCultureInfo("de"));

    Equal(0, notifications, "notification after disposal");
    Throws<ObjectDisposedException>(() => _ = resource.Value);
    return;

    void OnChanged(object? sender, PropertyChangedEventArgs args) => notifications++;
}

static void CompactSubscriptionsRaisesOneUnboundNotification()
{
    using var bridge = new AvaloniaLocalizationBridge(CultureInfo.GetCultureInfo("en"));
    using var resource = bridge.Bind("common.cancel");
    var resourceChanges = 0;
    var bridgeChanges = new List<string?>();
    resource.PropertyChanged += (_, _) => resourceChanges++;
    bridge.PropertyChanged += (_, args) => bridgeChanges.Add(args.PropertyName);

    bridge.CompactSubscriptions();

    Equal(1, bridgeChanges.Count, "compact notification count");
    var name = bridgeChanges[0];
    NotBlank(name ?? string.Empty, "compact property name");
    True(name is not ("Item[]" or nameof(AvaloniaLocalizationBridge.Culture)
        or nameof(AvaloniaLocalizationBridge.FlowDirection)), $"compact name {name} is read by no binding");
    Equal(0, resourceChanges, "bound resources do not re-read on compaction");

    bridge.Dispose();
    bridge.CompactSubscriptions();
    Equal(1, bridgeChanges.Count, "disposed bridge raises nothing");
}

static void DisposedBridgeReleasesSubscribers()
{
    var bridge = new AvaloniaLocalizationBridge(CultureInfo.GetCultureInfo("en"));
    using var resource = bridge.Bind("common.cancel");
    bridge.Dispose();
    bridge.Dispose();
    Throws<ObjectDisposedException>(() => bridge.SetCulture(CultureInfo.GetCultureInfo("de")));
    Throws<ObjectDisposedException>(() => _ = resource.Value);
}

static void LinuxCatalogFallbacks()
{
    foreach (var culture in PortableLocalizer.SupportedCultures.Prepend(CultureInfo.GetCultureInfo("en")))
    {
        using var bridge = new AvaloniaLocalizationBridge(culture);
        foreach (var key in AvaloniaLocalizationBridge.LinuxCatalogKeys)
            NotBlank(bridge.GetRequired(key), $"{culture.Name}:{key}");
    }
}

static void StatusTranslations()
{
    using var german = new AvaloniaLocalizationBridge(CultureInfo.GetCultureInfo("de"));
    Equal("Die Sicherungsdatei konnte nicht gelesen werden.", german.StatusMessage("backup.read_failed", "fallback"),
        "unreadable backup");
    const string detail = "The universal backup failed validation at modes[0].id.";
    Equal($"Die Sicherung ist ungültig. ({detail})", german.StatusMessage("backup.invalid", detail), "core detail");
    Equal("fallback", german.StatusMessage("unknown.code", "fallback"), "unknown error");
    foreach (var code in new[] { "credential.write_failed", "credential.delete_failed", "private_file_write_failed",
        "private_file_delete_failed", "settings.invalid_json", "local_api.bind", "sound_effects.invalid_volume",
        "autostart.executable_missing", "storage.path_unwritable", "clipboard_unavailable", "injection_disposed" })
        NotEqual("fallback", german.StatusMessage(code, "fallback"), $"untranslated platform error {code}");

    var sources = Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "StatusSources"), "*.cs");
    var codes = sources.SelectMany(file => Regex.Matches(File.ReadAllText(file),
        """(?:Failure\(|ModeRuleViolationException\(|Status\.(?:Success|Busy)\("[^"]*",)\s*"([a-z_]+\.[a-z_]+)(?=")""")
        .Select(match => match.Groups[1].Value)).ToHashSet();
    foreach (var prefix in new[] { "backup", "credentials", "settings", "modes" })
        True(codes.Any(code => code.StartsWith(prefix + ".")), $"missing status sources for {prefix}");
    foreach (var code in codes)
        True(AvaloniaLocalizationBridge.LinuxCatalogKeys.Contains("linux.uiStatus." + code), $"uncatalogued status {code}");
}

static void LinuxSatelliteCompleteness()
{
    var statuses = AvaloniaLocalizationBridge.LinuxCatalogKeys.Where(key => key.StartsWith("linux.uiStatus.", StringComparison.Ordinal)).ToHashSet();
    IReadOnlySet<string>? expected = null;
    foreach (var culture in PortableLocalizer.SupportedCultures)
    {
        var keys = AvaloniaLocalizationBridge.LinuxTranslatedKeys(culture);
        True(keys.Count >= 7, $"{culture.Name} Linux satellite is incomplete");
        using var bridge = new AvaloniaLocalizationBridge(culture);
        foreach (var key in statuses)
        {
            True(keys.Contains(key), $"{culture.Name} is missing {key}");
            var code = key["linux.uiStatus.".Length..];
            NotEqual("fallback", bridge.StatusMessage(code, "fallback"), $"{culture.Name} falls back for {code}");
        }
        expected ??= keys;
        True(expected.SetEquals(keys), $"{culture.Name} translated key set differs");
        // #3236: the window caption's Maximize/Restore pair is hand-translated in every locale.
        foreach (var key in new[] { "linux.window.caption.maximize", "linux.window.caption.restore" })
            True(keys.Contains(key), $"{culture.Name} has no translation for {key}");
    }
    foreach (var cultureName in new[] { "de", "ar", "zh-Hans" })
    {
        using var bridge = new AvaloniaLocalizationBridge(CultureInfo.GetCultureInfo(cultureName));
        NotEqual("Import", bridge.GetRequired("linux.ui.import"), $"{cultureName} exact reused translation");
    }
}

static void LinuxTranslationsKeepPlaceholders()
{
    static string Placeholders(string value) =>
        string.Join(",", Regex.Matches(value, @"\{\d+\}").Select(match => match.Value).Order(StringComparer.Ordinal));
    using var english = new AvaloniaLocalizationBridge(CultureInfo.GetCultureInfo("en"));
    foreach (var culture in PortableLocalizer.SupportedCultures)
    {
        using var bridge = new AvaloniaLocalizationBridge(culture);
        foreach (var key in AvaloniaLocalizationBridge.LinuxTranslatedKeys(culture))
            Equal(Placeholders(english.GetRequired(key)), Placeholders(bridge.GetRequired(key)), $"{culture.Name} {key}");
    }
}

static void LinuxSpecificFallbackIsExplicit()
{
    foreach (var cultureName in new[] { "de", "ar", "zh-Hans" })
    {
        var culture = CultureInfo.GetCultureInfo(cultureName);
        using var bridge = new AvaloniaLocalizationBridge(culture);
        True(!AvaloniaLocalizationBridge.LinuxTranslatedKeys(culture).Contains("linux.endpoint.tab.ollama"),
            $"{cultureName} a product name was marked translated");
        Equal("Ollama",
            bridge.GetRequired("linux.endpoint.tab.ollama"), $"{cultureName} invariant fallback");
    }

    using var arabic = new AvaloniaLocalizationBridge(CultureInfo.GetCultureInfo("ar"));
    Equal(FlowDirection.RightToLeft, arabic.FlowDirection, "Arabic satellite RTL flow");
}

static void VisibleLinuxTextsAreTranslated()
{
    // Signs and product names read the same in every language.
    var same = new HashSet<string>(StringComparer.Ordinal)
    {
        "linux.overlay.success_glyph", "linux.overlay.copy_glyph", "linux.overlay.secure_glyph",
        "linux.ui.linux.1.0", "linux.endpoint.tab.lmstudio", "linux.endpoint.tab.ollama", "linux.endpoint.test.httpError",
    };
    var catalog = AvaloniaLocalizationBridge.LinuxCatalogKeys.ToHashSet(StringComparer.Ordinal);
    var used = Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "LocalizationSurface"))
        .SelectMany(path => Regex.Matches(File.ReadAllText(path), @"[\[""](?<key>linux\.[A-Za-z0-9_.]+)[\]""]"))
        .Select(match => match.Groups["key"].Value).Where(key => catalog.Contains(key) && !same.Contains(key)).ToHashSet(StringComparer.Ordinal);
    True(used.Count > 150, $"only {used.Count} Linux texts were found in the windows and the tray");
    foreach (var culture in PortableLocalizer.SupportedCultures)
    {
        var translated = AvaloniaLocalizationBridge.LinuxTranslatedKeys(culture);
        var missing = used.Where(key => !translated.Contains(key)).Order(StringComparer.Ordinal).ToArray();
        True(missing.Length == 0, $"{culture.Name} shows English for {string.Join(", ", missing.Take(5))}");
    }
}

static void ProductionXamlHasNoLocalizableLiterals()
{
    var directory = Path.Combine(AppContext.BaseDirectory, "LocalizationSurface");
    var allowedOpaqueValues = new HashSet<string>(StringComparer.Ordinal)
    {
        // "H" is the brand mark on the About page and "·" separates the two halves of a history
        // row, the same way Windows writes Text=" · ". Neither is copy, so neither is translated.
        // The Vocabulary key caps read "Ctrl" and the return arrow on every locale, the way a
        // keyboard is labelled; "›" is the Getting-started row chevron and " · " is the same
        // separator Windows writes as Text=" · ". None of the five is copy.
        // "−" and "+" are the two halves of the clipboard restore-delay stepper, the arithmetic
        // signs Windows also writes as literal Content. Neither is copy.
        "!", "✨", "×", "·", " · ", "›", "↵", "Ctrl", "H", "−", "+",
        "WAV, MP3, M4A, FLAC, AAC, MP4, MOV…", "/path/to/vocabulary.tsv",
        "gpt-5.6-luna", "anthropic:claude-haiku-4-5", "gemma-4-E2B-it-Q4_K_M.gguf",
        "https://host/v1/chat/completions", "auto",
    };
    var attribute = new Regex("(?:Title|Text|Content|PlaceholderText|Header)=\\\"(?<value>[^\\\"]+)\\\"",
        RegexOptions.CultureInvariant);
    foreach (var path in Directory.GetFiles(directory, "*.axaml"))
    {
        var source = File.ReadAllText(path);
        True(!source.Contains("StringFormat=", StringComparison.Ordinal), $"hard-coded StringFormat in {path}");
        foreach (Match match in attribute.Matches(source))
        {
            var value = match.Groups["value"].Value;
            True(value.StartsWith('{') || allowedOpaqueValues.Contains(value),
                $"localizable literal '{value}' in {path}");
        }
    }
}

static void ProductionCodeUsesCataloguedFeedback()
{
    var source = File.ReadAllText(Path.Combine(AppContext.BaseDirectory,
        "LocalizationSurface", "MainWindow.axaml.cs"));
    string[] forbidden =
    [
        "Title = \\\"", "new FilePickerFileType(\\\"", "PlatformStatusText.Text = $\\\"",
        "PlatformStatusText.Text += $\\\"", "SetStorageText(\\\"StorageStatusText\\\", \\\"",
    ];
    foreach (var value in forbidden)
        True(!source.Contains(value, StringComparison.Ordinal), $"uncatalogued feedback pattern: {value}");
}

static void SettingsPagesMatchWindowsSurface()
{
    var source = File.ReadAllText(Path.Combine(AppContext.BaseDirectory,
        "LocalizationSurface", "MainWindow.axaml"));

    // The settings pages must carry no control Windows does not draw. Windows has no word
    // timestamp switch anywhere (it keeps the value as opaque JSON: Models/UniversalBackupModels
    // .cs:144-149) and no default-language box on any settings page, so neither does this app.
    // Word timestamps are stored unconditionally, which is what the shared default already does.
    True(!source.Contains("SettingsStoreWordTimestamps", StringComparison.Ordinal),
        "the word timestamp checkbox is back; Windows has no such control");
    True(!source.Contains("SettingsLanguageInput", StringComparison.Ordinal),
        "the default-language box is back; Windows picks a language per mode, not per app");

    // The app only reads which version is announced, so the switch is back, with the Windows words.
    True(source.Contains("Settings.AutoUpdateEnabled", StringComparison.Ordinal)
        && source.Contains("[settings.general.autoUpdate.title]", StringComparison.Ordinal),
        "the switch for the automatic update check is missing");

    // Copy that names another platform is worse than no copy. The shared
    // settings.output.hideClipboardHistory.subtitle says "Windows clipboard history", so the page
    // must resolve the Linux override instead of the shared key.
    True(!source.Contains("[settings.output.hideClipboardHistory.subtitle]", StringComparison.Ordinal),
        "the clipboard-history row uses the shared subtitle, which names Windows");
    True(source.Contains("[linux.settings.output.hideClipboardHistory.subtitle]", StringComparison.Ordinal),
        "the clipboard-history row is missing its Linux subtitle override");

    using var bridge = new AvaloniaLocalizationBridge(CultureInfo.GetCultureInfo("en"));
    var subtitle = bridge.GetRequired("linux.settings.output.hideClipboardHistory.subtitle");
    Contains("clipboard history", subtitle, "clipboard subtitle");
    True(!subtitle.Contains("Windows", StringComparison.OrdinalIgnoreCase),
        "the Linux clipboard subtitle still names Windows");
}

/// <summary>
/// The cheap half of #692's guard: is every commit path still WIRED. The numbers a commit produces
/// are not asserted here and the name does not claim they are — they are pinned for real by
/// LocalApiPortEntry's own test in the composition harness, which calls the rules, and by the smoke
/// probe, which TYPES into the field in a real window (MainWindow.Smoke.cs, exit codes 26 and 27).
/// This one costs nothing, runs in CI without an X server, and names the piece of wiring that went
/// missing.
///
/// Parsed as XML, not grepped: the clauses live on one element, and a grep for "Mode=OneWay" would
/// be satisfied by the attribute sitting on any other control on the page. Numbers are compared as
/// numbers and the binding is matched with a pattern, so an equivalent spelling — "65535.0",
/// "Mode = OneWay" — is not a failure on a field that behaves exactly as intended.
/// </summary>
static void LocalApiPortCommitWiringIsIntact()
{
    var surface = Path.Combine(AppContext.BaseDirectory, "LocalizationSurface");
    var document = XDocument.Load(Path.Combine(surface, "MainWindow.axaml"));
    XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
    var port = document.Descendants().FirstOrDefault(element =>
        element.Name.LocalName == "NumericUpDown"
        && (string?)element.Attribute(xaml + "Name") == "SettingsLocalApiPort");
    True(port is not null, "the Local API preferred port is no longer a named NumericUpDown");

    // The bounds the spinner counts inside. Do not raise Maximum to let the view model's own
    // Math.Clamp do the work: ViewModelBase.Set raises no PropertyChanged when the clamp lands on
    // the value already stored, so nothing would come back down a OneWay binding and the field
    // would again disagree with the port the server bound.
    True(ParsedAttribute(port!, "Minimum") == 0m, "the preferred port's Minimum is no longer 0");
    True(ParsedAttribute(port!, "Maximum") == 65535m, "the preferred port's Maximum is no longer 65535");

    // OneWay is the fix. A two-way binding writes Settings.LocalApiPort while the digits are still
    // going in, and that property is what the Local API restart chain listens to, so a partial
    // number could be bound and written into local-api.json. The path is asserted too: a binding
    // retargeted at another property with the same mode is not this field.
    var value = (string?)port!.Attribute("Value") ?? string.Empty;
    Contains("Settings.LocalApiPort", value, "the preferred port's Value binding path");
    True(Regex.IsMatch(value, @"Mode\s*=\s*OneWay"),
        $"the preferred port's Value binding is no longer OneWay, so it commits while typing: '{value}'");

    // ClipValueToMinMax must stay OFF. It clamps at BOTH ends, so "-1" became a committed port 0 —
    // and 0 is not a refused port, it makes the Local API bind a random one on every launch.
    // CommitLocalApiPort clamps the high end and refuses the low end instead.
    True(port.Attribute("ClipValueToMinMax") is null,
        "ClipValueToMinMax is back on the preferred port: it turns a negative entry into port 0");

    // Every way of finishing an edit has to be wired, because no binding trigger reaches them.
    Equal("OnLocalApiPortTemplateApplied", (string?)port.Attribute("TemplateApplied"),
        "the preferred port's Enter/blur wiring (TemplateApplied)");
    Equal("OnLocalApiPortLostFocus", (string?)port.Attribute("LostFocus"),
        "the preferred port's commit when focus leaves from the spinner (LostFocus)");
    Equal("OnLocalApiPortSpinned", (string?)port.Attribute("Spinned"),
        "the preferred port's commit on a spin (Spinned)");

    // ...and the fourth way is code, not markup: a port typed and left focused dies with the
    // window unless OnClosing commits it while the settings store is still usable.
    var code = File.ReadAllText(Path.Combine(surface, "MainWindow.axaml.cs"));
    var closing = Regex.Match(code, @"private async void OnClosing\(.*?_lifetime\.Cancel\(\);",
        RegexOptions.Singleline);
    True(closing.Success, "OnClosing no longer cancels the lifetime, so the close-path guard cannot be placed");
    Contains("CommitPendingSettingsEdits();", closing.Value,
        "OnClosing must commit a still-focused settings edit before it cancels the lifetime");

    // The close path has TWO halves and the second one is the one that reaches the disk: the
    // commit only moves the port into the view model, where it arms a 500ms save that can never
    // tick, because the window is going. Asserted on the method's own body — a bare mention of
    // the name is satisfied by the declaration itself.
    var flush = Regex.Match(code, @"private void CommitPendingSettingsEdits\(\)\r?\n    \{.*?\r?\n    \}",
        RegexOptions.Singleline);
    True(flush.Success, "CommitPendingSettingsEdits is gone, so the close path commits nothing");
    Contains("CommitLocalApiPort(", flush.Value,
        "the close path must commit a still-focused preferred port");
    Contains("SaveCommand.Execute(null)", flush.Value,
        "the close path must FLUSH the debounced save; without it the typed port reaches the view "
        + "model at quit and is never written to disk");

    // Enter and blur are wired in code, on the TEMPLATED text box. A bare identifier grep is
    // satisfied by an unreferenced private declaration — the registration is what makes Enter
    // commit rather than dead code, and an unreferenced private method raises no compiler
    // diagnostic, so nothing else would notice it going.
    True(Regex.IsMatch(code, @"AddHandler\(\s*InputElement\.KeyDownEvent,\s*OnLocalApiPortBoxKeyDown,"
            + @"\s*\r?\n?\s*RoutingStrategies\.Tunnel,\s*handledEventsToo:\s*true\)"),
        "the preferred port no longer commits on Enter: the tunnel-phase KeyDown handler is not "
        + "registered on the templated text box");
    True(Regex.IsMatch(code, @"AddHandler\(\s*InputElement\.LostFocusEvent,\s*OnLocalApiPortBoxLostFocus,"
            + @"\s*\r?\n?\s*RoutingStrategies\.Bubble,\s*handledEventsToo:\s*true\)"),
        "the preferred port no longer commits the RAW text on blur: the LostFocus handler is not "
        + "registered on the templated text box");
}

/// <summary>
/// #3185: the main window draws its own title row, so the window manager must draw none.
/// ExtendClientAreaToDecorationsHint does not do that on Linux: Avalonia's X11 backend ignores it
/// unless the experimental EnableDrawnDecorations flag is set, and GNOME and KDE then put their own
/// title bar above the app's row.
///
/// #3236: the window is resizable (minimum 1000x680, no maximum), the row carries minimise,
/// maximise/restore and close with screen-reader names and Tab stops, and eight grips resize the
/// frameless window. Without the drag handler, a button or a grip, a frameless window cannot be
/// moved, maximised, minimised, closed or resized.
/// </summary>
static void MainWindowHasNoWindowManagerFrame()
{
    var document = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "LocalizationSurface", "MainWindow.axaml"));
    XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
    var window = document.Root!;
    Equal("None", (string?)window.Attribute("WindowDecorations"),
        "MainWindow WindowDecorations (anything else lets the window manager draw a second title bar)");
    True(window.Attribute("ExtendClientAreaToDecorationsHint") is null,
        "ExtendClientAreaToDecorationsHint is back on MainWindow; the X11 backend ignores it");
    True((string?)window.Attribute("CanResize") is null or "True",
        "MainWindow CanResize must stay True: the window resizes from its edges and maximises (#3236)");
    True(window.Attribute("MaxWidth") is null && window.Attribute("MaxHeight") is null,
        "MainWindow has a MaxWidth/MaxHeight again; a maximised window must fill the screen (#3236)");
    Equal(1000m, ParsedAttribute(window, "MinWidth"), "MainWindow MinWidth");
    Equal(680m, ParsedAttribute(window, "MinHeight"), "MainWindow MinHeight");

    XElement? Named(string name) => document.Descendants().FirstOrDefault(element =>
        (string?)element.Attribute(xaml + "Name") == name);
    Equal("OnTitleBarPressed", (string?)Named("TitleBar")?.Attribute("PointerPressed"),
        "the title row's drag handler (without it a frameless window cannot be moved)");
    Equal("OnTitleBarMoved", (string?)Named("TitleBar")?.Attribute("PointerMoved"),
        "the title row's move handler (the move starts once the pointer travels, so a double-click still counts)");
    foreach (var (name, handler, key) in new[]
    {
        ("WindowMinimizeButton", "OnMinimizeWindow", "window.caption.minimize"),
        ("WindowMaximizeButton", "OnMaximizeWindow", (string?)null),
        ("WindowCloseButton", "OnCloseWindow", "window.caption.close"),
    })
    {
        var button = Named(name) ?? throw new InvalidOperationException($"the title row's {name} is gone");
        Equal(handler, (string?)button.Attribute("Click"), $"{name} Click");
        Equal("True", (string?)button.Attribute("IsTabStop"), $"{name} IsTabStop");
        if (key is not null)
            True(((string?)button.Attribute("AutomationProperties.Name"))?.Contains($"[{key}]", StringComparison.Ordinal) == true,
                $"{name} has no localized AutomationProperties.Name");
    }
    // The maximise button's name swaps with WindowState, so it is set by two styles rather than an
    // attribute (a local value would always win over the "restore" class).
    var styles = document.Descendants().Where(element => element.Name.LocalName == "Style").ToList();
    foreach (var (selector, key) in new[]
    {
        ("Button#WindowMaximizeButton", "linux.window.caption.maximize"),
        ("Button#WindowMaximizeButton.restore", "linux.window.caption.restore"),
    })
    {
        var style = styles.FirstOrDefault(element => (string?)element.Attribute("Selector") == selector)
            ?? throw new InvalidOperationException($"the {selector} style is gone");
        True(style.Elements().Any(setter => (string?)setter.Attribute("Property") == "AutomationProperties.Name"
                && ((string?)setter.Attribute("Value"))?.Contains($"[{key}]", StringComparison.Ordinal) == true),
            $"{selector} does not name the button with {key}");
    }

    // Eight grips, one per WindowEdge, every one wired to the resize handler.
    var grips = Named("WindowResizeGrips") ?? throw new InvalidOperationException("the resize grips are gone");
    Equal("LeftToRight", (string?)grips.Attribute("FlowDirection"),
        "WindowResizeGrips FlowDirection (RTL would mirror West onto the right edge)");
    var edges = grips.Elements().Where(element => (string?)element.Attribute("PointerPressed") == "OnResizeGripPressed")
        .Select(element => (string?)element.Attribute("Tag")).OrderBy(tag => tag, StringComparer.Ordinal).ToArray();
    Equal(string.Join(",", new[] { "East", "North", "NorthEast", "NorthWest", "South", "SouthEast", "SouthWest", "West" }),
        string.Join(",", edges), "resize grip edges");

    // No frame means no window-manager border or shadow on most X11 desktops, so the window draws
    // its own 1px edge. It must not take input, or it would eat clicks on the outermost pixel.
    var edge = Named("WindowEdge");
    if (edge is null)
        throw new InvalidOperationException(
            "the main window's 1px edge (WindowEdge) is gone; a frameless window has no edge");
    Equal("1", (string?)edge.Attribute("BorderThickness"), "WindowEdge BorderThickness");
    Equal("False", (string?)edge.Attribute("IsHitTestVisible"), "WindowEdge IsHitTestVisible");

    // Native fallback collapses the title row by name (MainWindow.Chrome.cs sets ShellGrid's first
    // row to 0), so the grid and its 44 px first row must stay where the code-behind expects them.
    var shell = Named("ShellGrid") ?? throw new InvalidOperationException("the main window's ShellGrid is gone");
    Equal("44", ((string?)shell.Attribute("RowDefinitions"))?.Split(',')[0].Trim(),
        "ShellGrid's first row (the title row, MainWindow.TitleRowHeight)");
    // The inactive look: the caption glyphs and the app name dim while another window is active.
    foreach (var selector in new[] { ":is(Window).inactive Button.caption Path", ":is(Window).inactive TextBlock#SidebarAppTitle" })
        True(styles.Any(element => (string?)element.Attribute("Selector") == selector
                && element.Elements().Any(setter => (string?)setter.Attribute("Property") == "Opacity")),
            $"the inactive-look style {selector} is gone");
}

/// <summary>A XAML numeric attribute read as a number, so an equivalent spelling still passes.</summary>
static decimal? ParsedAttribute(XElement element, string name)
    => decimal.TryParse((string?)element.Attribute(name), System.Globalization.NumberStyles.Number,
        System.Globalization.CultureInfo.InvariantCulture, out var parsed) ? parsed : null;

static void ConfirmButtonLabelsAreCentred()
{
    var document = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "LocalizationSurface", "ConfirmWindow.axaml"));
    XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
    // The notice reuses ConfirmYesButton for OK.
    foreach (var name in new[] { "ConfirmNoButton", "ConfirmYesButton" })
    {
        var button = document.Descendants().Single(element => (string?)element.Attribute(xaml + "Name") == name);
        Equal("Center", (string?)button.Attribute("HorizontalContentAlignment"), name);
    }
}

static void DialogsActivateOnOpen()
{
    // Focusing a field alone leaves the disabled owner with the first keystroke on Openbox.
    foreach (var dialog in new[] { "Confirm", "Credentials", "CustomEndpoint", "ModeEditor", "ProviderApiKey" })
    {
        var code = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "LocalizationSurface", dialog + "Window.axaml.cs"));
        True(Regex.IsMatch(code, @"Opened\s*\+=\s*\([^)]*\)\s*=>\s*Activate\(\)"),
            $"{dialog} does not activate on Opened");
    }
}

static void TrayLabelsAreCatalogued()
{
    var source = File.ReadAllText(Path.Combine(AppContext.BaseDirectory,
        "LocalizationSurface", "status-notifier.py"));
    True(source.Contains("TRAY_CATALOG", StringComparison.Ordinal), "tray catalog missing");
    True(source.Contains("label(\"sidebar.history\")", StringComparison.Ordinal), "history label is literal");
    True(source.Contains("CULTURE in RTL_CULTURES", StringComparison.Ordinal), "tray RTL metadata missing");
    True(!Regex.IsMatch(source, @"node\(\d+,\s*""[A-Za-z]"), "literal tray menu label");
}

static void StartupCultureSelectionIsBounded()
{
    Equal("de", AvaloniaLocalizationBridge.ResolveStartupCulture("de-DE").Name, "regional German");
    Equal("zh-Hans", AvaloniaLocalizationBridge.ResolveStartupCulture("zh-CN").Name, "Simplified Chinese");
    Equal("en", AvaloniaLocalizationBridge.ResolveStartupCulture("eo").Name, "unsupported locale");
    Equal("en", AvaloniaLocalizationBridge.ResolveStartupCulture("not_a_culture!").Name, "invalid locale");
}

static void Equal<T>(T expected, T actual, string message)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
        throw new InvalidOperationException($"{message}: expected '{expected}', got '{actual}'.");
}

static void NotEqual<T>(T unexpected, T actual, string message)
{
    if (EqualityComparer<T>.Default.Equals(unexpected, actual))
        throw new InvalidOperationException($"{message}: unexpectedly got '{actual}'.");
}

static void NotBlank(string value, string message)
{
    if (string.IsNullOrWhiteSpace(value))
        throw new InvalidOperationException($"{message}: value is blank.");
}

static void Contains(string expected, string actual, string message)
{
    if (!actual.Contains(expected, StringComparison.Ordinal))
        throw new InvalidOperationException($"{message}: '{actual}' does not contain '{expected}'.");
}

static void True(bool value, string message)
{
    if (!value) throw new InvalidOperationException($"{message}: expected true.");
}

static void Throws<T>(Action action) where T : Exception
{
    try
    {
        action();
    }
    catch (T)
    {
        return;
    }

    throw new InvalidOperationException($"Expected {typeof(T).Name}.");
}
