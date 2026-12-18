namespace PcClient.Core.Execution;

internal static class LocalTools
{
    private static readonly Lazy<string?> FfmpegPath = new(FindFfmpeg);
    public static string? Ffmpeg => FfmpegPath.Value;

    public static string? FindExecutable(string name)
    {
        string path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (string directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            string root = directory.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(root)) continue;
            string file = Path.Combine(root, name);
            if (File.Exists(file)) return file;
        }
        return null;
    }

    private static string? FindFfmpeg()
    {
        string? system = FindExecutable(OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg");
        if (system is not null) return system;
        if (!OperatingSystem.IsWindows() || FindExecutable("python.exe") is not { } python) return null;

        // Some Windows Python installations already bundle FFmpeg with imageio-ffmpeg.
        string binaries = Path.Combine(Path.GetDirectoryName(python)!, "Lib", "site-packages", "imageio_ffmpeg", "binaries");
        try
        {
            return Directory.Exists(binaries)
                ? Directory.EnumerateFiles(binaries, "ffmpeg-win-*.exe").FirstOrDefault()
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }
}
