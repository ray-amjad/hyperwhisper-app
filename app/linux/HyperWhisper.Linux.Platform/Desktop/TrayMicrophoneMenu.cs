namespace HyperWhisper.Linux.Platform.Desktop;

public enum TrayMicrophoneRowKind
{
    /// <summary>"Default · &lt;automatic pick&gt;". Picking it clears the saved choice.</summary>
    Default,

    /// <summary>The saved device, unplugged: shown checked and disabled, never clickable.</summary>
    NotConnected,

    /// <summary>A connected device. Picking it saves it.</summary>
    Device,
}

/// <summary>
/// One row of the tray's Microphone submenu. The device id and name stay in this process;
/// only <see cref="Label"/> is sent to the helper, and a click comes back as an index.
/// </summary>
public sealed record TrayMicrophoneRow(TrayMicrophoneRowKind Kind, string? DeviceId, string? DeviceName, string Label);

/// <summary>
/// The tray's Microphone submenu, in the macOS order (MainAppView.swift): "Default · &lt;pick&gt;",
/// the saved device when it is not connected, a separator the helper draws, then one row per
/// connected device. The rows and their localized labels come from the application's one
/// microphone picker; this type only orders, bounds and indexes them.
/// </summary>
public sealed class TrayMicrophoneMenu
{
    /// <summary>At most this many connected devices, plus the selected one when it sits past them.</summary>
    public const int MaximumDevices = 50;

    private TrayMicrophoneMenu(IReadOnlyList<TrayMicrophoneRow> rows, int activeIndex, bool enabled)
    {
        Rows = rows;
        ActiveIndex = activeIndex;
        Enabled = enabled;
    }

    public IReadOnlyList<TrayMicrophoneRow> Rows { get; }

    /// <summary>Index into <see cref="Rows"/> of the checked row, or -1.</summary>
    public int ActiveIndex { get; }

    /// <summary>False while onboarding is open: its microphone step owns the choice then.</summary>
    public bool Enabled { get; }

    /// <summary>True when the second row is the saved device that is not connected.</summary>
    public bool HasMissingDevice => Rows.Count > 1 && Rows[1].Kind == TrayMicrophoneRowKind.NotConnected;

    public bool IsSelectable(int index) =>
        Enabled && index >= 0 && index < Rows.Count && Rows[index].Kind != TrayMicrophoneRowKind.NotConnected;

    /// <summary>True when both menus show the same thing and resolve every index to the same device.</summary>
    public bool HasSameContent(TrayMicrophoneMenu other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return ActiveIndex == other.ActiveIndex && Enabled == other.Enabled && Rows.SequenceEqual(other.Rows);
    }

    /// <summary>Null when <paramref name="choices"/> has no "Default" row: there is no list to show yet.</summary>
    public static TrayMicrophoneMenu? Create(
        IEnumerable<TrayMicrophoneRow> choices, TrayMicrophoneRow? selected, bool enabled)
    {
        ArgumentNullException.ThrowIfNull(choices);
        var all = choices.ToList();
        if (all.Find(row => row.Kind == TrayMicrophoneRowKind.Default) is not { } first) return null;
        var ordered = new List<TrayMicrophoneRow> { first };
        if (all.Find(row => row.Kind == TrayMicrophoneRowKind.NotConnected) is { } missing) ordered.Add(missing);
        var devices = all.Where(row => row.Kind == TrayMicrophoneRowKind.Device).ToList();
        ordered.AddRange(devices.Where((row, index) => index < MaximumDevices || row == selected).Take(MaximumDevices + 1));
        return new TrayMicrophoneMenu(
            ordered.Select(row => row with { Label = BoundLabel(row) }).ToList(),
            selected is null ? -1 : ordered.IndexOf(selected), enabled);
    }

    /// <summary>As <see cref="TrayModeMenu.BoundLabel(string?)"/>, but a long unplugged device
    /// loses the end of its NAME, never the "(not connected)" that follows it.</summary>
    private static string BoundLabel(TrayMicrophoneRow row)
    {
        var label = TrayModeMenu.BoundLabel(row.Label, int.MaxValue / 2);
        if (label.Length > TrayModeMenu.MaximumLabelLength && row.Kind == TrayMicrophoneRowKind.NotConnected)
        {
            var name = TrayModeMenu.BoundLabel(row.DeviceName, int.MaxValue / 2);
            var room = TrayModeMenu.MaximumLabelLength - (label.Length - name.Length) - TrayModeMenu.Ellipsis.Length;
            if (name.Length > 0 && room > 0 && label.Contains(name, StringComparison.Ordinal))
                return label.Replace(name, TrayModeMenu.BoundLabel(name, room), StringComparison.Ordinal);
        }
        return TrayModeMenu.BoundLabel(row.Label);
    }
}
