using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace DeviceCore;

/// <summary>
/// Manages per-installation UUID v4 device identity with atomic persistence and cross-process concurrency safety.
/// </summary>
public static class DeviceIdentity
{
    public const string IdentityFileName = "device-identity.json";
    private const string LockFileName = "device-identity.lock";
    private const int CurrentSchemaVersion = 1;
    private const int MaxPreviewLength = 120;
    private static readonly TimeSpan DefaultLockTimeout = TimeSpan.FromSeconds(10);

    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    private static readonly ConcurrentDictionary<string, SemaphoreSlim> InProcessLocks = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    /// <summary>
    /// Loads the existing UUID v4 device identity from <paramref name="stateDirectory"/>,
    /// or atomically creates and persists a new UUID v4 if none exists.
    /// Throws <see cref="DeviceIdentityCorruptedException"/> if the identity file exists but is corrupted.
    /// </summary>
    public static Guid LoadOrCreate(string stateDirectory)
    {
        DeviceIdentityResult result = LoadOrCreateDetailed(stateDirectory);
        if (!result.IsSuccess)
        {
            throw new DeviceIdentityCorruptedException(result.Diagnostic!);
        }

        return result.DeviceId;
    }

    /// <summary>
    /// Non-throwing variant of <see cref="LoadOrCreate"/> that returns structured diagnostics
    /// when an existing identity file is corrupted.
    /// </summary>
    public static DeviceIdentityResult LoadOrCreateDetailed(string stateDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stateDirectory);

        string fullDirectory = Path.GetFullPath(stateDirectory);
        Directory.CreateDirectory(fullDirectory);

        string identityPath = Path.Combine(fullDirectory, IdentityFileName);
        string lockPath = Path.Combine(fullDirectory, LockFileName);

        SemaphoreSlim processLock = InProcessLocks.GetOrAdd(fullDirectory, static _ => new SemaphoreSlim(1, 1));
        processLock.Wait();

