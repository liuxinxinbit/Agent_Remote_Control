namespace DeviceCore;

/// <summary>
/// Categorizes why a persisted device identity file could not be loaded.
/// </summary>
public enum DeviceIdentityDiagnosticCode
{
    EmptyFile,
    InvalidJson,
    UnsupportedSchemaVersion,
    MissingDeviceId,
    InvalidDeviceIdFormat,
    UnsupportedUuidVersion,
    ReadFailure
}

/// <summary>
/// Structured diagnostic returned when an existing device identity file is corrupted or unreadable.
/// </summary>
public sealed record DeviceIdentityDiagnostic(
    DeviceIdentityDiagnosticCode Code,
    string IdentityFilePath,
    string Reason,
    string? ContentPreview = null);

/// <summary>
/// Result of loading or creating a persisted device identity.
/// </summary>
public sealed record DeviceIdentityResult(
    bool IsSuccess,
    Guid DeviceId,
    bool WasCreated,
    string IdentityFilePath,
    DeviceIdentityDiagnostic? Diagnostic)
{
    public static DeviceIdentityResult Created(Guid deviceId, string identityFilePath) =>
        new(true, deviceId, WasCreated: true, identityFilePath, Diagnostic: null);

    public static DeviceIdentityResult Loaded(Guid deviceId, string identityFilePath) =>
        new(true, deviceId, WasCreated: false, identityFilePath, Diagnostic: null);

    public static DeviceIdentityResult Failed(DeviceIdentityDiagnostic diagnostic) =>
        new(false, Guid.Empty, WasCreated: false, diagnostic.IdentityFilePath, diagnostic);
}

/// <summary>
/// Thrown by <see cref="DeviceIdentity.LoadOrCreate"/> when the identity file exists but is corrupted.
/// Callers can inspect <see cref="Diagnostic"/> to decide whether to migrate or re-pair.
/// </summary>
public sealed class DeviceIdentityCorruptedException : IOException
{
    public DeviceIdentityCorruptedException(DeviceIdentityDiagnostic diagnostic)
        : base($"Device identity file '{diagnostic.IdentityFilePath}' is corrupted ({diagnostic.Code}): {diagnostic.Reason}")
    {
        Diagnostic = diagnostic;
    }

    public DeviceIdentityDiagnostic Diagnostic { get; }
}
