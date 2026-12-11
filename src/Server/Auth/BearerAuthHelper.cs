using Server.Data;
using Server.Models;

namespace Server.Auth;

public static class BearerAuthHelper
{
    public static (AuthenticatedDevice? Device, IResult? ErrorResult) Authenticate(
        HttpRequest request,
        SqliteStore store,
        DeviceRole requiredRole)
    {
        string? rawToken = ExtractBearerToken(request);
        if (rawToken is null)
        {
            return (null, Results.Json(
                new ErrorResponse("unauthorized", "Missing or malformed Bearer token."),
                statusCode: StatusCodes.Status401Unauthorized));
        }

        AuthenticatedDevice? device = store.AuthenticateToken(rawToken);
        if (device is null)
        {
            return (null, Results.Json(
                new ErrorResponse("unauthorized", "Invalid or revoked Bearer token."),
                statusCode: StatusCodes.Status401Unauthorized));
        }

        if (device.Role != requiredRole)
        {
            return (null, Results.Json(
                new ErrorResponse("forbidden", "This credential is not authorized for the requested endpoint."),
                statusCode: StatusCodes.Status403Forbidden));
        }

        if (requiredRole == DeviceRole.Phone && string.IsNullOrWhiteSpace(device.UserId))
        {
            return (null, Results.Json(
                new ErrorResponse("unauthorized", "Legacy phone credential is not bound to an account. Sign in and call /v1/auth/adopt-legacy."),
                statusCode: StatusCodes.Status401Unauthorized));
        }

        if (requiredRole == DeviceRole.Pc && string.IsNullOrWhiteSpace(device.PcId))
        {
            return (null, Results.Json(
                new ErrorResponse("unauthorized", "PC credential is missing a bound pcId."),
                statusCode: StatusCodes.Status401Unauthorized));
        }

        return (device, null);
    }

    internal static string? ExtractBearerToken(HttpRequest request)
    {
        if (!request.Headers.TryGetValue("Authorization", out var values))
        {
            return null;
        }

        string? header = values.ToString();
        if (string.IsNullOrWhiteSpace(header))
        {
            return null;
        }

        const string prefix = "Bearer ";
        if (!header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        string token = header[prefix.Length..].Trim();
        return string.IsNullOrEmpty(token) ? null : token;
    }
}
