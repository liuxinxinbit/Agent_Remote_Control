using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using PcClient.Core.Models;
using PcClient.Core.Networking;

namespace PcClient.Core.Execution;

internal sealed partial class ResultMediaUploader(ServerApiClient apiClient, Action<string, string, string> log)
{
    private const int MaxFilesPerTurn = 8;
    private const long MaxFileBytes = 64L * 1024 * 1024;

    [GeneratedRegex(@"\]\(\s*(?<link><[^>\r\n]+>|[^)\r\n]+)\)|`(?<code>[^`\r\n]+)`", RegexOptions.CultureInvariant)]
    private static partial Regex FileReferences();

    public Task UploadAsync(string serverUrl, string token, PcCommandDto command, AuthorizedWorkspace workspace,
        string resultText, CancellationToken cancellationToken) =>
        UploadAsync(serverUrl, token, command.CommandId, command.SessionId, workspace.AbsolutePath, resultText, cancellationToken);

    public async Task UploadAsync(string serverUrl, string token, string sourceId, string sessionId, string directory,
        string resultText, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(resultText)) return;

        string root = Path.GetFullPath(directory);
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (Match reference in FileReferences().Matches(resultText))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                string? candidate = ResolveWorkspaceFile(root, ReadReference(reference));
                if (candidate is null || ContentType(candidate) is not { } contentType || !seen.Add(candidate)) continue;
                var file = new FileInfo(candidate);
                if (file.Length is <= 0 or > MaxFileBytes || file.Name.Length > 160) continue;

                await using FileStream stream = new(candidate, FileMode.Open, FileAccess.Read, FileShare.Read,
                    bufferSize: 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                string key = sourceId + "\n" + Path.GetRelativePath(root, candidate);
                var mediaId = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(key)).AsSpan(0, 16));
                await apiClient.PutResultMediaAsync(serverUrl, token, mediaId, sessionId, file.Name, contentType, stream, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // The agent turn has already completed. Missing media must not make its outcome ambiguous.
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or ServerApiException or HttpRequestException or OperationCanceledException)
            {
                log("WARN", "Media", $"A result attachment could not be synced ({ex.GetType().Name}).");
            }

            if (seen.Count >= MaxFilesPerTurn) break;
        }
    }

    internal static IEnumerable<string> ReadAttachments(string directory, string text)
    {
        string root = Path.GetFullPath(directory);
        foreach (Match reference in FileReferences().Matches(text))
        {
            string? file = null;
            try
            {
                file = ResolveWorkspaceFile(root, ReadReference(reference));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
            if (file is not null) yield return file;
        }
    }

    private static string ReadReference(Match match)
    {
        string value = (match.Groups["link"].Success ? match.Groups["link"].Value : match.Groups["code"].Value).Trim();
        return value.StartsWith('<') && value.EndsWith('>') ? value[1..^1] : value;
    }

    private static string? ResolveWorkspaceFile(string root, string reference)
    {
        if (string.IsNullOrWhiteSpace(reference)) return null;

        // Native absolute paths are checked before interpreting a drive letter as a URI scheme.
        if (!Path.IsPathFullyQualified(reference) && Uri.TryCreate(reference, UriKind.Absolute, out Uri? uri))
        {
            if (!uri.IsFile || uri.IsUnc) return null;
            reference = uri.LocalPath;
        }
        else
        {
            reference = Uri.UnescapeDataString(reference);
        }

        string fullPath = Path.GetFullPath(reference, root);
        string relative = Path.GetRelativePath(root, fullPath);
        if (relative == "." || Path.IsPathRooted(relative) || ContentType(fullPath) is null || !File.Exists(fullPath)) return null;

        string current = root;
        foreach (string segment in relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == "..") return null;
            current = Path.Combine(current, segment);
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return null;
        }

        return fullPath;
    }

    private static string? ContentType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".webp" => "image/webp",
        ".mp4" => "video/mp4",
        ".webm" => "video/webm",
        _ => null
    };
}
