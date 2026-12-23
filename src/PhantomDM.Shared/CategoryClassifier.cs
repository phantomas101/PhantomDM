namespace PhantomDM.Shared;

/// <summary>Maps a file extension to one of the built-in download categories.</summary>
public static class CategoryClassifier
{
    public static readonly IReadOnlyDictionary<string, string[]> BuiltInCategories =
        new Dictionary<string, string[]>
        {
            ["Programs"] = ["exe", "msi", "msix", "appx", "iso"],
            ["Compressed"] = ["zip", "rar", "7z", "tar", "gz", "bz2", "xz"],
            ["Documents"] = ["pdf", "doc", "docx", "xls", "xlsx", "ppt", "pptx", "txt", "csv"],
            ["Music"] = ["mp3", "wav", "flac", "aac", "m4a", "ogg"],
            ["Videos"] = ["mp4", "mkv", "avi", "mov", "webm", "wmv"],
            ["Images"] = ["jpg", "jpeg", "png", "gif", "bmp", "webp", "svg"],
            ["Others"] = [],
        };

    public static string Classify(string fileName)
    {
        var extension = Path.GetExtension(fileName).TrimStart('.').ToLowerInvariant();
        if (extension.Length == 0)
        {
            return "Others";
        }

        foreach (var (category, extensions) in BuiltInCategories)
        {
            if (extensions.Contains(extension))
            {
                return category;
            }
        }

        return "Others";
    }
}
