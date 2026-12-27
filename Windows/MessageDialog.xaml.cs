using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;

public partial class MessageDialog : Window
{
    readonly Hub hub;
    readonly ReceivedMessage message;
    string? savedPath;
    string? linkUrl;

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    internal MessageDialog(Hub hub, ReceivedMessage message)
    {
        this.hub = hub;
        this.message = message;
        savedPath = !string.IsNullOrEmpty(message.SavedPath) && File.Exists(message.SavedPath) ? message.SavedPath : null;

        InitializeComponent();
        MessageTextBox.Text = message.Text;
        SubtitleText.Text = $"sent a message · {message.ReceivedUtc.ToLocalTime():t}";

        var trimmed = message.Text.Trim();
        if (trimmed.Length is > 0 and <= 2048 && !trimmed.Any(char.IsWhiteSpace) &&
            Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            linkUrl = uri.AbsoluteUri;
            OpenLinkButton.ToolTip = linkUrl;
            OpenLinkButton.Visibility = Visibility.Visible;
        }

        UpdateSaveButtons();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;
        int dark = 1;
        DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int));
        int captionColor = 0x00100F0E;
        DwmSetWindowAttribute(hwnd, 35, ref captionColor, sizeof(int));
    }

    void UpdateSaveButtons()
    {
        var hasSaved = !string.IsNullOrEmpty(savedPath) && File.Exists(savedPath);
        SaveTxtButton.Visibility = hasSaved ? Visibility.Collapsed : Visibility.Visible;
        OpenLocationButton.Visibility = hasSaved ? Visibility.Visible : Visibility.Collapsed;
    }

    void Copy_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            System.Windows.Clipboard.SetText(message.Text);
            CopyButton.Content = "Copied";
            FeedbackText.Text = "Copied message to clipboard.";
            FeedbackText.Visibility = Visibility.Visible;
        }
        catch (Exception ex)
        {
            FeedbackText.Text = ex.Message;
            FeedbackText.Visibility = Visibility.Visible;
        }
    }

    void OpenLink_Click(object sender, RoutedEventArgs e)
    {
        if (linkUrl == null) return;
        try { Process.Start(new ProcessStartInfo(linkUrl) { UseShellExecute = true }); }
        catch (Exception ex)
        {
            FeedbackText.Text = ex.Message;
            FeedbackText.Visibility = Visibility.Visible;
        }
    }

    void SaveTxt_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            savedPath = hub.SaveMessageAsText(message.Id);
            UpdateSaveButtons();
            FeedbackText.Text = $"Saved as {Path.GetFileName(savedPath)}.";
            FeedbackText.Visibility = Visibility.Visible;
        }
        catch (Exception ex)
        {
            FeedbackText.Text = ex.Message;
            FeedbackText.Visibility = Visibility.Visible;
        }
    }

    void OpenLocation_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(savedPath) || !File.Exists(savedPath)) return;
        try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{savedPath}\"") { UseShellExecute = true }); }
        catch { }
    }

    void Close_Click(object sender, RoutedEventArgs e) => Close();

    void Dialog_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Close();
            e.Handled = true;
        }
    }

    internal static void ShowMessage(Hub hub, ReceivedMessage message)
    {
        var dialog = new MessageDialog(hub, message);
        dialog.Show();
        dialog.Activate();
    }
}
