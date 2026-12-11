using System.Text.Json;
using AgentAdapters.Models;
using AgentAdapters.Transport;

namespace AgentAdapters.Antigravity;

internal sealed record AcpNegotiatedFeatures(
    bool SupportsLoadSession,
    bool SupportsResumeSession,
    bool SupportsListSessions,
    string ProtocolVersion);

internal static class AntigravityProtocolMapper
{
    public static (AdapterCapabilities Capabilities, AcpNegotiatedFeatures Features) ParseInitializeResult(JsonElement result)
    {
        string protocolVersion = "1";
        if (result.ValueKind == JsonValueKind.Object &&
            result.TryGetProperty("protocolVersion", out JsonElement protoEl))
        {
            protocolVersion = protoEl.ValueKind == JsonValueKind.String
                ? protoEl.GetString() ?? "1"
                : protoEl.GetRawText();
        }

        string? serverName = null;
        string? serverVersion = null;
        if (result.ValueKind == JsonValueKind.Object &&
            result.TryGetProperty("agentInfo", out JsonElement agentInfo) &&
            agentInfo.ValueKind == JsonValueKind.Object)
        {
            serverName = JsonRpcCodec.TryGetString(agentInfo, "name", "title");
            serverVersion = JsonRpcCodec.TryGetString(agentInfo, "version");
        }

        bool loadSession = false;
        bool resumeSession = false;
        bool listSessions = false;

        if (result.ValueKind == JsonValueKind.Object &&
            result.TryGetProperty("agentCapabilities", out JsonElement agentCaps) &&
            agentCaps.ValueKind == JsonValueKind.Object)
        {
            if (agentCaps.TryGetProperty("loadSession", out JsonElement loadEl) &&
                loadEl.ValueKind == JsonValueKind.True)
            {
                loadSession = true;
            }

            if (agentCaps.TryGetProperty("sessionCapabilities", out JsonElement sessionCaps) &&
                sessionCaps.ValueKind == JsonValueKind.Object)
            {
                if (sessionCaps.TryGetProperty("resume", out JsonElement resumeEl) &&
                    resumeEl.ValueKind is not JsonValueKind.Null and not JsonValueKind.False and not JsonValueKind.Undefined)
                {
                    resumeSession = true;
                }

                if (sessionCaps.TryGetProperty("list", out JsonElement listEl) &&
                    listEl.ValueKind is not JsonValueKind.Null and not JsonValueKind.False and not JsonValueKind.Undefined)
                {
                    listSessions = true;
                }
            }
        }

        var capabilities = new AdapterCapabilities(
            CanCreateSession: true,
            CanSendPrompt: true,
            CanStreamEvents: true,
            CanResumeSession: loadSession || resumeSession,
            CanReadHistory: loadSession,
            CanListSessions: listSessions,
            CanInterruptTurn: true,
            CanSteerActiveTurn: false,
            SupportsServerRequests: true,
            ProtocolVersion: $"acp-v{protocolVersion}",
            ServerName: serverName ?? "agy-acp",
            ServerVersion: serverVersion,
            RawCapabilitiesJson: result.GetRawText());

        var features = new AcpNegotiatedFeatures(
            SupportsLoadSession: loadSession,
            SupportsResumeSession: resumeSession,
            SupportsListSessions: listSessions,
            ProtocolVersion: protocolVersion);

        return (capabilities, features);
    }

    public static TurnLifecycleState ParseStopReason(string? stopReason)
    {
        if (string.IsNullOrWhiteSpace(stopReason))
        {
            return TurnLifecycleState.Completed;
        }

        return stopReason.Trim().ToLowerInvariant() switch
        {
            "end_turn" or "max_tokens" or "max_turn_requests" => TurnLifecycleState.Completed,
            "cancelled" or "canceled" => TurnLifecycleState.Cancelled,
            "refusal" or "error" => TurnLifecycleState.Failed,
            _ => TurnLifecycleState.Completed
        };
    }

    public static string? ExtractUpdateText(JsonElement updateEl)
    {
        if (updateEl.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (updateEl.TryGetProperty("content", out JsonElement contentEl))
        {
            if (contentEl.ValueKind == JsonValueKind.Object)
            {
                string? text = JsonRpcCodec.TryGetString(contentEl, "text");
                if (!string.IsNullOrEmpty(text))
                {
                    return text;
                }
            }
            else if (contentEl.ValueKind == JsonValueKind.String)
            {
                return contentEl.GetString();
            }
        }

        return JsonRpcCodec.TryGetString(updateEl, "text", "delta");
    }
}
