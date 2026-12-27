using System.Text.RegularExpressions;

enum PhoneAccess { Both, SendOnly, ReceiveOnly }

sealed record TrustedPhone(string Id, string Name, PhoneAccess Access = PhoneAccess.Both)
{
    public bool CanSendToPc => Access != PhoneAccess.ReceiveOnly;
    public bool CanReceiveFromPc => Access != PhoneAccess.SendOnly;
    public override string ToString() => Name;
}

// The credential digest remains the namespace for queue and resume data. Keep
// broad trust files readable by earlier releases. Restricted records use file
// names earlier versions do not recognize, so rollback does not grant access.
sealed class PhoneRegistry(string root)
{
    readonly record struct Registration(string Path, bool Legacy, PhoneAccess Access);

    readonly string legacy = Path.Combine(root, "phone");
    readonly string devices = Path.Combine(root, "phones");
    readonly string revoked = Path.Combine(root, "revoked-phones");
    static readonly PhoneAccess[] restrictedRoles = [PhoneAccess.SendOnly, PhoneAccess.ReceiveOnly];

    internal static bool ValidId(string? id) => id is { Length: 64 } && Regex.IsMatch(id, @"\A[0-9A-F]{64}\z");

    static string ReadLabel(string path)
    {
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
    string RestrictedPath(string id, bool original, PhoneAccess access) =>
        Path.Combine(devices, id + (original ? ".legacy" : "") + (access == PhoneAccess.SendOnly ? ".send" : ".receive"));

    Registration? Find(string id)
    {
        if (!ValidId(id) || File.Exists(RevokedPath(id))) return null;

        // Restricted records win over broad records if an interrupted restore left both.
        foreach (var access in restrictedRoles)
        {
            var restricted = RestrictedPath(id, false, access);
            if (File.Exists(restricted)) return new Registration(restricted, false, access);
            restricted = RestrictedPath(id, true, access);
            if (File.Exists(restricted)) return new Registration(restricted, true, access);
        }

        var path = DevicePath(id);
        if (File.Exists(path)) return new Registration(path, false, PhoneAccess.Both);
        return LegacyId() == id ? new Registration(legacy, true, PhoneAccess.Both) : null;
    }

    public PhoneAccess? Access(string id) => Find(id)?.Access;
    public bool Contains(string id) => Find(id) != null;

    public TrustedPhone[] List()
    {
        var ids = new HashSet<string>();
        if (LegacyId() is { } original) ids.Add(original);
        if (Directory.Exists(devices))
        {
            foreach (var path in Directory.EnumerateFiles(devices))
            {
                var extension = Path.GetExtension(path);
                if (extension is not (".txt" or ".send" or ".receive")) continue;
                var id = Path.GetFileNameWithoutExtension(path);
                if (extension != ".txt" && id.EndsWith(".legacy", StringComparison.Ordinal))
                    id = id[..^7];
                if (ValidId(id)) ids.Add(id);
            }
        }

        var result = new List<TrustedPhone>();
        foreach (var id in ids)
        {
            if (Find(id) is not { } registration) continue;
            if (registration.Legacy)
            {
                result.Add(new TrustedPhone(id, OriginalName(id), registration.Access));
                continue;
            }
            try { result.Add(new TrustedPhone(id, ReadLabel(registration.Path), registration.Access)); }
            catch (FileNotFoundException) { /* Changed by another Relay process. */ }
        }
        return result.OrderBy(phone => phone.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    string OriginalName(string id)
    {
        try { return ReadLabel(LegacyLabel(id)); }
        catch (FileNotFoundException) { return "Original iPhone"; }
        catch (DirectoryNotFoundException) { return "Original iPhone"; }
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
        var registration = Find(id) ?? throw new InvalidOperationException("This iPhone is no longer paired.");
        name = name.Trim();
        if (name.Length is < 1 or > 40 || name.Any(char.IsControl))
            throw new ArgumentException("Enter a name of 1 to 40 characters.");
        if (List().Any(phone => phone.Id != id && string.Equals(phone.Name, name, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("Another iPhone already uses that name.");
        WriteLabel(registration.Legacy ? LegacyLabel(id) : registration.Path, name);
    }

    public void SetAccess(string id, PhoneAccess access)
    {
        if (!Enum.IsDefined(access)) throw new ArgumentOutOfRangeException(nameof(access));
        var registration = Find(id) ?? throw new InvalidOperationException("This iPhone is no longer paired.");
        if (registration.Access == access) return;
        Directory.CreateDirectory(devices);

        if (access != PhoneAccess.Both)
        {
            // A broad credential may have been written during an interrupted restore.
            // Remove that duplicate before publishing another restricted role.
            if (registration.Access != PhoneAccess.Both)
            {
                File.Delete(DevicePath(id));
                if (LegacyId() == id) File.Delete(legacy);
            }
            File.Move(registration.Path, RestrictedPath(id, registration.Legacy, access));
        }
        else if (!registration.Legacy)
        {
            File.Move(registration.Path, DevicePath(id), overwrite: true);
        }
        else if (!File.Exists(legacy))
        {
            File.Move(registration.Path, legacy);
        }
        else if (LegacyId() == id)
        {
            File.Delete(registration.Path);
        }
        else
        {
            // A rolled-back build may have used the legacy slot for a new
            // pairing. Leave it paired and restore this phone as an additional device.
            WriteLabel(DevicePath(id), OriginalName(id));
            File.Delete(registration.Path);
        }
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
        if (Find(id) is not { } registration) return;
        Directory.CreateDirectory(revoked);
        if (registration.Access != PhoneAccess.Both)
        {
            File.Delete(DevicePath(id));
            if (LegacyId() == id) File.Delete(legacy);
        }
        File.Move(registration.Path, RevokedPath(id));
    }
}
