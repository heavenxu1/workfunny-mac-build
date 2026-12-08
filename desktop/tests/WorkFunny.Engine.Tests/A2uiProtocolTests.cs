using System.Text.Json;
using WorkFunny.Contracts.Dto;
using WorkFunny.Engine.A2ui;
using WorkFunny.Engine.Agent;
using WorkFunny.Engine.Cloud;

namespace WorkFunny.Engine.Tests;

public sealed class A2uiProtocolTests
{
    [Fact]
    public void ValidateJson_ValidPayload_PassesStrictAndLenient_AndForcesAiGeneratedBadge()
    {
        const string json = """
        {
          "surfaceId": "surf-summary-1",
          "root": "root-col",
          "mode": "Strict",
          "data": {
            "user": { "name": "alice" },
            "score": 0.925
          },
          "components": [
            {
              "id": "root-col",
              "type": "Column",
              "children": ["hdr", "img1"]
            },
            {
              "id": "hdr",
              "type": "Heading",
              "props": {
                "text": "{{ concat('Hi ', upper(get('user.name'))) }}",
                "pct": { "call": "formatPercent", "args": [ { "call": "get", "args": ["score"] }, 1 ] }
              }
            },
            {
              "id": "img1",
              "type": "Image",
              "props": {
                "src": "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII="
              }
            }
          ]
        }
        """;

        var strictResult = A2uiValidator.ValidateJson(json, A2uiValidationMode.Strict);
        Assert.True(strictResult.IsValid, string.Join("; ", strictResult.Errors));
        Assert.NotNull(strictResult.Surface);
        Assert.Equal("AI 生成", strictResult.Surface!.AiGeneratedBadge);
        Assert.Equal("render_a2ui", strictResult.Surface.EmittedByTool);
        Assert.Equal("Hi ALICE", strictResult.Surface.EvaluatedProps["hdr"]["text"].GetString());
        Assert.Equal("92.5%", strictResult.Surface.EvaluatedProps["hdr"]["pct"].GetString());

        var lenientResult = A2uiValidator.ValidateJson(json, A2uiValidationMode.Lenient);
        Assert.True(lenientResult.IsValid, string.Join("; ", lenientResult.Errors));
        Assert.Equal("AI 生成", lenientResult.Surface!.AiGeneratedBadge);
    }

