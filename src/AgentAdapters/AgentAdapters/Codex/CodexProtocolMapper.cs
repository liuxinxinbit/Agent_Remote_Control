using System.Text;
using System.Text.Json;
using AgentAdapters.Models;
using AgentAdapters.Transport;

namespace AgentAdapters.Codex;

internal static class CodexProtocolMapper
{
    public static AdapterCapabilities ParseInitializeCapabilities(JsonElement result)
    {
        string? serverName = JsonRpcCodec.TryGetString(result, "userAgent", "serverName");
        string? serverVersion = JsonRpcCodec.TryGetString(result, "version", "serverVersion");
        string? protocolVersion = JsonRpcCodec.TryGetString(result, "protocolVersion");

        if (result.ValueKind == JsonValueKind.Object &&
            result.TryGetProperty("serverInfo", out JsonElement serverInfo) &&
            serverInfo.ValueKind == JsonValueKind.Object)
        {
            serverName ??= JsonRpcCodec.TryGetString(serverInfo, "name", "title");
            serverVersion ??= JsonRpcCodec.TryGetString(serverInfo, "version");
        }

        return new AdapterCapabilities(
            CanCreateSession: true,
            CanSendPrompt: true,
            CanStreamEvents: true,
            CanResumeSession: true,
            CanReadHistory: true,
            CanListSessions: true,
            CanInterruptTurn: true,
            CanSteerActiveTurn: true,
            SupportsServerRequests: true,
            ProtocolVersion: protocolVersion ?? "codex-app-server-v2",
            ServerName: serverName ?? "codex-app-server",
            ServerVersion: serverVersion,
            RawCapabilitiesJson: result.GetRawText());
    }

