using System.Globalization;
using System.Text.Json;
using Arc.Protocol;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Net.Http.Headers;
using Server.Auth;
using Server.Configuration;
using Server.Data;
using Server.Models;
using Server.Security;

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);

ServerOptions serverOptions = builder.Configuration
    .GetSection(ServerOptions.SectionName)
    .Get<ServerOptions>() ?? new ServerOptions();

string? configuredUrls = builder.Configuration["urls"]
    ?? Environment.GetEnvironmentVariable("ASPNETCORE_URLS");

if (string.IsNullOrWhiteSpace(configuredUrls))
{
    string listenUrl = string.IsNullOrWhiteSpace(serverOptions.ListenUrl)
        ? "http://127.0.0.1:5080"
        : serverOptions.ListenUrl;
    builder.WebHost.UseUrls(listenUrl);
}

builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
    options.SerializerOptions.PropertyNameCaseInsensitive = true;
});

var store = new SqliteStore(serverOptions.DatabasePath);
store.Initialize();

var mediaStore = new MediaStore(store.DatabaseFullPath, serverOptions.MaxStoredMediaBytes);

var loginRateLimiter = new LoginRateLimiter(
    windowSeconds: serverOptions.LoginRateLimitWindowSeconds,
    maxFailuresPerAccount: serverOptions.LoginMaxFailedAttemptsPerAccount,
    maxFailuresPerIp: serverOptions.LoginMaxFailedAttemptsPerIp);

builder.Services.AddSingleton(serverOptions);
builder.Services.AddSingleton(store);
builder.Services.AddSingleton(mediaStore);
builder.Services.AddSingleton(loginRateLimiter);
builder.Services.AddSingleton<ConversationReads>();
builder.Services.AddSingleton<SpeechTranscriptions>();
builder.Services.AddSingleton<PcQueueSignals>();

WebApplication app = builder.Build();

app.Logger.LogInformation(
    "Agent Remote Control Server initialized. DatabasePath={DatabasePath}",
    store.DatabaseFullPath);

JsonSerializerOptions requestJsonOptions = new(JsonSerializerDefaults.Web);

// GET /healthz
app.MapGet("/healthz", () => Results.Ok(new HealthResponse("ok")));

// POST /v1/auth/register
app.MapPost("/v1/auth/register", async (HttpRequest request, SqliteStore db, ServerOptions options) =>
{
    (bool ok, RegisterRequest? body, IResult? parseError) =
        await ReadRequiredJsonAsync<RegisterRequest>(request, requestJsonOptions);
    if (!ok)
    {
        return parseError!;
    }

    if (!IsValidUsername(body!.Username))
    {
        return BadRequest(
            "invalid_username",
            "Field 'username' must be 3 to 32 visible ASCII characters without spaces.");
    }

    if (!IsValidPassword(body.Password))
    {
        return BadRequest(
            "invalid_password",
            "Field 'password' must be between 8 and 128 characters.");
    }

    if (body.DeviceName is not null && body.DeviceName.Trim().Length > 128)
    {
        return BadRequest("invalid_request", "Field 'deviceName' must be 128 characters or fewer.");
    }

    RegisterOutcome outcome = db.RegisterUser(
        username: body.Username!,
        password: body.Password!,
        deviceName: body.DeviceName,
        passwordIterations: options.PasswordHashIterations);

    return outcome.Status switch
    {
        RegisterStatus.Success => Results.Json(outcome.Response!, statusCode: StatusCodes.Status201Created),
        RegisterStatus.UsernameTaken => Results.Json(
            new ErrorResponse("username_taken", "Username is already registered."),
            statusCode: StatusCodes.Status409Conflict),
        _ => Results.StatusCode(StatusCodes.Status500InternalServerError)
    };
});

// POST /v1/auth/login
app.MapPost("/v1/auth/login", async (
    HttpRequest request,
    SqliteStore db,
    ServerOptions options,
    LoginRateLimiter rateLimiter) =>
{
    (bool ok, LoginRequest? body, IResult? parseError) =
        await ReadRequiredJsonAsync<LoginRequest>(request, requestJsonOptions);
    if (!ok)
    {
        return parseError!;
    }

    if (string.IsNullOrWhiteSpace(body!.Username) || string.IsNullOrEmpty(body.Password))
    {
        return BadRequest("invalid_request", "Fields 'username' and 'password' are required.");
    }

    if (body.DeviceName is not null && body.DeviceName.Trim().Length > 128)
    {
        return BadRequest("invalid_request", "Field 'deviceName' must be 128 characters or fewer.");
    }

    string clientIp = GetClientIp(request);
    string normalizedUsername = body.Username.Trim().ToLowerInvariant();

    if (!rateLimiter.IsAllowed(clientIp, normalizedUsername, out int retryAfterSeconds))
    {
        request.HttpContext.Response.Headers["Retry-After"] =
            retryAfterSeconds.ToString(CultureInfo.InvariantCulture);
        return Results.Json(
            new ErrorResponse("rate_limited", "Too many failed login attempts. Please try again later."),
            statusCode: StatusCodes.Status429TooManyRequests);
    }

    if (body.Password.Length > 128 || !IsValidUsername(body.Username.Trim()))
    {
        PasswordHasher.VerifyDummy(body.Password.Length > 128 ? body.Password[..128] : body.Password, options.PasswordHashIterations);
        rateLimiter.RecordFailure(clientIp, normalizedUsername);
        return InvalidCredentialsResult();
    }

    LoginOutcome outcome = db.LoginUser(
        username: body.Username,
        password: body.Password,
        deviceName: body.DeviceName,
        passwordIterations: options.PasswordHashIterations);

    if (outcome.Status == LoginStatus.Success)
    {
        rateLimiter.RecordSuccess(clientIp, normalizedUsername);
        return Results.Ok(outcome.Response!);
    }

    rateLimiter.RecordFailure(clientIp, normalizedUsername);
    return InvalidCredentialsResult();
});

// GET /v1/auth/me
app.MapGet("/v1/auth/me", (HttpRequest request, SqliteStore db) =>
{
    (AuthenticatedDevice? phone, IResult? authError) =
        BearerAuthHelper.Authenticate(request, db, DeviceRole.Phone);
    if (authError is not null)
    {
        return authError;
    }

    return Results.Ok(new AuthMeResponse(
        UserId: phone!.UserId!,
        Username: phone.Username ?? string.Empty,
        DeviceId: phone.DeviceId));
});

// POST /v1/auth/logout
app.MapPost("/v1/auth/logout", (HttpRequest request, SqliteStore db) =>
{
    (AuthenticatedDevice? phone, IResult? authError) =
        BearerAuthHelper.Authenticate(request, db, DeviceRole.Phone);
    if (authError is not null)
    {
        return authError;
    }

    db.RevokePhoneSession(phone!.UserId!, phone.DeviceId);
    return Results.NoContent();
});

// POST /v1/auth/adopt-legacy
app.MapPost("/v1/auth/adopt-legacy", async (HttpRequest request, SqliteStore db) =>
{
    (AuthenticatedDevice? phone, IResult? authError) =
        BearerAuthHelper.Authenticate(request, db, DeviceRole.Phone);
    if (authError is not null)
    {
        return authError;
    }

    (bool ok, AdoptLegacyRequest? body, IResult? parseError) =
        await ReadRequiredJsonAsync<AdoptLegacyRequest>(request, requestJsonOptions);
    if (!ok)
    {
        return parseError!;
    }

    if (string.IsNullOrWhiteSpace(body!.LegacyToken))
    {
        return BadRequest("invalid_request", "Field 'legacyToken' is required.");
    }

    AdoptLegacyOutcome outcome = db.AdoptLegacyData(phone!.UserId!, body.LegacyToken);
    return outcome.Status switch
    {
        AdoptLegacyStatus.Success => Results.NoContent(),
        _ => Results.Json(
            new ErrorResponse("invalid_legacy_token", "Legacy phone credential is invalid or already migrated."),
            statusCode: StatusCodes.Status401Unauthorized)
    };
});