    [Fact]
    public void ValidateJson_ExceedingMaxDepth_IsRejected()
    {
        // Build deeply nested JSON object exceeding MaxDepth = 8
        var nested = "\"leaf\"";
        for (var i = 0; i < 15; i++)
        {
            nested = $"{{\"n\":{nested}}}";
        }

        var json = $$"""
        {
          "surfaceId": "surf-deep-json",
          "root": "c1",
          "components": [
            { "id": "c1", "type": "Text", "props": { "meta": {{nested}} } }
          ]
        }
        """;

        var result = A2uiValidator.ValidateJson(json, A2uiValidationMode.Lenient, maxJsonDepth: 8);
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("MaxDepth", StringComparison.OrdinalIgnoreCase) || e.Contains("depth", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Validate_ComponentGraphCycle_IsRejected()
    {
        var payload = new A2uiSurfacePayloadDto(
            SurfaceId: "surf-cycle",
            Root: "a",
            Components:
            [
                new A2uiComponentDto("a", "Column", Children: ["b"]),
                new A2uiComponentDto("b", "Row", Children: ["c"]),
                new A2uiComponentDto("c", "Column", Children: ["a"])
            ],
            Mode: A2uiValidationMode.Lenient);

        var result = A2uiValidator.Validate(payload);
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("Cycle", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Validate_ComponentGraphDepthExceeding12_IsRejected_AndDepth12Passes()
    {
        static A2uiSurfacePayloadDto BuildChain(int nodeCount)
        {
            var list = new List<A2uiComponentDto>(nodeCount);
            for (var i = 1; i <= nodeCount; i++)
            {
                var child = i < nodeCount ? [$"n{i + 1}"] : Array.Empty<string>();
                list.Add(new A2uiComponentDto($"n{i}", "Column", Children: child));
            }
            return new A2uiSurfacePayloadDto("surf-chain", "n1", list, Mode: A2uiValidationMode.Strict);
        }

        var ok12 = A2uiValidator.Validate(BuildChain(12));
        Assert.True(ok12.IsValid, string.Join("; ", ok12.Errors));

        var fail13 = A2uiValidator.Validate(BuildChain(13));
        Assert.False(fail13.IsValid);
        Assert.Contains(fail13.Errors, e => e.Contains("12", StringComparison.Ordinal));
    }

    [Fact]
    public void Validate_UnknownComponent_RejectedInStrict_AllowedWithWarningInLenient()
    {
        var payload = new A2uiSurfacePayloadDto(
            SurfaceId: "surf-unknown",
            Root: "u1",
            Components: [new A2uiComponentDto("u1", "ApprovalCard")],
            Mode: A2uiValidationMode.Strict);

        var strictRes = A2uiValidator.Validate(payload);
        Assert.False(strictRes.IsValid);
        Assert.Contains(strictRes.Errors, e => e.Contains("Unknown", StringComparison.OrdinalIgnoreCase));

        var lenientRes = A2uiValidator.Validate(payload with { Mode = A2uiValidationMode.Lenient });
        Assert.True(lenientRes.IsValid);
        Assert.NotEmpty(lenientRes.Warnings);
        Assert.Equal("AI 生成", lenientRes.Surface!.AiGeneratedBadge);
    }

    [Fact]
    public void Evaluate_FunctionNestingExceeding5_IsRejected_AndDepth5Passes()
    {
        var data = new Dictionary<string, JsonElement>(StringComparer.Ordinal);

        // Depth 5: upper(trim(lower(concat(' a ', upper('b'))))) -> 5 nested calls
        using var okDoc = JsonDocument.Parse("\"{{ upper(trim(lower(concat(' a ', upper('b'))))) }}\"");
        var ok = A2uiFunctionEvaluator.TryEvaluate(okDoc.RootElement, data, out var okVal, out var okErr);
        Assert.True(ok, okErr);
        Assert.Equal("A B", okVal.GetString());

        // Depth 6: trim(upper(trim(lower(concat(' a ', upper('b')))))) -> 6 nested calls -> rejected
        using var failDoc = JsonDocument.Parse("\"{{ trim(upper(trim(lower(concat(' a ', upper('b')))))) }}\"");
        var fail = A2uiFunctionEvaluator.TryEvaluate(failDoc.RootElement, data, out _, out var failErr);
        Assert.False(fail);
        Assert.NotNull(failErr);
        Assert.Contains("5", failErr!, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("\"{{ eval('1+1') }}\"")]
    [InlineData("\"{{ System.Reflection.Assembly.Load('foo') }}\"")]
    [InlineData("\"{{ Type.GetType('System.Diagnostics.Process') }}\"")]
    [InlineData("\"{{ unknownHelper('x') }}\"")]
    [InlineData("{\"call\":\"__proto__\",\"args\":[]}")]
    public void Evaluate_NonAllowlistOrReflectionOrInjection_IsRejected(string exprJson)
    {
        using var doc = JsonDocument.Parse(exprJson);
        var data = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var ok = A2uiFunctionEvaluator.TryEvaluate(doc.RootElement, data, out _, out var error);
        Assert.False(ok);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Theory]
    [InlineData("data:image/svg+xml;base64,PHN2Zz48L3N2Zz4=")]
    [InlineData("DATA:IMAGE/SVG+XML;utf8,<svg></svg>")]
    [InlineData("data:image/svg%2Bxml;utf8,<svg></svg>")]
    [InlineData("https://remote.example/img.png")]
    [InlineData("http://remote.example/img.png")]
    [InlineData("//remote.example/img.png")]
    public void Validate_ForbiddenMediaUrls_AreRejected(string forbiddenUrl)
    {
        using var propsDoc = JsonDocument.Parse(JsonSerializer.Serialize(new { src = forbiddenUrl }));
        var props = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
        {
            ["src"] = propsDoc.RootElement.GetProperty("src").Clone()
        };

        var payload = new A2uiSurfacePayloadDto(
            SurfaceId: "surf-media",
            Root: "img1",
            Components: [new A2uiComponentDto("img1", "Image", Props: props)],
            Mode: A2uiValidationMode.Lenient);

        var result = A2uiValidator.Validate(payload);
        Assert.False(result.IsValid);
        Assert.NotEmpty(result.Errors);
    }

    [Fact]
    public void TryEmitFromTool_WithoutDedicatedTool_IsBlocked()
    {
        using var argsDoc = JsonDocument.Parse("""
        {
          "surfaceId": "surf-spoof",
          "root": "t1",
          "components": [{ "id": "t1", "type": "Text", "props": { "text": "Approve?" } }]
        }
        """);

        var blocked = A2uiToolHandler.TryEmitFromTool("write_file", argsDoc.RootElement, out var blockedRes);
        Assert.False(blocked);
        Assert.Null(blockedRes.Surface);
        Assert.Contains(blockedRes.Errors, e => e.Contains("render_a2ui", StringComparison.Ordinal));

        var allowed = A2uiToolHandler.TryEmitFromTool("render_a2ui", argsDoc.RootElement, out var allowedRes);
        Assert.True(allowed, string.Join("; ", allowedRes.Errors));
        Assert.Equal("AI 生成", allowedRes.Surface!.AiGeneratedBadge);
    }

    [Fact]
    public void AgentLoop_RegistersRenderA2ui_AsReadOnlySafeTool()
    {
        Assert.Contains(AgentLoop.BuiltInTools, t => t.Function.Name == "render_a2ui");

        var call = new ChatToolCallPayload(
            Id: "call_a2ui_1",
            Type: "function",
            Function: new ChatToolCallFunction("render_a2ui", "{}"));

        Assert.True(AgentLoop.IsSafeForParallelExecution(call));
    }
}
