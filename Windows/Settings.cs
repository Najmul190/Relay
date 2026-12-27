using System.IO;
using System.Text.Json;

sealed class AppSettings
{
    public string? InboxFolder { get; set; }
    public bool NotificationsEnabled { get; set; } = true;
    public bool AutoCopyReceivedText { get; set; } = false;
    public bool ShowReceivedImmediately { get; set; } = false;
    public bool GlobalHotkeyEnabled { get; set; } = true;
    public uint GlobalHotkeyModifiers { get; set; } = GlobalHotkeyManager.DefaultModifiers;
    public int GlobalHotkeyVirtualKey { get; set; } = GlobalHotkeyManager.DefaultVirtualKey;

    public static string DefaultInbox =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "Relay");

    public string ResolveInbox()
    {
        if (string.IsNullOrWhiteSpace(InboxFolder)) return DefaultInbox;
        return Path.GetFullPath(InboxFolder);
    }

    public static AppSettings Load(string root)
    {
        try
        {
            var path = Path.Combine(root, "settings.json");
            if (File.Exists(path))
            {
                var loaded = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path));
                if (loaded != null) return loaded;
            }
        }
        catch { }
        return new AppSettings();
    }

    public void Save(string root)
    {
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "settings.json");
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(tmp, path, true);
    }
}