    public static string? ExtractThreadId(JsonElement result)
    {
        if (result.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (JsonRpcCodec.TryGetNestedString(result, "thread", "id", out string? nestedId) &&
            !string.IsNullOrWhiteSpace(nestedId))
        {
            return nestedId;
        }

        return JsonRpcCodec.TryGetString(result, "threadId", "id");
    }

    public static string? ExtractTurnId(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (JsonRpcCodec.TryGetNestedString(element, "turn", "id", out string? nestedId) &&
            !string.IsNullOrWhiteSpace(nestedId))
        {
            return nestedId;
        }

        return JsonRpcCodec.TryGetString(element, "turnId", "id");
    }

    public static TurnLifecycleState ParseTurnStatus(string? status)
    {
        if (string.IsNullOrWhiteSpace(status))
        {
            return TurnLifecycleState.Unknown;
        }

        return status.Trim().ToLowerInvariant() switch
        {
            "inprogress" or "in_progress" or "running" or "active" => TurnLifecycleState.Running,
            "completed" or "done" or "succeeded" => TurnLifecycleState.Completed,
            "interrupted" or "stopped" => TurnLifecycleState.Interrupted,
            "cancelled" or "canceled" => TurnLifecycleState.Cancelled,
            "failed" or "error" => TurnLifecycleState.Failed,
            "idle" => TurnLifecycleState.Idle,
            "waitingforapproval" or "waiting_for_approval" => TurnLifecycleState.WaitingForApproval,
            "waitingforinput" or "waiting_for_input" => TurnLifecycleState.WaitingForInput,
            _ => TurnLifecycleState.Unknown
        };
    }

    public static SessionStateSnapshot ParseThreadSnapshot(
        JsonElement result,
        string fallbackSessionId,
        string providerProfileId,
        string workspacePath,
        bool isReconnect,
        bool isAttachedToLiveStream)
    {
        string sessionId = ExtractThreadId(result) ?? fallbackSessionId;
        var locator = new SessionLocator(
            AgentProviderKind.Codex,
            providerProfileId,
            sessionId,
            Path.GetFullPath(workspacePath));

        var history = new List<TurnHistoryEntry>();
        ActiveTurnSnapshot? activeTurn = null;

        JsonElement threadEl = result.ValueKind == JsonValueKind.Object &&
                               result.TryGetProperty("thread", out JsonElement nestedThread) &&
                               nestedThread.ValueKind == JsonValueKind.Object
            ? nestedThread
            : result;

        if (threadEl.ValueKind == JsonValueKind.Object &&
            threadEl.TryGetProperty("turns", out JsonElement turnsEl) &&
            turnsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement turnEl in turnsEl.EnumerateArray())
            {
                if (turnEl.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                string turnId = JsonRpcCodec.TryGetString(turnEl, "id", "turnId") ?? Guid.NewGuid().ToString("N");
                string? statusStr = JsonRpcCodec.TryGetString(turnEl, "status");
                TurnLifecycleState state = ParseTurnStatus(statusStr);
                string? errorMsg = ExtractErrorMessage(turnEl);
                (string? userText, string? assistantSummary) = ExtractTurnTexts(turnEl);

                if (state is TurnLifecycleState.Running or TurnLifecycleState.WaitingForApproval or TurnLifecycleState.WaitingForInput)
                {
                    activeTurn = new ActiveTurnSnapshot(
                        NativeTurnId: turnId,
                        State: state,
                        StartedAtUtc: null,
                        IsAttachedToLiveStream: isAttachedToLiveStream,
                        ReconciledAfterReconnect: isReconnect);
                }
                else
                {
                    history.Add(new TurnHistoryEntry(
                        NativeTurnId: turnId,
                        State: state == TurnLifecycleState.Unknown ? TurnLifecycleState.Completed : state,
                        UserText: userText,
                        AssistantSummary: assistantSummary,
                        CompletedAtUtc: null,
                        ErrorMessage: errorMsg));
                }
            }
        }

        return new SessionStateSnapshot(
            Locator: locator,
            HistoryTurns: history,
            ActiveTurn: activeTurn,
            CapturedAtUtc: DateTimeOffset.UtcNow,
            IsReconciled: true);
    }

    public static string? ExtractErrorMessage(JsonElement container)
    {
        if (container.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (container.TryGetProperty("error", out JsonElement errorEl))
        {
            if (errorEl.ValueKind == JsonValueKind.String)
            {
                return errorEl.GetString();
            }

            if (errorEl.ValueKind == JsonValueKind.Object)
            {
                return JsonRpcCodec.TryGetString(errorEl, "message", "additionalDetails") ?? errorEl.GetRawText();
            }
        }

        return null;
    }

    public static string? ExtractAgentMessageText(JsonElement itemEl)
    {
        if (itemEl.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        string? directText = JsonRpcCodec.TryGetString(itemEl, "text");
        if (!string.IsNullOrEmpty(directText))
        {
            return directText;
        }

        if (itemEl.TryGetProperty("content", out JsonElement contentEl) && contentEl.ValueKind == JsonValueKind.Array)
        {
            var sb = new StringBuilder();
            foreach (JsonElement part in contentEl.EnumerateArray())
            {
                if (part.ValueKind == JsonValueKind.Object)
                {
                    string? text = JsonRpcCodec.TryGetString(part, "text");
                    if (!string.IsNullOrEmpty(text))
                    {
                        sb.Append(text);
                    }
                }
            }

            if (sb.Length > 0)
            {
                return sb.ToString();
            }
        }

        return null;
    }

    private static (string? UserText, string? AssistantSummary) ExtractTurnTexts(JsonElement turnEl)
    {
        if (!turnEl.TryGetProperty("items", out JsonElement itemsEl) || itemsEl.ValueKind != JsonValueKind.Array)
        {
            return (null, null);
        }

        string? userText = null;
        var assistantSb = new StringBuilder();

        foreach (JsonElement item in itemsEl.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            string? type = JsonRpcCodec.TryGetString(item, "type");
            if (string.Equals(type, "userMessage", StringComparison.OrdinalIgnoreCase))
            {
                userText ??= ExtractAgentMessageText(item);
            }
            else if (string.Equals(type, "agentMessage", StringComparison.OrdinalIgnoreCase))
            {
                string? text = ExtractAgentMessageText(item);
                if (!string.IsNullOrEmpty(text))
                {
                    assistantSb.Append(text);
                }
            }
        }

        string? assistantSummary = assistantSb.Length > 0 ? assistantSb.ToString() : null;
        return (userText, assistantSummary);
    }
}
