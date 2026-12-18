using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Server.Models;
using Server.Security;

namespace Server.Data;

public enum RegisterStatus
{
    Success,
    UsernameTaken
}

public sealed record RegisterOutcome(RegisterStatus Status, AuthResponse? Response = null);

public enum LoginStatus
{
    Success,
    InvalidCredentials
}

public sealed record LoginOutcome(LoginStatus Status, AuthResponse? Response = null);

public enum AdoptLegacyStatus
{
    Success,
    InvalidLegacyToken
}

public sealed record AdoptLegacyOutcome(AdoptLegacyStatus Status);

public enum PairPcStatus
{
    Success,
    InvalidInvite,
    InviteAlreadyUsed,
    InviteExpired,
    PcAlreadyPaired
}

public sealed record PairPcOutcome(PairPcStatus Status, PairPcResponse? Response = null);

public enum SubmitCommandStatus
{
    Created,
    IdempotentReplay,
    Conflict,
    TargetPcNotFound
}

public sealed record SubmitCommandOutcome(SubmitCommandStatus Status, CommandDto? Command = null);

public enum SubmitCommandResultStatus
{
    Updated,
    IdempotentReplay,
    NotFound,
    NotAcknowledged,
    Conflict
}

public sealed record SubmitCommandResultOutcome(SubmitCommandResultStatus Status, CommandDto? Command = null);

public enum RegisterMediaStatus
{
    Created,
    IdempotentReplay,
    Conflict,
    PcNotActive
}

public sealed record RegisterMediaOutcome(RegisterMediaStatus Status, MediaItemDto? Media = null);

public enum GetPcMediaStatus
{
    Found,
    PcNotFound,
    MediaNotFound
}

public sealed record GetPcMediaOutcome(GetPcMediaStatus Status, MediaItemDto? Media = null);

public sealed class SqliteStore
{
    private const int CurrentSchemaVersion = 3;

    private const string CommandSelectColumns = """
        command_id, target_pc_id, session_id, text, status,
        created_at_utc, acknowledged_at_utc, ack_message,
        action, provider, workspace_id, completed_at_utc, result_message
        """;

    private static readonly JsonSerializerOptions SnapshotJsonOptions = new(JsonSerializerDefaults.Web);

    private readonly string _connectionString;
    private readonly string _databaseFullPath;

    public SqliteStore(string databasePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);

