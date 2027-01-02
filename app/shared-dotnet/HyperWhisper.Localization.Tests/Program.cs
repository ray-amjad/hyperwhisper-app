using System.Globalization;
using System.Reflection;
using HyperWhisper.Localization;

var tests = new (string Name, Action Run)[]
{
    ("all 40 catalogs load", AllCatalogsLoad),
    ("audio length refusals show both durations in every language", AudioLengthRefusals),
    ("smoke cultures localize", SmokeCulturesLocalize),
    ("parent and missing cultures fall back", MissingCulturesFallBack),
    ("missing keys are rejected", MissingKeysAreRejected),
    ("formatting is validated and culture aware", FormattingIsValidated),
    ("legacy placeholders remain usable", LegacyPlaceholdersRemainUsable),
    ("RTL cultures are identified", RtlCulturesAreIdentified),
    ("routing and persisted identifiers remain opaque", IdentifiersRemainOpaque),
    ("product names stay English in every culture", ProductNamesStayEnglish),
    ("no stale English is shared across the catalogs", NoStaleEnglishIsSharedAcrossCatalogs),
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

static void AllCatalogsLoad()
{
    Equal(39, PortableLocalizer.SupportedCultures.Count, "translated culture count");
    // 658 (the count before this feature) + the nine keys Gemini 3.5 Transcribe
    // added, in two groups that landed in DIFFERENT commits.
    //
    // THIS NUMBER IS NOT DERIVED — it is a hand-maintained expectation, and the
    // only thing that keeps `Strings.resx` from growing keys nobody translated.
    // It has to be bumped in the same commit that adds the key. It was not, both
    // times: the four BYOK keys landed with the backend phase and left this at
    // 658, and the five `settings.streaming.*` keys landed with the Windows
    // phase-5 commit and left it at 662 — which is why this suite was red from
    // that commit until this line moved to 667, through the macOS phase-5 commit
    // (which does not touch `Strings.resx` at all) and the one after it. A red
    // localization suite is what a missing translation looks like here, so a
    // stale number here does not just fail CI, it hides the next missing key.
    //
    // Four for the BYOK pre-recorded provider:
    //   provider.geminiTranscribe
    //   mode.editor.provider.geminiTranscribe.tooltip
    //   settings.api.invalidKey.geminiTranscribe
    //   settings.api.provider.geminiTranscribe.description
    //
    // Five for the live/streaming surface — the BYOK streaming provider row and
    // its two status strings, plus the HyperWhisper Cloud live tier picker that
    // the tier now needs a choice in:
    //   settings.streaming.provider.geminiTranscribe
    //   settings.streaming.providerStatus.geminiTranscribe.configured
    //   settings.streaming.providerStatus.geminiTranscribe.missingKey
    //   settings.streaming.cloudTier.title
    //   settings.streaming.cloudTier.subtitle
    //
    // Four for the direct Meta BYOK provider:
    //   provider.meta
    //   mode.editor.provider.meta.tooltip
    //   settings.api.invalidKey.meta
    //   settings.api.provider.meta.description
    //
    // The catalog-v8 tier rename is key-count neutral: googleChirp3's
    // label/description became geminiTranscribe's.
    // PR #394 ported the macOS first-run onboarding to Windows: 176 onboarding.*
    // strings, plus app.unknown.error and errors.textNotDelivered. 671 -> 849.
    // This job is path-filtered, so it did not run on that merge and main only
    // went red days later, on an unrelated PR that touched localization.
    //
    // Two for the Cloud setup step's subtitle, which had ONE string for three
    // states and printed the finished one on arrival. 849 -> 851:
    //   onboarding.setup.cloud.subtitle.pending
    //   onboarding.setup.cloud.subtitle.balancePending
    // Plus one for the default mode's locked-name explanation (issue #494).
    // Plus one so cancelling a FILE transcription stops claiming a recording was
    // cancelled (issue #506). 852 -> 853:
    //   status.fileTranscriptionCancelled
    // Plus one for the History multi-selection heading, which was a bare English
    // literal in HistoryPage.xaml with no key at all (issue #505). 853 -> 854:
    //   history.selection.count
    // Plus ten for the Shortcuts, Streaming and About pages, whose error text,
    // conflict banners and version line were all hard-coded English (issue
    // #516). Ten keys replace SIXTEEN literals, counted site by site:
    //   singleModifier   x2  the validation service AND the recorder's own copy
    //   duplicate        x4  four interpolations of one sentence
    //   bareModifier     x1
    //   inUse            x1
    //   reserved         x1
    //   registerFailed   x1
    //   conflict.title   x2  HomePage AND ShortcutsSettingsPage
    //   openSettings     x2  HomePage AND StreamingSettingsPage (the latter since removed)
    //   changeShortcut   x1
    //   streaming title  x1
    // 854 -> 864:
    //   settings.shortcuts.error.singleModifier
    //   settings.shortcuts.error.duplicate
    //   settings.shortcuts.error.bareModifier
    //   settings.shortcuts.error.inUse
    //   settings.shortcuts.error.reserved
    //   settings.shortcuts.error.registerFailed
    //   settings.shortcuts.conflict.title
    //   settings.shortcuts.conflict.openSettings
    //   settings.shortcuts.conflict.changeShortcut
    //   settings.streaming.conflict.title
    // About's version line takes NO new key: menu.version.label is the same
    // one-argument string, shared with the macOS catalog.
    // 864 -> 853: the 11 `modes.cloudAccuracy.<tierId>.label` keys are gone (#837).
    // Each was a company or a model name — a proper noun, so all 40 catalogs held
    // the same English string, and `translation-status.json` already listed every
    // one of them as "identical by design". The picker reads the name from the
    // catalog now, where it is written once. The `.description` keys stay: those
    // are real sentences and they ARE translated.
    // 853 -> 851: `settings.streaming.deepgram.model.general` and `.medical` are gone. They
    // held "Nova 3 General" and "Nova 3 Medical", 2 model names in 40 files that the name
    // gate missed because it read only the quoted form (#837). Both Streaming pages read
    // the catalog now.
    // 851 -> 852: `errors.microphoneSentNoAudio` is new (#750, PR #1355). Windows tells
    // the user the microphone sent no audio instead of "No speech detected".
    // 852 -> 853: `transcripts.delete.failed` is new (#974). Windows History and
    // Delete Now tell the user a delete SQLite refused removed nothing.
    // 853 -> 855 (#1574): two Windows keys landed without this bump, because Linux CI
    // does not run on a Strings.resx-only change:
    //   errors.applicationControl.blocked                    (#933, PR #1368)
    //   settings.general.launchAtLogin.isolatedProfileNote   (#1471, PR #1556)
    // 855 -> 855 (#1644): `errors.retryModeDeleted` is new (Windows History Retry refuses
    // a row whose mode was deleted instead of running the default mode), and
    // `errors.noModeForRetry` is gone, its only use removed by the same change.
    // 855 -> 856 (#1574): `errors.fileTranscriptionBusy` is new (PR #1760, Windows only).
    // 856 -> 858 (#1452): `errors.fileEmpty` and `errors.fileUnreadable` are new (Windows
    // Transcribe File names an empty, damaged or non-audio file instead of NAudio's text).
    // 858 -> 860 (#1468): `settings.models.alert.cannotDelete.title` and `.message` are new
    // (Windows Model Library "model in use" delete warning, which showed the raw key).
    // 860 -> 861 (#1519): `status.fileTranscribing` is new (the Windows status bar says a
    // file is being transcribed instead of "Ready - Press Ctrl+Alt to record").
    // 861 -> 862 (#1754): `menu.mode.more` is new (the Windows tray mode menus cap at 50
    // modes and put the rest behind a "More" entry).
    // 862 -> 863: `settings.sound.mediaControl.muffleAudio` is new (the Windows Sound
    // settings "Muffle audio" media-control mode).
    // 863 -> 864 (#1489): `license.error.keyFormat` is new (the hint under the account key
    // field when the text cannot be any key; Windows and Linux).
    // 864 -> 865 (#1631): `settings.shortcuts.error.typingKey` is new (the Windows shortcut
    // recorder refuses a bare typing key such as Tab or a letter, as Linux has since #628).
    // 865 -> 867 (#1589): `history.savedLater.databaseLocked` and `.writeFailed` are new
    // (Windows toast when the History insert is refused and the row is saved later).
    // 867 -> 873: the Windows Settings -> Sound microphone picker adds
    // `settings.sound.microphone.subtitle`, `.default`, `.notConnected`, `.fallback`,
    // `.test` and `.stop` (its title reuses `menu.microphone`).
    // 873 -> 874: `settings.sound.microphone.fallbackNoDevice` is new (the Windows picker's
    // amber line when the saved microphone is unplugged and no other input is connected).
    // 874 -> 876 (#2219, #2294): `status.model.notActivated` and `status.model.noApiKey` are
    // new (the Windows status bar with no licence or no API key instead of Ready).
    // 876 -> 860: the thirteen per-provider `settings.api.invalidKey.<provider>` keys, their
    // `settings.api.invalidKey.title`, and `providerApiKey.invalid.title`/`.message` are
    // retired. The Windows and Linux key checks refuse only a blank key now, which closes
    // the dialog instead (Google's newer Gemini keys do not start with "AIza", and a
    // "should start with" rule refused them), so no invalid-key dialog is left.
    // 860 -> 861 (#1415): `settings.backup.import.summary.settings` is new (the Windows
    // backup import says "Settings restored." instead of zero mode/vocabulary counts).
    // 861 -> 862 (#2547): `status.model.keyInvalid` is new (the Windows status bar when the
    // provider rejected the saved BYOK key, instead of Ready).
    // 862 -> 863 (#2478): `mode.editor.field.name.taken` is new (the Windows mode editor
    // refuses a name another mode already uses, as macOS and the Local API do).
    // 863 -> 868 (#2377): `settings.backup.import.summary.apiKeys`, `.apiKeysFailed`,
    // `.apiKeysNone`, `.settingsFailed` and `settings.backup.import.partial` are new (the Windows backup
    // import says whether the API keys landed, and a failed section is not a plain success).
    // 868 -> 865 (#2001): `mode.editor.warning.vocabularyUnsupported.elevenlabs`, `.deepgramBase`
    // and `.deepgramWhisper` are gone, read by nothing since #1998 moved the warning to the models catalog.
    // 865 -> 866 (#2411): `recording.warning.micSilent` is new (the Windows and Linux recording
    // overlays warn "No sound from {mic}" while the microphone hears nothing).
    // 866 -> 877 (#2409): the Vocabulary page's Import/Export buttons add
    // `vocabulary.transfer.import`, `.export`, `.import.dialogTitle`, `.export.dialogTitle`,
    // `.fileType.any`, `.fileType.csv`, `.fileType.txt`, `.imported`, `.exported`,
    // `.importFailed` and `.exportFailed` (Windows and Linux).
    // 877 -> 878 (#2409 review): `vocabulary.transfer.saveFailed` tells a database failure
    // apart from an unreadable file.
    // 878 -> 882 (#3198): `model.label.route.hyperwhisperCloud`, `.ownKey`, `.thisPc` and
    // `.thisComputer` are new (the model label's hover text, Windows and Linux).
    // 882 -> 846: streaming mode was removed from Windows and Linux. Its 35 keys are gone
    // (`settings.nav.streaming`, `recording.state.streaming`, `errors.streamingDurationLimit`,
    // `settings.shortcuts.streaming.label` and the 31 `settings.streaming.*` keys), and so is
    // `settings.shortcuts.conflict.changeShortcut`, which only the Streaming page's banner read.
    // 846 -> 847: `errors.openedFilesNotTranscribed` is new (Windows tells the user when files
    // opened with Open With or a command line were not transcribed).
    // 847 -> 851: `settings.storage.maxRecordingDuration.title`, `.subtitle`, `.hour` and
    // `.minutes` are new (the Windows recording limit picker, macOS's keys and translations).
    // 851 -> 853: `settings.backup.import.summary.endpointKeysRemoved` and
    // `.endpointsNotApplied` are new (#2480). The Windows import line says when a custom
    // endpoint's stored key was removed, or the endpoint was left out.
    // 853 -> 854 (#1453): the Mode editor offers a retry when a delete fails.
    // 854 -> 857: errors.insufficientCredits, settings.shortcuts.mouseButton and settings.models.unloadIdle.
    // 857 -> 858: errors.audioTooLong shows the duration and provider limit.
    // 858 -> 859 (macOS #3151 parity): `recording.state.loadingModel` (the Windows overlay says
    // "Loading model…" while Parakeet cold-loads).
    // 859 -> 861: `settings.sound.vad.title` and `settings.sound.vad.info`, the Sound page's
    // "Remove silence before transcription" switch (macOS's enableVAD card).
    // 861 -> 862: `errors.videoNoAudio` is new (Windows Transcribe File names a video that has no
    // audio track, macOS's wording and translations).
    // 862 -> 866: `transcribe.file.busy.title`, `.message`, `.keepRunning` and `.cancelAndStart` are
    // new (Windows asks before a second file job replaces the running one, macOS's keys and translations).
    // 866 -> 868: `settings.storage.maxRecordingDuration.hours` and `.off` (Windows offers macOS's
    // 2-hour and Off recording limits).
    // 868 -> 869: `alerts.api.internet.offline` (Windows refuses a cloud recording while offline,
    // macOS's words).
    // 869 -> 873: `audio.error.readFile` and `recording.retry.pending`, `.modeDeleted` and
    // `.failed.missing` (Windows offers Retry on the recording bar, macOS's keys and translations).
    // 866 -> 871: `provider.status.valid`, `.unauthorized`, `.unreachable`, `.checking` and
    // `.notTested` are new (the Windows key list says what the provider last said about a key).
    // 871 -> 875: `settings.backup.localDownload.title`, `.message`, `.downloadAll` and `.dismiss` are
    // new (after a restore Windows offers the missing on-device models, macOS's keys and translations).
    // 875 -> 877: `settings.license.recovery.prompt` and `.button` are new (the signed-out Windows
    // account page links to the portal for a lost key, macOS's keys and translations).
    // 877 -> 880: `modes.provider.needsKey`, `modes.provider.manageInLibrary` and
    // `modes.postProcessing.privacyNotice` are new (the Windows mode editor's notes on the
    // clean-up provider, macOS's keys and translations).
    // 880 -> 881: `modes.preset.hyper.name` is new (the Windows mode card names the preset, macOS's key).
    // 866 -> 867: `transcripts.error.cannotRetry` is new (Windows "Retry With..." on a recording
    // whose audio is gone, macOS's words).
    // 867 -> 868: `common.done` is new (Windows ends editing a History text with it, macOS's
    // key and translations).
    // 868 -> 869: `history.audio.trimmed` is new (Windows History plays the recording without
    // its silence, macOS's word, translated).
    // 866 -> 868: `menu.bar.state.recording` and `.processing` (the Windows tray icon says what the app
    // is doing), macOS's keys and translations.
    // 868 -> 871: `api.key.required`, `home.api.keys.missing.single` and `home.add.api.key` (Windows Home
    // warns when the selected mode has no key), macOS's keys and translations.
    // 871 -> 872: `home.stats.wordsThisYear` is new (Windows Home), macOS's translations.
    // 872 -> 877: `history.autoDelete.unit.minutes`, `.hours` and `.days`, and
    // `settings.storage.autoDelete.nextCheck` and `.nextCheck.now` (Windows Storage), macOS's.
    // 858 -> 859: `errors.videoNoAudio` (Windows Transcribe File names a video that has no
    // audio track, macOS's wording and translations).
    // The numbers above are per branch; joined, the English file holds 902.
    Equal(902, PortableLocalizer.BaseKeyCount, "base key count");
    var english = new PortableLocalizer(CultureInfo.InvariantCulture);
    var key = english.Key("home.welcome.title");
    NotBlank(english.Get(key), "base value");
    foreach (var culture in PortableLocalizer.SupportedCultures)
    {
        NotBlank(new PortableLocalizer(culture).Get(key), culture.Name);
        var satellite = typeof(PortableLocalizer).Assembly.GetSatelliteAssembly(culture);
        True(
            satellite.GetManifestResourceNames().Contains(
                $"HyperWhisper.Localization.Resources.Strings.{culture.Name}.resources",
                StringComparer.Ordinal),
            $"{culture.Name} satellite catalog");
    }
}

static void AudioLengthRefusals()
{
    var english = new PortableLocalizer(CultureInfo.InvariantCulture);
    var key = english.Key("errors.audioTooLong");
    foreach (var culture in PortableLocalizer.SupportedCultures)
    {
        var localizer = new PortableLocalizer(culture);
        NotEqual(english.Get(key), localizer.Get(key), culture.Name);
        var text = localizer.Format(key, 63, 55, "Google Chirp");
        Contains("63", text, culture.Name);
        Contains("55", text, culture.Name);
        Contains("Google Chirp", text, culture.Name);
    }
}

static void SmokeCulturesLocalize()
{
    const string keyName = "common.cancel";
    var english = new PortableLocalizer(CultureInfo.GetCultureInfo("en"));
    var key = english.Key(keyName);
    Equal("Cancel", english.Get(key), "English fallback");
    NotEqual("Cancel", new PortableLocalizer(CultureInfo.GetCultureInfo("de")).Get(key), "German");
    NotEqual("Cancel", new PortableLocalizer(CultureInfo.GetCultureInfo("ar")).Get(key), "Arabic");
    NotEqual("Cancel", new PortableLocalizer(CultureInfo.GetCultureInfo("zh-Hans")).Get(key), "Simplified Chinese");
}

static void MissingCulturesFallBack()
{
    var key = new PortableLocalizer(CultureInfo.InvariantCulture).Key("settings.nav.general");
    Equal("General", new PortableLocalizer(CultureInfo.GetCultureInfo("en-NZ")).Get(key), "missing culture");
    Equal(
        new PortableLocalizer(CultureInfo.GetCultureInfo("de")).Get(key),
        new PortableLocalizer(CultureInfo.GetCultureInfo("de-AT")).Get(key),
        "parent culture");
}

static void MissingKeysAreRejected()
{
    var localizer = new PortableLocalizer();
    Equal("linux.key.that.does.not.exist", localizer.Get("linux.key.that.does.not.exist"), "dynamic key fallback");
    Equal(string.Empty, localizer.Get(string.Empty), "empty key fallback");
    Throws<KeyNotFoundException>(() => localizer.Key("linux.key.that.does.not.exist"));
    Throws<KeyNotFoundException>(() => new PortableLocalizer().Get(default(LocalizationKey)));
}

static void FormattingIsValidated()
{
    var localizer = new PortableLocalizer(CultureInfo.GetCultureInfo("de"));
    var key = localizer.Key("settings.models.empty.filtered");
    var formatted = localizer.Format(key, "Vulkan");
    Contains("Vulkan", formatted, "formatted argument");
    Throws<LocalizationFormatException>(() => localizer.Format(key));
    Throws<LocalizationFormatException>(() => localizer.Format(key, "one", "two"));
}

static void LegacyPlaceholdersRemainUsable()
{
    var localizer = new PortableLocalizer(CultureInfo.GetCultureInfo("de"));
    var key = localizer.Key("transcripts.delete.multiple.title");
    var formatted = localizer.Format(key, 12);
    Contains("12", formatted, "legacy %d normalization");
    DoesNotContain("%d", formatted, "legacy token");
}

static void RtlCulturesAreIdentified()
{
    True(new PortableLocalizer(CultureInfo.GetCultureInfo("ar")).IsRightToLeft, "Arabic");
    True(new PortableLocalizer(CultureInfo.GetCultureInfo("he")).IsRightToLeft, "Hebrew");
    False(new PortableLocalizer(CultureInfo.GetCultureInfo("de")).IsRightToLeft, "German");
    False(new PortableLocalizer(CultureInfo.GetCultureInfo("zh-Hans")).IsRightToLeft, "Chinese");
}

static void IdentifiersRemainOpaque()
{
    Equal("openai", PortableLocalizer.PreserveIdentifier(LocalizationIdentifierKind.Provider, "openai"), "provider");
    Equal("whisper-1", PortableLocalizer.PreserveIdentifier(LocalizationIdentifierKind.Model, "whisper-1"), "model");
    Equal("PushToTalk", PortableLocalizer.PreserveIdentifier(LocalizationIdentifierKind.PersistedValue, "PushToTalk"), "persisted value");
}

// Issue #552 split the values that are identical to English into two sets: the
// ones that are a defect, and the ones that are the product. The ceiling gate in
// HyperWhisper.Localization.CatalogValidator enforces the first set at build
// time, off translation-status.json. This test pins the SECOND set at runtime —
// it is what stops a well-meaning translation batch from rendering the app's own
// name, or a vendor's, in Cyrillic or kana.
static void ProductNamesStayEnglish()
{
    string[] byDesign =
    [
        "app.title",                                  // HyperWhisper
        "settings.nav.cloud",                         // HyperWhisper Cloud
        "provider.openai",                            // OpenAI
        "provider.deepgram",                          // Deepgram
    ];

    var english = new PortableLocalizer(CultureInfo.GetCultureInfo("en"));
    foreach (var keyName in byDesign)
    {
        var key = english.Key(keyName);
        var expected = english.Get(key);
        NotBlank(expected, keyName);
        foreach (var culture in PortableLocalizer.SupportedCultures)
        {
            Equal(expected, new PortableLocalizer(culture).Get(key), $"{keyName} in {culture.Name}");
        }
    }
}

// Issue #574. ProductNamesStayEnglish above pins the values that must not be
// translated. This pins the opposite failure: a value that IS translated, in
// every catalog, into the SAME string — which is not translation, it is the
// English that used to be in Strings.resx before someone rewrote the base value.
// Seven keys were in that state, among them one that described the Grok model as
// "slower" (it is not) and one that told Windows users to look in Finder.
//
// CatalogValidator gates the same rule at build time off the .resx sources. This
// runs against the compiled satellite assemblies, so it also catches a catalog
// that failed to embed.
static void NoStaleEnglishIsSharedAcrossCatalogs()
{
    // Deliberately NOT sharedValueCeiling from translation-status.json. Restating
    // that number here would let the two drift silently, and a test that claims to
    // mirror a gate but does not is worse than no test. This is the independent,
    // strictly weaker bound that needs no number: more than half the languages
    // agreeing on one non-English string cannot be translation. CatalogValidator
    // holds the tight bound, off the JSON, at build time.
    var ceiling = PortableLocalizer.SupportedCultures.Count / 2;

    var english = new PortableLocalizer(CultureInfo.GetCultureInfo("en"));
    var sharers = new Dictionary<(string Key, string Value), int>();

    foreach (var name in PortableLocalizer.BaseKeyNames)
    {
        var key = english.Key(name);
        var baseValue = english.Get(key);
        foreach (var culture in PortableLocalizer.SupportedCultures)
        {
            var value = new PortableLocalizer(culture).Get(key);
            if (value == baseValue || !value.Any(char.IsLetter))
            {
                continue;
            }

            sharers[(name, value)] = sharers.GetValueOrDefault((name, value)) + 1;
        }
    }

    var worst = sharers.OrderByDescending(pair => pair.Value).First();
    True(
        worst.Value <= ceiling,
        $"'{worst.Key.Key}' is \"{worst.Key.Value}\" in {worst.Value} of " +
        $"{PortableLocalizer.SupportedCultures.Count} locales while the base catalog says " +
        $"\"{english.Get(english.Key(worst.Key.Key))}\" — that is stale English, not a translation");
}

static void Equal<T>(T expected, T actual, string message)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
    {
        throw new InvalidOperationException($"{message}: expected '{expected}', got '{actual}'.");
    }
}

static void NotEqual<T>(T unexpected, T actual, string message)
{
    if (EqualityComparer<T>.Default.Equals(unexpected, actual))
    {
        throw new InvalidOperationException($"{message}: unexpectedly got '{actual}'.");
    }
}

static void NotBlank(string value, string message)
{
    if (string.IsNullOrWhiteSpace(value))
    {
        throw new InvalidOperationException($"{message}: value is blank.");
    }
}

static void Contains(string expected, string actual, string message)
{
    if (!actual.Contains(expected, StringComparison.Ordinal))
    {
        throw new InvalidOperationException($"{message}: '{actual}' does not contain '{expected}'.");
    }
}

static void DoesNotContain(string unexpected, string actual, string message)
{
    if (actual.Contains(unexpected, StringComparison.Ordinal))
    {
        throw new InvalidOperationException($"{message}: '{actual}' contains '{unexpected}'.");
    }
}

static void True(bool value, string message)
{
    if (!value)
    {
        throw new InvalidOperationException($"{message}: expected true.");
    }
}

static void False(bool value, string message) => True(!value, message);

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
