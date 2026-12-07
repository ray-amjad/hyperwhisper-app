// QUICK CAPTURE → TEXT FILE
// The Windows destination for the Quick Capture shortcut (macOS sends the same
// capture to Apple Notes, NotesDestination.swift). Ray chose a new text file in a
// folder the user picks; the folder default and the file name are shared with
// Linux so a capture looks the same on both:
//   folder  %USERPROFILE%\Documents\HyperWhisper\Quick Capture
//           (the Documents Known Folder, so a redirected Documents still works)
//   file    HyperWhisper YYYY-MM-DD HH-mm-ss.txt, UTF-8, the transcript only
//
// No WPF here: the console test project compiles this file on its own.

using System.Globalization;
using System.IO;
using System.Text;
using HyperWhisper.Models;

namespace HyperWhisper.Services;

public static class QuickCaptureFileWriter
{
    /// <summary>The highest " (n)" suffix tried before giving up on a free name.</summary>
    private const int MaxNameAttempts = 100;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>
    /// Documents\HyperWhisper\Quick Capture. MyDocuments resolves through the
    /// Known Folder API, so OneDrive or Group Policy redirection is honoured.
    /// </summary>
    public static string DefaultFolder()
        => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            "HyperWhisper",
            "Quick Capture");

    /// <summary>
    /// The folder a capture goes to: the user's choice, or the default when
    /// none is stored. Never touches the disk.
    /// </summary>
    public static string ResolveFolder(string? stored)
        => string.IsNullOrWhiteSpace(stored) ? DefaultFolder() : stored.Trim();

    /// <summary>"HyperWhisper 2026-12-07 10-04-05.txt", in local time.</summary>
    public static string FileNameFor(DateTime localTime)
        => "HyperWhisper " + localTime.ToString("yyyy-MM-dd HH-mm-ss", CultureInfo.InvariantCulture) + ".txt";

    /// <summary>
    /// Writes <paramref name="text"/> to a NEW file in <paramref name="folder"/>
    /// (created if missing) and returns its full path. Two captures in the same
    /// second never overwrite each other: the second one gets " (2)", and so on.
    /// </summary>
    public static Result<string> Write(string folder, string text, DateTime localTime)
    {
        if (string.IsNullOrWhiteSpace(folder))
            return Result<string>.Failure("No Quick Capture folder");
        if (string.IsNullOrWhiteSpace(text))
            return Result<string>.Failure("Empty transcript");

        try
        {
            Directory.CreateDirectory(folder);
        }
        catch (Exception ex)
        {
            return Result<string>.Failure($"Could not create the Quick Capture folder ({ex.GetType().Name})", ex);
        }

        var baseName = FileNameFor(localTime);
        var stem = Path.GetFileNameWithoutExtension(baseName);
        var bytes = Utf8NoBom.GetBytes(text);

        for (var attempt = 1; attempt <= MaxNameAttempts; attempt++)
        {
            var name = attempt == 1 ? baseName : $"{stem} ({attempt}).txt";
            var path = Path.Combine(folder, name);
            try
            {
                // CreateNew, not Create: an existing capture is never overwritten,
                // even when another write lands between a check and the open.
                using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                stream.Write(bytes, 0, bytes.Length);
                return Result<string>.Success(path);
            }
            catch (IOException) when (File.Exists(path))
            {
                // Taken: try the next suffix.
            }
            catch (Exception ex)
            {
                return Result<string>.Failure($"Could not write the Quick Capture file ({ex.GetType().Name})", ex);
            }
        }

        return Result<string>.Failure("No free Quick Capture file name");
    }
}