// POST /v1/pair/claim (retired in favor of account registration/login and /v1/auth/adopt-legacy)
app.MapPost("/v1/pair/claim", () =>
    Results.Json(
        new ErrorResponse(
            "claim_retired",
            "Legacy global phone claim has been retired. Use /v1/auth/register, /v1/auth/login, and /v1/auth/adopt-legacy."),
        statusCode: StatusCodes.Status410Gone));

// POST /v1/pair/invites
app.MapPost("/v1/pair/invites", async (HttpRequest request, SqliteStore db, ServerOptions options) =>
{
    (AuthenticatedDevice? phone, IResult? authError) =
        BearerAuthHelper.Authenticate(request, db, DeviceRole.Phone);
    if (authError is not null)
    {
        return authError;
    }

    (bool ok, CreateInviteRequest? body, IResult? parseError) =
        await ReadOptionalJsonAsync<CreateInviteRequest>(request, requestJsonOptions);
    if (!ok)
    {
        return parseError!;
    }

    int ttlMinutes = body?.TtlMinutes ?? options.InviteTtlMinutes;
    if (ttlMinutes <= 0)
    {
        return BadRequest("invalid_request", "Field 'ttlMinutes' must be positive.");
    }

    CreateInviteResponse invite = db.CreatePcInvite(phone!.UserId!, phone.DeviceId, ttlMinutes);
    return Results.Json(invite, statusCode: StatusCodes.Status201Created);
});

// POST /v1/pair/pcs
app.MapPost("/v1/pair/pcs", async (HttpRequest request, SqliteStore db) =>
{
    (bool ok, PairPcRequest? body, IResult? parseError) =
        await ReadRequiredJsonAsync<PairPcRequest>(request, requestJsonOptions);
    if (!ok)
    {
        return parseError!;
    }

    if (string.IsNullOrWhiteSpace(body!.InviteCode))
    {
        return BadRequest("invalid_request", "Field 'inviteCode' is required.");
    }

    if (string.IsNullOrWhiteSpace(body.PcId) ||
        !Guid.TryParse(body.PcId.Trim(), out Guid parsedPcId) ||
        parsedPcId == Guid.Empty)
    {
        return BadRequest("invalid_pc_id", "Field 'pcId' must be a valid non-empty UUID.");
    }

    if (string.IsNullOrWhiteSpace(body.DisplayName))
    {
        return BadRequest("invalid_request", "Field 'displayName' is required.");
    }

    if (body.DisplayName.Trim().Length > 128)
    {
        return BadRequest("invalid_request", "Field 'displayName' must be 128 characters or fewer.");
    }

    PairPcOutcome outcome = db.PairPc(body.InviteCode, parsedPcId, body.DisplayName);
    return outcome.Status switch
    {
        PairPcStatus.Success => Results.Json(outcome.Response!, statusCode: StatusCodes.Status201Created),
        PairPcStatus.InviteAlreadyUsed => Results.Json(
            new ErrorResponse("invite_already_used", "Invite code has already been used."),
            statusCode: StatusCodes.Status409Conflict),
        PairPcStatus.InviteExpired => Results.Json(
            new ErrorResponse("invite_expired", "Invite code has expired."),
            statusCode: StatusCodes.Status410Gone),
        PairPcStatus.PcAlreadyPaired => Results.Json(
            new ErrorResponse("pc_already_paired", "A PC with this pcId is already paired."),
            statusCode: StatusCodes.Status409Conflict),
        _ => Results.Json(
            new ErrorResponse("invalid_invite_code", "Invite code is invalid."),
            statusCode: StatusCodes.Status401Unauthorized)
    };
});

// GET /v1/pcs
app.MapGet("/v1/pcs", (HttpRequest request, SqliteStore db) =>
{
    (AuthenticatedDevice? phone, IResult? authError) =
        BearerAuthHelper.Authenticate(request, db, DeviceRole.Phone);
    if (authError is not null)
    {
        return authError;
    }

    IReadOnlyList<PcSummary> pcs = db.ListPcs(phone!.UserId!);
    return Results.Ok(new ListPcsResponse(pcs));
});

app.MapGet("/v1/pcs/snapshots", (Guid? pcId, bool? overview, HttpRequest request, SqliteStore db) =>
{
    (AuthenticatedDevice? phone, IResult? authError) = BearerAuthHelper.Authenticate(request, db, DeviceRole.Phone);
    if (authError is not null) return authError;
    if (pcId == Guid.Empty) return BadRequest("invalid_pc_id", "The requested PC ID must not be empty.");

    IList<EntityTagHeaderValue> tags = request.GetTypedHeaders().IfNoneMatch;
    (string tag, ListPcSnapshotsResponse? body) = db.LoadPcSnapshots(phone!.UserId!, pcId, overview == true,
        candidate =>
        {
            EntityTagHeaderValue current = EntityTagHeaderValue.Parse(candidate);
            return tags.Any(tag => tag.Equals(EntityTagHeaderValue.Any) || tag.Compare(current, useStrongComparison: false));
        });
    IHeaderDictionary headers = request.HttpContext.Response.Headers;
    headers.ETag = tag;
    headers.CacheControl = "private, no-cache";
    headers.Vary = "Authorization";
    return body is null ? Results.StatusCode(StatusCodes.Status304NotModified) : Results.Ok(body);
});

// PATCH /v1/pcs/{pcId}
app.MapPatch("/v1/pcs/{pcId}", async (string pcId, HttpRequest request, SqliteStore db) =>
{
    (AuthenticatedDevice? phone, IResult? authError) =
        BearerAuthHelper.Authenticate(request, db, DeviceRole.Phone);
    if (authError is not null)
    {
        return authError;
    }

    if (string.IsNullOrWhiteSpace(pcId) ||
        !Guid.TryParse(pcId.Trim(), out Guid parsedPcId) ||
        parsedPcId == Guid.Empty)
    {
        return BadRequest("invalid_pc_id", "Route parameter 'pcId' must be a valid non-empty UUID.");
    }

    (bool ok, RenamePcRequest? body, IResult? parseError) =
        await ReadRequiredJsonAsync<RenamePcRequest>(request, requestJsonOptions);
    if (!ok)
    {
        return parseError!;
    }

    if (string.IsNullOrWhiteSpace(body!.DisplayName))
    {
        return BadRequest("invalid_request", "Field 'displayName' is required.");
    }

    if (body.DisplayName.Trim().Length > 128)
    {
        return BadRequest("invalid_request", "Field 'displayName' must be 128 characters or fewer.");
    }

    PcSummary? updated = db.RenamePc(phone!.UserId!, parsedPcId, body.DisplayName);
    if (updated is null)
    {
        return Results.Json(
            new ErrorResponse("pc_not_found", "Target PC was not found."),
            statusCode: StatusCodes.Status404NotFound);
    }

    return Results.Ok(updated);
});

// DELETE /v1/pcs/{pcId}
app.MapDelete("/v1/pcs/{pcId}", (string pcId, HttpRequest request, SqliteStore db, PcQueueSignals signals) =>
{
    (AuthenticatedDevice? phone, IResult? authError) =
        BearerAuthHelper.Authenticate(request, db, DeviceRole.Phone);
    if (authError is not null)
    {
        return authError;
    }

    if (string.IsNullOrWhiteSpace(pcId) ||
        !Guid.TryParse(pcId.Trim(), out Guid parsedPcId) ||
        parsedPcId == Guid.Empty)
    {
        return BadRequest("invalid_pc_id", "Route parameter 'pcId' must be a valid non-empty UUID.");
    }

    bool revoked = db.RevokePc(phone!.UserId!, parsedPcId);
    if (!revoked)
    {
        return Results.Json(
            new ErrorResponse("pc_not_found", "Target PC was not found."),
            statusCode: StatusCodes.Status404NotFound);
    }

    string normalizedPcId = parsedPcId.ToString("D");
    signals.Notify(normalizedPcId, PcQueue.Commands);
    signals.Notify(normalizedPcId, PcQueue.History);
    signals.Notify(normalizedPcId, PcQueue.Speech);
    return Results.NoContent();
});

