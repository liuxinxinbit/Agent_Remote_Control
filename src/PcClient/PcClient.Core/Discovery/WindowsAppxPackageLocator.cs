using System.Diagnostics;
using System.Runtime.InteropServices;

namespace PcClient.Core.Discovery;

/// <summary>
/// Locates installed official OpenAI.Codex MSIX package directories on Windows.
/// Queries <c>Get-AppxPackage -Name OpenAI.Codex</c> via system Windows PowerShell
/// using strictly constant arguments before falling back to <c>WindowsApps</c> directory
/// enumeration (which is commonly access-denied on standard Windows accounts).
/// Results are cached in-process to avoid spawning PowerShell on repeated probes.
/// </summary>
internal static class WindowsAppxPackageLocator
{
    private const string CodexAppxPackageName = "OpenAI.Codex";
    private const string CodexAppxQueryCommand =
        "Get-AppxPackage -Name OpenAI.Codex | ForEach-Object { if ($_.InstallLocation) { $_.InstallLocation } }";

    private static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan PositiveCacheTtl = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan NegativeCacheTtl = TimeSpan.FromSeconds(30);

    private static readonly SemaphoreSlim QueryLock = new(1, 1);

    private static volatile CacheEntry? s_cache;

    private sealed record CacheEntry(string[] Locations, DateTimeOffset ExpiresAtUtc);

