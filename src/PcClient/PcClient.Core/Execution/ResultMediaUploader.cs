using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Arc.Protocol;
using PcClient.Core.Models;
using PcClient.Core.Networking;
using SkiaSharp;

namespace PcClient.Core.Execution;

internal sealed record MediaAccessScope(
    string? PrimaryWorkspaceDir,
    string? AntigravityBrainDir = null,
    bool AllowExplicitExternalFiles = false);

internal sealed record ResolvedMediaFile(
    Guid MediaId,
    Guid? PreviewMediaId,
    string FullPath,
    string FileName,
    string ContentType,
    string Kind,
    long SizeBytes,
    string? Caption = null);

internal sealed partial class ResultMediaUploader(ServerApiClient apiClient, Action<string, string, string> log)
{
    private const int MaxFilesPerTurn = 32;
    private const long MaxFileBytes = 256L * 1024 * 1024;
    private const int PreviewMaxDimension = 960;
    private const int PreviewWebpQuality = 78;
    private const long ThumbnailSkipThresholdBytes = 120 * 1024;

    private readonly ConcurrentDictionary<Guid, byte> _uploadedMediaIds = new();


    [GeneratedRegex(@"!\[(?<alt>[^\]\r\n]*)\]\(\s*(?<imglink><[^>\r\n]+>|[^)\r\n]+)\)|\]\(\s*(?<link><[^>\r\n]+>|[^)\r\n]+)\)|`(?<code>[^`\r\n]+)`", RegexOptions.CultureInvariant)]
    private static partial Regex FileReferences();

