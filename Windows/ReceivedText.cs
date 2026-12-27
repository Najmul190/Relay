using System.Text;

static class ReceivedText
{
    public static bool IsTextFile(string path) =>
        Path.GetExtension(path).Equals(".txt", StringComparison.OrdinalIgnoreCase);

    public static string Read(string path)
    {
        using var stream = File.OpenRead(path);
        if (stream.Length > 1024 * 1024)
            throw new InvalidOperationException("Use Explorer to open text files larger than 1 MB.");
        string text = Read(stream);
        if (text.Length == 0)
            throw new InvalidOperationException("This file contains no text to copy.");
        if (text.Contains('\0'))
            throw new InvalidOperationException("This file contains data that cannot be copied as plain text.");
        return text;
    }

    public static Uri? ReadWebLink(string path)
    {
        if (!IsTextFile(path)) return null;
        try
        {
            using var stream = File.OpenRead(path);
            if (stream.Length > 4096) return null;
            var text = Read(stream).Trim();
            if (text.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c == '\\') ||
                !Uri.TryCreate(text, UriKind.Absolute, out var address) || !address.IsWellFormedOriginalString() ||
                (address.Scheme != Uri.UriSchemeHttps && address.Scheme != Uri.UriSchemeHttp) ||
                address.Host.Length == 0 || address.UserInfo.Length != 0) return null;
            return address;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    static string Read(Stream stream)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
        return reader.ReadToEnd();
    }
}