    public static async Task<IReadOnlyList<string>> GetCodexPackageDirectoriesAsync(
        Action<string, string, string> log,
        CancellationToken cancellationToken)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return Array.Empty<string>();
        }

        string[] appxLocations = await GetCachedAppxInstallLocationsAsync(log, cancellationToken).ConfigureAwait(false);
        if (appxLocations.Length > 0)
        {
            return appxLocations;
        }

        return EnumerateWindowsAppsFallback();
    }

    private static async Task<string[]> GetCachedAppxInstallLocationsAsync(
        Action<string, string, string> log,
        CancellationToken cancellationToken)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (TryGetValidCache(now, out string[] cached))
        {
            return cached;
        }

        await QueryLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            now = DateTimeOffset.UtcNow;
            if (TryGetValidCache(now, out cached))
            {
                return cached;
            }

            string[] queried = await QueryCodexAppxInstallLocationsAsync(log, cancellationToken).ConfigureAwait(false);
            TimeSpan ttl = queried.Length > 0 ? PositiveCacheTtl : NegativeCacheTtl;
            s_cache = new CacheEntry(queried, DateTimeOffset.UtcNow.Add(ttl));
            return queried;
        }
        finally
        {
            QueryLock.Release();
        }
    }

    private static bool TryGetValidCache(DateTimeOffset now, out string[] cached)
    {
        CacheEntry? entry = s_cache;
        if (entry is null || now >= entry.ExpiresAtUtc)
        {
            cached = Array.Empty<string>();
            return false;
        }

        if (entry.Locations.Length > 0)
        {
            foreach (string dir in entry.Locations)
            {
                if (!SafeDirectoryExists(dir))
                {
                    cached = Array.Empty<string>();
                    return false;
                }
            }
        }

        cached = entry.Locations;
        return true;
    }

    private static async Task<string[]> QueryCodexAppxInstallLocationsAsync(
        Action<string, string, string> log,
        CancellationToken cancellationToken)
    {
        string? powershellPath = ResolveSystemPowerShellPath();
        if (string.IsNullOrWhiteSpace(powershellPath))
        {
            return Array.Empty<string>();
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = powershellPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            WorkingDirectory = Path.GetDirectoryName(powershellPath) ?? Environment.SystemDirectory
        };

        startInfo.ArgumentList.Add("-NoLogo");
        startInfo.ArgumentList.Add("-NoProfile");
        startInfo.ArgumentList.Add("-NonInteractive");
        startInfo.ArgumentList.Add("-Command");
        startInfo.ArgumentList.Add(CodexAppxQueryCommand);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(QueryTimeout);

        Process? process = null;
        Task<string>? stdoutTask = null;
        Task<string>? stderrTask = null;

        try
        {
            process = Process.Start(startInfo);
            if (process is null)
            {
                return Array.Empty<string>();
            }

            try
            {
                process.StandardInput.Close();
            }
            catch
            {
                // Ignore if process already exited.
            }

            stdoutTask = process.StandardOutput.ReadToEndAsync();
            stderrTask = process.StandardError.ReadToEndAsync();

            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);

            string stdout = await stdoutTask.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
            string stderr = await stderrTask.WaitAsync(timeoutCts.Token).ConfigureAwait(false);

            if (process.ExitCode != 0)
            {
                string detail = string.IsNullOrWhiteSpace(stderr)
                    ? $"exit code {process.ExitCode}"
                    : $"exit code {process.ExitCode}: {stderr.Trim()}";
                log("WARN", "Discovery", $"Windows Appx query for {CodexAppxPackageName} failed ({detail}); falling back to WindowsApps enumeration.");
                return Array.Empty<string>();
            }

            return ParseInstallLocations(stdout);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            TryKillProcess(process);
            log("WARN", "Discovery", $"Windows Appx query for {CodexAppxPackageName} timed out after {QueryTimeout.TotalSeconds:0.#}s; falling back to WindowsApps enumeration.");
            return Array.Empty<string>();
        }
        catch (OperationCanceledException)
        {
            TryKillProcess(process);
            throw;
        }
        catch (Exception ex)
        {
            TryKillProcess(process);
            log("WARN", "Discovery", $"Windows Appx query for {CodexAppxPackageName} threw {ex.GetType().Name}: {ex.Message}; falling back to WindowsApps enumeration.");
            return Array.Empty<string>();
        }
        finally
        {
            if (stdoutTask is not null)
            {
                ObserveTaskSafely(stdoutTask);
            }

            if (stderrTask is not null)
            {
                ObserveTaskSafely(stderrTask);
            }

            process?.Dispose();
        }
    }

    private static string[] ParseInstallLocations(string stdout)
    {
        if (string.IsNullOrWhiteSpace(stdout))
        {
            return Array.Empty<string>();
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var results = new List<string>();

        string[] lines = stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (string rawLine in lines)
        {
            string candidate = rawLine.Trim().Trim('"');
            if (string.IsNullOrWhiteSpace(candidate) || !Path.IsPathRooted(candidate))
            {
                continue;
            }

            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(candidate);
            }
            catch
            {
                continue;
            }

            if (SafeDirectoryExists(fullPath) && seen.Add(fullPath))
            {
                results.Add(fullPath);
            }
        }

        results.Sort(static (a, b) => StringComparer.OrdinalIgnoreCase.Compare(b, a));
        return results.ToArray();
    }

    private static string[] EnumerateWindowsAppsFallback()
    {
        string? programFiles = GetProgramFilesDirectory();
        if (string.IsNullOrWhiteSpace(programFiles))
        {
            return Array.Empty<string>();
        }

        string windowsAppsDir = Path.Combine(programFiles, "WindowsApps");
        try
        {
            if (!Directory.Exists(windowsAppsDir))
            {
                return Array.Empty<string>();
            }

            return Directory
                .GetDirectories(windowsAppsDir, "OpenAI.Codex_*", SearchOption.TopDirectoryOnly)
                .OrderByDescending(static d => d, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch
        {
            // WindowsApps commonly denies directory listing on standard accounts; skip safely.
            return Array.Empty<string>();
        }
    }

    private static string? ResolveSystemPowerShellPath()
    {
        try
        {
            string systemDir = Environment.GetFolderPath(Environment.SpecialFolder.System);
            if (!string.IsNullOrWhiteSpace(systemDir))
            {
                string candidate = Path.Combine(systemDir, "WindowsPowerShell", "v1.0", "powershell.exe");
                if (SafeFileExists(candidate))
                {
                    return candidate;
                }
            }
        }
        catch
        {
            // Fall through to SystemRoot check.
        }

        try
        {
            string? systemRoot = Environment.GetEnvironmentVariable("SystemRoot");
            if (!string.IsNullOrWhiteSpace(systemRoot))
            {
                string candidate = Path.Combine(systemRoot.Trim(), "System32", "WindowsPowerShell", "v1.0", "powershell.exe");
                if (SafeFileExists(candidate))
                {
                    return candidate;
                }
            }
        }
        catch
        {
            // Ignore.
        }

        return null;
    }

    private static string? GetProgramFilesDirectory()
    {
        string? fromEnv = Environment.GetEnvironmentVariable("ProgramFiles");
        if (!string.IsNullOrWhiteSpace(fromEnv))
        {
            return fromEnv.Trim();
        }

        try
        {
            string fromFolder = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            return string.IsNullOrWhiteSpace(fromFolder) ? null : fromFolder;
        }
        catch
        {
            return null;
        }
    }

    private static bool SafeFileExists(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        try
        {
            return File.Exists(path);
        }
        catch
        {
            return false;
        }
    }

    private static bool SafeDirectoryExists(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        try
        {
            return Directory.Exists(path);
        }
        catch
        {
            return false;
        }
    }

    private static void TryKillProcess(Process? process)
    {
        if (process is null)
        {
            return;
        }

        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // Ignore cleanup failures.
        }
    }

    private static void ObserveTaskSafely(Task task)
    {
        if (task.IsCompleted)
        {
            _ = task.Exception;
            return;
        }

        _ = task.ContinueWith(
            static t => _ = t.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }
}
