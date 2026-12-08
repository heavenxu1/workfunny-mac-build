using System.Text.Json;
using WorkFunny.Contracts.Protocol;

namespace WorkFunny.Engine.Tests;

public sealed class RpcModelsTests
{
    [Fact]
    public void RpcRequest_Roundtrip_PreservesFields()
    {
        var json = """{"type":"req","id":"req_01","method":"app.saveSettings","params":{"theme":"obsidian-jade"}}""";
        var req = JsonSerializer.Deserialize<RpcRequest>(json, RpcJsonOptions.Default);

        Assert.NotNull(req);
        Assert.Equal("req", req.Type);
        Assert.Equal("req_01", req.Id);
        Assert.Equal("app.saveSettings", req.Method);
        Assert.True(req.Params.HasValue);
        Assert.Equal("obsidian-jade", req.Params.Value.GetProperty("theme").GetString());
    }

    [Fact]
    public void RpcResponse_SuccessAndFail_SerializeExpectedShape()
    {
        var okJson = JsonSerializer.Serialize(RpcResponse.Success("r1", new { count = 2 }), RpcJsonOptions.Default);
        using var okDoc = JsonDocument.Parse(okJson);
        Assert.Equal("res", okDoc.RootElement.GetProperty("type").GetString());
        Assert.Equal("r1", okDoc.RootElement.GetProperty("id").GetString());
        Assert.True(okDoc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal(2, okDoc.RootElement.GetProperty("data").GetProperty("count").GetInt32());
        Assert.False(okDoc.RootElement.TryGetProperty("error", out _));

        var errJson = JsonSerializer.Serialize(RpcResponse.Fail("r2", "INSUFFICIENT_CREDITS", "No credits"), RpcJsonOptions.Default);
        using var errDoc = JsonDocument.Parse(errJson);
        Assert.Equal("res", errDoc.RootElement.GetProperty("type").GetString());
        Assert.False(errDoc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal("INSUFFICIENT_CREDITS", errDoc.RootElement.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public void RpcEvent_Create_SerializesExpectedShape()
    {
        var evt = RpcEvent.Create("chat.delta", new { sessionId = "s1", text = "hi" });
        var json = JsonSerializer.Serialize(evt, RpcJsonOptions.Default);
        using var doc = JsonDocument.Parse(json);

        Assert.Equal("evt", doc.RootElement.GetProperty("type").GetString());
        Assert.Equal("chat.delta", doc.RootElement.GetProperty("event").GetString());
        Assert.Equal("hi", doc.RootElement.GetProperty("payload").GetProperty("text").GetString());
    }
}
