using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PcClient.Core.Storage;

/// <summary>
/// Persists the PC Bearer credential separately from device-identity.json and pc-state.json.
/// Uses Windows DPAPI (CurrentUser) on Windows and a 0600 user-only file on Linux/macOS.
/// </summary>
public sealed class CredentialProtector
{
    public const string CredentialFileName = "device-credential.json";
    private const int CurrentSchemaVersion = 1;
    private static readonly byte[] DpapiEntropy = Encoding.UTF8.GetBytes("AgentRemoteControl.PcClient.Credential.v1");
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    private readonly string _stateDirectory;
    private readonly string _credentialPath;

    public CredentialProtector(string stateDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stateDirectory);
        _stateDirectory = Path.GetFullPath(stateDirectory);
        _credentialPath = Path.Combine(_stateDirectory, CredentialFileName);
    }

    public string StorageModeDescription =>
        OperatingSystem.IsWindows()
            ? "Windows DPAPI (CurrentUser)"
            : "Linux/Unix 0600 state file";

    public bool HasCredential() => File.Exists(_credentialPath);

    public string? LoadToken()
    {
        if (!File.Exists(_credentialPath))
        {
            return null;
        }

        string raw = File.ReadAllText(_credentialPath, Utf8NoBom);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        PersistedCredential? record = JsonSerializer.Deserialize<PersistedCredential>(raw, JsonOptions);
        if (record is null || record.SchemaVersion != CurrentSchemaVersion || string.IsNullOrWhiteSpace(record.Payload))
        {
            throw new InvalidOperationException("Persisted credential file is corrupted or uses an unsupported schema version.");
        }

        if (string.Equals(record.Protection, "dpapi-current-user", StringComparison.Ordinal))
        {
            if (!OperatingSystem.IsWindows())
            {
                throw new PlatformNotSupportedException("Credential was protected with Windows DPAPI and cannot be decrypted on this OS.");
            }

            byte[] protectedBytes = Convert.FromBase64String(record.Payload);
            byte[] plainBytes = ProtectedData.Unprotect(protectedBytes, DpapiEntropy, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(plainBytes);
        }

        if (string.Equals(record.Protection, "file-0600", StringComparison.Ordinal))
        {
            byte[] plainBytes = Convert.FromBase64String(record.Payload);
            return Encoding.UTF8.GetString(plainBytes);
        }

        throw new InvalidOperationException($"Unsupported credential protection mode '{record.Protection}'.");
    }

    public void SaveToken(string token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        Directory.CreateDirectory(_stateDirectory);

        byte[] plainBytes = Encoding.UTF8.GetBytes(token.Trim());
        string protection;
        string payload;

        if (OperatingSystem.IsWindows())
        {
            byte[] protectedBytes = ProtectedData.Protect(plainBytes, DpapiEntropy, DataProtectionScope.CurrentUser);
            protection = "dpapi-current-user";
            payload = Convert.ToBase64String(protectedBytes);
        }
        else
        {
            protection = "file-0600";
            payload = Convert.ToBase64String(plainBytes);
        }

        var record = new PersistedCredential(
            SchemaVersion: CurrentSchemaVersion,
            Protection: protection,
            Payload: payload,
            SavedAtUtc: DateTimeOffset.UtcNow);

        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(record, JsonOptions);
        string tempPath = Path.Combine(_stateDirectory, $".{CredentialFileName}.{Guid.NewGuid():N}.tmp");

        try
        {
            using (var fs = new FileStream(
                tempPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 4096,
                FileOptions.WriteThrough))
            {
                fs.Write(bytes);
                fs.Flush(flushToDisk: true);
            }

            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(tempPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            File.Move(tempPath, _credentialPath, overwrite: true);
        }
        catch
        {
            TryDelete(tempPath);
            throw;
        }
    }

    public void ClearToken()
    {
        TryDelete(_credentialPath);
    }

    private static void TryDelete(string path)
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
            // Best-effort cleanup.
        }
    }

    private sealed record PersistedCredential(
        int SchemaVersion,
        string Protection,
        string Payload,
        DateTimeOffset SavedAtUtc);
}