        try
        {
            using FileStream fileLock = AcquireExclusiveFileLock(lockPath, DefaultLockTimeout);

            if (File.Exists(identityPath))
            {
                return ReadAndValidate(identityPath);
            }

            Guid createdId = CreateUuidV4();
            WriteIdentityAtomically(fullDirectory, identityPath, createdId);
            return DeviceIdentityResult.Created(createdId, identityPath);
        }
        finally
        {
            processLock.Release();
        }
    }

    /// <summary>
    /// Returns the platform-conventional user state directory for Agent Remote Control.
    /// </summary>
    public static string GetDefaultStateDirectory()
    {
        if (OperatingSystem.IsWindows())
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return Path.Combine(localAppData, "AgentRemoteControl");
        }

        string? xdgStateHome = Environment.GetEnvironmentVariable("XDG_STATE_HOME");
        if (!string.IsNullOrWhiteSpace(xdgStateHome))
        {
            return Path.Combine(xdgStateHome, "agent-remote-control");
        }

        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(home, ".local", "state", "agent-remote-control");
    }

    /// <summary>
    /// Generates a cryptographically random RFC 4122 UUID v4.
    /// </summary>
    public static Guid CreateUuidV4()
    {
        Span<byte> bytes = stackalloc byte[16];
        RandomNumberGenerator.Fill(bytes);

        // RFC 4122 big-endian layout: version 4 in high nibble of byte 6, variant 1 (10xxxxxx) in byte 8.
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x40);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);

        return new Guid(bytes, bigEndian: true);
    }

    /// <summary>
    /// Validates that <paramref name="value"/> is a non-empty RFC 4122 UUID v4.
    /// </summary>
    public static bool IsValidUuidV4(Guid value)
    {
        if (value == Guid.Empty)
        {
            return false;
        }

        Span<byte> bytes = stackalloc byte[16];
        if (!value.TryWriteBytes(bytes, bigEndian: true, out _))
        {
            return false;
        }

        bool isVersion4 = (bytes[6] & 0xF0) == 0x40;
        bool isRfc4122Variant = (bytes[8] & 0xC0) == 0x80;
        return isVersion4 && isRfc4122Variant;
    }

    private static FileStream AcquireExclusiveFileLock(string lockPath, TimeSpan timeout)
    {
        long startTimestamp = Stopwatch.GetTimestamp();

        while (true)
        {
            try
            {
                return new FileStream(
                    lockPath,
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    bufferSize: 1,
                    FileOptions.None);
            }
            catch (IOException)
            {
                if (Stopwatch.GetElapsedTime(startTimestamp) >= timeout)
                {
                    throw new TimeoutException($"Timed out waiting for device identity lock file '{lockPath}'.");
                }

                Thread.Sleep(Random.Shared.Next(5, 25));
            }
            catch (UnauthorizedAccessException)
            {
                if (Stopwatch.GetElapsedTime(startTimestamp) >= timeout)
                {
                    throw;
                }

                Thread.Sleep(Random.Shared.Next(5, 25));
            }
        }
    }

    private static DeviceIdentityResult ReadAndValidate(string identityPath)
    {
        string rawText;
        try
        {
            rawText = File.ReadAllText(identityPath, Utf8NoBom);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return DeviceIdentityResult.Failed(new DeviceIdentityDiagnostic(
                DeviceIdentityDiagnosticCode.ReadFailure,
                identityPath,
                $"Unable to read identity file: {ex.Message}"));
        }

        if (string.IsNullOrWhiteSpace(rawText))
        {
            return DeviceIdentityResult.Failed(new DeviceIdentityDiagnostic(
                DeviceIdentityDiagnosticCode.EmptyFile,
                identityPath,
                "Identity file is empty."));
        }

        string preview = BuildPreview(rawText);

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(rawText);
        }
        catch (JsonException ex)
        {
            return DeviceIdentityResult.Failed(new DeviceIdentityDiagnostic(
                DeviceIdentityDiagnosticCode.InvalidJson,
                identityPath,
                $"Identity file does not contain valid JSON: {ex.Message}",
                preview));
        }

        using (document)
        {
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return DeviceIdentityResult.Failed(new DeviceIdentityDiagnostic(
                    DeviceIdentityDiagnosticCode.InvalidJson,
                    identityPath,
                    "Identity file root element must be a JSON object.",
                    preview));
            }

            if (root.TryGetProperty("schemaVersion", out JsonElement schemaVersionElement))
            {
                if (schemaVersionElement.ValueKind != JsonValueKind.Number ||
                    !schemaVersionElement.TryGetInt32(out int schemaVersion) ||
                    schemaVersion != CurrentSchemaVersion)
                {
                    return DeviceIdentityResult.Failed(new DeviceIdentityDiagnostic(
                        DeviceIdentityDiagnosticCode.UnsupportedSchemaVersion,
                        identityPath,
                        $"Unsupported schemaVersion. Expected {CurrentSchemaVersion}.",
                        preview));
                }
            }

            if (!root.TryGetProperty("deviceId", out JsonElement deviceIdElement) ||
                deviceIdElement.ValueKind != JsonValueKind.String)
            {
                return DeviceIdentityResult.Failed(new DeviceIdentityDiagnostic(
                    DeviceIdentityDiagnosticCode.MissingDeviceId,
                    identityPath,
                    "Missing or non-string 'deviceId' property.",
                    preview));
            }

            string? deviceIdText = deviceIdElement.GetString()?.Trim();
            if (string.IsNullOrEmpty(deviceIdText))
            {
                return DeviceIdentityResult.Failed(new DeviceIdentityDiagnostic(
                    DeviceIdentityDiagnosticCode.MissingDeviceId,
                    identityPath,
                    "The 'deviceId' property is empty.",
                    preview));
            }

            if (!Guid.TryParseExact(deviceIdText, "D", out Guid parsedId))
            {
                return DeviceIdentityResult.Failed(new DeviceIdentityDiagnostic(
                    DeviceIdentityDiagnosticCode.InvalidDeviceIdFormat,
                    identityPath,
                    $"The 'deviceId' value '{deviceIdText}' is not a canonical hyphenated UUID.",
                    preview));
            }

            if (!IsValidUuidV4(parsedId))
            {
                return DeviceIdentityResult.Failed(new DeviceIdentityDiagnostic(
                    DeviceIdentityDiagnosticCode.UnsupportedUuidVersion,
                    identityPath,
                    $"The 'deviceId' value '{deviceIdText}' is not a valid RFC 4122 UUID v4.",
                    preview));
            }

            return DeviceIdentityResult.Loaded(parsedId, identityPath);
        }
    }

    private static void WriteIdentityAtomically(string fullDirectory, string identityPath, Guid deviceId)
    {
        var payload = new PersistedDeviceIdentity(
            SchemaVersion: CurrentSchemaVersion,
            DeviceId: deviceId.ToString("D"),
            CreatedAtUtc: DateTimeOffset.UtcNow);

        byte[] serializedBytes = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);
        string tempPath = Path.Combine(fullDirectory, $".{IdentityFileName}.{Guid.NewGuid():N}.tmp");

        try
        {
            using (var tempStream = new FileStream(
                tempPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 4096,
                FileOptions.WriteThrough))
            {
                tempStream.Write(serializedBytes);
                tempStream.Flush(flushToDisk: true);
            }

            File.Move(tempPath, identityPath, overwrite: false);
        }
        catch
        {
            TryDeleteFile(tempPath);
            throw;
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Best-effort cleanup of temporary file.
        }
    }

    private static string BuildPreview(string rawText)
    {
        string normalized = rawText.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return normalized.Length <= MaxPreviewLength
            ? normalized
            : normalized[..MaxPreviewLength] + "...";
    }

    private sealed record PersistedDeviceIdentity(
        int SchemaVersion,
        string DeviceId,
        DateTimeOffset CreatedAtUtc);
}
