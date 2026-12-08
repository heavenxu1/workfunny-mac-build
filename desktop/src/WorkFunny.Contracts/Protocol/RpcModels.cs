using System.Text.Json;
using System.Text.Json.Serialization;

namespace WorkFunny.Contracts.Protocol;

public static class RpcJsonOptions
{
    public static readonly JsonSerializerOptions Default = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
}

public sealed record RpcRequest(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("method")] string Method,
    [property: JsonPropertyName("params")] JsonElement? Params = null);

public sealed record RpcError(
    [property: JsonPropertyName("code")] string Code,
    [property: JsonPropertyName("message")] string Message,
    [property: JsonPropertyName("details")] object? Details = null);

public sealed record RpcResponse(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("ok")] bool Ok,
    [property: JsonPropertyName("data")] object? Data = null,
    [property: JsonPropertyName("error")] RpcError? Error = null)
{
    public static RpcResponse Success(string id, object? data = null)
        => new("res", id, true, data, null);

    public static RpcResponse Fail(string id, string code, string message, object? details = null)
        => new("res", id, false, null, new RpcError(code, message, details));
}

public sealed record RpcEvent(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("event")] string Event,
    [property: JsonPropertyName("payload")] object? Payload = null)
{
    public static RpcEvent Create(string eventName, object? payload = null)
        => new("evt", eventName, payload);
}
