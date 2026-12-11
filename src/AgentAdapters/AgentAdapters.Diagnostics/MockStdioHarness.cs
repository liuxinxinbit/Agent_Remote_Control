using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentAdapters.Diagnostics;

internal static class MockStdioHarness
{
    public static async Task<int> RunMockCodexAsync()
    {
        await Console.Error.WriteLineAsync("[mock-codex] started stdio server");

        string? line;
        int threadCounter = 0;
        int turnCounter = 0;
        var historyTurns = new Dictionary<string, List<(string TurnId, string Prompt, string Reply)>>(StringComparer.Ordinal);
        string? activeTurnId = null;
        string? activeThreadId = null;

        while ((line = await Console.In.ReadLineAsync()) is not null)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            using JsonDocument doc = JsonDocument.Parse(line);
            JsonElement root = doc.RootElement;

            bool hasMethod = root.TryGetProperty("method", out JsonElement methodEl) && methodEl.ValueKind == JsonValueKind.String;
            bool hasId = root.TryGetProperty("id", out JsonElement idEl) && idEl.ValueKind is not JsonValueKind.Null and not JsonValueKind.Undefined;

            if (!hasMethod)
            {
                // Response from client to a server-initiated request.
                continue;
            }

            string method = methodEl.GetString() ?? string.Empty;
            JsonElement? parameters = root.TryGetProperty("params", out JsonElement pEl) ? pEl : null;

            switch (method)
            {
                case "initialize":
                {
                    var result = new JsonObject
                    {
                        ["userAgent"] = "mock-codex-app-server/0.1",
                        ["protocolVersion"] = "codex-app-server-v2"
                    };
                    await WriteResponseAsync(idEl, result);
                    break;
                }

                case "initialized":
                    break;

                case "thread/start":
                {
                    string threadId = $"thr_mock_{++threadCounter}";
                    historyTurns[threadId] = new List<(string, string, string)>();
                    var result = new JsonObject
                    {
                        ["thread"] = new JsonObject
                        {
                            ["id"] = threadId,
                            ["turns"] = new JsonArray()
                        }
                    };
                    await WriteResponseAsync(idEl, result);
                    break;
                }

                case "thread/resume":
                case "thread/read":
                {
                    string threadId = parameters?.TryGetProperty("threadId", out JsonElement tidEl) == true
                        ? tidEl.GetString() ?? "thr_mock_1"
                        : "thr_mock_1";

                    var turnsArray = new JsonArray();
                    if (historyTurns.TryGetValue(threadId, out List<(string TurnId, string Prompt, string Reply)>? list))
                    {
                        foreach ((string tId, string prompt, string reply) in list)
                        {
                            turnsArray.Add(new JsonObject
                            {
                                ["id"] = tId,
                                ["status"] = "completed",
                                ["items"] = new JsonArray
                                {
                                    new JsonObject { ["type"] = "userMessage", ["text"] = prompt },
                                    new JsonObject { ["type"] = "agentMessage", ["text"] = reply }
                                }
                            });
                        }
                    }

                    if (activeThreadId == threadId && activeTurnId is not null)
                    {
                        turnsArray.Add(new JsonObject
                        {
                            ["id"] = activeTurnId,
                            ["status"] = "inProgress",
                            ["items"] = new JsonArray()
                        });
                    }

                    var result = new JsonObject
                    {
                        ["thread"] = new JsonObject
                        {
                            ["id"] = threadId,
                            ["turns"] = turnsArray
                        }
                    };
                    await WriteResponseAsync(idEl, result);
                    break;
                }

                case "turn/start":
                {
                    string threadId = parameters?.TryGetProperty("threadId", out JsonElement tidEl) == true
                        ? tidEl.GetString() ?? "thr_mock_1"
                        : "thr_mock_1";
                    string prompt = ExtractCodexPrompt(parameters);
                    string turnId = $"turn_mock_{++turnCounter}";
                    activeThreadId = threadId;
                    activeTurnId = turnId;

                    await WriteResponseAsync(idEl, new JsonObject
                    {
                        ["turn"] = new JsonObject
                        {
                            ["id"] = turnId,
                            ["status"] = "inProgress"
                        }
                    });

                    await WriteNotificationAsync("turn/started", new JsonObject
                    {
                        ["threadId"] = threadId,
                        ["turn"] = new JsonObject { ["id"] = turnId, ["status"] = "inProgress" }
                    });

                    if (prompt.Contains("TRIGGER_EXIT", StringComparison.Ordinal))
                    {
                        await Console.Error.WriteLineAsync("[mock-codex] simulating unexpected crash");
                        return 42;
                    }

                    if (prompt.Contains("TRIGGER_APPROVAL", StringComparison.Ordinal))
                    {
                        await WriteServerRequestAsync("srv-req-1", "item/commandExecution/requestApproval", new JsonObject
                        {
                            ["threadId"] = threadId,
                            ["turnId"] = turnId,
                            ["command"] = "echo diagnostic"
                        });

                        // Read client's explicit decision response before finishing the turn.
                        string? approvalReply = await Console.In.ReadLineAsync();
                        await Console.Error.WriteLineAsync($"[mock-codex] received approval reply: {approvalReply}");
                    }

                    if (prompt.Contains("WAIT_INTERRUPT", StringComparison.Ordinal))
                    {
                        // Wait for turn/interrupt request.
                        string? nextLine = await Console.In.ReadLineAsync();
                        if (!string.IsNullOrWhiteSpace(nextLine))
                        {
                            using JsonDocument intrDoc = JsonDocument.Parse(nextLine);
                            JsonElement intrRoot = intrDoc.RootElement;
                            if (intrRoot.TryGetProperty("id", out JsonElement intrId))
                            {
                                await WriteResponseAsync(intrId, new JsonObject());
                            }
                        }

                        activeTurnId = null;
                        activeThreadId = null;
                        await WriteNotificationAsync("turn/completed", new JsonObject
                        {
                            ["threadId"] = threadId,
                            ["turn"] = new JsonObject { ["id"] = turnId, ["status"] = "interrupted" }
                        });
                        break;
                    }

                    string reply = $"Echo from mock Codex: {prompt}";
                    await WriteNotificationAsync("item/agentMessage/delta", new JsonObject
                    {
                        ["threadId"] = threadId,
                        ["turnId"] = turnId,
                        ["itemId"] = $"item_{turnCounter}",
                        ["delta"] = "Echo from mock Codex: "
                    });
                    await WriteNotificationAsync("item/agentMessage/delta", new JsonObject
                    {
                        ["threadId"] = threadId,
                        ["turnId"] = turnId,
                        ["itemId"] = $"item_{turnCounter}",
                        ["delta"] = prompt
                    });

                    if (!historyTurns.TryGetValue(threadId, out List<(string, string, string)>? list))
                    {
                        list = new List<(string, string, string)>();
                        historyTurns[threadId] = list;
                    }
                    list.Add((turnId, prompt, reply));

                    activeTurnId = null;
                    activeThreadId = null;

                    await WriteNotificationAsync("turn/completed", new JsonObject
                    {
                        ["threadId"] = threadId,
                        ["turn"] = new JsonObject
                        {
                            ["id"] = turnId,
                            ["status"] = "completed"
                        }
                    });
                    break;
                }

                case "turn/interrupt":
                {
                    if (hasId)
                    {
                        await WriteResponseAsync(idEl, new JsonObject());
                    }

                    if (activeThreadId is not null && activeTurnId is not null)
                    {
                        string tId = activeTurnId;
                        string thId = activeThreadId;
                        activeTurnId = null;
                        activeThreadId = null;
                        await WriteNotificationAsync("turn/completed", new JsonObject
                        {
                            ["threadId"] = thId,
                            ["turn"] = new JsonObject { ["id"] = tId, ["status"] = "interrupted" }
                        });
                    }
                    break;
                }

                default:
                {
                    if (hasId)
                    {
                        await WriteErrorAsync(idEl, -32601, $"Mock Codex unknown method: {method}");
                    }
                    break;
                }
            }
        }

