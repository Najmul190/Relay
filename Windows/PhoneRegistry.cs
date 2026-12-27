using System.Text.RegularExpressions;

sealed record TrustedPhone(string Id, string Name)
{
    public override string ToString() => Name;
}

// Keep the original trust file readable by an older Relay executable. The digest
// remains the namespace for its existing queue and resume data.
sealed class PhoneRegistry(string root)
{
    readonly string legacy = Path.Combine(root, "phone");
    readonly string devices = Path.Combine(root, "phones");
    readonly string revoked = Path.Combine(root, "revoked-phones");

    internal static bool ValidId(string? id) => id is { Length: 64 } && Regex.IsMatch(id, @"\A[0-9A-F]{64}\z");

    static string ReadLabel(string path)
    {
        // Explorer may be reading the registry while the tray updates it.
        using var reader = new StreamReader(File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete));
        return reader.ReadToEnd();
    }

    string? LegacyId()
    {
        try
        {
            var value = ReadLabel(legacy);
            return ValidId(value) ? value : null;
        }
        catch (FileNotFoundException) { return null; }
    }

    string DevicePath(string id) => Path.Combine(devices, id + ".txt");
    string LegacyLabel(string id) => Path.Combine(devices, id + ".legacy");
    string RevokedPath(string id) => Path.Combine(revoked, id + ".txt");

    public bool Contains(string id) => ValidId(id) && !File.Exists(RevokedPath(id)) &&
        (File.Exists(DevicePath(id)) || LegacyId() == id);

    public TrustedPhone[] List()
    {
        var result = new List<TrustedPhone>();
        var legacyId = LegacyId();
        if (legacyId != null && !File.Exists(RevokedPath(legacyId)))
        {
            string name;
            try { name = ReadLabel(LegacyLabel(legacyId)); }
            catch (FileNotFoundException) { name = "Original iPhone"; }
            catch (DirectoryNotFoundException) { name = "Original iPhone"; }
            result.Add(new TrustedPhone(legacyId, name));
        }
        if (Directory.Exists(devices))
        {
            foreach (var path in Directory.EnumerateFiles(devices, "*.txt"))
            {
                var id = Path.GetFileNameWithoutExtension(path);
                if (!ValidId(id) || id == legacyId || File.Exists(RevokedPath(id))) continue;
                try { result.Add(new TrustedPhone(id, ReadLabel(path))); }
                catch (FileNotFoundException) { /* Revoked by another Relay process. */ }
            }
        }
        return result.OrderBy(phone => phone.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    public bool Add(string id)
    {
        if (!ValidId(id) || Contains(id) || File.Exists(RevokedPath(id))) return false;
        var names = new HashSet<string>(List().Select(phone => phone.Name), StringComparer.OrdinalIgnoreCase);
        string name = "iPhone";
        for (int i = 2; names.Contains(name); i++) name = $"iPhone {i}";
        WriteLabel(DevicePath(id), name);
        return true;
    }

    public void Rename(string id, string name)
    {
        if (!Contains(id)) throw new InvalidOperationException("This iPhone is no longer paired.");
        name = name.Trim();
        if (name.Length is < 1 or > 40 || name.Any(char.IsControl))
            throw new ArgumentException("Enter a name of 1 to 40 characters.");
        if (List().Any(phone => phone.Id != id && string.Equals(phone.Name, name, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("Another iPhone already uses that name.");
        WriteLabel(LegacyId() == id ? LegacyLabel(id) : DevicePath(id), name);
    }

    void WriteLabel(string path, string name)
    {
        Directory.CreateDirectory(devices);
        var pending = path + ".tmp";
        try
        {
            File.WriteAllText(pending, name);
            File.Move(pending, path, overwrite: true);
        }
        finally { File.Delete(pending); }
    }

    public void Revoke(string id)
    {
        if (!Contains(id)) return;
        Directory.CreateDirectory(revoked);
        File.Move(LegacyId() == id ? legacy : DevicePath(id), RevokedPath(id));
    }
}