// GET /v1/pcs/{pcId}/snapshot
app.MapGet("/v1/pcs/{pcId}/snapshot", (string pcId, HttpRequest request, SqliteStore db) =>
{
    (AuthenticatedDevice? phone, IResult? authError) =
        BearerAuthHelper.Authenticate(request, db, DeviceRole.Phone);
    if (authError is not null)
    {
        return authError;
    }

    if (string.IsNullOrWhiteSpace(pcId) ||
        !Guid.TryParse(pcId.Trim(), out Guid parsedPcId) ||
        parsedPcId == Guid.Empty)
    {
        return BadRequest("invalid_pc_id", "Route parameter 'pcId' must be a valid non-empty UUID.");
    }

    PcSnapshotResponse? snapshot = db.GetPcSnapshot(phone!.UserId!, parsedPcId);
    if (snapshot is null)
    {
        return Results.Json(
            new ErrorResponse("pc_not_found", "Target PC was not found."),
            statusCode: StatusCodes.Status404NotFound);
    }

    return Results.Ok(snapshot);
});

app.MapGet("/v1/pcs/{pcId:guid}/sessions/{sessionId}/history", (
    Guid pcId, string sessionId, string? cursor, HttpRequest request, SqliteStore db, ConversationReads reads,
    PcQueueSignals signals) =>
{
    (AuthenticatedDevice? phone, IResult? authError) = BearerAuthHelper.Authenticate(request, db, DeviceRole.Phone);
    if (authError is not null) return authError;
    if (sessionId.Length > 256 || cursor is { Length: > 512 })
        return BadRequest("invalid_request", "Invalid conversation or page cursor.");

    string owner = phone!.UserId!;
    PcSnapshotResponse? snapshot = db.GetPcSnapshot(owner, pcId);
    var session = snapshot?.Sessions.FirstOrDefault(s => s.SessionId == sessionId);
    if (session is null) return Results.NotFound();
    string fullWorkspace = session.Provider == "antigravity" ? "ws-full-antigravity" : "ws-full-codex";
    if (!snapshot!.Workspaces.Any(w => w.WorkspaceId == session.WorkspaceId || w.WorkspaceId == fullWorkspace))
        return Results.Ok(new ConversationPage("unauthorized_workspace", []));

    request.HttpContext.Response.Headers.CacheControl = "no-store";
    string normalizedPcId = pcId.ToString("D");
    ConversationPage result = reads.Read(normalizedPcId, owner, sessionId, string.IsNullOrEmpty(cursor) ? null : cursor,
        session.UpdatedAtUtc, out bool enqueued);
    if (enqueued) signals.Notify(normalizedPcId, PcQueue.History);
    return Results.Ok(result);
});

app.MapGet("/v1/pc/history-requests", (int? waitSeconds, HttpRequest request, SqliteStore db, ConversationReads reads,
    PcQueueSignals signals) => PollPcQueueAsync(request, db, signals, PcQueue.History, waitSeconds,
        pc => reads.Take(pc.PcId!, pc.UserId), work => work is not null, work => Results.Ok(new { request = work })));

app.MapPut("/v1/pc/history-requests/{id:guid}", async (
    Guid id, HttpRequest request, SqliteStore db, ConversationReads reads, ServerOptions options) =>
{
    (AuthenticatedDevice? pc, IResult? authError) = BearerAuthHelper.Authenticate(request, db, DeviceRole.Pc);
    if (authError is not null) return authError;
    int maxHistoryBytes = Math.Max(768 * 1024, options.MaxHistoryBodyBytes);
    (bool ok, ConversationPage? page, IResult? parseError) =
        await ReadBoundedJsonAsync<ConversationPage>(request, requestJsonOptions, maxHistoryBytes);
    if (!ok) return parseError!;
    if (!IsValidConversationPage(page))
        return BadRequest("invalid_request", "Invalid conversation history page.");

    return reads.Complete(pc!.PcId!, pc.UserId, id, page!) ? Results.NoContent() : Results.NotFound();
});