        return 0;
    }

    public static async Task<int> RunMockAcpAsync()
    {
        await Console.Error.WriteLineAsync("[mock-acp] started stdio server");

        string? line;
        int sessionCounter = 0;
        var history = new Dictionary<string, List<(string User, string Assistant)>>(StringComparer.Ordinal);

        while ((line = await Console.In.ReadLineAsync()) is not null)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            using JsonDocument doc = JsonDocument.Parse(line);
            JsonElement root = doc.RootElement;

            bool hasMethod = root.TryGetProperty("method", out JsonElement methodEl) && methodEl.ValueKind == JsonValueKind.String;
            bool hasId = root.TryGetProperty("id", out JsonElement idEl) && idEl.ValueKind is not JsonValueKind.Null and not JsonValueKind.Undefined;

            if (!hasMethod)
            {
                continue;
            }

            string method = methodEl.GetString() ?? string.Empty;
            JsonElement? parameters = root.TryGetProperty("params", out JsonElement pEl) ? pEl : null;

            switch (method)
            {
                case "initialize":
                {
                    var result = new JsonObject
                    {
                        ["protocolVersion"] = 1,
                        ["agentInfo"] = new JsonObject
                        {
                            ["name"] = "mock-agy-acp",
                            ["version"] = "0.1.0"
                        },
                        ["agentCapabilities"] = new JsonObject
                        {
                            ["loadSession"] = true,
                            ["promptCapabilities"] = new JsonObject
                            {
                                ["embeddedContext"] = true
                            },
                            ["sessionCapabilities"] = new JsonObject
                            {
                                ["list"] = new JsonObject(),
                                ["resume"] = new JsonObject()
                            }
                        }
                    };
                    await WriteResponseAsync(idEl, result);
                    break;
                }

                case "session/new":
                {
                    string sessionId = $"acp_sess_{++sessionCounter}";
                    history[sessionId] = new List<(string, string)>();
                    await WriteResponseAsync(idEl, new JsonObject
                    {
                        ["sessionId"] = sessionId
                    });
                    break;
                }

                case "session/load":
                {
                    string sessionId = parameters?.TryGetProperty("sessionId", out JsonElement sidEl) == true
                        ? sidEl.GetString() ?? "acp_sess_1"
                        : "acp_sess_1";

                    if (history.TryGetValue(sessionId, out List<(string User, string Assistant)>? turns))
                    {
                        foreach ((string user, string assistant) in turns)
                        {
                            await WriteNotificationAsync("session/update", new JsonObject
                            {
                                ["sessionId"] = sessionId,
                                ["update"] = new JsonObject
                                {
                                    ["sessionUpdate"] = "user_message_chunk",
                                    ["content"] = new JsonObject { ["type"] = "text", ["text"] = user }
                                }
                            });
                            await WriteNotificationAsync("session/update", new JsonObject
                            {
                                ["sessionId"] = sessionId,
                                ["update"] = new JsonObject
                                {
                                    ["sessionUpdate"] = "agent_message_chunk",
                                    ["content"] = new JsonObject { ["type"] = "text", ["text"] = assistant }
                                }
                            });
                        }
                    }

                    await WriteResponseAsync(idEl, new JsonObject());
                    break;
                }

                case "session/prompt":
                {
                    string sessionId = parameters?.TryGetProperty("sessionId", out JsonElement sidEl) == true
                        ? sidEl.GetString() ?? "acp_sess_1"
                        : "acp_sess_1";
                    string prompt = ExtractAcpPrompt(parameters);

                    if (prompt.Contains("TRIGGER_PERMISSION", StringComparison.Ordinal))
                    {
                        await WriteServerRequestAsync("acp-perm-1", "session/request_permission", new JsonObject
                        {
                            ["sessionId"] = sessionId,
                            ["options"] = new JsonArray
                            {
                                new JsonObject { ["optionId"] = "allow-1", ["name"] = "Allow once", ["kind"] = "allow_once" },
                                new JsonObject { ["optionId"] = "reject-1", ["name"] = "Reject once", ["kind"] = "reject_once" }
                            }
                        });

                        string? permReply = await Console.In.ReadLineAsync();
                        await Console.Error.WriteLineAsync($"[mock-acp] received permission reply: {permReply}");
                    }

                    if (prompt.Contains("WAIT_CANCEL", StringComparison.Ordinal))
                    {
                        // Wait for session/cancel notification.
                        _ = await Console.In.ReadLineAsync();
                        await WriteResponseAsync(idEl, new JsonObject
                        {
                            ["stopReason"] = "cancelled"
                        });
                        break;
                    }

                    string reply = $"Echo from mock ACP: {prompt}";
                    await WriteNotificationAsync("session/update", new JsonObject
                    {
                        ["sessionId"] = sessionId,
                        ["update"] = new JsonObject
                        {
                            ["sessionUpdate"] = "agent_message_chunk",
                            ["content"] = new JsonObject { ["type"] = "text", ["text"] = "Echo from mock ACP: " }
                        }
                    });
                    await WriteNotificationAsync("session/update", new JsonObject
                    {
                        ["sessionId"] = sessionId,
                        ["update"] = new JsonObject
                        {
                            ["sessionUpdate"] = "agent_message_chunk",
                            ["content"] = new JsonObject { ["type"] = "text", ["text"] = prompt }
                        }
                    });

                    if (!history.TryGetValue(sessionId, out List<(string, string)>? list))
                    {
                        list = new List<(string, string)>();
                        history[sessionId] = list;
                    }
                    list.Add((prompt, reply));

                    await WriteResponseAsync(idEl, new JsonObject
                    {
                        ["stopReason"] = "end_turn"
                    });
                    break;
                }

                case "session/cancel":
                    await Console.Error.WriteLineAsync("[mock-acp] received session/cancel");
                    break;

                default:
                {
                    if (hasId)
                    {
                        await WriteErrorAsync(idEl, -32601, $"Mock ACP unknown method: {method}");
                    }
                    break;
                }
            }
        }

        return 0;
    }

    private static string ExtractCodexPrompt(JsonElement? parameters)
    {
        if (parameters is JsonElement p &&
            p.ValueKind == JsonValueKind.Object &&
            p.TryGetProperty("input", out JsonElement inputEl) &&
            inputEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in inputEl.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object &&
                    item.TryGetProperty("text", out JsonElement textEl) &&
                    textEl.ValueKind == JsonValueKind.String)
                {
                    return textEl.GetString() ?? string.Empty;
                }
            }
        }

        return string.Empty;
    }

    private static string ExtractAcpPrompt(JsonElement? parameters)
    {
        if (parameters is JsonElement p &&
            p.ValueKind == JsonValueKind.Object &&
            p.TryGetProperty("prompt", out JsonElement promptEl) &&
            promptEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in promptEl.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object &&
                    item.TryGetProperty("text", out JsonElement textEl) &&
                    textEl.ValueKind == JsonValueKind.String)
                {
                    return textEl.GetString() ?? string.Empty;
                }
            }
        }

        return string.Empty;
    }

    private static async Task WriteResponseAsync(JsonElement id, JsonNode result)
    {
        var msg = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = JsonNode.Parse(id.GetRawText()),
            ["result"] = result
        };
        await Console.Out.WriteLineAsync(msg.ToJsonString());
        await Console.Out.FlushAsync();
    }

    private static async Task WriteErrorAsync(JsonElement id, int code, string message)
    {
        var msg = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = JsonNode.Parse(id.GetRawText()),
            ["error"] = new JsonObject
            {
                ["code"] = code,
                ["message"] = message
            }
        };
        await Console.Out.WriteLineAsync(msg.ToJsonString());
        await Console.Out.FlushAsync();
    }

    private static async Task WriteNotificationAsync(string method, JsonNode parameters)
    {
        var msg = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = method,
            ["params"] = parameters
        };
        await Console.Out.WriteLineAsync(msg.ToJsonString());
        await Console.Out.FlushAsync();
    }

    private static async Task WriteServerRequestAsync(string id, string method, JsonNode parameters)
    {
        var msg = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["method"] = method,
            ["params"] = parameters
        };
        await Console.Out.WriteLineAsync(msg.ToJsonString());
        await Console.Out.FlushAsync();
    }
}
