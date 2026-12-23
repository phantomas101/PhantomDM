using System;
using System.IO;

namespace PhantomDM.App.Services;

public static class AppPaths
{
    public static string DataDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PhantomDM");

    public static string DatabasePath => Path.Combine(DataDirectory, "phantomdm.db");
    public static string LogsDirectory => Path.Combine(DataDirectory, "logs");
    public static string TempDirectory => Path.Combine(DataDirectory, "temp");

    public static string DefaultDownloadFolder
    {
        get
        {
            var downloads = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "PhantomDM");
            return downloads;
        }
    }

    public static void EnsureDirectories()
    {
        Directory.CreateDirectory(DataDirectory);
        Directory.CreateDirectory(LogsDirectory);
        Directory.CreateDirectory(TempDirectory);
    }
}
