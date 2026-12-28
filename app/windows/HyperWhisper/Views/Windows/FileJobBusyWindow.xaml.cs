using System.Windows;

namespace HyperWhisper.Views.Windows;

/// <summary>
/// FILE JOB BUSY WINDOW
///
/// Asks whether a new file job may cancel the running one. Keep Running is the
/// default: Enter, Escape and closing the window all choose it.
///
/// Not modal, so the running job's progress window and its Cancel stay live. No
/// owner, because the main window may be hidden in the tray, and topmost, because the
/// progress window in the middle of the screen is topmost too.
/// </summary>
public partial class FileJobBusyWindow : Window
{
    private readonly TaskCompletionSource<bool> _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public FileJobBusyWindow()
    {
        InitializeComponent();
        Closed += (_, _) => _answer.TrySetResult(false);
    }

    /// <summary>True when the user chose Cancel It and Start. Completes when the window has closed.</summary>
    internal Task<bool> Answer => _answer.Task;

    /// <summary>Shows the question in front of everything and returns the answer.</summary>
    public static Task<bool> AskAsync()
    {
        var window = new FileJobBusyWindow();
        window.Show();
        window.Activate();
        return window.Answer;
    }

    private void CancelAndStartButton_Click(object sender, RoutedEventArgs e)
    {
        _answer.TrySetResult(true);
        Close();
    }

    private void KeepRunningButton_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }
}
