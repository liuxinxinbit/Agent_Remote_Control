using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Encodings.Web;
using System.Text.Json;
using Arc.Protocol;
using PcClient.Core.Models;

namespace PcClient.Core.Networking;

public sealed class ServerApiException : Exception
{
    public HttpStatusCode? StatusCode { get; }

    public string? ErrorCode { get; }

    public ServerApiException(string message, HttpStatusCode? statusCode = null, string? errorCode = null, Exception? innerException = null)
        : base(message, innerException)
    {
        StatusCode = statusCode;
        ErrorCode = errorCode;
    }
}

/// <summary>
/// HTTP client for A01 + A03-S Server endpoints used by the PC client.
/// </summary>
public sealed class ServerApiClient : IDisposable
{
    private static readonly string? ConfiguredServerUrl = ReadServerUrl("ARC_DEFAULT_SERVER_URL");
    private static readonly string? PreviousServerUrl = ReadServerUrl("ARC_LEGACY_SERVER_URL");
    public static string DefaultServerUrl { get; } = ConfiguredServerUrl ?? "http://127.0.0.1:5080";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly JsonSerializerOptions SnapshotJsonOptions = new(JsonOptions)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
    private const int DefaultSnapshotByteLimit = 262_144;

    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly HttpClient _mediaHttpClient = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromMinutes(10)
    };

    public ServerApiClient(HttpClient? httpClient = null)
    {
        if (httpClient is null)
        {
            _httpClient = new HttpClient(new SocketsHttpHandler
            {
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
                ConnectTimeout = TimeSpan.FromSeconds(6),
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            })
            {
                Timeout = TimeSpan.FromSeconds(15)
            };
            _ownsHttpClient = true;
        }
        else
        {
            _httpClient = httpClient;
            _ownsHttpClient = false;
        }
    }

    public static string NormalizeBaseUrl(string serverBaseUrl)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverBaseUrl);
        string trimmed = serverBaseUrl.Trim().TrimEnd('/');
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException("Server URL must be a valid http:// or https:// absolute URL.", nameof(serverBaseUrl));
        }

        return MigrateServerUrl(trimmed);
    }

    private static string? ReadServerUrl(string variable) =>
        Environment.GetEnvironmentVariable(variable)?.Trim().TrimEnd('/') is { Length: > 0 } url ? url : null;

    public static string MigrateServerUrl(string value) =>
        ConfiguredServerUrl is not null && PreviousServerUrl is not null &&
        string.Equals(value.Trim().TrimEnd('/'), PreviousServerUrl, StringComparison.OrdinalIgnoreCase)
            ? ConfiguredServerUrl
            : value;

    public async Task<HealthResponse> CheckHealthAsync(string serverBaseUrl, CancellationToken cancellationToken = default)
    {
        string baseUrl = NormalizeBaseUrl(serverBaseUrl);
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/healthz");
        return await SendJsonAsync<HealthResponse>(request, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PairPcResponse> PairPcAsync(
        string serverBaseUrl,
        PairPcRequest payload,
        CancellationToken cancellationToken = default)
    {
        string baseUrl = NormalizeBaseUrl(serverBaseUrl);
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/v1/pair/pcs")
        {
            Content = JsonContent.Create(payload, options: JsonOptions)
        };

        return await SendJsonAsync<PairPcResponse>(request, cancellationToken).ConfigureAwait(false);
    }

    public async Task PutSnapshotAsync(
        string serverBaseUrl,
        string bearerToken,
        PutPcSnapshotRequest payload,
        CancellationToken cancellationToken = default)
    {
        string baseUrl = NormalizeBaseUrl(serverBaseUrl);
        using var request = CreateAuthenticatedRequest(HttpMethod.Put, $"{baseUrl}/v1/pc/snapshot", bearerToken);
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(payload, SnapshotJsonOptions);
        if (bytes.Length > DefaultSnapshotByteLimit)
        {
            // Keep the conversation list when the reply excerpts would exceed the server's snapshot limit.
            var summary = payload with
            {
                Sessions = payload.Sessions.Select(session => session with { LastText = null }).ToArray()
            };
            bytes = JsonSerializer.SerializeToUtf8Bytes(summary, SnapshotJsonOptions);
            if (bytes.Length > DefaultSnapshotByteLimit)
            {
                summary = summary with
                {
                    Sessions = summary.Sessions.Select(session => session.Title.Length <= 32 ? session :
                        session with { Title = session.Title[..(char.IsHighSurrogate(session.Title[31]) ? 31 : 32)] }).ToArray()
                };
                bytes = JsonSerializer.SerializeToUtf8Bytes(summary, SnapshotJsonOptions);
            }
        }
        request.Content = new ByteArrayContent(bytes);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        await SendNoContentOrJsonAsync(request, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ListPcCommandsResponse> GetPendingCommandsAsync(
        string serverBaseUrl,
        string bearerToken,
        CancellationToken cancellationToken = default,
        bool waitForChange = false)
    {
        string baseUrl = NormalizeBaseUrl(serverBaseUrl);
        string wait = waitForChange ? "?waitSeconds=8" : "";
        using var request = CreateAuthenticatedRequest(HttpMethod.Get, $"{baseUrl}/v1/pc/commands{wait}", bearerToken);
        return await SendJsonAsync<ListPcCommandsResponse>(request, cancellationToken).ConfigureAwait(false);
    }

    public async Task TouchSnapshotAsync(string serverUrl, string token, CancellationToken cancellationToken)
    {
        using var request = CreateAuthenticatedRequest(HttpMethod.Post, $"{serverUrl}/v1/pc/heartbeat", token);
        await SendNoContentOrJsonAsync(request, cancellationToken).ConfigureAwait(false);
    }

    private sealed record PendingConversationRead(ConversationReadRequest? Request);

    public async Task<ConversationReadRequest?> TakeConversationReadAsync(
        string serverUrl, string token, CancellationToken cancellationToken, bool waitForChange = false)
    {
        string wait = waitForChange ? "?waitSeconds=8" : "";
        using var request = CreateAuthenticatedRequest(HttpMethod.Get, $"{serverUrl}/v1/pc/history-requests{wait}", token);
        return (await SendJsonAsync<PendingConversationRead>(request, cancellationToken).ConfigureAwait(false)).Request;
    }

    public async Task SubmitConversationReadAsync(
        string serverUrl, string token, Guid requestId, ConversationPage page, CancellationToken cancellationToken)
    {
        using var request = CreateAuthenticatedRequest(HttpMethod.Put, $"{serverUrl}/v1/pc/history-requests/{requestId:D}", token);
        request.Content = JsonContent.Create(page, options: SnapshotJsonOptions);
        await SendNoContentOrJsonAsync(request, cancellationToken).ConfigureAwait(false);
    }

    private sealed record PendingSpeechRead(SpeechReadRequest? Request);

    public async Task<SpeechReadRequest?> TakeSpeechRequestAsync(
        string serverUrl, string token, CancellationToken cancellationToken, bool waitForChange = false)
    {
        string wait = waitForChange ? "?waitSeconds=12" : "";
        using var request = CreateAuthenticatedRequest(HttpMethod.Get, $"{serverUrl}/v1/pc/speech-requests{wait}", token);
        return (await SendJsonAsync<PendingSpeechRead>(request, cancellationToken).ConfigureAwait(false)).Request;
    }

    public async Task<byte[]> GetSpeechAudioAsync(
        string serverUrl, string token, Guid requestId, CancellationToken cancellationToken)
    {
        using var request = CreateAuthenticatedRequest(HttpMethod.Get, $"{serverUrl}/v1/pc/speech-requests/{requestId:D}/audio", token);
        using HttpResponseMessage response = await SendCoreAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            string body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            throw BuildApiException(response.StatusCode, body);
        }
        return await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task SubmitSpeechResultAsync(
        string serverUrl, string token, Guid requestId, SpeechTranscribeResult result, CancellationToken cancellationToken)
    {
        using var request = CreateAuthenticatedRequest(HttpMethod.Put, $"{serverUrl}/v1/pc/speech-requests/{requestId:D}", token);
        request.Content = JsonContent.Create(result, options: SnapshotJsonOptions);
        await SendNoContentOrJsonAsync(request, cancellationToken).ConfigureAwait(false);
    }

    public async Task PutResultMediaAsync(string serverBaseUrl, string bearerToken, Guid mediaId,
        string sessionId, string fileName, string contentType, Stream file, CancellationToken cancellationToken)
    {
        string baseUrl = NormalizeBaseUrl(serverBaseUrl);
        string query = $"sessionId={Uri.EscapeDataString(sessionId)}&fileName={Uri.EscapeDataString(fileName)}";
        using var request = CreateAuthenticatedRequest(HttpMethod.Put, $"{baseUrl}/v1/pc/media/{mediaId:D}?{query}", bearerToken);
        request.Content = new StreamContent(file);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue(contentType);

        using HttpResponseMessage response = await _mediaHttpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new ServerApiException($"Result media upload returned HTTP {(int)response.StatusCode}.", response.StatusCode);
        }
    }

    public async Task ReportDesktopWaitAsync(string serverBaseUrl, string bearerToken, string commandId,
        CancellationToken cancellationToken)
    {
        string baseUrl = NormalizeBaseUrl(serverBaseUrl);
        string encodedId = Uri.EscapeDataString(commandId);
        using var request = CreateAuthenticatedRequest(
            HttpMethod.Post, $"{baseUrl}/v1/pc/commands/{encodedId}/defer", bearerToken);
        await SendNoContentOrJsonAsync(request, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PcCommandDto> AcknowledgeCommandAsync(
        string serverBaseUrl,
        string bearerToken,
        string commandId,
        string? message = null,
        CancellationToken cancellationToken = default)
    {
        string baseUrl = NormalizeBaseUrl(serverBaseUrl);
        string encodedId = Uri.EscapeDataString(commandId);
        using var request = CreateAuthenticatedRequest(
            HttpMethod.Post,
            $"{baseUrl}/v1/pc/commands/{encodedId}/ack",
            bearerToken);
        request.Content = JsonContent.Create(new AckCommandRequest(message), options: JsonOptions);
        return await SendJsonAsync<PcCommandDto>(request, cancellationToken).ConfigureAwait(false);
    }

    public async Task SubmitCommandResultAsync(
        string serverBaseUrl,
        string bearerToken,
        string commandId,
        CommandResultRequest payload,
        CancellationToken cancellationToken = default)
    {
        string baseUrl = NormalizeBaseUrl(serverBaseUrl);
        string encodedId = Uri.EscapeDataString(commandId);
        using var request = CreateAuthenticatedRequest(
            HttpMethod.Post,
            $"{baseUrl}/v1/pc/commands/{encodedId}/result",
            bearerToken);
        request.Content = JsonContent.Create(payload, options: JsonOptions);
        await SendNoContentOrJsonAsync(request, cancellationToken).ConfigureAwait(false);
    }

    private static HttpRequestMessage CreateAuthenticatedRequest(HttpMethod method, string url, string bearerToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bearerToken);
        var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken.Trim());
        return request;
    }

    private async Task<T> SendJsonAsync<T>(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await SendCoreAsync(request, cancellationToken).ConfigureAwait(false);
        string body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            throw BuildApiException(response.StatusCode, body);
        }

        if (string.IsNullOrWhiteSpace(body))
        {
            throw new ServerApiException($"Server returned empty body for {request.Method} {request.RequestUri?.AbsolutePath}.", response.StatusCode);
        }

        try
        {
            T? parsed = JsonSerializer.Deserialize<T>(body, JsonOptions);
            if (parsed is null)
            {
                throw new ServerApiException($"Server returned null JSON for {request.Method} {request.RequestUri?.AbsolutePath}.", response.StatusCode);
            }

            return parsed;
        }
        catch (JsonException ex)
        {
            throw new ServerApiException(
                $"Failed to parse JSON response from {request.Method} {request.RequestUri?.AbsolutePath}: {ex.Message}",
                response.StatusCode,
                innerException: ex);
        }
    }

    private async Task SendNoContentOrJsonAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await SendCoreAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            string body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            throw BuildApiException(response.StatusCode, body);
        }
    }

    private async Task<HttpResponseMessage> SendCoreAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        try
        {
            if (_ownsHttpClient && request.RequestUri?.Scheme == Uri.UriSchemeHttps)
            {
                request.Version = HttpVersion.Version20;
                request.VersionPolicy = HttpVersionPolicy.RequestVersionOrLower;
            }

            return await _httpClient.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new ServerApiException($"Network error contacting server: {ex.Message}", ex.StatusCode, "network_error", ex);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ServerApiException("Request to server timed out.", null, "timeout", ex);
        }
    }

    private static ServerApiException BuildApiException(HttpStatusCode statusCode, string responseBody)
    {
        string? errorCode = null;
        string? message = null;

        if (!string.IsNullOrWhiteSpace(responseBody))
        {
            try
            {
                ErrorResponse? err = JsonSerializer.Deserialize<ErrorResponse>(responseBody, JsonOptions);
                if (err is not null)
                {
                    errorCode = err.Error;
                    message = err.Message;
                }
            }
            catch (JsonException)
            {
                // Fall back to raw status code.
            }
        }

        string formatted = !string.IsNullOrWhiteSpace(message)
            ? $"HTTP {(int)statusCode} ({errorCode ?? "error"}): {message}"
            : $"HTTP {(int)statusCode} ({statusCode})";

        return new ServerApiException(formatted, statusCode, errorCode);
    }

    public void Dispose()
    {
        _mediaHttpClient.Dispose();
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }
}
