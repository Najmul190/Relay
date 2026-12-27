using System.Text.Json;

sealed record FailedSend(Guid Id, string Source, string PhoneId, string PhoneName, string Reason, DateTime FailedUtc,
    bool Preparing = false);

sealed class FailedSends(string directory)
{
    string PathFor(Guid id) => Path.Combine(directory, id.ToString("N") + ".json");

    public void Write(FailedSend failure)
    {
        Directory.CreateDirectory(directory);
        var path = PathFor(failure.Id);
        var staged = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(staged, JsonSerializer.Serialize(failure));
            File.Move(staged, path, overwrite: true);
        }
        finally { File.Delete(staged); }
    }

    public FailedSend? Read(Guid id)
    {
        try
        {
            using var stream = File.Open(PathFor(id), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var entry = JsonSerializer.Deserialize<FailedSend>(stream);
            return entry?.Id == id && PhoneRegistry.ValidId(entry.PhoneId) &&
                !string.IsNullOrWhiteSpace(entry.Source) && Path.IsPathFullyQualified(entry.Source) ? entry : null;
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        catch (JsonException) { return null; }
    }

    public IEnumerable<FailedSend> Recent()
    {
        if (!Directory.Exists(directory)) yield break;
        foreach (var file in new DirectoryInfo(directory).EnumerateFiles("*.json").OrderByDescending(file => file.LastWriteTimeUtc))
            if (Guid.TryParseExact(Path.GetFileNameWithoutExtension(file.Name), "N", out var id) && Read(id) is { } entry)
                yield return entry;
    }

    public void Remove(Guid id)
    {
        if (Directory.Exists(directory)) File.Delete(PathFor(id));
    }

    public IEnumerable<Guid> Ids()
    {
        if (!Directory.Exists(directory)) yield break;
        foreach (var file in Directory.EnumerateFiles(directory, "*.json"))
            if (Guid.TryParseExact(Path.GetFileNameWithoutExtension(file), "N", out var id)) yield return id;
    }
}