        _databaseFullPath = Path.GetFullPath(databasePath);
        string? directory = Path.GetDirectoryName(_databaseFullPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = _databaseFullPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared
        };
        _connectionString = builder.ToString();
    }

    public string DatabaseFullPath => _databaseFullPath;

    public void Initialize(string? initialClaimCode = null, int claimCodeTtlMinutes = 30)
    {
        _ = initialClaimCode;
        _ = claimCodeTtlMinutes;

        using SqliteConnection connection = OpenConnection();

        using (SqliteCommand walCmd = connection.CreateCommand())
        {
            walCmd.CommandText = "PRAGMA journal_mode = WAL;";
            walCmd.ExecuteNonQuery();
        }

        using (SqliteCommand schemaCmd = connection.CreateCommand())
        {
            schemaCmd.CommandText = """
                CREATE TABLE IF NOT EXISTS users (
                    user_id TEXT PRIMARY KEY,
                    username TEXT NOT NULL,
                    username_normalized TEXT NOT NULL UNIQUE,
                    password_hash TEXT NOT NULL,
                    created_at_utc TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS claim_codes (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    code_hash TEXT NOT NULL UNIQUE,
                    created_at_utc TEXT NOT NULL,
                    expires_at_utc TEXT NOT NULL,
                    claimed_at_utc TEXT NULL,
                    claimed_by_device_id TEXT NULL
                );

                CREATE TABLE IF NOT EXISTS devices (
                    device_id TEXT PRIMARY KEY,
                    device_type TEXT NOT NULL CHECK (device_type IN ('phone', 'pc')),
                    pc_id TEXT NULL UNIQUE,
                    display_name TEXT NOT NULL,
                    token_hash TEXT NOT NULL UNIQUE,
                    owner_user_id TEXT NULL,
                    created_at_utc TEXT NOT NULL,
                    revoked_at_utc TEXT NULL,
                    FOREIGN KEY (owner_user_id) REFERENCES users(user_id)
                );

                CREATE TABLE IF NOT EXISTS pc_invites (
                    invite_id TEXT PRIMARY KEY,
                    code_hash TEXT NOT NULL UNIQUE,
                    owner_user_id TEXT NULL,
                    created_by_device_id TEXT NOT NULL,
                    created_at_utc TEXT NOT NULL,
                    expires_at_utc TEXT NOT NULL,
                    used_at_utc TEXT NULL,
                    bound_pc_id TEXT NULL,
                    FOREIGN KEY (owner_user_id) REFERENCES users(user_id),
                    FOREIGN KEY (created_by_device_id) REFERENCES devices(device_id)
                );

                CREATE TABLE IF NOT EXISTS commands (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    owner_user_id TEXT NULL,
                    command_id TEXT NOT NULL,
                    sender_device_id TEXT NOT NULL,
                    target_pc_id TEXT NOT NULL,
                    session_id TEXT NOT NULL,
                    text TEXT NOT NULL,
                    action TEXT NULL,
                    provider TEXT NULL,
                    workspace_id TEXT NULL,
                    status TEXT NOT NULL CHECK (status IN ('received', 'acknowledged', 'completed', 'failed')),
                    created_at_utc TEXT NOT NULL,
                    updated_at_utc TEXT NOT NULL,
                    acknowledged_at_utc TEXT NULL,
                    acknowledged_by_pc_id TEXT NULL,
                    ack_message TEXT NULL,
                    completed_at_utc TEXT NULL,
                    completed_by_pc_id TEXT NULL,
                    result_message TEXT NULL,
                    FOREIGN KEY (owner_user_id) REFERENCES users(user_id),
                    FOREIGN KEY (sender_device_id) REFERENCES devices(device_id),
                    FOREIGN KEY (target_pc_id) REFERENCES devices(pc_id)
                );

                CREATE TABLE IF NOT EXISTS pc_snapshots (
                    pc_id TEXT PRIMARY KEY,
                    last_seen_at_utc TEXT NOT NULL,
                    workspaces_json TEXT NOT NULL,
                    sessions_json TEXT NOT NULL,
                    updated_at_utc TEXT NOT NULL,
                    FOREIGN KEY (pc_id) REFERENCES devices(pc_id)
                );

                CREATE TABLE IF NOT EXISTS pc_heartbeats (
                    pc_id TEXT PRIMARY KEY,
                    last_seen_at_utc TEXT NOT NULL,
                    FOREIGN KEY (pc_id) REFERENCES devices(pc_id)
                );

                CREATE TABLE IF NOT EXISTS pc_media (
                    pc_id TEXT NOT NULL,
                    media_id TEXT NOT NULL,
                    session_id TEXT NOT NULL,
                    file_name TEXT NOT NULL,
                    content_type TEXT NOT NULL,
                    size_bytes INTEGER NOT NULL,
                    created_at_utc TEXT NOT NULL,
                    PRIMARY KEY (pc_id, media_id),
                    FOREIGN KEY (pc_id) REFERENCES devices(pc_id)
                );
                """;
            schemaCmd.ExecuteNonQuery();
        }

        MigrateSchemaIfNeeded(connection);
    }

    public RegisterOutcome RegisterUser(
        string username,
        string password,
        string? deviceName,
        int passwordIterations = PasswordHasher.MinIterations)
    {
        string trimmedUsername = username.Trim();
        string normalizedUsername = trimmedUsername.ToLowerInvariant();
        string resolvedDeviceName = NormalizeDeviceName(deviceName);
        string passwordHash = PasswordHasher.HashPassword(password, passwordIterations);

        DateTimeOffset now = DateTimeOffset.UtcNow;
        string nowIso = FormatUtc(now);
        string userId = Guid.NewGuid().ToString("D");
        string phoneDeviceId = Guid.NewGuid().ToString("D");
        string rawToken = TokenService.GenerateToken("arc_ph_");
        string tokenHash = TokenService.ComputeSha256Hex(rawToken);

        using SqliteConnection connection = OpenConnection();
        using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);

        using (SqliteCommand existsCmd = connection.CreateCommand())
        {
            existsCmd.Transaction = transaction;
            existsCmd.CommandText = """
                SELECT 1
                FROM users
                WHERE username_normalized = @usernameNormalized
                LIMIT 1;
                """;
            existsCmd.Parameters.AddWithValue("@usernameNormalized", normalizedUsername);

            if (existsCmd.ExecuteScalar() is not null)
            {
                return new RegisterOutcome(RegisterStatus.UsernameTaken);
            }
        }

        using (SqliteCommand insertUserCmd = connection.CreateCommand())
        {
            insertUserCmd.Transaction = transaction;
            insertUserCmd.CommandText = """
                INSERT INTO users (
                    user_id, username, username_normalized, password_hash, created_at_utc
                ) VALUES (
                    @userId, @username, @usernameNormalized, @passwordHash, @now
                );
                """;
            insertUserCmd.Parameters.AddWithValue("@userId", userId);
            insertUserCmd.Parameters.AddWithValue("@username", trimmedUsername);
            insertUserCmd.Parameters.AddWithValue("@usernameNormalized", normalizedUsername);
            insertUserCmd.Parameters.AddWithValue("@passwordHash", passwordHash);
            insertUserCmd.Parameters.AddWithValue("@now", nowIso);
            insertUserCmd.ExecuteNonQuery();
        }

        using (SqliteCommand insertDeviceCmd = connection.CreateCommand())
        {
            insertDeviceCmd.Transaction = transaction;
            insertDeviceCmd.CommandText = """
                INSERT INTO devices (
                    device_id, device_type, pc_id, display_name, token_hash, owner_user_id, created_at_utc, revoked_at_utc
                ) VALUES (
                    @deviceId, 'phone', NULL, @displayName, @tokenHash, @ownerUserId, @now, NULL
                );
                """;
            insertDeviceCmd.Parameters.AddWithValue("@deviceId", phoneDeviceId);
            insertDeviceCmd.Parameters.AddWithValue("@displayName", resolvedDeviceName);
            insertDeviceCmd.Parameters.AddWithValue("@tokenHash", tokenHash);
            insertDeviceCmd.Parameters.AddWithValue("@ownerUserId", userId);
            insertDeviceCmd.Parameters.AddWithValue("@now", nowIso);
            insertDeviceCmd.ExecuteNonQuery();
        }

        transaction.Commit();
        return new RegisterOutcome(
            RegisterStatus.Success,
            new AuthResponse(userId, trimmedUsername, phoneDeviceId, rawToken));
    }

    public LoginOutcome LoginUser(
        string username,
        string password,
        string? deviceName,
        int passwordIterations = PasswordHasher.MinIterations)
    {
        string normalizedUsername = username.Trim().ToLowerInvariant();
        string resolvedDeviceName = NormalizeDeviceName(deviceName);

        string? userId = null;
        string? storedUsername = null;
        string? storedPasswordHash = null;

        using (SqliteConnection readConnection = OpenConnection())
        using (SqliteCommand lookupCmd = readConnection.CreateCommand())
        {
            lookupCmd.CommandText = """
                SELECT user_id, username, password_hash
                FROM users
                WHERE username_normalized = @usernameNormalized
                LIMIT 1;
                """;
            lookupCmd.Parameters.AddWithValue("@usernameNormalized", normalizedUsername);

            using SqliteDataReader reader = lookupCmd.ExecuteReader();
            if (reader.Read())
            {
                userId = reader.GetString(0);
                storedUsername = reader.GetString(1);
                storedPasswordHash = reader.GetString(2);
            }
        }

        if (userId is null || storedUsername is null || storedPasswordHash is null)
        {
            PasswordHasher.VerifyDummy(password, passwordIterations);
            return new LoginOutcome(LoginStatus.InvalidCredentials);
        }

        if (!PasswordHasher.VerifyPassword(password, storedPasswordHash))
        {
            return new LoginOutcome(LoginStatus.InvalidCredentials);
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;
        string nowIso = FormatUtc(now);
        string phoneDeviceId = Guid.NewGuid().ToString("D");
        string rawToken = TokenService.GenerateToken("arc_ph_");
        string tokenHash = TokenService.ComputeSha256Hex(rawToken);

        using SqliteConnection writeConnection = OpenConnection();
        using SqliteCommand insertDeviceCmd = writeConnection.CreateCommand();
        insertDeviceCmd.CommandText = """
            INSERT INTO devices (
                device_id, device_type, pc_id, display_name, token_hash, owner_user_id, created_at_utc, revoked_at_utc
            ) VALUES (
                @deviceId, 'phone', NULL, @displayName, @tokenHash, @ownerUserId, @now, NULL
            );
            """;
        insertDeviceCmd.Parameters.AddWithValue("@deviceId", phoneDeviceId);
        insertDeviceCmd.Parameters.AddWithValue("@displayName", resolvedDeviceName);
        insertDeviceCmd.Parameters.AddWithValue("@tokenHash", tokenHash);
        insertDeviceCmd.Parameters.AddWithValue("@ownerUserId", userId);
        insertDeviceCmd.Parameters.AddWithValue("@now", nowIso);
        insertDeviceCmd.ExecuteNonQuery();

        return new LoginOutcome(
            LoginStatus.Success,
            new AuthResponse(userId, storedUsername, phoneDeviceId, rawToken));
    }

    public bool RevokePhoneSession(string ownerUserId, string phoneDeviceId)
    {
        string nowIso = FormatUtc(DateTimeOffset.UtcNow);

        using SqliteConnection connection = OpenConnection();
        using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = """
            UPDATE devices
            SET revoked_at_utc = @now
            WHERE device_id = @deviceId
              AND device_type = 'phone'
              AND owner_user_id = @ownerUserId
              AND revoked_at_utc IS NULL;
            """;
        cmd.Parameters.AddWithValue("@now", nowIso);
        cmd.Parameters.AddWithValue("@deviceId", phoneDeviceId);
        cmd.Parameters.AddWithValue("@ownerUserId", ownerUserId);

        return cmd.ExecuteNonQuery() == 1;
    }

    public AdoptLegacyOutcome AdoptLegacyData(string ownerUserId, string legacyToken)
    {
        if (string.IsNullOrWhiteSpace(legacyToken))
        {
            return new AdoptLegacyOutcome(AdoptLegacyStatus.InvalidLegacyToken);
        }

        string tokenHash = TokenService.ComputeSha256Hex(legacyToken.Trim());
        string nowIso = FormatUtc(DateTimeOffset.UtcNow);

        using SqliteConnection connection = OpenConnection();
        using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);

        using (SqliteCommand verifyLegacyCmd = connection.CreateCommand())
        {
            verifyLegacyCmd.Transaction = transaction;
            verifyLegacyCmd.CommandText = """
                SELECT device_id
                FROM devices
                WHERE token_hash = @tokenHash
                  AND device_type = 'phone'
                  AND owner_user_id IS NULL
                  AND revoked_at_utc IS NULL
                LIMIT 1;
                """;
            verifyLegacyCmd.Parameters.AddWithValue("@tokenHash", tokenHash);

            if (verifyLegacyCmd.ExecuteScalar() is null)
            {
                return new AdoptLegacyOutcome(AdoptLegacyStatus.InvalidLegacyToken);
            }
        }

        // Invalidate all legacy phone credentials and bind them to the adopting user so adoption is one-time.
        using (SqliteCommand revokeLegacyPhonesCmd = connection.CreateCommand())
        {
            revokeLegacyPhonesCmd.Transaction = transaction;
            revokeLegacyPhonesCmd.CommandText = """
                UPDATE devices
                SET owner_user_id = @ownerUserId,
                    revoked_at_utc = COALESCE(revoked_at_utc, @now)
                WHERE device_type = 'phone'
                  AND owner_user_id IS NULL;
                """;
            revokeLegacyPhonesCmd.Parameters.AddWithValue("@ownerUserId", ownerUserId);
            revokeLegacyPhonesCmd.Parameters.AddWithValue("@now", nowIso);
            revokeLegacyPhonesCmd.ExecuteNonQuery();
        }

        // Bind all unowned legacy PCs while preserving active PC credentials.
        using (SqliteCommand adoptPcsCmd = connection.CreateCommand())
        {
            adoptPcsCmd.Transaction = transaction;
            adoptPcsCmd.CommandText = """
                UPDATE devices
                SET owner_user_id = @ownerUserId
                WHERE device_type = 'pc'
                  AND owner_user_id IS NULL;
                """;
            adoptPcsCmd.Parameters.AddWithValue("@ownerUserId", ownerUserId);
            adoptPcsCmd.ExecuteNonQuery();
        }

        using (SqliteCommand adoptInvitesCmd = connection.CreateCommand())
        {
            adoptInvitesCmd.Transaction = transaction;
            adoptInvitesCmd.CommandText = """
                UPDATE pc_invites
                SET owner_user_id = @ownerUserId
                WHERE owner_user_id IS NULL;
                """;
            adoptInvitesCmd.Parameters.AddWithValue("@ownerUserId", ownerUserId);
            adoptInvitesCmd.ExecuteNonQuery();
        }

        // Avoid unique constraint collision if the adopting user already issued a command with the same command_id.
        using (SqliteCommand resolveCommandCollisionsCmd = connection.CreateCommand())
        {
            resolveCommandCollisionsCmd.Transaction = transaction;
            resolveCommandCollisionsCmd.CommandText = """
                UPDATE commands
                SET command_id = 'legacy-' || id || '-' || command_id
                WHERE owner_user_id IS NULL
                  AND EXISTS (
                      SELECT 1
                      FROM commands c2
                      WHERE c2.owner_user_id = @ownerUserId
                        AND c2.command_id = commands.command_id
                  );
                """;
            resolveCommandCollisionsCmd.Parameters.AddWithValue("@ownerUserId", ownerUserId);
            resolveCommandCollisionsCmd.ExecuteNonQuery();
        }

        using (SqliteCommand adoptCommandsCmd = connection.CreateCommand())
        {
            adoptCommandsCmd.Transaction = transaction;
            adoptCommandsCmd.CommandText = """
                UPDATE commands
                SET owner_user_id = @ownerUserId
                WHERE owner_user_id IS NULL;
                """;
            adoptCommandsCmd.Parameters.AddWithValue("@ownerUserId", ownerUserId);
            adoptCommandsCmd.ExecuteNonQuery();
        }

        transaction.Commit();
        return new AdoptLegacyOutcome(AdoptLegacyStatus.Success);
    }

    public AuthenticatedDevice? AuthenticateToken(string rawToken)
    {
        if (string.IsNullOrWhiteSpace(rawToken))
        {
            return null;
        }

        string tokenHash = TokenService.ComputeSha256Hex(rawToken);

        using SqliteConnection connection = OpenConnection();
        using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT d.device_id, d.device_type, d.pc_id, d.display_name, d.owner_user_id, u.username
            FROM devices d
            LEFT JOIN users u ON u.user_id = d.owner_user_id
            WHERE d.token_hash = @tokenHash AND d.revoked_at_utc IS NULL
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("@tokenHash", tokenHash);

        using SqliteDataReader reader = cmd.ExecuteReader();
        if (!reader.Read())
        {
            return null;
        }

        string deviceId = reader.GetString(0);
        string deviceType = reader.GetString(1);
        string? pcId = reader.IsDBNull(2) ? null : reader.GetString(2);
        string displayName = reader.GetString(3);
        string? ownerUserId = reader.IsDBNull(4) ? null : reader.GetString(4);
        string? username = reader.IsDBNull(5) ? null : reader.GetString(5);

        DeviceRole role = deviceType switch
        {
            "phone" => DeviceRole.Phone,
            "pc" => DeviceRole.Pc,
            _ => throw new InvalidOperationException($"Unknown device_type '{deviceType}'.")
        };

        return new AuthenticatedDevice(deviceId, role, pcId, displayName, ownerUserId, username);
    }

    public CreateInviteResponse CreatePcInvite(string ownerUserId, string phoneDeviceId, int ttlMinutes)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        DateTimeOffset expiresAt = now.AddMinutes(Math.Clamp(ttlMinutes, 1, 60));

        string inviteId = Guid.NewGuid().ToString("D");
        string inviteCode = TokenService.GenerateToken("arc_inv_", numBytes: 24);
        string codeHash = TokenService.ComputeSha256Hex(inviteCode);

        using SqliteConnection connection = OpenConnection();
        using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO pc_invites (
                invite_id, code_hash, owner_user_id, created_by_device_id, created_at_utc, expires_at_utc, used_at_utc, bound_pc_id
            ) VALUES (
                @inviteId, @codeHash, @ownerUserId, @phoneDeviceId, @createdAt, @expiresAt, NULL, NULL
            );
            """;
        cmd.Parameters.AddWithValue("@inviteId", inviteId);
        cmd.Parameters.AddWithValue("@codeHash", codeHash);
        cmd.Parameters.AddWithValue("@ownerUserId", ownerUserId);
        cmd.Parameters.AddWithValue("@phoneDeviceId", phoneDeviceId);
        cmd.Parameters.AddWithValue("@createdAt", FormatUtc(now));
        cmd.Parameters.AddWithValue("@expiresAt", FormatUtc(expiresAt));
        cmd.ExecuteNonQuery();

        return new CreateInviteResponse(inviteId, inviteCode, expiresAt);
    }

    public PairPcOutcome PairPc(string inviteCode, Guid pcId, string displayName)
    {
        string normalizedPcId = pcId.ToString("D");
        string codeHash = TokenService.ComputeSha256Hex(inviteCode.Trim());
        string trimmedName = displayName.Trim();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        string nowIso = FormatUtc(now);

        using SqliteConnection connection = OpenConnection();
        using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);

        string inviteId;
        string? inviteOwnerUserId;
        DateTimeOffset expiresAt;
        string? usedAt;

        using (SqliteCommand lookupInviteCmd = connection.CreateCommand())
        {
            lookupInviteCmd.Transaction = transaction;
            lookupInviteCmd.CommandText = """
                SELECT invite_id, owner_user_id, expires_at_utc, used_at_utc
                FROM pc_invites
                WHERE code_hash = @codeHash
                LIMIT 1;
                """;
            lookupInviteCmd.Parameters.AddWithValue("@codeHash", codeHash);

            using SqliteDataReader reader = lookupInviteCmd.ExecuteReader();
            if (!reader.Read())
            {
                return new PairPcOutcome(PairPcStatus.InvalidInvite);
            }

            inviteId = reader.GetString(0);
            inviteOwnerUserId = reader.IsDBNull(1) ? null : reader.GetString(1);
            expiresAt = ParseUtc(reader.GetString(2));
            usedAt = reader.IsDBNull(3) ? null : reader.GetString(3);
        }

        if (string.IsNullOrWhiteSpace(inviteOwnerUserId))
        {
            return new PairPcOutcome(PairPcStatus.InvalidInvite);
        }

        if (usedAt is not null)
        {
            return new PairPcOutcome(PairPcStatus.InviteAlreadyUsed);
        }

        if (expiresAt <= now)
        {
            return new PairPcOutcome(PairPcStatus.InviteExpired);
        }

        string? existingDeviceId = null;
        string? existingOwnerUserId = null;
        string? existingRevokedAt = null;

        using (SqliteCommand checkPcCmd = connection.CreateCommand())
        {
            checkPcCmd.Transaction = transaction;
            checkPcCmd.CommandText = """
                SELECT device_id, owner_user_id, revoked_at_utc
                FROM devices
                WHERE pc_id = @pcId
                LIMIT 1;
                """;
            checkPcCmd.Parameters.AddWithValue("@pcId", normalizedPcId);

            using SqliteDataReader reader = checkPcCmd.ExecuteReader();
            if (reader.Read())
            {
                existingDeviceId = reader.GetString(0);
                existingOwnerUserId = reader.IsDBNull(1) ? null : reader.GetString(1);
                existingRevokedAt = reader.IsDBNull(2) ? null : reader.GetString(2);
            }
        }

        bool isSameOwnerRebind = false;
        if (existingDeviceId is not null)
        {
            // Active PC cannot be paired again; revoked PC can only be re-bound by its original owner account.
            if (existingRevokedAt is null ||
                !string.Equals(existingOwnerUserId, inviteOwnerUserId, StringComparison.Ordinal))
            {
                return new PairPcOutcome(PairPcStatus.PcAlreadyPaired);
            }

            isSameOwnerRebind = true;
        }

        using (SqliteCommand consumeInviteCmd = connection.CreateCommand())
        {
            consumeInviteCmd.Transaction = transaction;
            consumeInviteCmd.CommandText = """
                UPDATE pc_invites
                SET used_at_utc = @now,
                    bound_pc_id = @pcId
                WHERE invite_id = @inviteId AND used_at_utc IS NULL;
                """;
            consumeInviteCmd.Parameters.AddWithValue("@now", nowIso);
            consumeInviteCmd.Parameters.AddWithValue("@pcId", normalizedPcId);
            consumeInviteCmd.Parameters.AddWithValue("@inviteId", inviteId);

            if (consumeInviteCmd.ExecuteNonQuery() != 1)
            {
                return new PairPcOutcome(PairPcStatus.InviteAlreadyUsed);
            }
        }

        string rawToken = TokenService.GenerateToken("arc_pc_");
        string tokenHash = TokenService.ComputeSha256Hex(rawToken);

        if (isSameOwnerRebind)
        {
            using SqliteCommand rebindPcCmd = connection.CreateCommand();
            rebindPcCmd.Transaction = transaction;
            rebindPcCmd.CommandText = """
                UPDATE devices
                SET display_name = @displayName,
                    token_hash = @tokenHash,
                    created_at_utc = @now,
                    revoked_at_utc = NULL
                WHERE device_id = @deviceId
                  AND owner_user_id = @ownerUserId
                  AND revoked_at_utc IS NOT NULL;
                """;
            rebindPcCmd.Parameters.AddWithValue("@displayName", trimmedName);
            rebindPcCmd.Parameters.AddWithValue("@tokenHash", tokenHash);
            rebindPcCmd.Parameters.AddWithValue("@now", nowIso);
            rebindPcCmd.Parameters.AddWithValue("@deviceId", existingDeviceId!);
            rebindPcCmd.Parameters.AddWithValue("@ownerUserId", inviteOwnerUserId);

            if (rebindPcCmd.ExecuteNonQuery() != 1)
            {
                return new PairPcOutcome(PairPcStatus.PcAlreadyPaired);
            }
        }
        else
        {
            string deviceId = Guid.NewGuid().ToString("D");

            using SqliteCommand insertPcCmd = connection.CreateCommand();
            insertPcCmd.Transaction = transaction;
            insertPcCmd.CommandText = """
                INSERT INTO devices (
                    device_id, device_type, pc_id, display_name, token_hash, owner_user_id, created_at_utc, revoked_at_utc
                ) VALUES (
                    @deviceId, 'pc', @pcId, @displayName, @tokenHash, @ownerUserId, @now, NULL
                );
                """;
            insertPcCmd.Parameters.AddWithValue("@deviceId", deviceId);
            insertPcCmd.Parameters.AddWithValue("@pcId", normalizedPcId);
            insertPcCmd.Parameters.AddWithValue("@displayName", trimmedName);
            insertPcCmd.Parameters.AddWithValue("@tokenHash", tokenHash);
            insertPcCmd.Parameters.AddWithValue("@ownerUserId", inviteOwnerUserId);
            insertPcCmd.Parameters.AddWithValue("@now", nowIso);
            insertPcCmd.ExecuteNonQuery();
        }

        transaction.Commit();
        return new PairPcOutcome(
            PairPcStatus.Success,
            new PairPcResponse(normalizedPcId, trimmedName, rawToken, now));
    }

    public IReadOnlyList<PcSummary> ListPcs(string ownerUserId)
    {
        using SqliteConnection connection = OpenConnection();
        using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT d.pc_id, d.display_name, d.created_at_utc,
                   CASE WHEN h.last_seen_at_utc > s.last_seen_at_utc
                        THEN h.last_seen_at_utc ELSE s.last_seen_at_utc END
            FROM devices d
            LEFT JOIN pc_snapshots s ON s.pc_id = d.pc_id
            LEFT JOIN pc_heartbeats h ON h.pc_id = d.pc_id
            WHERE d.device_type = 'pc'
              AND d.owner_user_id = @ownerUserId
              AND d.revoked_at_utc IS NULL
            ORDER BY d.created_at_utc ASC, d.pc_id ASC;
            """;
        cmd.Parameters.AddWithValue("@ownerUserId", ownerUserId);

        var results = new List<PcSummary>();
        using SqliteDataReader reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            results.Add(new PcSummary(
                PcId: reader.GetString(0),
                DisplayName: reader.GetString(1),
                PairedAtUtc: ParseUtc(reader.GetString(2)),
                LastSeenAtUtc: reader.IsDBNull(3) ? null : ParseUtc(reader.GetString(3))));
        }

        return results;
    }

    public (string Tag, ListPcSnapshotsResponse? Body) LoadPcSnapshots(string ownerUserId, Guid? detailPc,
        bool overview, Func<string, bool> matchesTag)
    {
        string? detailPcId = detailPc?.ToString("D");
        var summaries = new List<PcSummary>();
        var revisions = new List<string?>();
        var storedSnapshots = new List<(string PcId, DateTimeOffset? LastSeen, string? Workspaces, string? Sessions)>();
        string tag;
        using (SqliteConnection connection = OpenConnection())
        using (SqliteTransaction transaction = connection.BeginTransaction(deferred: true))
        {
            using (SqliteCommand metadata = connection.CreateCommand())
            {
                metadata.Transaction = transaction;
                metadata.CommandText = """
                    SELECT d.pc_id, d.display_name, d.created_at_utc,
                           CASE WHEN h.last_seen_at_utc > s.last_seen_at_utc
                                THEN h.last_seen_at_utc ELSE s.last_seen_at_utc END,
                           s.last_seen_at_utc
                    FROM devices d
                    LEFT JOIN pc_snapshots s ON s.pc_id = d.pc_id
                    LEFT JOIN pc_heartbeats h ON h.pc_id = d.pc_id
                    WHERE d.device_type = 'pc'
                      AND d.owner_user_id = @ownerUserId
                      AND d.revoked_at_utc IS NULL
                    ORDER BY d.created_at_utc ASC, d.pc_id ASC;
                    """;
                metadata.Parameters.AddWithValue("@ownerUserId", ownerUserId);
                using SqliteDataReader reader = metadata.ExecuteReader();
                while (reader.Read())
                {
                    string pcId = reader.GetString(0);
                    summaries.Add(new PcSummary(pcId, reader.GetString(1), ParseUtc(reader.GetString(2)),
                        reader.IsDBNull(3) ? null : ParseUtc(reader.GetString(3))));
                    if (!overview && (detailPcId is null || pcId == detailPcId))
                        revisions.Add(reader.IsDBNull(4) ? null : reader.GetString(4));
                }
            }

            byte[] metadataBytes = JsonSerializer.SerializeToUtf8Bytes(new
            {
                Owner = ownerUserId,
                Overview = overview,
                Detail = detailPcId,
                Pcs = summaries,
                Revisions = revisions
            });
            tag = $"W/\"{Convert.ToHexString(SHA256.HashData(metadataBytes))}\"";
            if (matchesTag(tag))
                return (tag, null);

            if (!overview)
            {
                using SqliteCommand snapshot = connection.CreateCommand();
                snapshot.Transaction = transaction;
                snapshot.CommandText = """
                    SELECT workspaces_json, sessions_json
                    FROM pc_snapshots
                    WHERE pc_id = @pcId;
                    """;
                SqliteParameter pcId = snapshot.Parameters.Add("@pcId", SqliteType.Text);
                foreach (PcSummary pc in summaries)
                {
                    if (detailPcId is not null && pc.PcId != detailPcId) continue;
                    pcId.Value = pc.PcId;
                    using SqliteDataReader reader = snapshot.ExecuteReader();
                    storedSnapshots.Add(reader.Read()
                        ? (pc.PcId, pc.LastSeenAtUtc, reader.GetString(0), reader.GetString(1))
                        : (pc.PcId, pc.LastSeenAtUtc, null, null));
                }
            }
        }

        PcSnapshotResponse[] snapshots = storedSnapshots
            .Select(s => ReadSnapshot(s.PcId, s.LastSeen, s.Workspaces, s.Sessions)).ToArray();
        return (tag, new ListPcSnapshotsResponse(summaries, snapshots));
    }

    public PcSummary? RenamePc(string ownerUserId, Guid pcId, string displayName)
    {
        string normalizedPcId = pcId.ToString("D");
        string trimmedName = displayName.Trim();

        using SqliteConnection connection = OpenConnection();
        using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);

        using (SqliteCommand updateCmd = connection.CreateCommand())
        {
            updateCmd.Transaction = transaction;
            updateCmd.CommandText = """
                UPDATE devices
                SET display_name = @displayName
                WHERE device_type = 'pc'
                  AND pc_id = @pcId
                  AND owner_user_id = @ownerUserId
                  AND revoked_at_utc IS NULL;
                """;
            updateCmd.Parameters.AddWithValue("@displayName", trimmedName);
            updateCmd.Parameters.AddWithValue("@pcId", normalizedPcId);
            updateCmd.Parameters.AddWithValue("@ownerUserId", ownerUserId);

            if (updateCmd.ExecuteNonQuery() != 1)
            {
                return null;
            }
        }

        PcSummary? summary = null;
        using (SqliteCommand selectCmd = connection.CreateCommand())
        {
            selectCmd.Transaction = transaction;
            selectCmd.CommandText = """
                SELECT pc_id, display_name, created_at_utc
                FROM devices
                WHERE device_type = 'pc'
                  AND pc_id = @pcId
                  AND owner_user_id = @ownerUserId
                  AND revoked_at_utc IS NULL
                LIMIT 1;
                """;
            selectCmd.Parameters.AddWithValue("@pcId", normalizedPcId);
            selectCmd.Parameters.AddWithValue("@ownerUserId", ownerUserId);

            using SqliteDataReader reader = selectCmd.ExecuteReader();
            if (reader.Read())
            {
                summary = new PcSummary(
                    PcId: reader.GetString(0),
                    DisplayName: reader.GetString(1),
                    PairedAtUtc: ParseUtc(reader.GetString(2)));
            }
        }

        transaction.Commit();
        return summary;
    }

    public bool RevokePc(string ownerUserId, Guid pcId)
    {
        string normalizedPcId = pcId.ToString("D");
        string nowIso = FormatUtc(DateTimeOffset.UtcNow);

        using SqliteConnection connection = OpenConnection();
        using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);

        using (SqliteCommand revokeCmd = connection.CreateCommand())
        {
            revokeCmd.Transaction = transaction;
            revokeCmd.CommandText = """
                UPDATE devices
                SET revoked_at_utc = @now
                WHERE device_type = 'pc'
                  AND pc_id = @pcId
                  AND owner_user_id = @ownerUserId
                  AND revoked_at_utc IS NULL;
                """;
            revokeCmd.Parameters.AddWithValue("@now", nowIso);
            revokeCmd.Parameters.AddWithValue("@pcId", normalizedPcId);
            revokeCmd.Parameters.AddWithValue("@ownerUserId", ownerUserId);

            if (revokeCmd.ExecuteNonQuery() != 1)
            {
                return false;
            }
        }

        using (SqliteCommand failCommandsCmd = connection.CreateCommand())
        {
            failCommandsCmd.Transaction = transaction;
            failCommandsCmd.CommandText = """
                UPDATE commands
                SET status = 'failed',
                    completed_at_utc = @now,
                    result_message = COALESCE(result_message, 'PC credential revoked.'),
                    updated_at_utc = @now
                WHERE owner_user_id = @ownerUserId
                  AND target_pc_id = @pcId
                  AND status IN ('received', 'acknowledged');
                """;
            failCommandsCmd.Parameters.AddWithValue("@now", nowIso);
            failCommandsCmd.Parameters.AddWithValue("@ownerUserId", ownerUserId);
            failCommandsCmd.Parameters.AddWithValue("@pcId", normalizedPcId);
            failCommandsCmd.ExecuteNonQuery();
        }

        using (SqliteCommand deleteSnapshotCmd = connection.CreateCommand())
        {
            deleteSnapshotCmd.Transaction = transaction;
            deleteSnapshotCmd.CommandText = """
                DELETE FROM pc_snapshots
                WHERE pc_id = @pcId;

                DELETE FROM pc_heartbeats
                WHERE pc_id = @pcId;
                """;
            deleteSnapshotCmd.Parameters.AddWithValue("@pcId", normalizedPcId);
            deleteSnapshotCmd.ExecuteNonQuery();
        }

        transaction.Commit();
        return true;
    }

    public SubmitCommandOutcome SubmitCommand(
        string ownerUserId,
        string senderDeviceId,
        string commandId,
        Guid pcId,
        string sessionId,
        string text,
        string? action = null,
        string? provider = null,
        string? workspaceId = null)
    {
        string normalizedPcId = pcId.ToString("D");
        DateTimeOffset now = DateTimeOffset.UtcNow;
        string nowIso = FormatUtc(now);

        using SqliteConnection connection = OpenConnection();
        using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);

        using (SqliteCommand lookupCmd = connection.CreateCommand())
        {
            lookupCmd.Transaction = transaction;
            lookupCmd.CommandText = $"""
                SELECT {CommandSelectColumns}
                FROM commands
                WHERE owner_user_id = @ownerUserId AND command_id = @commandId
                LIMIT 1;
                """;
            lookupCmd.Parameters.AddWithValue("@ownerUserId", ownerUserId);
            lookupCmd.Parameters.AddWithValue("@commandId", commandId);

            using SqliteDataReader reader = lookupCmd.ExecuteReader();
            if (reader.Read())
            {
                CommandDto existing = ReadCommand(reader);

                bool payloadMatches =
                    string.Equals(existing.PcId, normalizedPcId, StringComparison.Ordinal) &&
                    string.Equals(existing.SessionId, sessionId, StringComparison.Ordinal) &&
                    string.Equals(existing.Text, text, StringComparison.Ordinal) &&
                    string.Equals(existing.Action, action, StringComparison.Ordinal) &&
                    string.Equals(existing.Provider, provider, StringComparison.Ordinal) &&
                    string.Equals(existing.WorkspaceId, workspaceId, StringComparison.Ordinal);

                return payloadMatches
                    ? new SubmitCommandOutcome(SubmitCommandStatus.IdempotentReplay, existing)
                    : new SubmitCommandOutcome(SubmitCommandStatus.Conflict);
            }
        }

        using (SqliteCommand checkTargetCmd = connection.CreateCommand())
        {
            checkTargetCmd.Transaction = transaction;
            checkTargetCmd.CommandText = """
                SELECT 1
                FROM devices
                WHERE device_type = 'pc'
                  AND pc_id = @pcId
                  AND owner_user_id = @ownerUserId
                  AND revoked_at_utc IS NULL
                LIMIT 1;
                """;
            checkTargetCmd.Parameters.AddWithValue("@pcId", normalizedPcId);
            checkTargetCmd.Parameters.AddWithValue("@ownerUserId", ownerUserId);

            if (checkTargetCmd.ExecuteScalar() is null)
            {
                return new SubmitCommandOutcome(SubmitCommandStatus.TargetPcNotFound);
            }
        }

        using (SqliteCommand insertCmd = connection.CreateCommand())
        {
            insertCmd.Transaction = transaction;
            insertCmd.CommandText = """
                INSERT INTO commands (
                    owner_user_id, command_id, sender_device_id, target_pc_id, session_id, text,
                    action, provider, workspace_id,
                    status, created_at_utc, updated_at_utc,
                    acknowledged_at_utc, acknowledged_by_pc_id, ack_message,
                    completed_at_utc, completed_by_pc_id, result_message
                ) VALUES (
                    @ownerUserId, @commandId, @senderDeviceId, @targetPcId, @sessionId, @text,
                    @action, @provider, @workspaceId,
                    'received', @now, @now,
                    NULL, NULL, NULL,
                    NULL, NULL, NULL
                );
                """;
            insertCmd.Parameters.AddWithValue("@ownerUserId", ownerUserId);
            insertCmd.Parameters.AddWithValue("@commandId", commandId);
            insertCmd.Parameters.AddWithValue("@senderDeviceId", senderDeviceId);
            insertCmd.Parameters.AddWithValue("@targetPcId", normalizedPcId);
            insertCmd.Parameters.AddWithValue("@sessionId", sessionId);
            insertCmd.Parameters.AddWithValue("@text", text);
            insertCmd.Parameters.AddWithValue("@action", (object?)action ?? DBNull.Value);
            insertCmd.Parameters.AddWithValue("@provider", (object?)provider ?? DBNull.Value);
            insertCmd.Parameters.AddWithValue("@workspaceId", (object?)workspaceId ?? DBNull.Value);
            insertCmd.Parameters.AddWithValue("@now", nowIso);
            insertCmd.ExecuteNonQuery();
        }

        transaction.Commit();

        var created = new CommandDto(
            CommandId: commandId,
            PcId: normalizedPcId,
            SessionId: sessionId,
            Text: text,
            Status: "received",
            CreatedAtUtc: now,
            AcknowledgedAtUtc: null,
            AckMessage: null,
            Action: action,
            Provider: provider,
            WorkspaceId: workspaceId,
            CompletedAtUtc: null,
            ResultMessage: null);

        return new SubmitCommandOutcome(SubmitCommandStatus.Created, created);
    }

    public CommandDto? GetCommandForUser(string ownerUserId, string commandId)
    {
        using SqliteConnection connection = OpenConnection();
        using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            SELECT {CommandSelectColumns}
            FROM commands
            WHERE owner_user_id = @ownerUserId AND command_id = @commandId
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("@ownerUserId", ownerUserId);
        cmd.Parameters.AddWithValue("@commandId", commandId);

        using SqliteDataReader reader = cmd.ExecuteReader();
        return reader.Read() ? ReadCommand(reader) : null;
    }

    public IReadOnlyList<CommandDto> ListPendingCommandsForPc(string authenticatedPcId, string? pcOwnerUserId)
    {
        using SqliteConnection connection = OpenConnection();
        using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            SELECT {CommandSelectColumns}
            FROM commands
            WHERE target_pc_id = @pcId
              AND owner_user_id IS @ownerUserId
              AND status = 'received'
            ORDER BY created_at_utc ASC, id ASC;
            """;
        cmd.Parameters.AddWithValue("@pcId", authenticatedPcId);
        cmd.Parameters.AddWithValue("@ownerUserId", (object?)pcOwnerUserId ?? DBNull.Value);

        var results = new List<CommandDto>();
        using SqliteDataReader reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            results.Add(ReadCommand(reader));
        }

        return results;
    }

    public CommandDto? AcknowledgeCommand(
        string authenticatedPcId,
        string? pcOwnerUserId,
        string commandId,
        string? ackMessage,
        bool keepQueued = false)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        string nowIso = FormatUtc(now);
        string? normalizedMessage = string.IsNullOrWhiteSpace(ackMessage) ? null : ackMessage.Trim();

        using SqliteConnection connection = OpenConnection();
        using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);

        long rowId;
        CommandDto existing;
        using (SqliteCommand lookupCmd = connection.CreateCommand())
        {
            lookupCmd.Transaction = transaction;
            lookupCmd.CommandText = $"""
                SELECT {CommandSelectColumns}, id
                FROM commands
                WHERE command_id = @commandId
                  AND target_pc_id = @pcId
                  AND owner_user_id IS @ownerUserId
                LIMIT 1;
                """;
            lookupCmd.Parameters.AddWithValue("@commandId", commandId);
            lookupCmd.Parameters.AddWithValue("@pcId", authenticatedPcId);
            lookupCmd.Parameters.AddWithValue("@ownerUserId", (object?)pcOwnerUserId ?? DBNull.Value);

            using SqliteDataReader reader = lookupCmd.ExecuteReader();
            if (!reader.Read())
            {
                return null;
            }

            existing = ReadCommand(reader);
            rowId = reader.GetInt64(13);
        }

        // Preserve already-acknowledged or terminal states without downgrading.
        if (!string.Equals(existing.Status, "received", StringComparison.Ordinal))
        {
            return existing;
        }
        if (keepQueued && existing.AcknowledgedAtUtc is not null && existing.AckMessage == normalizedMessage)
        {
            return existing;
        }

        string nextStatus = keepQueued ? "received" : "acknowledged";
        using (SqliteCommand updateCmd = connection.CreateCommand())
        {
            updateCmd.Transaction = transaction;
            updateCmd.CommandText = """
                UPDATE commands
                SET status = @status,
                    acknowledged_at_utc = COALESCE(acknowledged_at_utc, @now),
                    acknowledged_by_pc_id = @pcId,
                    ack_message = @ackMessage,
                    updated_at_utc = @now
                WHERE id = @rowId
                  AND target_pc_id = @pcId
                  AND owner_user_id IS @ownerUserId
                  AND status = 'received';
                """;
            updateCmd.Parameters.AddWithValue("@now", nowIso);
            updateCmd.Parameters.AddWithValue("@pcId", authenticatedPcId);
            updateCmd.Parameters.AddWithValue("@ackMessage", (object?)normalizedMessage ?? DBNull.Value);
            updateCmd.Parameters.AddWithValue("@status", nextStatus);
            updateCmd.Parameters.AddWithValue("@rowId", rowId);
            updateCmd.Parameters.AddWithValue("@ownerUserId", (object?)pcOwnerUserId ?? DBNull.Value);
            updateCmd.ExecuteNonQuery();
        }

        transaction.Commit();

        return existing with
        {
            Status = nextStatus,
            AcknowledgedAtUtc = existing.AcknowledgedAtUtc ?? now,
            AckMessage = normalizedMessage
        };
    }

    public SubmitCommandResultOutcome SubmitCommandResult(
        string authenticatedPcId,
        string? pcOwnerUserId,
        string commandId,
        string terminalStatus,
        string? resultMessage)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        string nowIso = FormatUtc(now);
        string? normalizedMessage = string.IsNullOrWhiteSpace(resultMessage) ? null : resultMessage.Trim();

        using SqliteConnection connection = OpenConnection();
        using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);

        long rowId;
        CommandDto existing;
        using (SqliteCommand lookupCmd = connection.CreateCommand())
        {
            lookupCmd.Transaction = transaction;
            lookupCmd.CommandText = $"""
                SELECT {CommandSelectColumns}, id
                FROM commands
                WHERE command_id = @commandId
                  AND target_pc_id = @pcId
                  AND owner_user_id IS @ownerUserId
                LIMIT 1;
                """;
            lookupCmd.Parameters.AddWithValue("@commandId", commandId);
            lookupCmd.Parameters.AddWithValue("@pcId", authenticatedPcId);
            lookupCmd.Parameters.AddWithValue("@ownerUserId", (object?)pcOwnerUserId ?? DBNull.Value);

            using SqliteDataReader reader = lookupCmd.ExecuteReader();
            if (!reader.Read())
            {
                return new SubmitCommandResultOutcome(SubmitCommandResultStatus.NotFound);
            }

            existing = ReadCommand(reader);
            rowId = reader.GetInt64(13);
        }

        if (string.Equals(existing.Status, "received", StringComparison.Ordinal))
        {
            return new SubmitCommandResultOutcome(SubmitCommandResultStatus.NotAcknowledged, existing);
        }

        if (existing.Status is "completed" or "failed")
        {
            return string.Equals(existing.Status, terminalStatus, StringComparison.Ordinal)
                ? new SubmitCommandResultOutcome(SubmitCommandResultStatus.IdempotentReplay, existing)
                : new SubmitCommandResultOutcome(SubmitCommandResultStatus.Conflict, existing);
        }

        using (SqliteCommand updateCmd = connection.CreateCommand())
        {
            updateCmd.Transaction = transaction;
            updateCmd.CommandText = """
                UPDATE commands
                SET status = @status,
                    completed_at_utc = @now,
                    completed_by_pc_id = @pcId,
                    result_message = @resultMessage,
                    updated_at_utc = @now
                WHERE id = @rowId
                  AND target_pc_id = @pcId
                  AND owner_user_id IS @ownerUserId
                  AND status = 'acknowledged';
                """;
            updateCmd.Parameters.AddWithValue("@status", terminalStatus);
            updateCmd.Parameters.AddWithValue("@now", nowIso);
            updateCmd.Parameters.AddWithValue("@pcId", authenticatedPcId);
            updateCmd.Parameters.AddWithValue("@resultMessage", (object?)normalizedMessage ?? DBNull.Value);
            updateCmd.Parameters.AddWithValue("@rowId", rowId);
            updateCmd.Parameters.AddWithValue("@ownerUserId", (object?)pcOwnerUserId ?? DBNull.Value);

            if (updateCmd.ExecuteNonQuery() != 1)
            {
                return new SubmitCommandResultOutcome(SubmitCommandResultStatus.Conflict, existing);
            }
        }

        transaction.Commit();

        CommandDto updated = existing with
        {
            Status = terminalStatus,
            CompletedAtUtc = now,
            ResultMessage = normalizedMessage
        };

        return new SubmitCommandResultOutcome(SubmitCommandResultStatus.Updated, updated);
    }

    public PcSnapshotResponse? UpsertPcSnapshot(
        string authenticatedPcId,
        IReadOnlyList<SnapshotWorkspaceDto> workspaces,
        IReadOnlyList<SnapshotSessionDto> sessions)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        string nowIso = FormatUtc(now);
        string workspacesJson = JsonSerializer.Serialize(workspaces, SnapshotJsonOptions);
        string sessionsJson = JsonSerializer.Serialize(sessions, SnapshotJsonOptions);

        using SqliteConnection connection = OpenConnection();
        using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);

        using (SqliteCommand checkPcCmd = connection.CreateCommand())
        {
            checkPcCmd.Transaction = transaction;
            checkPcCmd.CommandText = """
                SELECT 1
                FROM devices
                WHERE device_type = 'pc' AND pc_id = @pcId AND revoked_at_utc IS NULL
                LIMIT 1;
                """;
            checkPcCmd.Parameters.AddWithValue("@pcId", authenticatedPcId);

            if (checkPcCmd.ExecuteScalar() is null)
            {
                return null;
            }
        }

        using (SqliteCommand upsertCmd = connection.CreateCommand())
        {
            upsertCmd.Transaction = transaction;
            upsertCmd.CommandText = """
                INSERT INTO pc_snapshots (
                    pc_id, last_seen_at_utc, workspaces_json, sessions_json, updated_at_utc
                ) VALUES (
                    @pcId, @now, @workspacesJson, @sessionsJson, @now
                )
                ON CONFLICT(pc_id) DO UPDATE SET
                    last_seen_at_utc = excluded.last_seen_at_utc,
                    workspaces_json = excluded.workspaces_json,
                    sessions_json = excluded.sessions_json,
                    updated_at_utc = excluded.updated_at_utc;
                """;
            upsertCmd.Parameters.AddWithValue("@pcId", authenticatedPcId);
            upsertCmd.Parameters.AddWithValue("@now", nowIso);
            upsertCmd.Parameters.AddWithValue("@workspacesJson", workspacesJson);
            upsertCmd.Parameters.AddWithValue("@sessionsJson", sessionsJson);
            upsertCmd.ExecuteNonQuery();
        }

        transaction.Commit();
        return new PcSnapshotResponse(authenticatedPcId, now, workspaces, sessions);
    }

    public bool TouchPcHeartbeat(string pcId, string token)
    {
        using SqliteConnection connection = OpenConnection();
        using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO pc_heartbeats (pc_id, last_seen_at_utc)
            SELECT d.pc_id, @now
            FROM devices d
            INNER JOIN pc_snapshots s ON s.pc_id = d.pc_id
            WHERE d.pc_id = @pcId
              AND d.device_type = 'pc'
              AND d.revoked_at_utc IS NULL
              AND d.token_hash = @tokenHash
            ON CONFLICT(pc_id) DO UPDATE SET last_seen_at_utc =
                MAX(pc_heartbeats.last_seen_at_utc, excluded.last_seen_at_utc);
            """;
        cmd.Parameters.AddWithValue("@pcId", pcId);
        cmd.Parameters.AddWithValue("@tokenHash", TokenService.ComputeSha256Hex(token));
        cmd.Parameters.AddWithValue("@now", FormatUtc(DateTimeOffset.UtcNow));
        return cmd.ExecuteNonQuery() == 1;
    }

    public PcSnapshotResponse? GetPcSnapshot(string ownerUserId, Guid pcId)
    {
        string normalizedPcId = pcId.ToString("D");
        using SqliteConnection connection = OpenConnection();
        using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT CASE WHEN h.last_seen_at_utc > s.last_seen_at_utc
                        THEN h.last_seen_at_utc ELSE s.last_seen_at_utc END,
                   s.workspaces_json, s.sessions_json
            FROM devices d
            LEFT JOIN pc_snapshots s ON s.pc_id = d.pc_id
            LEFT JOIN pc_heartbeats h ON h.pc_id = d.pc_id
            WHERE d.pc_id = @pcId AND d.device_type = 'pc'
              AND d.owner_user_id = @ownerUserId AND d.revoked_at_utc IS NULL;
            """;
        cmd.Parameters.AddWithValue("@pcId", normalizedPcId);
        cmd.Parameters.AddWithValue("@ownerUserId", ownerUserId);
        using SqliteDataReader reader = cmd.ExecuteReader();
        if (!reader.Read()) return null;
        return ReadSnapshot(normalizedPcId,
            reader.IsDBNull(0) ? null : ParseUtc(reader.GetString(0)),
            reader.IsDBNull(1) ? null : reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2));
    }

    private static PcSnapshotResponse ReadSnapshot(string pcId, DateTimeOffset? lastSeen, string? workspacesJson,
        string? sessionsJson)
    {
        IReadOnlyList<SnapshotWorkspaceDto> workspaces = DeserializeSnapshotList<SnapshotWorkspaceDto>(workspacesJson);
        IReadOnlyList<SnapshotSessionDto> sessions = DeserializeSnapshotList<SnapshotSessionDto>(sessionsJson);
        return new PcSnapshotResponse(pcId, lastSeen, workspaces, sessions);
    }

    private static IReadOnlyList<T> DeserializeSnapshotList<T>(string? value) =>
        value is null ? [] : JsonSerializer.Deserialize<T[]>(value, SnapshotJsonOptions) ?? [];

    public RegisterMediaOutcome RegisterPcMedia(
        string authenticatedPcId,
        Guid mediaId,
        string sessionId,
        string fileName,
        string contentType,
        long sizeBytes)
    {
        string normalizedMediaId = mediaId.ToString("D");
        string nowIso = FormatUtc(DateTimeOffset.UtcNow);

        using SqliteConnection connection = OpenConnection();
        using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);

        using (SqliteCommand checkPcCmd = connection.CreateCommand())
        {
            checkPcCmd.Transaction = transaction;
            checkPcCmd.CommandText = """
                SELECT 1
                FROM devices
                WHERE device_type = 'pc'
                  AND pc_id = @pcId
                  AND revoked_at_utc IS NULL
                LIMIT 1;
                """;
            checkPcCmd.Parameters.AddWithValue("@pcId", authenticatedPcId);

            if (checkPcCmd.ExecuteScalar() is null)
            {
                return new RegisterMediaOutcome(RegisterMediaStatus.PcNotActive);
            }
        }

        using (SqliteCommand lookupCmd = connection.CreateCommand())
        {
            lookupCmd.Transaction = transaction;
            lookupCmd.CommandText = """
                SELECT session_id, file_name, content_type, size_bytes
                FROM pc_media
                WHERE pc_id = @pcId AND media_id = @mediaId
                LIMIT 1;
                """;
            lookupCmd.Parameters.AddWithValue("@pcId", authenticatedPcId);
            lookupCmd.Parameters.AddWithValue("@mediaId", normalizedMediaId);

            using SqliteDataReader reader = lookupCmd.ExecuteReader();
            if (reader.Read())
            {
                string existingSessionId = reader.GetString(0);
                string existingFileName = reader.GetString(1);
                string existingContentType = reader.GetString(2);
                long existingSizeBytes = reader.GetInt64(3);

                var existingDto = new MediaItemDto(
                    MediaId: normalizedMediaId,
                    FileName: existingFileName,
                    ContentType: existingContentType,
                    SizeBytes: existingSizeBytes);

                bool matches =
                    string.Equals(existingSessionId, sessionId, StringComparison.Ordinal) &&
                    string.Equals(existingFileName, fileName, StringComparison.Ordinal) &&
                    string.Equals(existingContentType, contentType, StringComparison.OrdinalIgnoreCase) &&
                    existingSizeBytes == sizeBytes;

                return matches
                    ? new RegisterMediaOutcome(RegisterMediaStatus.IdempotentReplay, existingDto)
                    : new RegisterMediaOutcome(RegisterMediaStatus.Conflict, existingDto);
            }
        }

        using (SqliteCommand insertCmd = connection.CreateCommand())
        {
            insertCmd.Transaction = transaction;
            insertCmd.CommandText = """
                INSERT INTO pc_media (
                    pc_id, media_id, session_id, file_name, content_type, size_bytes, created_at_utc
                ) VALUES (
                    @pcId, @mediaId, @sessionId, @fileName, @contentType, @sizeBytes, @createdAt
                );
                """;
            insertCmd.Parameters.AddWithValue("@pcId", authenticatedPcId);
            insertCmd.Parameters.AddWithValue("@mediaId", normalizedMediaId);
            insertCmd.Parameters.AddWithValue("@sessionId", sessionId);
            insertCmd.Parameters.AddWithValue("@fileName", fileName);
            insertCmd.Parameters.AddWithValue("@contentType", contentType);
            insertCmd.Parameters.AddWithValue("@sizeBytes", sizeBytes);
            insertCmd.Parameters.AddWithValue("@createdAt", nowIso);
            insertCmd.ExecuteNonQuery();
        }

        transaction.Commit();

        var created = new MediaItemDto(
            MediaId: normalizedMediaId,
            FileName: fileName,
            ContentType: contentType,
            SizeBytes: sizeBytes);

        return new RegisterMediaOutcome(RegisterMediaStatus.Created, created);
    }

    public IReadOnlyList<MediaItemDto>? ListSessionMedia(string ownerUserId, Guid pcId, string sessionId)
    {
        string normalizedPcId = pcId.ToString("D");

        using SqliteConnection connection = OpenConnection();

        using (SqliteCommand checkPcCmd = connection.CreateCommand())
        {
            checkPcCmd.CommandText = """
                SELECT 1
                FROM devices
                WHERE device_type = 'pc'
                  AND pc_id = @pcId
                  AND owner_user_id = @ownerUserId
                  AND revoked_at_utc IS NULL
                LIMIT 1;
                """;
            checkPcCmd.Parameters.AddWithValue("@pcId", normalizedPcId);
            checkPcCmd.Parameters.AddWithValue("@ownerUserId", ownerUserId);

            if (checkPcCmd.ExecuteScalar() is null)
            {
                return null;
            }
        }

        using SqliteCommand queryCmd = connection.CreateCommand();
        queryCmd.CommandText = """
            SELECT media_id, file_name, content_type, size_bytes
            FROM pc_media
            WHERE pc_id = @pcId AND session_id = @sessionId
            ORDER BY created_at_utc ASC, media_id ASC;
            """;
        queryCmd.Parameters.AddWithValue("@pcId", normalizedPcId);
        queryCmd.Parameters.AddWithValue("@sessionId", sessionId);

        var items = new List<MediaItemDto>();
        using SqliteDataReader reader = queryCmd.ExecuteReader();
        while (reader.Read())
        {
            items.Add(new MediaItemDto(
                MediaId: reader.GetString(0),
                FileName: reader.GetString(1),
                ContentType: reader.GetString(2),
                SizeBytes: reader.GetInt64(3)));
        }

        return items;
    }

    public GetPcMediaOutcome GetPcMediaForUser(string ownerUserId, Guid pcId, Guid mediaId)
    {
        string normalizedPcId = pcId.ToString("D");
        string normalizedMediaId = mediaId.ToString("D");

        using SqliteConnection connection = OpenConnection();

        using (SqliteCommand checkPcCmd = connection.CreateCommand())
        {
            checkPcCmd.CommandText = """
                SELECT 1
                FROM devices
                WHERE device_type = 'pc'
                  AND pc_id = @pcId
                  AND owner_user_id = @ownerUserId
                  AND revoked_at_utc IS NULL
                LIMIT 1;
                """;
            checkPcCmd.Parameters.AddWithValue("@pcId", normalizedPcId);
            checkPcCmd.Parameters.AddWithValue("@ownerUserId", ownerUserId);

            if (checkPcCmd.ExecuteScalar() is null)
            {
                return new GetPcMediaOutcome(GetPcMediaStatus.PcNotFound);
            }
        }

        using SqliteCommand queryCmd = connection.CreateCommand();
        queryCmd.CommandText = """
            SELECT media_id, file_name, content_type, size_bytes
            FROM pc_media
            WHERE pc_id = @pcId AND media_id = @mediaId
            LIMIT 1;
            """;
        queryCmd.Parameters.AddWithValue("@pcId", normalizedPcId);
        queryCmd.Parameters.AddWithValue("@mediaId", normalizedMediaId);

        using SqliteDataReader reader = queryCmd.ExecuteReader();
        if (!reader.Read())
        {
            return new GetPcMediaOutcome(GetPcMediaStatus.MediaNotFound);
        }

        var item = new MediaItemDto(
            MediaId: reader.GetString(0),
            FileName: reader.GetString(1),
            ContentType: reader.GetString(2),
            SizeBytes: reader.GetInt64(3));

        return new GetPcMediaOutcome(GetPcMediaStatus.Found, item);
    }

    public bool HasActivePcForUser(string ownerUserId, Guid pcId)
    {
        string normalizedPcId = pcId.ToString("D");
        using SqliteConnection connection = OpenConnection();
        using SqliteCommand checkPcCmd = connection.CreateCommand();
        checkPcCmd.CommandText = """
            SELECT 1
            FROM devices
            WHERE device_type = 'pc'
              AND pc_id = @pcId
              AND owner_user_id = @ownerUserId
              AND revoked_at_utc IS NULL
            LIMIT 1;
            """;
        checkPcCmd.Parameters.AddWithValue("@pcId", normalizedPcId);
        checkPcCmd.Parameters.AddWithValue("@ownerUserId", ownerUserId);
        return checkPcCmd.ExecuteScalar() is not null;
    }

    public IReadOnlyList<(Guid PcId, Guid MediaId, long SizeBytes)> ListOldestMediaForEviction(
        DateTimeOffset olderThanUtc,
        int limit = 64)
    {
        string cutoffIso = FormatUtc(olderThanUtc);
        using SqliteConnection connection = OpenConnection();
        using SqliteCommand queryCmd = connection.CreateCommand();
        queryCmd.CommandText = """
            SELECT pc_id, media_id, size_bytes
            FROM pc_media
            WHERE created_at_utc <= @cutoff
            ORDER BY created_at_utc ASC, media_id ASC
            LIMIT @limit;
            """;
        queryCmd.Parameters.AddWithValue("@cutoff", cutoffIso);
        queryCmd.Parameters.AddWithValue("@limit", Math.Clamp(limit, 1, 256));

        var results = new List<(Guid, Guid, long)>();
        using SqliteDataReader reader = queryCmd.ExecuteReader();
        while (reader.Read())
        {
            if (Guid.TryParse(reader.GetString(0), out Guid pcId) &&
                Guid.TryParse(reader.GetString(1), out Guid mediaId))
            {
                results.Add((pcId, mediaId, reader.GetInt64(2)));
            }
        }
        return results;
    }

    public bool DeletePcMediaRow(Guid pcId, Guid mediaId)
    {
        using SqliteConnection connection = OpenConnection();
        using SqliteCommand deleteCmd = connection.CreateCommand();
        deleteCmd.CommandText = """
            DELETE FROM pc_media
            WHERE pc_id = @pcId AND media_id = @mediaId;
            """;
        deleteCmd.Parameters.AddWithValue("@pcId", pcId.ToString("D"));
        deleteCmd.Parameters.AddWithValue("@mediaId", mediaId.ToString("D"));
        return deleteCmd.ExecuteNonQuery() > 0;
    }

    private static void MigrateSchemaIfNeeded(SqliteConnection connection)
    {
        HashSet<string> deviceColumns = GetTableColumns(connection, "devices");
        HashSet<string> inviteColumns = GetTableColumns(connection, "pc_invites");
        HashSet<string> commandColumns = GetTableColumns(connection, "commands");

        string? commandsTableSql = GetTableCreateSql(connection, "commands");

        bool needsDeviceOwnerColumn = !deviceColumns.Contains("owner_user_id");
        bool needsInviteOwnerColumn = !inviteColumns.Contains("owner_user_id");

        bool hasAllV2CommandColumns =
            commandColumns.Contains("action") &&
            commandColumns.Contains("provider") &&
            commandColumns.Contains("workspace_id") &&
            commandColumns.Contains("completed_at_utc") &&
            commandColumns.Contains("completed_by_pc_id") &&
            commandColumns.Contains("result_message");

        bool allowsTerminalStatuses =
            commandsTableSql is not null &&
            commandsTableSql.Contains("'completed'", StringComparison.OrdinalIgnoreCase) &&
            commandsTableSql.Contains("'failed'", StringComparison.OrdinalIgnoreCase);

        bool hasV3CommandSchema =
            commandColumns.Contains("id") &&
            commandColumns.Contains("owner_user_id") &&
            hasAllV2CommandColumns &&
            allowsTerminalStatuses;

        if (needsDeviceOwnerColumn || needsInviteOwnerColumn || !hasV3CommandSchema)
        {
            using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);

            if (needsDeviceOwnerColumn)
            {
                using SqliteCommand alterDevicesCmd = connection.CreateCommand();
                alterDevicesCmd.Transaction = transaction;
                alterDevicesCmd.CommandText = "ALTER TABLE devices ADD COLUMN owner_user_id TEXT NULL REFERENCES users(user_id);";
                alterDevicesCmd.ExecuteNonQuery();
            }

            if (needsInviteOwnerColumn)
            {
                using SqliteCommand alterInvitesCmd = connection.CreateCommand();
                alterInvitesCmd.Transaction = transaction;
                alterInvitesCmd.CommandText = "ALTER TABLE pc_invites ADD COLUMN owner_user_id TEXT NULL REFERENCES users(user_id);";
                alterInvitesCmd.ExecuteNonQuery();
            }

            if (!hasV3CommandSchema)
            {
                string ownerExpr = commandColumns.Contains("owner_user_id") ? "owner_user_id" : "NULL";
                string actionExpr = commandColumns.Contains("action") ? "action" : "NULL";
                string providerExpr = commandColumns.Contains("provider") ? "provider" : "NULL";
                string workspaceExpr = commandColumns.Contains("workspace_id") ? "workspace_id" : "NULL";
                string completedAtExpr = commandColumns.Contains("completed_at_utc") ? "completed_at_utc" : "NULL";
                string completedByExpr = commandColumns.Contains("completed_by_pc_id") ? "completed_by_pc_id" : "NULL";
                string resultMessageExpr = commandColumns.Contains("result_message") ? "result_message" : "NULL";

                using SqliteCommand migrateCommandsCmd = connection.CreateCommand();
                migrateCommandsCmd.Transaction = transaction;
                migrateCommandsCmd.CommandText = $"""
                    DROP TABLE IF EXISTS commands_v3;

                    CREATE TABLE commands_v3 (
                        id INTEGER PRIMARY KEY AUTOINCREMENT,
                        owner_user_id TEXT NULL,
                        command_id TEXT NOT NULL,
                        sender_device_id TEXT NOT NULL,
                        target_pc_id TEXT NOT NULL,
                        session_id TEXT NOT NULL,
                        text TEXT NOT NULL,
                        action TEXT NULL,
                        provider TEXT NULL,
                        workspace_id TEXT NULL,
                        status TEXT NOT NULL CHECK (status IN ('received', 'acknowledged', 'completed', 'failed')),
                        created_at_utc TEXT NOT NULL,
                        updated_at_utc TEXT NOT NULL,
                        acknowledged_at_utc TEXT NULL,
                        acknowledged_by_pc_id TEXT NULL,
                        ack_message TEXT NULL,
                        completed_at_utc TEXT NULL,
                        completed_by_pc_id TEXT NULL,
                        result_message TEXT NULL,
                        FOREIGN KEY (owner_user_id) REFERENCES users(user_id),
                        FOREIGN KEY (sender_device_id) REFERENCES devices(device_id),
                        FOREIGN KEY (target_pc_id) REFERENCES devices(pc_id)
                    );

                    INSERT INTO commands_v3 (
                        owner_user_id, command_id, sender_device_id, target_pc_id, session_id, text,
                        action, provider, workspace_id,
                        status, created_at_utc, updated_at_utc,
                        acknowledged_at_utc, acknowledged_by_pc_id, ack_message,
                        completed_at_utc, completed_by_pc_id, result_message
                    )
                    SELECT
                        {ownerExpr}, command_id, sender_device_id, target_pc_id, session_id, text,
                        {actionExpr}, {providerExpr}, {workspaceExpr},
                        status, created_at_utc, updated_at_utc,
                        acknowledged_at_utc, acknowledged_by_pc_id, ack_message,
                        {completedAtExpr}, {completedByExpr}, {resultMessageExpr}
                    FROM commands;

                    DROP TABLE commands;
                    ALTER TABLE commands_v3 RENAME TO commands;
                    """;
                migrateCommandsCmd.ExecuteNonQuery();
            }

            transaction.Commit();
        }

        using (SqliteCommand indexCmd = connection.CreateCommand())
        {
            indexCmd.CommandText = """
                CREATE INDEX IF NOT EXISTS idx_devices_token_hash
                    ON devices(token_hash);

                CREATE INDEX IF NOT EXISTS idx_devices_owner_type
                    ON devices(owner_user_id, device_type, revoked_at_utc);

                CREATE INDEX IF NOT EXISTS idx_pc_invites_owner
                    ON pc_invites(owner_user_id);

                CREATE UNIQUE INDEX IF NOT EXISTS idx_commands_owner_command_id
                    ON commands(owner_user_id, command_id)
                    WHERE owner_user_id IS NOT NULL;

                CREATE UNIQUE INDEX IF NOT EXISTS idx_commands_legacy_command_id
                    ON commands(command_id)
                    WHERE owner_user_id IS NULL;

                CREATE INDEX IF NOT EXISTS idx_commands_target_status
                    ON commands(target_pc_id, status, created_at_utc);

                CREATE INDEX IF NOT EXISTS idx_commands_owner_target
                    ON commands(owner_user_id, target_pc_id, status);

                CREATE INDEX IF NOT EXISTS idx_pc_media_pc_session
                    ON pc_media(pc_id, session_id, created_at_utc, media_id);
                """;
            indexCmd.ExecuteNonQuery();
        }

        using (SqliteCommand readVersionCmd = connection.CreateCommand())
        {
            readVersionCmd.CommandText = "PRAGMA user_version;";
            long userVersion = (long)(readVersionCmd.ExecuteScalar() ?? 0L);
            if (userVersion < CurrentSchemaVersion)
            {
                using SqliteCommand setVersionCmd = connection.CreateCommand();
                setVersionCmd.CommandText = $"PRAGMA user_version = {CurrentSchemaVersion};";
                setVersionCmd.ExecuteNonQuery();
            }
        }
    }

    private static HashSet<string> GetTableColumns(SqliteConnection connection, string tableName)
    {
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using SqliteCommand pragmaCmd = connection.CreateCommand();
        pragmaCmd.CommandText = $"PRAGMA table_info({tableName});";
        using SqliteDataReader reader = pragmaCmd.ExecuteReader();
        while (reader.Read())
        {
            columns.Add(reader.GetString(1));
        }

        return columns;
    }

    private static string? GetTableCreateSql(SqliteConnection connection, string tableName)
    {
        using SqliteCommand sqlCmd = connection.CreateCommand();
        sqlCmd.CommandText = """
            SELECT sql
            FROM sqlite_master
            WHERE type = 'table' AND name = @tableName
            LIMIT 1;
            """;
        sqlCmd.Parameters.AddWithValue("@tableName", tableName);
        return sqlCmd.ExecuteScalar() as string;
    }

    private SqliteConnection OpenConnection()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();

        using SqliteCommand pragmaCmd = connection.CreateCommand();
        pragmaCmd.CommandText = "PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 5000;";
        pragmaCmd.ExecuteNonQuery();

        return connection;
    }

    private static string NormalizeDeviceName(string? deviceName)
    {
        if (string.IsNullOrWhiteSpace(deviceName))
        {
            return "Phone";
        }

        string trimmed = deviceName.Trim();
        return trimmed.Length > 128 ? trimmed[..128] : trimmed;
    }

    private static CommandDto ReadCommand(SqliteDataReader reader)
    {
        return new CommandDto(
            CommandId: reader.GetString(0),
            PcId: reader.GetString(1),
            SessionId: reader.GetString(2),
            Text: reader.GetString(3),
            Status: reader.GetString(4),
            CreatedAtUtc: ParseUtc(reader.GetString(5)),
            AcknowledgedAtUtc: reader.IsDBNull(6) ? null : ParseUtc(reader.GetString(6)),
            AckMessage: reader.IsDBNull(7) ? null : reader.GetString(7),
            Action: reader.IsDBNull(8) ? null : reader.GetString(8),
            Provider: reader.IsDBNull(9) ? null : reader.GetString(9),
            WorkspaceId: reader.IsDBNull(10) ? null : reader.GetString(10),
            CompletedAtUtc: reader.IsDBNull(11) ? null : ParseUtc(reader.GetString(11)),
            ResultMessage: reader.IsDBNull(12) ? null : reader.GetString(12));
    }

    private static string FormatUtc(DateTimeOffset value) =>
        value.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);

    private static DateTimeOffset ParseUtc(string value) =>
        DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
}
