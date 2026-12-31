using HyperWhisper.Models;

namespace HyperWhisper.Services;

/// <summary>The preset's name on a mode card (macOS ModeCard).</summary>
internal static class PresetLabel
{
    /// <summary>The text key for the preset a mode runs, as <see cref="PresetTypeExtensions.FromString"/> reads it.</summary>
    internal static string KeyFor(string? preset) => PresetTypeExtensions.FromString(preset ?? "") switch
    {
        // The editor's own text for it adds "(Recommended)".
        PresetType.Hyper => "modes.preset.hyper.name",
        var other => $"mode.editor.preset.{other.ToStringValue()}",
    };
}
