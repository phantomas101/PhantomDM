namespace PhantomDM.Shared;

/// <summary>
/// Makes a server-suggested file name safe to write on Windows and Linux.
/// Arabic and other Unicode names are preserved; only characters that are
/// illegal on Windows, path separators, control characters, reserved device
/// names, and trailing dots/spaces are neutralized.
/// </summary>
public static class FileNameSanitizer
{
    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    private const string IllegalChars = "<>:\"/\\|?*";
    private const int MaxFileNameLength = 200;

    public static string Sanitize(string? fileName, string fallback = "download")
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return fallback;
        }

        // Strip any directory portion a hostile server might include.
        var name = fileName.Replace('\\', '/');
        var lastSlash = name.LastIndexOf('/');
        if (lastSlash >= 0)
        {
            name = name[(lastSlash + 1)..];
        }

        var chars = name.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            if (chars[i] < 0x20 || IllegalChars.Contains(chars[i]))
            {
                chars[i] = '_';
            }
        }

        name = new string(chars).Trim().TrimEnd('.', ' ');

        if (name.Length == 0 || name is "." or "..")
        {
            return fallback;
        }

        var extension = Path.GetExtension(name);
        var stem = extension.Length > 0 ? name[..^extension.Length] : name;

        if (ReservedNames.Contains(stem))
        {
            stem += "_";
            name = stem + extension;
        }

        if (name.Length > MaxFileNameLength)
        {
            var keepStem = Math.Max(1, MaxFileNameLength - extension.Length);
            name = stem[..Math.Min(keepStem, stem.Length)] + extension;
        }

        return name;
    }
}
