using System.Diagnostics;
using System.Text.RegularExpressions;
using HyperWhisper.Linux.Platform.Desktop;

/// <summary>What the app says about itself reaches the desktop: language, state, shortcut, version, files.</summary>
static class TrayStatusHelperTests
{
    public static async Task HelperShowsTheStatus()
    {
        await using var probe = await ModeProbe.StartAsync();
        if (probe is null)
        {
            Console.WriteLine("SKIP StatusNotifierItem helper shows the status: needs python3-gi and dbus-daemon");
            return;
        }
        // The helper's keys are the ones the app translates.
        var catalog = Regex.Match(File.ReadAllText(ModeProbe.Helper), @"TRAY_CATALOG = \{(.*?)\n\}", RegexOptions.Singleline).Groups[1].Value;
        var keys = Regex.Matches(catalog, @"""([a-zA-Z.]+)"": ").Select(match => match.Groups[1].Value).Order(StringComparer.Ordinal);
        Assert.Equal(string.Join(",", TrayStatus.LabelKeys.Order(StringComparer.Ordinal)), string.Join(",", keys));

        using var helper = Process.Start(new ProcessStartInfo(ModeProbe.Python, ModeProbe.Helper)
        { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true })
            ?? throw new InvalidOperationException("helper failed to start");
        try
        {
            async Task<string?> HelperLine() => await helper.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5));
            async Task Send(string line) { await helper.StandardInput.WriteAsync(line + "\n"); await helper.StandardInput.FlushAsync(); }
            Assert.Equal("CAPABILITY|available", await HelperLine());
            await probe.NextAsync();
            var modes = TrayModeMenu.Create([new(Guid.NewGuid(), "Work"), new(Guid.NewGuid(), " ")], null, enabled: true);
            await Send(LinuxStatusNotifierItemService.SerializeModeMenu(modes, 4));
            var before = await probe.SendAsync("wait 1");
            Assert.Equal("hyperwhisper", (await probe.SendAsync("item")).GetProperty("icon").GetString());

            TrayStatus Status(TrayActivity activity, string language, bool rtl, TrayPixmap? icon = null) => new(activity,
                "Ctrl+Alt+Space", "Version 1.18.0", rtl, TrayStatus.LabelKeys.ToDictionary(key => key, key => language + " " + key), icon);
            string Label(System.Text.Json.JsonElement layout, int id) =>
                layout.GetProperty("items").GetProperty(id.ToString(System.Globalization.CultureInfo.InvariantCulture)).GetProperty("label").GetString()!;
            bool Flag(System.Text.Json.JsonElement layout, int id, string name) =>
                layout.GetProperty("items").GetProperty(id.ToString(System.Globalization.CultureInfo.InvariantCulture)).GetProperty(name).GetBoolean();

            await Send(Status(TrayActivity.Idle, "he", rtl: true).Serialize());
            var idle = await probe.SendAsync($"wait {before.GetProperty("revision").GetInt32()}");
            Assert.Equal("he home.gettingStarted.recording.title (Ctrl+Alt+Space)", Label(idle, 1));
            Assert.True(Flag(idle, 1, "visible") && Flag(idle, 1, "enabled") && !Flag(idle, 2, "visible"), "idle shows Stop, or no Start");
            Assert.Equal("Version 1.18.0", Label(idle, 26));
            Assert.True(!Flag(idle, 26, "enabled") && Flag(idle, 26, "visible"), "the version is a button, or hidden");
            Assert.Equal("he sidebar.history", Label(idle, 5));
            // A list that came before the language is shown in it, too.
            Assert.Equal("he menu.mode.unnamed", idle.GetProperty("rows")[1].GetProperty("label").GetString());
            Assert.Equal("rtl", (await probe.SendAsync("item")).GetProperty("direction").GetString());
            // A new language changes every submenu, and KDE refreshes only the ones a signal names.
            var languageRevision = idle.GetProperty("revision").GetInt32();
            var announced = (await probe.SendAsync($"wait {languageRevision - 1} nofetch")).GetProperty("signals").EnumerateArray()
                .Where(update => update[0].GetInt32() == languageRevision).Select(update => update[1].GetInt32()).Order();
            Assert.Equal("0,8,12,14", string.Join(",", announced));

            // Transcribe File lists the same modes and says which one was clicked.
            var files = idle.GetProperty("file-rows").EnumerateArray().ToArray();
            Assert.Equal("Work", files[0].GetProperty("label").GetString());
            await probe.SendAsync($"click {files[0].GetProperty("id").GetInt32()}");
            Assert.Equal("ACTION|file-mode-select|4|0", await HelperLine());

            await Send(Status(TrayActivity.Recording, "de", rtl: false, new(2, new byte[16])).Serialize());
            var recording = await probe.SendAsync($"wait {idle.GetProperty("revision").GetInt32()}");
            Assert.Equal("de menu.recording.stop (Ctrl+Alt+Space)", Label(recording, 2));
            Assert.True(Flag(recording, 2, "visible") && !Flag(recording, 1, "visible"), "recording shows Start, or no Stop");
            var item = await probe.SendAsync("item");
            Assert.Equal("HyperWhisper - de menu.bar.state.recording", item.GetProperty("title").GetString());
            Assert.Equal("", item.GetProperty("icon").GetString());
            Assert.Equal("2,2,16", string.Join(",", item.GetProperty("pixmap").EnumerateArray().Select(value => value.GetInt32())));
            Assert.Equal("NewTitle,NewIcon,NewToolTip", string.Join(",", item.GetProperty("changes").EnumerateArray().Select(value => value.GetString())));

            await Send(Status(TrayActivity.Processing, "de", rtl: false).Serialize());
            var processing = await probe.SendAsync($"wait {recording.GetProperty("revision").GetInt32()}");
            Assert.True(Flag(processing, 1, "visible") && !Flag(processing, 1, "enabled") && !Flag(processing, 2, "visible"), "a recording can be started while one is processed");
            Assert.Equal("hyperwhisper", (await probe.SendAsync("item")).GetProperty("icon").GetString());
        }
        finally
        {
            if (!helper.HasExited)
                try { helper.Kill(entireProcessTree: true); await helper.WaitForExitAsync(); } catch { }
        }
    }

    public static Task RecordingIconKeepsItsShape()
    {
        // Clear, tile, edge, rocket.
        var icon = TrayRecordingIcon.FromBgra(2, [0, 0, 0, 0, 10, 8, 6, 255, 52, 52, 52, 128, 200, 200, 200, 255]);
        Assert.Equal("0,255,59,48,255,255,59,48,128,255,157,151,255,255,255,255", string.Join(",", icon.Argb));
        return Task.CompletedTask;
    }
}
