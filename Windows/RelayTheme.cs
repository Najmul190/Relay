using System.Runtime.InteropServices;
using Microsoft.Win32;

enum RelayAppearance { Light, Dark, HighContrast }

static class RelayTheme
{
    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

    public static RelayAppearance Current()
    {
        if (SystemInformation.HighContrast) return RelayAppearance.HighContrast;
        return Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
            "AppsUseLightTheme", 1) is 0 ? RelayAppearance.Dark : RelayAppearance.Light;
    }

    public static void Apply(Form window, RelayAppearance appearance, Label? heading = null, params Button[] primary)
    {
        bool highContrast = appearance == RelayAppearance.HighContrast;
        bool dark = appearance == RelayAppearance.Dark;
        var background = highContrast ? SystemColors.Control : dark ? Color.FromArgb(26, 30, 33) : Color.FromArgb(244, 247, 247);
        var foreground = highContrast ? SystemColors.ControlText : dark ? Color.FromArgb(234, 241, 240) : Color.FromArgb(23, 43, 43);
        var surface = highContrast ? SystemColors.Window : dark ? Color.FromArgb(35, 40, 44) : Color.White;
        var surfaceText = highContrast ? SystemColors.WindowText : foreground;
        var accent = highContrast ? foreground : dark ? Color.FromArgb(48, 198, 174) : Color.FromArgb(0, 102, 91);
        window.BackColor = background;
        window.ForeColor = foreground;
        if (heading != null) heading.ForeColor = accent;

        void Style(Control parent)
        {
            foreach (Control child in parent.Controls)
            {
                switch (child)
                {
                    case ListView list:
                        list.BackColor = surface;
                        list.ForeColor = surfaceText;
                        list.OwnerDraw = !highContrast;
                        break;
                    case ComboBox choices:
                        choices.FlatStyle = highContrast ? FlatStyle.Standard : FlatStyle.Flat;
                        choices.BackColor = surface;
                        choices.ForeColor = surfaceText;
                        break;
                    case TextBoxBase edit:
                        edit.BackColor = surface;
                        edit.ForeColor = surfaceText;
                        break;
                    case Button button:
                        button.FlatStyle = highContrast ? FlatStyle.System : FlatStyle.Flat;
                        if (highContrast)
                        {
                            button.BackColor = SystemColors.Control;
                            button.ForeColor = SystemColors.ControlText;
                            button.UseVisualStyleBackColor = true;
                            break;
                        }
                        button.UseVisualStyleBackColor = false;
                        bool primaryAction = primary.Contains(button);
                        button.FlatAppearance.BorderColor = accent;
                        button.BackColor = primaryAction ? accent : background;
                        button.ForeColor = primaryAction ? (dark ? background : Color.White) : foreground;
                        break;
                }
                Style(child);
            }
        }
        Style(window);

        if (window.IsHandleCreated)
        {
            int caption = dark ? 1 : 0;
            DwmSetWindowAttribute(window.Handle, 20, ref caption, sizeof(int));
        }
    }
}
