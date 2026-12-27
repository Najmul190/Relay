using System.Windows;
using System.Windows.Input;

public partial class StudioDialog : Window
{
    bool confirmed;

    StudioDialog(string title, string body, string? detail, string confirmLabel, string? cancelLabel, bool destructive)
    {
        InitializeComponent();
        Title = title;
        HeadingText.Text = title;
        BodyText.Text = body;

        if (!string.IsNullOrWhiteSpace(detail))
        {
            DetailText.Text = detail;
            DetailBox.Visibility = Visibility.Visible;
        }

        ConfirmButton.Content = confirmLabel;
        if (destructive)
            ConfirmButton.Style = (Style)FindResource("DestructiveSolidButton");

        if (cancelLabel != null)
        {
            CancelButton.Content = cancelLabel;
            CancelButton.Visibility = Visibility.Visible;
        }
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        RelayHelpers.ApplyDarkTitleBar(this);
    }

    void Dialog_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            confirmed = false;
            Close();
            e.Handled = true;
        }
    }

    void Cancel_Click(object sender, RoutedEventArgs e)
    {
        confirmed = false;
        Close();
    }

    void Confirm_Click(object sender, RoutedEventArgs e)
    {
        confirmed = true;
        Close();
    }

    static Window? ResolveOwner()
    {
        var app = System.Windows.Application.Current;
        if (app == null) return null;
        foreach (Window w in app.Windows)
            if (w.IsVisible && w.IsActive) return w;
        foreach (Window w in app.Windows)
            if (w.IsVisible) return w;
        return null;
    }

    public static void Info(string title, string body, string? detail = null)
    {
        _ = Run(title, body, detail, "OK", null, destructive: false);
    }

    public static bool Confirm(string title, string body, string confirmLabel, string cancelLabel = "Cancel", string? detail = null, bool destructive = false)
    {
        return Run(title, body, detail, confirmLabel, cancelLabel, destructive);
    }

    static bool Run(string title, string body, string? detail, string confirmLabel, string? cancelLabel, bool destructive)
    {
        var app = System.Windows.Application.Current;
        if (app == null)
        {
            var result = System.Windows.Forms.MessageBox.Show(body, title,
                cancelLabel != null ? System.Windows.Forms.MessageBoxButtons.YesNo : System.Windows.Forms.MessageBoxButtons.OK);
            return result == System.Windows.Forms.DialogResult.Yes || result == System.Windows.Forms.DialogResult.OK;
        }

        bool ShowOnUi()
        {
            var dialog = new StudioDialog(title, body, detail, confirmLabel, cancelLabel, destructive);
            var owner = ResolveOwner();
            if (owner != null)
            {
                dialog.Owner = owner;
                dialog.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            }
            else
            {
                dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            }
            dialog.ShowDialog();
            return dialog.confirmed;
        }

        return app.Dispatcher.CheckAccess() ? ShowOnUi() : app.Dispatcher.Invoke(ShowOnUi);
    }
}
