using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentAdapters.Transport;

internal enum IncomingRpcKind
{
    Response,
    ServerRequest,
    Notification
}

internal sealed record IncomingRpcMessage(
    IncomingRpcKind Kind,
    string? IdKey,
    JsonElement? RawId,
    string? Method,
    JsonElement? Params,
    JsonElement? Result,
    JsonElement? Error,
    string RawJson);

internal static class JsonRpcCodec
{
    public static readonly JsonSerializerOptions CompactJsonOptions = new()
    {
        WriteIndented = false
    };

    public static string SerializeRequest(long id, string method, JsonNode? parameters)
    {
        var obj = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["method"] = method
        };

        if (parameters is not null)
        {
            obj["params"] = parameters.DeepClone();
        }

        return obj.ToJsonString(CompactJsonOptions);
    }

    public static string SerializeNotification(string method, JsonNode? parameters)
    {
        var obj = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = method
        };

        if (parameters is not null)
        {
            obj["params"] = parameters.DeepClone();
        }

        return obj.ToJsonString(CompactJsonOptions);
    }

    public static string SerializeServerResponse(JsonElement rawId, JsonNode? result)
    {
        var obj = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = JsonNode.Parse(rawId.GetRawText()),
            ["result"] = result?.DeepClone() ?? new JsonObject()
        };

        return obj.ToJsonString(CompactJsonOptions);
    }

    public static string SerializeServerError(JsonElement rawId, int code, string message)
    {
        var obj = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = JsonNode.Parse(rawId.GetRawText()),
            ["error"] = new JsonObject
            {
                ["code"] = code,
                ["message"] = message
            }
        };

        return obj.ToJsonString(CompactJsonOptions);
    }

    public static bool TryParse(string line, out IncomingRpcMessage? message, out string? error)
    {
        message = null;
        error = null;

        try
        {
            using JsonDocument doc = JsonDocument.Parse(line);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "JSON-RPC payload is not a JSON object.";
                return false;
            }

            bool hasId = root.TryGetProperty("id", out JsonElement idEl) &&
                         idEl.ValueKind is not JsonValueKind.Undefined and not JsonValueKind.Null;
            bool hasMethod = root.TryGetProperty("method", out JsonElement methodEl) &&
                             methodEl.ValueKind == JsonValueKind.String;

            string? idKey = hasId ? NormalizeId(idEl) : null;
            JsonElement? rawId = hasId ? idEl.Clone() : null;
            string? method = hasMethod ? methodEl.GetString() : null;

            JsonElement? parameters = root.TryGetProperty("params", out JsonElement paramsEl)
                ? paramsEl.Clone()
                : null;
            JsonElement? result = root.TryGetProperty("result", out JsonElement resultEl)
                ? resultEl.Clone()
                : null;
            JsonElement? rpcError = root.TryGetProperty("error", out JsonElement errorEl)
                ? errorEl.Clone()
                : null;

            IncomingRpcKind kind;
            if (hasMethod && hasId)
            {
                kind = IncomingRpcKind.ServerRequest;
            }
            else if (hasMethod)
            {
                kind = IncomingRpcKind.Notification;
            }
            else if (hasId)
            {
                kind = IncomingRpcKind.Response;
            }
            else
            {
                error = "JSON object has neither 'method' nor 'id'.";
                return false;
            }

            message = new IncomingRpcMessage(kind, idKey, rawId, method, parameters, result, rpcError, line);
            return true;
        }
        catch (JsonException ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public static string NormalizeId(JsonElement idElement) =>
        idElement.ValueKind switch
        {
            JsonValueKind.Number => idElement.GetRawText(),
            JsonValueKind.String => idElement.GetString() ?? string.Empty,
            _ => idElement.GetRawText()
        };

    public static string? TryGetString(JsonElement element, params string[] propertyNames)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (string name in propertyNames)
        {
            if (element.TryGetProperty(name, out JsonElement prop) && prop.ValueKind == JsonValueKind.String)
            {
                return prop.GetString();
            }
        }

        return null;
    }

    public static bool TryGetNestedString(JsonElement element, string outer, string inner, out string? value)
    {
        value = null;
        if (element.ValueKind == JsonValueKind.Object &&
            element.TryGetProperty(outer, out JsonElement outerEl) &&
            outerEl.ValueKind == JsonValueKind.Object &&
            outerEl.TryGetProperty(inner, out JsonElement innerEl) &&
            innerEl.ValueKind == JsonValueKind.String)
        {
            value = innerEl.GetString();
            return true;
        }

        return false;
    }
}