// POST /v1/pcs/{pcId}/speech/transcribe?language=zh
app.MapPost("/v1/pcs/{pcId:guid}/speech/transcribe", async (
    Guid pcId,
    string? language,
    HttpRequest request,
    SqliteStore db,
    SpeechTranscriptions speech,
    PcQueueSignals signals,
    ServerOptions options) =>
{
    (AuthenticatedDevice? phone, IResult? authError) = BearerAuthHelper.Authenticate(request, db, DeviceRole.Phone);
    if (authError is not null) return authError;
    if (pcId == Guid.Empty) return BadRequest("invalid_pc_id", "The requested PC ID must not be empty.");
    if (!db.HasActivePcForUser(phone!.UserId!, pcId))
    {
        return Results.Json(
            new ErrorResponse("pc_not_found", "Target PC was not found."),
            statusCode: StatusCodes.Status404NotFound);
    }

    if (!TryNormalizeSpeechContentType(request.ContentType, out string contentType))
    {
        return Results.Json(
            new ErrorResponse("unsupported_media_type", "Audio Content-Type must be audio/mp4, audio/m4a, audio/aac, audio/ogg, audio/webm, audio/wav, or audio/mpeg."),
            statusCode: StatusCodes.Status415UnsupportedMediaType);
    }

    string normalizedLang = string.IsNullOrWhiteSpace(language) ? "auto" : language.Trim();
    if (normalizedLang.Length > 32 || !char.IsAsciiLetter(normalizedLang[0]) ||
        normalizedLang.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')))
    {
        return BadRequest("invalid_request", "Expected a language code such as zh, en or zh-CN.");
    }

    int maxAudioBytes = Math.Clamp(options.MaxSpeechAudioBytes, 64 * 1024, 8 * 1024 * 1024);
    (bool readOk, byte[]? audioBytes, IResult? readError) = await ReadBoundedBytesAsync(request, maxAudioBytes);
    if (!readOk) return readError!;

    string normalizedPcId = pcId.ToString("D");
    if (!speech.TryEnqueue(normalizedPcId, phone.UserId!, contentType, normalizedLang, audioBytes!,
            out Guid requestId, out Task<SpeechTranscribeResult> completionTask))
    {
        return Results.Json(
            new ErrorResponse("speech_queue_busy", "Too many pending speech transcription requests for this PC."),
            statusCode: StatusCodes.Status429TooManyRequests);
    }

    request.HttpContext.Response.Headers.CacheControl = "no-store";
    signals.Notify(normalizedPcId, PcQueue.Speech);

    try
    {
        SpeechTranscribeResult completed = await completionTask.WaitAsync(TimeSpan.FromSeconds(15), request.HttpContext.RequestAborted);
        return Results.Ok(new SpeechTranscribeResponse(requestId, completed.Status, completed.Text, completed.Error));
    }
    catch (TimeoutException)
    {
        return Results.Ok(new SpeechTranscribeResponse(requestId, "pending"));
    }
    catch (OperationCanceledException) when (request.HttpContext.RequestAborted.IsCancellationRequested)
    {
        return Results.Empty;
    }
});

// GET /v1/pcs/{pcId}/speech/transcribe/{id}
app.MapGet("/v1/pcs/{pcId:guid}/speech/transcribe/{id:guid}", (
    Guid pcId,
    Guid id,
    HttpRequest request,
    SqliteStore db,
    SpeechTranscriptions speech) =>
{
    (AuthenticatedDevice? phone, IResult? authError) = BearerAuthHelper.Authenticate(request, db, DeviceRole.Phone);
    if (authError is not null) return authError;
    request.HttpContext.Response.Headers.CacheControl = "no-store";
    SpeechTranscribeResponse? status = speech.GetStatus(pcId.ToString("D"), phone!.UserId!, id);
    return status is null ? Results.NotFound() : Results.Ok(status);
});

// GET /v1/pc/speech-requests
app.MapGet("/v1/pc/speech-requests", (
    int? waitSeconds, HttpRequest request, SqliteStore db, SpeechTranscriptions speech, PcQueueSignals signals) =>
    PollPcQueueAsync(request, db, signals, PcQueue.Speech, waitSeconds,
        pc => speech.Take(pc.PcId!, pc.UserId), work => work is not null, work => Results.Ok(new { request = work })));

// GET /v1/pc/speech-requests/{id}/audio
app.MapGet("/v1/pc/speech-requests/{id:guid}/audio", (
    Guid id, HttpRequest request, SqliteStore db, SpeechTranscriptions speech) =>
{
    (AuthenticatedDevice? pc, IResult? authError) = BearerAuthHelper.Authenticate(request, db, DeviceRole.Pc);
    if (authError is not null) return authError;
    request.HttpContext.Response.Headers.CacheControl = "no-store";
    (byte[] Bytes, string ContentType)? audio = speech.ReadAudio(pc!.PcId!, pc.UserId, id);
    return audio is null ? Results.NotFound() : Results.Bytes(audio.Value.Bytes, audio.Value.ContentType);
});

// PUT /v1/pc/speech-requests/{id}
app.MapPut("/v1/pc/speech-requests/{id:guid}", async (
    Guid id, HttpRequest request, SqliteStore db, SpeechTranscriptions speech) =>
{
    (AuthenticatedDevice? pc, IResult? authError) = BearerAuthHelper.Authenticate(request, db, DeviceRole.Pc);
    if (authError is not null) return authError;
    (bool ok, SpeechTranscribeResult? result, IResult? parseError) =
        await ReadBoundedJsonAsync<SpeechTranscribeResult>(request, requestJsonOptions, 64 * 1024);
    if (!ok) return parseError!;
    if (result is null || result.Status is not ("ready" or "failed") ||
        result.Text is { Length: > 16_000 } || result.Error is { Length: > 1_000 })
    {
        return BadRequest("invalid_request", "Invalid speech transcription result payload.");
    }

    return speech.Complete(pc!.PcId!, pc.UserId, id, result) ? Results.NoContent() : Results.NotFound();
});

app.MapPost("/v1/pc/heartbeat", (HttpRequest request, SqliteStore db) =>
{
    (AuthenticatedDevice? pc, IResult? authError) = BearerAuthHelper.Authenticate(request, db, DeviceRole.Pc);
    if (authError is not null) return authError;

    string token = BearerAuthHelper.ExtractBearerToken(request)!;
    if (db.TouchPcHeartbeat(pc!.PcId!, token)) return Results.NoContent();

    (_, authError) = BearerAuthHelper.Authenticate(request, db, DeviceRole.Pc);
    return authError ?? Results.Conflict(new ErrorResponse("snapshot_required", "PC must upload its current snapshot."));
});

// PUT /v1/pc/snapshot
app.MapPut("/v1/pc/snapshot", async (HttpRequest request, SqliteStore db, ServerOptions options) =>
{
    (AuthenticatedDevice? pc, IResult? authError) =
        BearerAuthHelper.Authenticate(request, db, DeviceRole.Pc);
    if (authError is not null)
    {
        return authError;
    }

    int maxBodyBytes = Math.Max(1024, options.MaxSnapshotBodyBytes);
    (bool ok, PutPcSnapshotRequest? body, IResult? parseError) =
        await ReadBoundedJsonAsync<PutPcSnapshotRequest>(request, requestJsonOptions, maxBodyBytes);
    if (!ok)
    {
        return parseError!;
    }

    // Reject explicit cross-device pcId spoofing; source PC is always bound to the Bearer credential.
    if (!string.IsNullOrWhiteSpace(body!.PcId))
    {
        if (!Guid.TryParse(body.PcId.Trim(), out Guid bodyPcId) ||
            !string.Equals(bodyPcId.ToString("D"), pc!.PcId, StringComparison.OrdinalIgnoreCase))
        {
            return Results.Json(
                new ErrorResponse("cross_device_forbidden", "Cannot write snapshot for another PC."),
                statusCode: StatusCodes.Status403Forbidden);
        }
    }

    if (body.Workspaces is null || body.Sessions is null)
    {
        return BadRequest("invalid_request", "Fields 'workspaces' and 'sessions' are required arrays.");
    }

    int maxWorkspaces = Math.Max(1, options.MaxSnapshotWorkspaces);
    if (body.Workspaces.Count > maxWorkspaces)
    {
        return PayloadTooLarge(
            "snapshot_too_large",
            $"Snapshot workspaces count exceeds the maximum allowed limit of {maxWorkspaces}.");
    }

    int maxSessions = Math.Max(1, options.MaxSnapshotSessions);
    if (body.Sessions.Count > maxSessions)
    {
        return PayloadTooLarge(
            "snapshot_too_large",
            $"Snapshot sessions count exceeds the maximum allowed limit of {maxSessions}.");
    }

    var workspaceIds = new HashSet<string>(StringComparer.Ordinal);
    var normalizedWorkspaces = new List<SnapshotWorkspaceDto>(body.Workspaces.Count);
    for (int i = 0; i < body.Workspaces.Count; i++)
    {
        SnapshotWorkspaceInput? workspace = body.Workspaces[i];
        if (workspace is null)
        {
            return BadRequest("invalid_request", $"workspaces[{i}] must be a JSON object.");
        }

        string? workspaceId = workspace.WorkspaceId?.Trim();
        if (string.IsNullOrEmpty(workspaceId) || workspaceId.Length > 128)
        {
            return BadRequest("invalid_request", $"workspaces[{i}].workspaceId is required and must be 128 characters or fewer.");
        }

        if (!workspaceIds.Add(workspaceId))
        {
            return BadRequest("invalid_request", $"Duplicate workspaceId '{workspaceId}' in snapshot.");
        }

        string? displayName = workspace.DisplayName?.Trim();
        if (string.IsNullOrEmpty(displayName) || displayName.Length > 256)
        {
            return BadRequest("invalid_request", $"workspaces[{i}].displayName is required and must be 256 characters or fewer.");
        }

        if (!TryNormalizeProvider(workspace.Provider, out string provider))
        {
            return BadRequest("invalid_provider", $"workspaces[{i}].provider must be 'codex' or 'antigravity'.");
        }

        normalizedWorkspaces.Add(new SnapshotWorkspaceDto(workspaceId, displayName, provider));
    }

    int maxLastTextLength = Math.Max(64, options.MaxSnapshotLastTextLength);
    var sessionIds = new HashSet<string>(StringComparer.Ordinal);
    var normalizedSessions = new List<SnapshotSessionDto>(body.Sessions.Count);
    for (int i = 0; i < body.Sessions.Count; i++)
    {
        SnapshotSessionInput? session = body.Sessions[i];
        if (session is null)
        {
            return BadRequest("invalid_request", $"sessions[{i}] must be a JSON object.");
        }

        string? sessionId = session.SessionId?.Trim();
        if (string.IsNullOrEmpty(sessionId) || sessionId.Length > 256)
        {
            return BadRequest("invalid_request", $"sessions[{i}].sessionId is required and must be 256 characters or fewer.");
        }

        if (!sessionIds.Add(sessionId))
        {
            return BadRequest("invalid_request", $"Duplicate sessionId '{sessionId}' in snapshot.");
        }

        string? workspaceId = session.WorkspaceId?.Trim();
        if (string.IsNullOrEmpty(workspaceId) || workspaceId.Length > 128)
        {
            return BadRequest("invalid_request", $"sessions[{i}].workspaceId is required and must be 128 characters or fewer.");
        }

        if (!TryNormalizeProvider(session.Provider, out string provider))
        {
            return BadRequest("invalid_provider", $"sessions[{i}].provider must be 'codex' or 'antigravity'.");
        }

        string title = (session.Title ?? string.Empty).Trim();
        if (title.Length > 512)
        {
            return BadRequest("invalid_request", $"sessions[{i}].title must be 512 characters or fewer.");
        }

        string? status = session.Status?.Trim();
        if (string.IsNullOrEmpty(status) || status.Length > 64)
        {
            return BadRequest("invalid_request", $"sessions[{i}].status is required and must be 64 characters or fewer.");
        }

        string? lastText = session.LastText;
        if (lastText is not null && lastText.Length > maxLastTextLength)
        {
            return PayloadTooLarge(
                "snapshot_too_large",
                $"sessions[{i}].lastText exceeds the maximum allowed length of {maxLastTextLength} characters.");
        }

        if (session.UpdatedAtUtc is null)
        {
            return BadRequest("invalid_request", $"sessions[{i}].updatedAtUtc is required.");
        }

        normalizedSessions.Add(new SnapshotSessionDto(
            SessionId: sessionId,
            WorkspaceId: workspaceId,
            Provider: provider,
            Title: title,
            Status: status,
            LastText: lastText,
            UpdatedAtUtc: session.UpdatedAtUtc.Value.ToUniversalTime()));
    }

    PcSnapshotResponse? saved = db.UpsertPcSnapshot(pc!.PcId!, normalizedWorkspaces, normalizedSessions);
    if (saved is null)
    {
        return Results.Json(
            new ErrorResponse("unauthorized", "PC device is no longer active."),
            statusCode: StatusCodes.Status401Unauthorized);
    }

    return Results.Ok(saved);
});

// POST /v1/commands
app.MapPost("/v1/commands", async (HttpRequest request, SqliteStore db, PcQueueSignals signals) =>
{
    (AuthenticatedDevice? phone, IResult? authError) =
        BearerAuthHelper.Authenticate(request, db, DeviceRole.Phone);
    if (authError is not null)
    {
        return authError;
    }

    (bool ok, CreateCommandRequest? body, IResult? parseError) =
        await ReadRequiredJsonAsync<CreateCommandRequest>(request, requestJsonOptions);
    if (!ok)
    {
        return parseError!;
    }

    string? commandId = body!.CommandId?.Trim();
    if (string.IsNullOrEmpty(commandId) || commandId.Length > 128)
    {
        return BadRequest("invalid_request", "Field 'commandId' is required and must be 128 characters or fewer.");
    }

    if (string.IsNullOrWhiteSpace(body.PcId) ||
        !Guid.TryParse(body.PcId.Trim(), out Guid parsedPcId) ||
        parsedPcId == Guid.Empty)
    {
        return BadRequest("invalid_pc_id", "Field 'pcId' must be a valid non-empty UUID.");
    }

    string? sessionId = body.SessionId?.Trim();
    if (string.IsNullOrEmpty(sessionId) || sessionId.Length > 256)
    {
        return BadRequest("invalid_request", "Field 'sessionId' is required and must be 256 characters or fewer.");
    }

    if (string.IsNullOrWhiteSpace(body.Text))
    {
        return BadRequest("invalid_request", "Field 'text' is required.");
    }

    string? normalizedAction = null;
    if (body.Action is not null)
    {
        if (!TryNormalizeAction(body.Action, out string action))
        {
            return BadRequest("invalid_action", "Field 'action' must be 'start' or 'continue'.");
        }

        normalizedAction = action;
    }

    string? normalizedProvider = null;
    if (body.Provider is not null)
    {
        if (!TryNormalizeProvider(body.Provider, out string provider))
        {
            return BadRequest("invalid_provider", "Field 'provider' must be 'codex' or 'antigravity'.");
        }

        normalizedProvider = provider;
    }

    string? normalizedWorkspaceId = null;
    if (body.WorkspaceId is not null)
    {
        string trimmedWorkspaceId = body.WorkspaceId.Trim();
        if (string.IsNullOrEmpty(trimmedWorkspaceId) || trimmedWorkspaceId.Length > 128)
        {
            return BadRequest("invalid_request", "Field 'workspaceId' must be non-empty and 128 characters or fewer.");
        }

        normalizedWorkspaceId = trimmedWorkspaceId;
    }

    SubmitCommandOutcome outcome = db.SubmitCommand(
        ownerUserId: phone!.UserId!,
        senderDeviceId: phone.DeviceId,
        commandId: commandId,
        pcId: parsedPcId,
        sessionId: sessionId,
        text: body.Text,
        action: normalizedAction,
        provider: normalizedProvider,
        workspaceId: normalizedWorkspaceId);

    if (outcome.Status == SubmitCommandStatus.Created) signals.Notify(parsedPcId.ToString("D"), PcQueue.Commands);
    return outcome.Status switch
    {
        SubmitCommandStatus.Created => Results.Json(outcome.Command!, statusCode: StatusCodes.Status201Created),
        SubmitCommandStatus.IdempotentReplay => Results.Ok(outcome.Command!),
        SubmitCommandStatus.Conflict => Results.Json(
            new ErrorResponse("command_id_conflict", "Command ID already exists with a different payload."),
            statusCode: StatusCodes.Status409Conflict),
        SubmitCommandStatus.TargetPcNotFound => Results.Json(
            new ErrorResponse("pc_not_found", "Target PC was not found."),
            statusCode: StatusCodes.Status404NotFound),
        _ => Results.StatusCode(StatusCodes.Status500InternalServerError)
    };
});

// GET /v1/commands/{commandId}
app.MapGet("/v1/commands/{commandId}", (string commandId, HttpRequest request, SqliteStore db) =>
{
    (AuthenticatedDevice? phone, IResult? authError) =
        BearerAuthHelper.Authenticate(request, db, DeviceRole.Phone);
    if (authError is not null)
    {
        return authError;
    }

    CommandDto? command = db.GetCommandForUser(phone!.UserId!, commandId);
    if (command is null)
    {
        return Results.Json(
            new ErrorResponse("command_not_found", "Command not found."),
            statusCode: StatusCodes.Status404NotFound);
    }

    return Results.Ok(command);
});

// GET /v1/pc/commands
app.MapGet("/v1/pc/commands", (int? waitSeconds, HttpRequest request, SqliteStore db, PcQueueSignals signals) =>
    PollPcQueueAsync(request, db, signals, PcQueue.Commands, waitSeconds,
        pc => db.ListPendingCommandsForPc(pc.PcId!, pc.UserId), rows => rows.Count > 0,
        rows => Results.Ok(new ListPcCommandsResponse(rows))));

// A waiting receipt keeps the command in the server queue so the PC can retry the original chat.
app.MapPost("/v1/pc/commands/{commandId}/defer", (string commandId, HttpRequest request, SqliteStore db) =>
{
    (AuthenticatedDevice? pc, IResult? authError) =
        BearerAuthHelper.Authenticate(request, db, DeviceRole.Pc);
    if (authError is not null)
    {
        return authError;
    }

    const string message = "电脑已收到，正在等待桌面原会话释放。空闲后按发送顺序执行。";
    CommandDto? updated = db.AcknowledgeCommand(pc!.PcId!, pc.UserId, commandId, message, keepQueued: true);
    return updated is null
        ? Results.Json(new ErrorResponse("command_not_found", "Command not found."), statusCode: StatusCodes.Status404NotFound)
        : Results.Ok(updated);
});

// POST /v1/pc/commands/{commandId}/ack
app.MapPost("/v1/pc/commands/{commandId}/ack", async (string commandId, HttpRequest request, SqliteStore db) =>
{
    (AuthenticatedDevice? pc, IResult? authError) =
        BearerAuthHelper.Authenticate(request, db, DeviceRole.Pc);
    if (authError is not null)
    {
        return authError;
    }

    (bool ok, AckCommandRequest? body, IResult? parseError) =
        await ReadOptionalJsonAsync<AckCommandRequest>(request, requestJsonOptions);
    if (!ok)
    {
        return parseError!;
    }

    CommandDto? updated = db.AcknowledgeCommand(pc!.PcId!, pc.UserId, commandId, body?.Message);
    if (updated is null)
    {
        // Intentionally return 404 for both non-existent and cross-device/cross-account command IDs.
        return Results.Json(
            new ErrorResponse("command_not_found", "Command not found."),
            statusCode: StatusCodes.Status404NotFound);
    }

    return Results.Ok(updated);
});

// POST /v1/pc/commands/{commandId}/result
app.MapPost("/v1/pc/commands/{commandId}/result", async (string commandId, HttpRequest request, SqliteStore db) =>
{
    (AuthenticatedDevice? pc, IResult? authError) =
        BearerAuthHelper.Authenticate(request, db, DeviceRole.Pc);
    if (authError is not null)
    {
        return authError;
    }

    (bool ok, SubmitCommandResultRequest? body, IResult? parseError) =
        await ReadRequiredJsonAsync<SubmitCommandResultRequest>(request, requestJsonOptions);
    if (!ok)
    {
        return parseError!;
    }

    if (!TryNormalizeCommandResultStatus(body!.Status, out string terminalStatus))
    {
        return BadRequest("invalid_result_status", "Field 'status' must be 'completed' or 'failed'.");
    }

    if (body.Message is not null && body.Message.Trim().Length > 4096)
    {
        return BadRequest("invalid_request", "Field 'message' must be 4096 characters or fewer.");
    }

    SubmitCommandResultOutcome outcome = db.SubmitCommandResult(
        authenticatedPcId: pc!.PcId!,
        pcOwnerUserId: pc.UserId,
        commandId: commandId,
        terminalStatus: terminalStatus,
        resultMessage: body.Message);

    return outcome.Status switch
    {
        SubmitCommandResultStatus.Updated => Results.Ok(outcome.Command!),
        SubmitCommandResultStatus.IdempotentReplay => Results.Ok(outcome.Command!),
        SubmitCommandResultStatus.NotFound => Results.Json(
            new ErrorResponse("command_not_found", "Command not found."),
            statusCode: StatusCodes.Status404NotFound),
        SubmitCommandResultStatus.NotAcknowledged => Results.Json(
            new ErrorResponse("command_not_acknowledged", "Command must be acknowledged before submitting a final result."),
            statusCode: StatusCodes.Status409Conflict),
        SubmitCommandResultStatus.Conflict => Results.Json(
            new ErrorResponse("command_already_finalized", "Command has already reached a different terminal status."),
            statusCode: StatusCodes.Status409Conflict),
        _ => Results.StatusCode(StatusCodes.Status500InternalServerError)
    };
});

// PUT /v1/pc/media/{mediaId}?sessionId=...&fileName=...
app.MapPut("/v1/pc/media/{mediaId}", async (
    string mediaId,
    string? sessionId,
    string? fileName,
    HttpRequest request,
    SqliteStore db,
    MediaStore media,
    ServerOptions options) =>
{
    (AuthenticatedDevice? pc, IResult? authError) =
        BearerAuthHelper.Authenticate(request, db, DeviceRole.Pc);
    if (authError is not null)
    {
        return authError;
    }

    if (!Guid.TryParse(pc!.PcId, out Guid parsedPcId) || parsedPcId == Guid.Empty)
    {
        return Results.Json(
            new ErrorResponse("unauthorized", "PC credential is missing a valid bound pcId."),
            statusCode: StatusCodes.Status401Unauthorized);
    }

    if (string.IsNullOrWhiteSpace(mediaId) ||
        !Guid.TryParse(mediaId.Trim(), out Guid parsedMediaId) ||
        parsedMediaId == Guid.Empty)
    {
        return BadRequest("invalid_media_id", "Route parameter 'mediaId' must be a valid non-empty UUID.");
    }

    string? normalizedSessionId = sessionId?.Trim();
    if (string.IsNullOrEmpty(normalizedSessionId) || normalizedSessionId.Length > 256)
    {
        return BadRequest("invalid_request", "Query parameter 'sessionId' is required and must be 256 characters or fewer.");
    }

    if (!MediaStore.TryNormalizeDisplayFileName(fileName, out string normalizedFileName))
    {
        return BadRequest("invalid_file_name", "Query parameter 'fileName' is required and must be a safe display file name.");
    }

    if (!MediaStore.TryNormalizeContentType(request.ContentType, out string normalizedContentType))
    {
        return Results.Json(
            new ErrorResponse(
                "unsupported_media_type",
                "Content-Type must be image/jpeg, image/png, image/webp, image/gif, video/mp4, or video/webm."),
            statusCode: StatusCodes.Status415UnsupportedMediaType);
    }

    IHttpMaxRequestBodySizeFeature? maxBodySizeFeature =
        request.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>();
    if (maxBodySizeFeature is { IsReadOnly: false })
    {
        maxBodySizeFeature.MaxRequestBodySize = MediaStore.MaxMediaBytes;
    }

    await media.UploadGate.WaitAsync(request.HttpContext.RequestAborted);
    try
    {
        long TryEvictOldestMedia(long bytesNeeded)
        {
            int minAgeSec = Math.Max(0, options.MediaEvictionMinAgeSeconds);
            DateTimeOffset cutoff = DateTimeOffset.UtcNow.AddSeconds(-minAgeSec);
            long freed = 0;
            var candidates = db.ListOldestMediaForEviction(cutoff, 64);
            foreach (var (evictPcId, evictMediaId, sizeBytes) in candidates)
            {
                if (evictPcId == parsedPcId && evictMediaId == parsedMediaId) continue;
                media.TryDeleteMediaFile(evictPcId, evictMediaId);
                if (db.DeletePcMediaRow(evictPcId, evictMediaId))
                {
                    freed += Math.Max(0L, sizeBytes);
                }
                if (freed >= bytesNeeded) break;
            }
            return freed;
        }

        MediaWriteOutcome writeOutcome = await media.WriteImmutableAsync(
            parsedPcId,
            parsedMediaId,
            request.Body,
            request.ContentLength,
            request.HttpContext.RequestAborted,
            TryEvictOldestMedia);

        if (writeOutcome.Status == MediaWriteStatus.EmptyBody)
        {
            return BadRequest("invalid_request", "Media request body must not be empty.");
        }

        if (writeOutcome.Status == MediaWriteStatus.PayloadTooLarge)
        {
            return PayloadTooLarge(
                "media_too_large",
                $"Media payload exceeds the maximum allowed size of {MediaStore.MaxMediaBytes} bytes.");
        }

        if (writeOutcome.Status == MediaWriteStatus.QuotaExceeded)
        {
            return Results.Json(new ErrorResponse("media_quota_exceeded", "The server result media storage is full."),
                statusCode: StatusCodes.Status507InsufficientStorage);
        }

        if (writeOutcome.Status == MediaWriteStatus.Conflict)
        {
            return Results.Json(new ErrorResponse("media_id_conflict", "Media ID already exists with different bytes."),
                statusCode: StatusCodes.Status409Conflict);
        }

        if (writeOutcome.Status == MediaWriteStatus.StorageError)
        {
            return Results.Json(
                new ErrorResponse("media_storage_error", "Unable to persist media payload."),
                statusCode: StatusCodes.Status500InternalServerError);
        }

        RegisterMediaOutcome registerOutcome;
        try
        {
            registerOutcome = db.RegisterPcMedia(
                authenticatedPcId: parsedPcId.ToString("D"),
                mediaId: parsedMediaId,
                sessionId: normalizedSessionId,
                fileName: normalizedFileName,
                contentType: normalizedContentType,
                sizeBytes: writeOutcome.SizeBytes);
        }
        catch
        {
            if (writeOutcome.CreatedNewFile)
            {
                media.TryDeleteMediaFile(parsedPcId, parsedMediaId);
            }

            throw;
        }

        if (registerOutcome.Status is RegisterMediaStatus.Conflict or RegisterMediaStatus.PcNotActive &&
            writeOutcome.CreatedNewFile)
        {
            media.TryDeleteMediaFile(parsedPcId, parsedMediaId);
        }

        return registerOutcome.Status switch
        {
            RegisterMediaStatus.Created => Results.Json(registerOutcome.Media!, statusCode: StatusCodes.Status201Created),
            RegisterMediaStatus.IdempotentReplay => Results.Ok(registerOutcome.Media!),
            RegisterMediaStatus.Conflict => Results.Json(
                new ErrorResponse("media_id_conflict", "Media ID already exists with different metadata."),
                statusCode: StatusCodes.Status409Conflict),
            RegisterMediaStatus.PcNotActive => Results.Json(
                new ErrorResponse("unauthorized", "PC device is no longer active."),
                statusCode: StatusCodes.Status401Unauthorized),
            _ => Results.StatusCode(StatusCodes.Status500InternalServerError)
        };
    }
    finally
    {
        media.UploadGate.Release();
    }
});

// GET /v1/pcs/{pcId}/sessions/{sessionId}/media
app.MapGet("/v1/pcs/{pcId}/sessions/{sessionId}/media", (
    string pcId,
    string sessionId,
    HttpRequest request,
    SqliteStore db) =>
{
    (AuthenticatedDevice? phone, IResult? authError) =
        BearerAuthHelper.Authenticate(request, db, DeviceRole.Phone);
    if (authError is not null)
    {
        return authError;
    }

    if (string.IsNullOrWhiteSpace(pcId) ||
        !Guid.TryParse(pcId.Trim(), out Guid parsedPcId) ||
        parsedPcId == Guid.Empty)
    {
        return BadRequest("invalid_pc_id", "Route parameter 'pcId' must be a valid non-empty UUID.");
    }

    string? normalizedSessionId = sessionId?.Trim();
    if (string.IsNullOrEmpty(normalizedSessionId) || normalizedSessionId.Length > 256)
    {
        return BadRequest("invalid_request", "Route parameter 'sessionId' is required and must be 256 characters or fewer.");
    }

    IReadOnlyList<MediaItemDto>? items = db.ListSessionMedia(phone!.UserId!, parsedPcId, normalizedSessionId);
    if (items is null)
    {
        return Results.Json(
            new ErrorResponse("pc_not_found", "Target PC was not found."),
            statusCode: StatusCodes.Status404NotFound);
    }

    return Results.Ok(new ListSessionMediaResponse(items));
});

// GET /v1/pcs/{pcId}/media/{mediaId}
app.MapGet("/v1/pcs/{pcId}/media/{mediaId}", (
    string pcId,
    string mediaId,
    HttpRequest request,
    SqliteStore db,
    MediaStore media) =>
{
    (AuthenticatedDevice? phone, IResult? authError) =
        BearerAuthHelper.Authenticate(request, db, DeviceRole.Phone);
    if (authError is not null)
    {
        return authError;
    }

    if (string.IsNullOrWhiteSpace(pcId) ||
        !Guid.TryParse(pcId.Trim(), out Guid parsedPcId) ||
        parsedPcId == Guid.Empty)
    {
        return BadRequest("invalid_pc_id", "Route parameter 'pcId' must be a valid non-empty UUID.");
    }

    if (string.IsNullOrWhiteSpace(mediaId) ||
        !Guid.TryParse(mediaId.Trim(), out Guid parsedMediaId) ||
        parsedMediaId == Guid.Empty)
    {
        return BadRequest("invalid_media_id", "Route parameter 'mediaId' must be a valid non-empty UUID.");
    }

    GetPcMediaOutcome outcome = db.GetPcMediaForUser(phone!.UserId!, parsedPcId, parsedMediaId);
    if (outcome.Status == GetPcMediaStatus.PcNotFound)
    {
        return Results.Json(
            new ErrorResponse("pc_not_found", "Target PC was not found."),
            statusCode: StatusCodes.Status404NotFound);
    }

    if (outcome.Status != GetPcMediaStatus.Found || outcome.Media is null)
    {
        return Results.Json(
            new ErrorResponse("media_not_found", "Media artifact was not found."),
            statusCode: StatusCodes.Status404NotFound);
    }

    if (!media.TryGetExistingFilePath(parsedPcId, parsedMediaId, out string fullPath))
    {
        return Results.Json(
            new ErrorResponse("media_not_found", "Media artifact was not found."),
            statusCode: StatusCodes.Status404NotFound);
    }

    return Results.File(
        path: fullPath,
        contentType: outcome.Media.ContentType,
        enableRangeProcessing: true);
});

app.Run();

static async Task<IResult> PollPcQueueAsync<T>(HttpRequest request, SqliteStore db, PcQueueSignals signals,
    PcQueue queue, int? waitSeconds, Func<AuthenticatedDevice, T> read, Func<T, bool> hasWork,
    Func<T, IResult> respond)
{
    (AuthenticatedDevice? pc, IResult? authError) = BearerAuthHelper.Authenticate(request, db, DeviceRole.Pc);
    if (authError is not null) return authError;

    IHeaderDictionary headers = request.HttpContext.Response.Headers;
    headers.CacheControl = "no-store";
    headers["X-Arc-Wait"] = "1";
    int wait = Math.Clamp(waitSeconds.GetValueOrDefault(), 0, 20);
    using PcQueueSignals.Subscription? subscription = wait == 0 ? null : signals.Subscribe(pc!.PcId!, queue);
    T work = read(pc!);
    if (subscription is null || hasWork(work)) return respond(work);

    try
    {
        await subscription.Signal.WaitAsync(TimeSpan.FromSeconds(wait), request.HttpContext.RequestAborted);
    }
    catch (TimeoutException)
    {
        // A lease may become available while nothing new is enqueued.
    }
    catch (OperationCanceledException) when (request.HttpContext.RequestAborted.IsCancellationRequested)
    {
        return Results.Empty;
    }

    (pc, authError) = BearerAuthHelper.Authenticate(request, db, DeviceRole.Pc);
    return authError ?? respond(read(pc!));
}

static IResult BadRequest(string error, string message) =>
    Results.Json(new ErrorResponse(error, message), statusCode: StatusCodes.Status400BadRequest);

static IResult PayloadTooLarge(string error, string message) =>
    Results.Json(new ErrorResponse(error, message), statusCode: StatusCodes.Status413PayloadTooLarge);

static IResult InvalidCredentialsResult() =>
    Results.Json(
        new ErrorResponse("invalid_credentials", "Invalid username or password."),
        statusCode: StatusCodes.Status401Unauthorized);

static string GetClientIp(HttpRequest request) =>
    request.HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";

static bool IsValidUsername(string? raw)
{
    if (string.IsNullOrEmpty(raw) || raw.Length < 3 || raw.Length > 32)
    {
        return false;
    }

    for (int i = 0; i < raw.Length; i++)
    {
        char c = raw[i];
        if (c < 0x21 || c > 0x7E)
        {
            return false;
        }
    }

    return true;
}

static bool IsValidPassword(string? raw) =>
    raw is not null && raw.Length >= 8 && raw.Length <= 128;

static bool TryNormalizeProvider(string? raw, out string normalized)
{
    normalized = string.Empty;
    if (string.IsNullOrWhiteSpace(raw))
    {
        return false;
    }

    string candidate = raw.Trim().ToLowerInvariant();
    if (candidate is "codex" or "antigravity")
    {
        normalized = candidate;
        return true;
    }

    return false;
}

static bool TryNormalizeAction(string? raw, out string normalized)
{
    normalized = string.Empty;
    if (string.IsNullOrWhiteSpace(raw))
    {
        return false;
    }

    string candidate = raw.Trim().ToLowerInvariant();
    if (candidate is "start" or "continue")
    {
        normalized = candidate;
        return true;
    }

    return false;
}

static bool TryNormalizeCommandResultStatus(string? raw, out string normalized)
{
    normalized = string.Empty;
    if (string.IsNullOrWhiteSpace(raw))
    {
        return false;
    }

    string candidate = raw.Trim().ToLowerInvariant();
    if (candidate is "completed" or "failed")
    {
        normalized = candidate;
        return true;
    }

    return false;
}

static async Task<(bool Ok, T? Value, IResult? ErrorResult)> ReadBoundedJsonAsync<T>(
    HttpRequest request,
    JsonSerializerOptions options,
    int maxBodyBytes)
{
    if (request.ContentLength.HasValue && request.ContentLength.Value > maxBodyBytes)
    {
        return (false, default, PayloadTooLarge(
            "snapshot_too_large",
            $"Snapshot payload exceeds the maximum allowed size of {maxBodyBytes} bytes."));
    }

    using var buffer = new MemoryStream();
    byte[] chunk = new byte[8192];
    int totalRead = 0;

    while (true)
    {
        int read = await request.Body.ReadAsync(chunk.AsMemory(0, chunk.Length), request.HttpContext.RequestAborted);
        if (read == 0)
        {
            break;
        }

        totalRead += read;
        if (totalRead > maxBodyBytes)
        {
            return (false, default, PayloadTooLarge(
                "snapshot_too_large",
                $"Snapshot payload exceeds the maximum allowed size of {maxBodyBytes} bytes."));
        }

        buffer.Write(chunk, 0, read);
    }

    if (totalRead == 0)
    {
        return (false, default, BadRequest("invalid_json", "Request body must be a valid JSON object."));
    }

    buffer.Position = 0;
    try
    {
        T? value = await JsonSerializer.DeserializeAsync<T>(buffer, options, request.HttpContext.RequestAborted);
        if (value is null)
        {
            return (false, default, BadRequest("invalid_json", "Request body must be a valid JSON object."));
        }

        return (true, value, null);
    }
    catch (JsonException)
    {
        return (false, default, BadRequest("invalid_json", "Request body is not valid JSON."));
    }
}

static async Task<(bool Ok, T? Value, IResult? ErrorResult)> ReadRequiredJsonAsync<T>(
    HttpRequest request,
    JsonSerializerOptions options)
{
    try
    {
        T? value = await JsonSerializer.DeserializeAsync<T>(request.Body, options, request.HttpContext.RequestAborted);
        if (value is null)
        {
            return (false, default, BadRequest("invalid_json", "Request body must be a valid JSON object."));
        }

        return (true, value, null);
    }
    catch (JsonException)
    {
        return (false, default, BadRequest("invalid_json", "Request body is not valid JSON."));
    }
}

static async Task<(bool Ok, T? Value, IResult? ErrorResult)> ReadOptionalJsonAsync<T>(
    HttpRequest request,
    JsonSerializerOptions options)
{
    if (request.ContentLength == 0)
    {
        return (true, default, null);
    }

    if (request.ContentLength is null && string.IsNullOrWhiteSpace(request.ContentType))
    {
        return (true, default, null);
    }

    using var reader = new StreamReader(request.Body);
    string raw = await reader.ReadToEndAsync(request.HttpContext.RequestAborted);
    if (string.IsNullOrWhiteSpace(raw))
    {
        return (true, default, null);
    }

    try
    {
        T? value = JsonSerializer.Deserialize<T>(raw, options);
        return (true, value, null);
    }
    catch (JsonException)
    {
        return (false, default, BadRequest("invalid_json", "Request body is not valid JSON."));
    }
}

static bool IsValidConversationPage(ConversationPage? page)
{
    if (page is null || page.Status is not ("ready" or "unavailable") || page.NextCursor is { Length: > 512 } ||
        page.Messages is null || page.Messages.Count > 96)
    {
        return false;
    }

    foreach (ConversationMessage m in page.Messages)
    {
        if (m is null || string.IsNullOrEmpty(m.Id) || m.Id.Length > 256 ||
            m.Role is not ("user" or "assistant") ||
            m.Text is null || m.Text.Length > 48_000 ||
            m.Status is { Length: > 64 })
        {
            return false;
        }

        bool hasBlocks = m.Blocks is { Count: > 0 };
        if (string.IsNullOrWhiteSpace(m.Text) && !hasBlocks)
        {
            return false;
        }

        if (m.Blocks is not null)
        {
            if (m.Blocks.Count > 64) return false;
            foreach (ContentBlock block in m.Blocks)
            {
                if (!IsValidContentBlock(block)) return false;
            }
        }
    }

    return true;
}

static bool IsValidContentBlock(ContentBlock? block)
{
    if (block is null || block.Kind is not ("markdown" or "thinking" or "tool_call" or "command" or "file_diff" or "media" or "notice"))
    {
        return false;
    }

    if (block.Text is { Length: > 48_000 } ||
        block.Title is { Length: > 512 } ||
        block.Status is { Length: > 64 } ||
        block.Language is { Length: > 64 } ||
        block.Command is { Length: > 4_096 } ||
        block.Output is { Length: > 32_768 } ||
        block.Diff is { Length: > 32_768 })
    {
        return false;
    }

    if (block.Media is { } media)
    {
        if (string.IsNullOrWhiteSpace(media.MediaId) || media.MediaId.Length > 64 ||
            media.Kind is not ("image" or "video") ||
            string.IsNullOrWhiteSpace(media.FileName) || media.FileName.Length > 255 ||
            string.IsNullOrWhiteSpace(media.ContentType) || media.ContentType.Length > 64 ||
            media.SizeBytes < 0 ||
            media.PreviewMediaId is { Length: > 64 } ||
            media.Caption is { Length: > 512 } ||
            media.State is not (null or "ready" or "uploading" or "unavailable"))
        {
            return false;
        }
    }

    return true;
}

static bool TryNormalizeSpeechContentType(string? rawContentType, out string normalized)
{
    normalized = "audio/mp4";
    if (string.IsNullOrWhiteSpace(rawContentType))
    {
        return true;
    }

    string mediaType = rawContentType.Split(';', 2)[0].Trim().ToLowerInvariant();
    if (mediaType is "audio/mp4" or "audio/m4a" or "audio/x-m4a" or "audio/aac" or "audio/ogg" or "audio/webm" or "audio/wav" or "audio/x-wav" or "audio/mpeg" or "application/octet-stream")
    {
        normalized = mediaType;
        return true;
    }

    return false;
}

static async Task<(bool Ok, byte[]? Bytes, IResult? ErrorResult)> ReadBoundedBytesAsync(
    HttpRequest request,
    int maxBodyBytes)
{
    if (request.ContentLength.HasValue && request.ContentLength.Value > maxBodyBytes)
    {
        return (false, null, PayloadTooLarge(
            "payload_too_large",
            $"Request payload exceeds the maximum allowed size of {maxBodyBytes} bytes."));
    }

    using var buffer = new MemoryStream();
    byte[] chunk = new byte[16_384];
    int totalRead = 0;

    while (true)
    {
        int read = await request.Body.ReadAsync(chunk.AsMemory(0, chunk.Length), request.HttpContext.RequestAborted);
        if (read == 0) break;
        totalRead += read;
        if (totalRead > maxBodyBytes)
        {
            return (false, null, PayloadTooLarge(
                "payload_too_large",
                $"Request payload exceeds the maximum allowed size of {maxBodyBytes} bytes."));
        }
        buffer.Write(chunk, 0, read);
    }

    if (totalRead == 0)
    {
        return (false, null, BadRequest("invalid_request", "Audio payload must not be empty."));
    }

    return (true, buffer.ToArray(), null);
}

public partial class Program;
