using System.Text.Json;
using System.Text.Json.Nodes;
using AgentAdapters.Models;

namespace AgentAdapters.Abstractions;

public sealed record ServerRequestContext(
    AgentProviderKind Provider,
    string RequestId,
    string Method,
    JsonElement? Params,
    string? NativeSessionId,
    string? NativeTurnId);

public sealed record ServerRequestDecision(
    bool IsError,
    JsonNode? Result = null,
    int ErrorCode = -32601,
    string? ErrorMessage = null,
    string? Summary = null)
{
    public static ServerRequestDecision Succeed(JsonNode result, string? summary = null) =>
        new(false, result, 0, null, summary);

    public static ServerRequestDecision Fail(int errorCode, string errorMessage, string? summary = null) =>
        new(true, null, errorCode, errorMessage, summary ?? errorMessage);
}

public interface IServerRequestHandler
{
    Task<ServerRequestDecision> HandleAsync(
        ServerRequestContext context,
        CancellationToken cancellationToken);
}

public sealed class DefaultServerRequestHandler : IServerRequestHandler
{
    private readonly ServerRequestPolicy _policy;

    public DefaultServerRequestHandler(ServerRequestPolicy policy = ServerRequestPolicy.DeclineByDefault)
    {
        _policy = policy;
    }

    public Task<ServerRequestDecision> HandleAsync(
        ServerRequestContext context,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        return Task.FromResult(context.Provider switch
        {
            AgentProviderKind.Codex => HandleCodexRequest(context),
            AgentProviderKind.Antigravity => HandleAntigravityRequest(context),
            _ => ServerRequestDecision.Fail(-32601, $"Unsupported server request '{context.Method}'.")
        });
    }

    private ServerRequestDecision HandleCodexRequest(ServerRequestContext context)
    {
        bool accept = _policy == ServerRequestPolicy.AcceptForDiagnostics;

        if (context.Method is "item/commandExecution/requestApproval"
            or "item/fileChange/requestApproval"
            or "execCommandApproval"
            or "applyPatchApproval")
        {
            string decision = accept ? "accept" : "decline";
            var result = new JsonObject
            {
                ["decision"] = decision
            };
            return ServerRequestDecision.Succeed(result, $"Codex approval '{context.Method}' -> {decision}");
        }

        if (context.Method is "item/tool/requestUserInput")
        {
            var result = new JsonObject
            {
                ["answers"] = new JsonObject()
            };
            return ServerRequestDecision.Succeed(result, "Codex user input request returned empty answers.");
        }

        return ServerRequestDecision.Fail(
            -32601,
            $"Server request '{context.Method}' is not handled by the local diagnostic adapter.");
    }

    private ServerRequestDecision HandleAntigravityRequest(ServerRequestContext context)
    {
        if (context.Method is "session/request_permission")
        {
            bool accept = _policy == ServerRequestPolicy.AcceptForDiagnostics;
            string? selectedOptionId = TryPickAcpPermissionOption(context.Params, accept);

            JsonObject outcome = selectedOptionId is not null
                ? new JsonObject
                {
                    ["outcome"] = "selected",
                    ["optionId"] = selectedOptionId
                }
                : new JsonObject
                {
                    ["outcome"] = "cancelled"
                };

            var result = new JsonObject
            {
                ["outcome"] = outcome
            };

            string summary = selectedOptionId is not null
                ? $"ACP permission selected option '{selectedOptionId}'"
                : "ACP permission cancelled by default policy";
            return ServerRequestDecision.Succeed(result, summary);
        }

        if (context.Method.StartsWith("fs/", StringComparison.Ordinal) ||
            context.Method.StartsWith("terminal/", StringComparison.Ordinal))
        {
            return ServerRequestDecision.Fail(
                -32601,
                $"Client capability for '{context.Method}' is intentionally disabled; tool permissions remain managed by the tool itself.");
        }

        return ServerRequestDecision.Fail(
            -32601,
            $"ACP server request '{context.Method}' is not supported by this adapter.");
    }

    private static string? TryPickAcpPermissionOption(JsonElement? parameters, bool accept)
    {
        if (parameters is null || parameters.Value.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (!parameters.Value.TryGetProperty("options", out JsonElement optionsEl) ||
            optionsEl.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        string? preferredKind = accept ? "allow_once" : "reject_once";
        string? fallbackKind = accept ? "allow_always" : "reject_always";
        string? fallbackOptionId = null;

        foreach (JsonElement option in optionsEl.EnumerateArray())
        {
            if (option.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            string? optionId = option.TryGetProperty("optionId", out JsonElement idEl) && idEl.ValueKind == JsonValueKind.String
                ? idEl.GetString()
                : null;
            string? kind = option.TryGetProperty("kind", out JsonElement kindEl) && kindEl.ValueKind == JsonValueKind.String
                ? kindEl.GetString()
                : null;

            if (string.IsNullOrWhiteSpace(optionId))
            {
                continue;
            }

            if (string.Equals(kind, preferredKind, StringComparison.OrdinalIgnoreCase))
            {
                return optionId;
            }

            if (fallbackOptionId is null &&
                string.Equals(kind, fallbackKind, StringComparison.OrdinalIgnoreCase))
            {
                fallbackOptionId = optionId;
            }
        }

        return fallbackOptionId;
    }
}
