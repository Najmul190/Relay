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
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        string text = reader.ReadToEnd();
        if (text.Length == 0)
            throw new InvalidOperationException("This file contains no text to copy.");
        if (text.Contains('\0'))
            throw new InvalidOperationException("This file contains data that cannot be copied as plain text.");
        return text;
    }
}
