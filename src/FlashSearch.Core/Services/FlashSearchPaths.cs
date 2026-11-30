using System;
using System.IO;
using System.Linq;

namespace FlashSearch.Core.Services;

/// <summary>
/// Resolves FlashSearch's per-user or self-contained Windows portable data directory.
/// Portable mode activates when --portable is passed, FLASHSEARCH_PORTABLE=1 is set,
/// or a portable.flag / data\ folder exists alongside the executable.
/// </summary>
public static class FlashSearchPaths
{
    public static bool IsPortableMode
    {
        get
        {
            if (string.Equals(Environment.GetEnvironmentVariable("FLASHSEARCH_PORTABLE"), "1", StringComparison.Ordinal))
            {
                return true;
            }

            try
            {
                if (Environment.GetCommandLineArgs().Any(a => string.Equals(a, "--portable", StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }
            }
            catch
            {
                // Ignore command-line inspection errors in restricted hosts
            }

            string baseDir = AppContext.BaseDirectory;
            return File.Exists(Path.Combine(baseDir, "portable.flag")) ||
                   Directory.Exists(Path.Combine(baseDir, "data"));
        }
    }

    public static string DataDirectory => IsPortableMode
        ? Path.Combine(AppContext.BaseDirectory, "data")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FlashSearch");

    public static string GetDataFile(string fileName) => Path.Combine(DataDirectory, fileName);

    public static string GetDataSubdirectory(params string[] segments)
    {
        var all = new string[segments.Length + 1];
        all[0] = DataDirectory;
        Array.Copy(segments, 0, all, 1, segments.Length);
        return Path.Combine(all);
    }
}
