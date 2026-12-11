using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace AgentAdapters.Transport;

internal static class ExecutableResolver
{
    public static string? Resolve(string configuredExecutable)
    {
        if (string.IsNullOrWhiteSpace(configuredExecutable))
        {
            return null;
        }

        string trimmed = configuredExecutable.Trim();
        bool hasDirectorySeparator =
            trimmed.Contains(Path.DirectorySeparatorChar) ||
            trimmed.Contains(Path.AltDirectorySeparatorChar) ||
            Path.IsPathRooted(trimmed);

        if (hasDirectorySeparator)
        {
            string fullPath = Path.GetFullPath(trimmed);
            if (File.Exists(fullPath))
            {
                return fullPath;
            }

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows) && !Path.HasExtension(fullPath))
            {
                foreach (string ext in GetWindowsPathExtensions())
                {
                    string candidate = fullPath + ext;
                    if (File.Exists(candidate))
                    {
                        return candidate;
                    }
                }
            }

            return null;
        }

        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv))
        {
            return null;
        }

        string[] directories = pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        string[] extensions = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
            ? (Path.HasExtension(trimmed) ? [string.Empty] : GetWindowsPathExtensions())
            : [string.Empty];

        foreach (string rawDir in directories)
        {
            string dir = rawDir.Trim().Trim('"');
            if (string.IsNullOrWhiteSpace(dir))
            {
                continue;
            }

            foreach (string ext in extensions)
            {
                string candidate = Path.Combine(dir, trimmed + ext);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    public static ProcessStartInfo CreateStartInfo(
        string resolvedExecutablePath,
        IReadOnlyList<string> arguments,
        string workspacePath,
        IReadOnlyDictionary<string, string?> environmentVariables)
    {
        bool isWindowsBatchShim =
            RuntimeInformation.IsOSPlatform(OSPlatform.Windows) &&
            (resolvedExecutablePath.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) ||
             resolvedExecutablePath.EndsWith(".bat", StringComparison.OrdinalIgnoreCase));

        var startInfo = new ProcessStartInfo
        {
            FileName = isWindowsBatchShim ? GetWindowsCmdPath() : resolvedExecutablePath,
            WorkingDirectory = Path.GetFullPath(workspacePath),
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        if (isWindowsBatchShim)
        {
            startInfo.ArgumentList.Add("/d");
            startInfo.ArgumentList.Add("/s");
            startInfo.ArgumentList.Add("/c");
            startInfo.ArgumentList.Add(resolvedExecutablePath);
        }

        foreach (string arg in arguments)
        {
            startInfo.ArgumentList.Add(arg);
        }

        foreach (KeyValuePair<string, string?> kvp in environmentVariables)
        {
            if (kvp.Value is null)
            {
                startInfo.Environment.Remove(kvp.Key);
            }
            else
            {
                startInfo.Environment[kvp.Key] = kvp.Value;
            }
        }

        return startInfo;
    }

    private static string GetWindowsCmdPath()
    {
        string? comSpec = Environment.GetEnvironmentVariable("ComSpec");
        return !string.IsNullOrWhiteSpace(comSpec) ? comSpec : "cmd.exe";
    }

    private static string[] GetWindowsPathExtensions()
    {
        string? pathExt = Environment.GetEnvironmentVariable("PATHEXT");
        if (string.IsNullOrWhiteSpace(pathExt))
        {
            return [".exe", ".cmd", ".bat", ".com"];
        }

        return pathExt
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(ext => ext.StartsWith('.') ? ext.ToLowerInvariant() : "." + ext.ToLowerInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }
}
