using System.Security.Cryptography;

namespace Server.Data;

public enum MediaWriteStatus
{
    Written,
    AlreadyExists,
    Conflict,
    EmptyBody,
    PayloadTooLarge,
    QuotaExceeded,
    StorageError
}

public sealed record MediaWriteOutcome(
    MediaWriteStatus Status,
    long SizeBytes = 0,
    bool CreatedNewFile = false);

public sealed class MediaStore
{
    public const long MaxMediaBytes = 256L * 1024 * 1024;
    private const long DefaultMaxStoredMediaBytes = 512L * 1024 * 1024;
    private const int CopyBufferSize = 64 * 1024;

    private static readonly HashSet<string> AllowedContentTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "image/jpeg",
        "image/png",
        "image/webp",
        "image/gif",
        "video/mp4",
        "video/webm"
    };

    private readonly string _mediaRootFullPath;
    private readonly long _maxStoredMediaBytes;

    public MediaStore(string databaseFullPath, long? maxStoredMediaBytes = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databaseFullPath);

        string? dataDirectory = Path.GetDirectoryName(Path.GetFullPath(databaseFullPath));
        if (string.IsNullOrEmpty(dataDirectory))
        {
            throw new InvalidOperationException("Unable to determine data directory from database path.");
        }

        _mediaRootFullPath = Path.GetFullPath(Path.Combine(dataDirectory, "media"));
        _maxStoredMediaBytes = maxStoredMediaBytes is > 0 ? maxStoredMediaBytes.Value : DefaultMaxStoredMediaBytes;
        Directory.CreateDirectory(_mediaRootFullPath);
    }

    public string MediaRootFullPath => _mediaRootFullPath;
    public SemaphoreSlim UploadGate { get; } = new(1, 1);

    public static bool TryNormalizeContentType(string? rawContentType, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(rawContentType))
        {
            return false;
        }

        string mediaType = rawContentType.Split(';', 2)[0].Trim().ToLowerInvariant();
        if (!AllowedContentTypes.Contains(mediaType))
        {
            return false;
        }

        normalized = mediaType;
        return true;
    }

    public static bool TryNormalizeDisplayFileName(string? rawFileName, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(rawFileName))
        {
            return false;
        }

        string candidate = rawFileName.Trim();
        if (candidate.Length == 0 || candidate.Length > 255)
        {
            return false;
        }

        if (candidate is "." or ".." ||
            candidate.Contains("..", StringComparison.Ordinal) ||
            candidate.Contains('/') ||
            candidate.Contains('\\') ||
            candidate.Contains('\0'))
        {
            return false;
        }

        for (int i = 0; i < candidate.Length; i++)
        {
            if (char.IsControl(candidate[i]))
            {
                return false;
            }
        }

        if (!string.Equals(Path.GetFileName(candidate), candidate, StringComparison.Ordinal))
        {
            return false;
        }

        normalized = candidate;
        return true;
    }

    public async Task<MediaWriteOutcome> WriteImmutableAsync(
        Guid pcId,
        Guid mediaId,
        Stream source,
        long? contentLength,
        CancellationToken cancellationToken,
        Func<long, long>? tryFreeSpaceBytes = null)
    {
        if (contentLength.HasValue && contentLength.Value > MaxMediaBytes)
        {
            return new MediaWriteOutcome(MediaWriteStatus.PayloadTooLarge);
        }

        string pcDir;
        string finalPath;
        long availableBytes;
        try
        {
            pcDir = GetPcDirectoryPath(pcId);
            finalPath = GetMediaFilePath(pcId, mediaId);
            Directory.CreateDirectory(pcDir);
            if (File.Exists(finalPath))
            {
                return await ConfirmReplayAsync(finalPath, source, contentLength, cancellationToken);
            }
            availableBytes = ComputeAvailableBytes();
            long preNeeded = contentLength.HasValue
                ? Math.Max(0L, contentLength.Value - availableBytes)
                : (availableBytes <= 0 ? Math.Min(_maxStoredMediaBytes, 4L * 1024 * 1024) : 0L);
            if (preNeeded > 0 && tryFreeSpaceBytes is not null)
            {
                tryFreeSpaceBytes(preNeeded);
                availableBytes = ComputeAvailableBytes();
            }
        }

        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new MediaWriteOutcome(MediaWriteStatus.StorageError);
        }

        if (availableBytes <= 0 || (contentLength.HasValue && contentLength.Value > availableBytes))
        {
            return new MediaWriteOutcome(MediaWriteStatus.QuotaExceeded);
        }

        string tempPath = Path.Combine(pcDir, $".tmp-{mediaId:D}-{Guid.NewGuid():N}");
        long totalBytes = 0;

        try
        {
            await using (var tempStream = new FileStream(
                tempPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: CopyBufferSize,
                useAsync: true))
            {
                byte[] buffer = new byte[CopyBufferSize];
                while (true)
                {
                    int read = await source.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken);
                    if (read == 0)
                    {
                        break;
                    }

                    totalBytes += read;
                    if (totalBytes > MaxMediaBytes)
                    {
                        await tempStream.DisposeAsync();
                        TryDeleteFilePath(tempPath);
                        return new MediaWriteOutcome(MediaWriteStatus.PayloadTooLarge);
                    }
                    if (totalBytes > availableBytes)
                    {
                        if (tryFreeSpaceBytes is not null)
                        {
                            long needed = Math.Max(totalBytes - availableBytes, Math.Min(_maxStoredMediaBytes, 1024L * 1024));
                            if (tryFreeSpaceBytes(needed) > 0)
                            {
                                // Account for already-written temp bytes included in ComputeAvailableBytes
                                availableBytes = ComputeAvailableBytes() + totalBytes - read;
                            }
                        }
                        if (totalBytes > availableBytes)
                        {
                            await tempStream.DisposeAsync();
                            TryDeleteFilePath(tempPath);
                            return new MediaWriteOutcome(MediaWriteStatus.QuotaExceeded);
                        }
                    }

                    await tempStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                }

                await tempStream.FlushAsync(cancellationToken);
            }

            if (totalBytes == 0)
            {
                TryDeleteFilePath(tempPath);
                return new MediaWriteOutcome(MediaWriteStatus.EmptyBody);
            }

            try
            {
                File.Move(tempPath, finalPath, overwrite: false);
                return new MediaWriteOutcome(MediaWriteStatus.Written, totalBytes, CreatedNewFile: true);
            }
            catch (IOException) when (File.Exists(finalPath))
            {
                TryDeleteFilePath(tempPath);
                return new MediaWriteOutcome(MediaWriteStatus.AlreadyExists, totalBytes, CreatedNewFile: false);
            }
        }
        catch (OperationCanceledException)
        {
            TryDeleteFilePath(tempPath);
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TryDeleteFilePath(tempPath);
            return new MediaWriteOutcome(MediaWriteStatus.StorageError);
        }
        catch
        {
            TryDeleteFilePath(tempPath);
            throw;
        }
    }

    private static async Task<MediaWriteOutcome> ConfirmReplayAsync(
        string finalPath, Stream source, long? contentLength, CancellationToken cancellationToken)
    {
        await using var stored = new FileStream(finalPath, FileMode.Open, FileAccess.Read, FileShare.Read,
            CopyBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (contentLength.HasValue && contentLength != stored.Length)
        {
            return new MediaWriteOutcome(MediaWriteStatus.Conflict);
        }

        long length = 0;
        byte[] buffer = new byte[CopyBufferSize];
        using var sentHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        int read;
        while ((read = await source.ReadAsync(buffer, cancellationToken)) > 0)
        {
            length += read;
            if (length > stored.Length) return new MediaWriteOutcome(MediaWriteStatus.Conflict);
            sentHash.AppendData(buffer.AsSpan(0, read));
        }

        if (length != stored.Length)
        {
            return new MediaWriteOutcome(MediaWriteStatus.Conflict);
        }

        byte[] storedHash = await SHA256.HashDataAsync(stored, cancellationToken);
        if (!sentHash.GetHashAndReset().AsSpan().SequenceEqual(storedHash))
        {
            return new MediaWriteOutcome(MediaWriteStatus.Conflict);
        }

        return new MediaWriteOutcome(MediaWriteStatus.AlreadyExists, length);
    }

    public bool TryGetExistingFilePath(Guid pcId, Guid mediaId, out string fullPath)
    {
        fullPath = string.Empty;
        try
        {
            string candidate = GetMediaFilePath(pcId, mediaId);
            if (!File.Exists(candidate))
            {
                return false;
            }

            fullPath = candidate;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public void TryDeleteMediaFile(Guid pcId, Guid mediaId)
    {
        try
        {
            string finalPath = GetMediaFilePath(pcId, mediaId);
            TryDeleteFilePath(finalPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort cleanup only.
        }
    }

    private long ComputeAvailableBytes()
    {
        long storedTotal = Directory.EnumerateFiles(_mediaRootFullPath, "*", SearchOption.AllDirectories)
            .Sum(file => new FileInfo(file).Length);
        return _maxStoredMediaBytes - storedTotal;
    }

    private string GetPcDirectoryPath(Guid pcId)
    {
        string pcDir = Path.GetFullPath(Path.Combine(_mediaRootFullPath, pcId.ToString("D")));
        EnsureUnderMediaRoot(pcDir);
        return pcDir;
    }

    private string GetMediaFilePath(Guid pcId, Guid mediaId)
    {
        string filePath = Path.GetFullPath(Path.Combine(_mediaRootFullPath, pcId.ToString("D"), mediaId.ToString("D")));
        EnsureUnderMediaRoot(filePath);
        return filePath;
    }

    private void EnsureUnderMediaRoot(string fullPath)
    {
        string rootWithSeparator = _mediaRootFullPath.EndsWith(Path.DirectorySeparatorChar)
            ? _mediaRootFullPath
            : _mediaRootFullPath + Path.DirectorySeparatorChar;

        if (!fullPath.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase))
        {
            throw new UnauthorizedAccessException("Resolved media path escapes the media root directory.");
        }
    }

    private static void TryDeleteFilePath(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort cleanup only.
        }
    }
}
