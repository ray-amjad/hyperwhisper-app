// RECORDING DURATION LIMIT: THE APP AROUND THE RULES
//
// The setting (default, clamp, hand-edited file), the Storage page's picker, and what
// each provider's own size cap means for a recording at either limit. The dictation
// flow under the cap is in ScriptGuardPorts, next to the fake microphone it needs.

using System.Reflection;
using System.Windows.Controls;
using HyperWhisper.Localization;
using HyperWhisper.Models;
using HyperWhisper.Services;
using HyperWhisper.Views.Pages.Settings;

namespace HyperWhisper.SmokeTests;

internal static class RecordingDurationSettingChecks
{
    public static void RunAll(Action<string, Action> run, Func<System.Windows.Application> ensureApplication)
    {
        run("recording limit: nothing stored reads as 20 minutes and a hand-edited value is clamped", () => WithSavedLimit(settings =>
        {
            foreach (var (stored, expected) in new (int?, int)[]
            {
                (null, 1200), (0, 0), (-5, 1200), (600, 600), (3600, 3600), (7200, 7200), (99999, 7200),
            })
            {
                SetStored(settings, stored);
                Assert(settings.MaxRecordingDurationSeconds == expected,
                    $"stored {stored?.ToString() ?? "nothing"}: expected {expected}, got {settings.MaxRecordingDurationSeconds}");
            }

            SetStored(settings, null);
            settings.MaxRecordingDurationSeconds = 7201;
            Assert(settings.MaxRecordingDurationSeconds == 7200, "a write above the ceiling was not clamped to 2 hours");
            settings.MaxRecordingDurationSeconds = 0;
            Assert(settings.MaxRecordingDurationSeconds == 0, "a write of 0 must be Off");
        }));

        run("recording limit: the Storage picker shows the live value and never writes one back", () => WithSavedLimit(settings =>
        {
            ensureApplication();
            var page = new StorageSettingsPage();
            var combo = page.MaxRecordingDurationComboBox;

            int[] Rows() => combo.Items.Cast<ComboBoxItem>().Select(item => (int)item.Tag).ToArray();
            int? Selected() => (combo.SelectedItem as ComboBoxItem)?.Tag as int?;
            void Pick(int seconds) => combo.SelectedItem = combo.Items.Cast<ComboBoxItem>().Single(item => (int)item.Tag == seconds);
            void Expect(string step, int value, params int[] rows)
            {
                Assert(settings.MaxRecordingDurationSeconds == value, $"{step}: the setting is {settings.MaxRecordingDurationSeconds}, not {value}");
                Assert(Selected() == value, $"{step}: the picker shows {Selected()?.ToString() ?? "nothing"}, not {value}");
                Assert(Rows().SequenceEqual(rows), $"{step}: the rows are [{string.Join(", ", Rows())}]");
            }

            settings.MaxRecordingDurationSeconds = 1200;
            page.LoadMaxRecordingDuration();
            Expect("default", 1200, 1200, 3600, 7200, 0);
            Assert(((ComboBoxItem)combo.Items[0]).Content as string == Loc.S("settings.storage.maxRecordingDuration.minutes", 20)
                   && ((ComboBoxItem)combo.Items[1]).Content as string == Loc.S("settings.storage.maxRecordingDuration.hour")
                   && ((ComboBoxItem)combo.Items[2]).Content as string == Loc.S("settings.storage.maxRecordingDuration.hours", 2)
                   && ((ComboBoxItem)combo.Items[3]).Content as string == Loc.S("settings.storage.maxRecordingDuration.off"),
                "the rows are not labelled 20 minutes, 1 hour, 2 hours and Off");

            Pick(3600);
            Expect("picked 1 hour", 3600, 1200, 3600, 7200, 0);

            Pick(0);
            Expect("picked Off", 0, 1200, 3600, 7200, 0);

            // A shorter cap restored from a backup, over a live preset.
            settings.MaxRecordingDurationSeconds = 600;
            page.LoadMaxRecordingDuration();
            Expect("restored 600", 600, 600, 1200, 3600, 7200, 0);

            Pick(1200);
            Expect("picked 20 minutes", 1200, 600, 1200, 3600, 7200, 0);

            // The extra row goes on the next load, without moving the setting.
            page.LoadMaxRecordingDuration();
            Expect("reopened", 1200, 1200, 3600, 7200, 0);
        }));

        run("recording limit: which provider size caps a 20-minute and a 1-hour recording fit", () =>
        {
            // AudioRecorderService records 16 kHz mono 16-bit PCM: 32,000 bytes a second,
            // plus the WAV header. File transcription enforces these caps, and so do the
            // services that check a size before upload.
            var format = new NAudio.Wave.WaveFormat(16000, 16, 1);
            Assert(format.AverageBytesPerSecond == 32_000, $"a recording is {format.AverageBytesPerSecond} bytes a second");
            long Bytes(int seconds) => (long)format.AverageBytesPerSecond * seconds + 44;

            var neither = new[]
            {
                CloudTranscriptionProvider.OpenAI, CloudTranscriptionProvider.Groq, CloudTranscriptionProvider.Meta,
                CloudTranscriptionProvider.GeminiTranscribe, CloudTranscriptionProvider.GoogleSpeech,
            };
            var onlyTwentyMinutes = new[] { CloudTranscriptionProvider.Mistral };
            foreach (var provider in Enum.GetValues<CloudTranscriptionProvider>())
            {
                if (provider is CloudTranscriptionProvider.None) continue;
                var cap = provider.GetMaxFileSizeBytes();
                var expected = (Twenty: !neither.Contains(provider), Hour: !neither.Contains(provider) && !onlyTwentyMinutes.Contains(provider));
                var actual = (Twenty: Bytes(RecordingDurationLimit.DefaultSeconds) <= cap, Hour: Bytes(60 * 60) <= cap);
                Assert(actual == expected,
                    $"{provider} ({cap:N0} bytes) fits (20 min, 1 h) = {actual}, documented as {expected}; "
                    + "update the docs and this table together");
            }
        });
    }

    private static void WithSavedLimit(Action<SettingsService> body)
    {
        var settings = SettingsService.Instance;
        var before = settings.MaxRecordingDurationSeconds;
        try { body(settings); }
        finally { settings.MaxRecordingDurationSeconds = before; }
    }

    /// <summary>What Load() leaves for a value no setter wrote: the raw field, unclamped.</summary>
    private static void SetStored(SettingsService settings, int? seconds)
    {
        var data = typeof(SettingsService).GetField("_settings", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(settings)!;
        data.GetType().GetProperty("MaxRecordingDuration")!.SetValue(data, seconds);
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
