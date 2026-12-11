namespace Server.Configuration;

public sealed class ServerOptions
{
    public const string SectionName = "Server";

    /// <summary>
    /// Default loopback listen URL used when ASPNETCORE_URLS / --urls is not specified.
    /// </summary>
    public string ListenUrl { get; set; } = "http://127.0.0.1:5080";

    /// <summary>
    /// Path to the SQLite database file.
    /// </summary>
    public string DatabasePath { get; set; } = "data/agent-remote-control.db";

    /// <summary>
    /// Optional one-time phone claim code seeded on startup if no phone has claimed yet.
    /// </summary>
    public string? ClaimCode { get; set; }

    /// <summary>
    /// Lifetime in minutes for the initial phone claim code.
    /// </summary>
    public int ClaimCodeTtlMinutes { get; set; } = 30;

    /// <summary>
    /// Default lifetime in minutes for short-lived PC pairing invites.
    /// </summary>
    public int InviteTtlMinutes { get; set; } = 10;

    /// <summary>
    /// Maximum allowed HTTP request body size in bytes for PUT /v1/pc/snapshot.
    /// </summary>
    public int MaxSnapshotBodyBytes { get; set; } = 262_144;

    /// <summary>
    /// Maximum number of workspaces allowed in a single PC snapshot.
    /// </summary>
    public int MaxSnapshotWorkspaces { get; set; } = 100;

    /// <summary>
    /// Maximum number of sessions allowed in a single PC snapshot.
    /// </summary>
    public int MaxSnapshotSessions { get; set; } = 500;

    /// <summary>
    /// Maximum character length allowed for each session's lastText summary.
    /// </summary>
    public int MaxSnapshotLastTextLength { get; set; } = 4_096;

    /// <summary>
    /// PBKDF2-HMAC-SHA256 work factor for password hashing (enforced minimum: 600,000).
    /// </summary>
    public int PasswordHashIterations { get; set; } = 600_000;

    /// <summary>
    /// Sliding window length in seconds for login failure rate limiting.
    /// </summary>
    public int LoginRateLimitWindowSeconds { get; set; } = 60;

    /// <summary>
    /// Maximum failed login attempts allowed per (client IP, username) within the rate-limit window.
    /// </summary>
    public int LoginMaxFailedAttemptsPerAccount { get; set; } = 5;

    /// <summary>
    /// Maximum failed login attempts allowed per client IP within the rate-limit window.
    /// </summary>
    public int LoginMaxFailedAttemptsPerIp { get; set; } = 25;
}