    // Plain file links from terminal output. Match a whole local path, never the path portion of a web URL.
    [GeneratedRegex("""(?:^|[\s"'（(：=])(?<file>(?:file:///(?!/)|[A-Za-z]:[\\/]|/(?!/)|\.{1,2}[\\/]|[\w.-]+[\\/])[^\s"'<>|*?\x00-\x1f]+?\.(?:png|jpe?g|gif|webp|mp4|webm))(?=$|[\s"',.;:，。；）)\]])""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PlainMediaPaths();

    internal static bool IsStillAuthorized(MediaAccessScope scope, ResolvedMediaFile file)
    {
        try
        {
            return ResolveAllowedFile(scope, file.FullPath, out _) is not null &&
                new FileInfo(file.FullPath).Length == file.SizeBytes;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    public (IReadOnlyList<MediaBlockRef> Refs, IReadOnlyList<ResolvedMediaFile> Files) BuildBindings(
        MediaAccessScope scope,
        string sourceId,
        string? text,
        IReadOnlyList<string>? extraPaths = null,
        int maxFiles = MaxFilesPerTurn)
    {
        var refs = new List<MediaBlockRef>();
        var files = new List<ResolvedMediaFile>();
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        void TryAddCandidate(string rawPath, string? caption)
        {
            if (files.Count >= maxFiles) return;
            try
            {
                string? candidate = ResolveAllowedFile(scope, rawPath, out string? canonicalKey);
                if (candidate is null || canonicalKey is null || ContentType(candidate) is not { } contentType || !seen.Add(candidate))
                    return;

                var info = new FileInfo(candidate);
                if (info.Length is <= 0 or > MaxFileBytes || info.Name.Length > 160) return;

                string kind = contentType.StartsWith("video/", StringComparison.OrdinalIgnoreCase) ? "video" : "image";
                // A regenerated preview often overwrites an existing path. Both IDs must change together.
                string revision = $"{canonicalKey}\n{info.Length}:{info.LastWriteTimeUtc.Ticks}";
                Guid mediaId = ComputeDeterministicId(sourceId + "\n" + revision);
                bool canHavePreview = kind == "image" &&
                    !string.Equals(contentType, "image/gif", StringComparison.OrdinalIgnoreCase) &&
                    info.Length > ThumbnailSkipThresholdBytes;
                bool canHaveVideoPoster = kind == "video" && LocalTools.Ffmpeg is not null;
                Guid? previewId = (canHavePreview || canHaveVideoPoster)
                    ? ComputeDeterministicId("preview:" + sourceId + "\n" + revision)
                    : null;

                string state = _uploadedMediaIds.ContainsKey(mediaId) ? "ready" : "uploading";
                files.Add(new ResolvedMediaFile(mediaId, previewId, candidate, info.Name, contentType, kind, info.Length, caption));
                refs.Add(new MediaBlockRef(
                    MediaId: mediaId.ToString("D"),
                    Kind: kind,
                    FileName: info.Name,
                    ContentType: contentType,
                    SizeBytes: info.Length,
                    PreviewMediaId: previewId?.ToString("D"),
                    Caption: string.IsNullOrWhiteSpace(caption) ? null : caption[..Math.Min(512, caption.Length)].Trim(),
                    State: state));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                // Skip unreadable or invalid path references safely.
            }
        }

        if (!string.IsNullOrWhiteSpace(text))
        {
            foreach ((string raw, string? alt) in FindMediaReferences(text))
            {
                if (files.Count >= maxFiles) break;
                TryAddCandidate(raw, alt);
            }
        }

        if (extraPaths is not null)
        {
            foreach (string path in extraPaths)
            {
                TryAddCandidate(path, caption: null);
            }
        }

        return (refs, files);
    }

    public async Task UploadResolvedFilesAsync(
        string serverUrl,
        string token,
        string sessionId,
        IReadOnlyList<ResolvedMediaFile> files,
        CancellationToken cancellationToken)
    {
        if (files.Count == 0) return;

        // Pass 1: Upload lightweight WebP preview thumbnails / video posters first so the phone renders immediately.
        foreach (ResolvedMediaFile item in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (item.PreviewMediaId is not { } previewId || _uploadedMediaIds.ContainsKey(previewId)) continue;

            try
            {
                byte[]? previewBytes = item.Kind == "image"
                    ? TryCreateWebpThumbnail(item.FullPath)
                    : await TryExtractVideoPosterAsync(item.FullPath, cancellationToken).ConfigureAwait(false);
                if (previewBytes is { Length: > 0 })
                {
                    string previewName = Path.GetFileNameWithoutExtension(item.FileName) + ".preview.webp";
                    if (previewName.Length > 160) previewName = "preview.webp";
                    using var ms = new MemoryStream(previewBytes, writable: false);
                    await apiClient.PutResultMediaAsync(serverUrl, token, previewId, sessionId, previewName, "image/webp", ms, cancellationToken)
                        .ConfigureAwait(false);
                    MarkUploaded(previewId);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or ServerApiException or HttpRequestException or OperationCanceledException)
            {
                log("WARN", "Media", $"A media preview could not be synced ({ex.GetType().Name}).");
            }
        }

        // Pass 2: Upload original image/video payloads.
        foreach (ResolvedMediaFile item in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_uploadedMediaIds.ContainsKey(item.MediaId)) continue;

            try
            {
                await using FileStream stream = new(item.FullPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                    bufferSize: 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                await apiClient.PutResultMediaAsync(serverUrl, token, item.MediaId, sessionId, item.FileName, item.ContentType, stream, cancellationToken)
                    .ConfigureAwait(false);
                MarkUploaded(item.MediaId);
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
        }
    }

    internal static string? ResolveAntigravityBrainDir(string sessionId, string? provider = null, string? nativeSessionId = null)
    {
        string? rawId = nativeSessionId;
        if (string.IsNullOrWhiteSpace(rawId) &&
            sessionId.StartsWith(DesktopSessionMonitor.AntigravitySessionPrefix, StringComparison.Ordinal))
        {
            rawId = sessionId[DesktopSessionMonitor.AntigravitySessionPrefix.Length..];
        }
        else if (string.IsNullOrWhiteSpace(rawId) &&
            string.Equals(provider, ProviderNames.Antigravity, StringComparison.OrdinalIgnoreCase))
        {
            rawId = sessionId;
        }

        if (string.IsNullOrWhiteSpace(rawId) || !Guid.TryParse(rawId.Trim(), out Guid parsed) || parsed == Guid.Empty)
        {
            return null;
        }

        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string candidate = Path.GetFullPath(Path.Combine(home, ".gemini", "antigravity", "brain", parsed.ToString("D")));
        return Directory.Exists(candidate) ? candidate : null;
    }

    private static IEnumerable<(string Path, string? Caption)> FindMediaReferences(string text)
    {
        // Preserve the order of mixed plain paths and Markdown in the desktop response.
        Match link = FileReferences().Match(text);
        Match path = PlainMediaPaths().Match(text);
        while (link.Success || path.Success)
        {
            if (link.Success && (!path.Success || link.Index <= path.Groups["file"].Index))
            {
                yield return ReadReference(link);
                link = link.NextMatch();
            }
            else
            {
                yield return (path.Groups["file"].Value, null);
                path = path.NextMatch();
            }
        }
        using var lines = new StringReader(text);
        while (lines.ReadLine() is { } line)
        {
            string value = line.Trim().Trim('"', '\'');
            if (value.Length is > 0 and < 1024 && ContentType(value) is not null)
                yield return (value, null);
        }
    }

    internal static IEnumerable<string> ReadAttachments(string directory, string text) =>
        ReadAttachments(new MediaAccessScope(directory), text);

    internal static IEnumerable<string> ReadAttachments(MediaAccessScope scope, string text)
    {
        foreach ((string raw, _) in FindMediaReferences(text))
        {
            string? file = null;
            try
            {
                file = ResolveAllowedFile(scope, raw, out _);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
            if (file is not null) yield return file;
        }
    }

    internal static IReadOnlyList<string> ReadSessionArtifacts(MediaAccessScope scope)
    {
        // Only the current conversation's direct artifacts. Do not traverse other projects, cache or subfolders.
        if (scope.AntigravityBrainDir is not { } dir || !Directory.Exists(dir)) return [];
        try
        {
            return new DirectoryInfo(dir).EnumerateFiles()
                .Where(f => (f.Attributes & (FileAttributes.Hidden | FileAttributes.ReparsePoint)) == 0 &&
                    !f.Name.StartsWith('.') && ContentType(f.Name) is not null &&
                    f.Length is > 0 and <= MaxFileBytes)
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Take(MaxFilesPerTurn)
                .Select(f => f.FullName).ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private void MarkUploaded(Guid mediaId)
    {
        if (_uploadedMediaIds.Count > 2048) _uploadedMediaIds.Clear();
        _uploadedMediaIds[mediaId] = 1;
    }

    private static Guid ComputeDeterministicId(string key) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes(key)).AsSpan(0, 16));

    private static (string Value, string? Caption) ReadReference(Match match)
    {
        string value;
        string? caption = null;
        if (match.Groups["imglink"].Success)
        {
            value = match.Groups["imglink"].Value.Trim();
            caption = match.Groups["alt"].Value.Trim();
        }
        else if (match.Groups["link"].Success)
        {
            value = match.Groups["link"].Value.Trim();
        }
        else
        {
            value = match.Groups["code"].Value.Trim();
        }

        if (value.StartsWith('<') && value.EndsWith('>'))
        {
            value = value[1..^1];
        }
        // Strip optional markdown link title e.g. path.png "title"
        int spaceQuote = value.IndexOf(" \"", StringComparison.Ordinal);
        if (spaceQuote > 0 && !File.Exists(value))
        {
            value = value[..spaceQuote].Trim();
        }
        return (value, caption);
    }

    private static string? ResolveAllowedFile(MediaAccessScope scope, string reference, out string? canonicalKey)
    {
        canonicalKey = null;
        if (string.IsNullOrWhiteSpace(reference) || reference.Length > 4096) return null;

        string? cleaned = NormalizeReferencePath(reference);
        if (string.IsNullOrWhiteSpace(cleaned) || cleaned.StartsWith(@"\\", StringComparison.Ordinal) ||
            cleaned.StartsWith("//", StringComparison.Ordinal)) return null;

        // 1. Check primary workspace directory
        if (!string.IsNullOrWhiteSpace(scope.PrimaryWorkspaceDir) && Directory.Exists(scope.PrimaryWorkspaceDir))
        {
            if (TryResolveUnderRoot(scope.PrimaryWorkspaceDir, cleaned, out string? resolved, out string? relative))
            {
                canonicalKey = "ws:" + relative;
                return resolved;
            }
        }

        // 2. Check session-scoped Antigravity brain directory (strictly bound to current conversation UUID)
        if (!string.IsNullOrWhiteSpace(scope.AntigravityBrainDir) && Directory.Exists(scope.AntigravityBrainDir))
        {
            if (TryResolveUnderRoot(scope.AntigravityBrainDir, cleaned, out string? resolved, out string? relative))
            {
                canonicalKey = "brain:" + relative;
                return resolved;
            }
        }

        // Paths outside the project and this conversation require full-device authorization.
        if (scope.AllowExplicitExternalFiles && Path.IsPathFullyQualified(cleaned))
        {
            string fullPath = Path.GetFullPath(cleaned);
            if (ContentType(fullPath) is not null && File.Exists(fullPath) && !HasReparsePointOnPath(fullPath))
            {
                canonicalKey = "ext:" + (OperatingSystem.IsWindows() ? fullPath.ToLowerInvariant() : fullPath);
                return fullPath;
            }
        }

        return null;
    }

    private static string? NormalizeReferencePath(string reference)
    {
        // Strip optional query/fragment (e.g. file:///a/b.png#L1 or ?v=1) unless literally exists
        if (!Path.IsPathFullyQualified(reference) && Uri.TryCreate(reference, UriKind.Absolute, out Uri? uri))
        {
            if (!uri.IsFile || uri.IsUnc) return null;
            return uri.LocalPath;
        }

        int suffix = reference.IndexOfAny(['?', '#']);
        if (suffix > 0 && ContentType(reference[..suffix]) is not null) reference = reference[..suffix];
        try
        {
            return Uri.UnescapeDataString(reference);
        }
        catch (UriFormatException)
        {
            return reference;
        }
    }

    private static bool TryResolveUnderRoot(string rootDir, string reference, out string? resolvedPath, out string? relativePath)
    {
        resolvedPath = null;
        relativePath = null;

        string root = Path.GetFullPath(rootDir);
        if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0) return false;
        string fullPath = Path.GetFullPath(reference, root);
        string relative = Path.GetRelativePath(root, fullPath);
        if (relative == "." || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
            Path.IsPathRooted(relative) || ContentType(fullPath) is null || !File.Exists(fullPath))
        {
            return false;
        }

        string current = root;
        foreach (string segment in relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == "..") return false;
            current = Path.Combine(current, segment);
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return false;
        }

        resolvedPath = fullPath;
        relativePath = relative.Replace('\\', '/');
        return true;
    }

    private static bool HasReparsePointOnPath(string fullPath)
    {
        try
        {
            if ((File.GetAttributes(fullPath) & FileAttributes.ReparsePoint) != 0) return true;
            string? dir = Path.GetDirectoryName(fullPath);
            while (!string.IsNullOrEmpty(dir))
            {
                string? parent = Path.GetDirectoryName(dir);
                if (parent is null) break; // stop at volume root
                if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) return true;
                dir = parent;
            }
            return false;
        }
        catch
        {
            return true;
        }
    }

    private static byte[]? TryCreateWebpThumbnail(string imagePath)
    {
        try
        {
            using var input = File.OpenRead(imagePath);
            using SKBitmap? bitmap = SKBitmap.Decode(input);
            if (bitmap is null || bitmap.Width <= 0 || bitmap.Height <= 0) return null;

            int maxSide = Math.Max(bitmap.Width, bitmap.Height);
            SKBitmap target = bitmap;
            SKBitmap? resized = null;
            try
            {
                if (maxSide > PreviewMaxDimension)
                {
                    float scale = (float)PreviewMaxDimension / maxSide;
                    int newW = Math.Max(1, (int)Math.Round(bitmap.Width * scale));
                    int newH = Math.Max(1, (int)Math.Round(bitmap.Height * scale));
                    resized = bitmap.Resize(new SKImageInfo(newW, newH), SKFilterQuality.Medium);
                    if (resized is not null) target = resized;
                }

                using SKImage image = SKImage.FromBitmap(target);
                using SKData? encoded = image.Encode(SKEncodedImageFormat.Webp, PreviewWebpQuality);
                return encoded?.ToArray();
            }
            finally
            {
                resized?.Dispose();
            }
        }
        catch
        {
            return null;
        }
    }

    private static async Task<byte[]?> TryExtractVideoPosterAsync(string videoPath, CancellationToken cancellationToken)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "arc-video-posters");
        Directory.CreateDirectory(tempDir);
        string outPath = Path.Combine(tempDir, $"{Guid.NewGuid():N}.webp");
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = LocalTools.Ffmpeg!,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.ArgumentList.Add("-loglevel");
            psi.ArgumentList.Add("error");
            psi.ArgumentList.Add("-y");
            psi.ArgumentList.Add("-ss");
            psi.ArgumentList.Add("0");
            psi.ArgumentList.Add("-i");
            psi.ArgumentList.Add(videoPath);
            psi.ArgumentList.Add("-vframes");
            psi.ArgumentList.Add("1");
            psi.ArgumentList.Add("-vf");
            psi.ArgumentList.Add($"scale='min({PreviewMaxDimension},iw)':-2");
            psi.ArgumentList.Add("-q:v");
            psi.ArgumentList.Add("75");
            psi.ArgumentList.Add(outPath);

            using var process = Process.Start(psi);
            if (process is null) return null;

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(4));
            await LocalSpeechTranscriber.WaitForToolAsync(process, timeout.Token).ConfigureAwait(false);
            if (process.ExitCode == 0 && File.Exists(outPath))
            {
                byte[] bytes = await File.ReadAllBytesAsync(outPath, cancellationToken).ConfigureAwait(false);
                if (bytes.Length > 0 && bytes.Length <= 512 * 1024) return bytes;
            }
        }
        catch
        {
            // Best-effort poster extraction only.
        }
        finally
        {
            try { if (File.Exists(outPath)) File.Delete(outPath); } catch { }
        }
        return null;
    }

    internal static string? ContentType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".webp" => "image/webp",
        ".gif" => "image/gif",
        ".mp4" => "video/mp4",
        ".webm" => "video/webm",
        _ => null
    };
}
