using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using WorkFunny.Engine.Lsp;
using WorkFunny.Engine.Lsp.Protocol;
using LspRange = WorkFunny.Engine.Lsp.Protocol.Range;

var mode = "happy";
for (var i = 0; i < args.Length - 1; i++)
{
    if (args[i] == "--mode")
    {
        mode = args[i + 1];
    }
}

using var stdin = Console.OpenStandardInput();
using var stdout = Console.OpenStandardOutput();
using var stderr = Console.OpenStandardError();
using var writeLock = new SemaphoreSlim(1, 1);

var shutdownRequested = false;
var diagAttempt = 0;
var canceledIds = new ConcurrentQueue<string>();
var pendingReverseResponses = new ConcurrentDictionary<JsonRpcId, TaskCompletionSource<JsonRpcResponse>>();
var reverseReqSeq = 0;
var initializedSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

if (string.Equals(mode, "stderr-blast", StringComparison.OrdinalIgnoreCase))
{
    await BlastStderrAsync(stderr, 192 * 1024);
}

while (true)
{
    byte[]? frame;
    try
    {
        frame = await LspMessageFraming.ReadFrameAsync(stdin);
    }
    catch
    {
        return 1;
    }

    if (frame is null)
    {
        return shutdownRequested ? 0 : 1;
    }

    var msg = JsonSerializer.Deserialize(frame, LspJsonSerializerContext.Default.JsonRpcMessage);
    if (msg is null)
    {
        continue;
    }

    if (msg.IsResponse && msg.Id.HasValue)
    {
        if (pendingReverseResponses.TryRemove(msg.Id.Value, out var tcs))
        {
            tcs.TrySetResult(new JsonRpcResponse
            {
                Id = msg.Id.Value,
                Result = msg.Result,
                Error = msg.Error
            });
        }
        continue;
    }

    if (msg.IsNotification)
    {
        if (msg.Method == "initialized")
        {
            initializedSignal.TrySetResult();
            if (string.Equals(mode, "stdin-hang", StringComparison.OrdinalIgnoreCase))
            {
                // Intentionally stop reading stdin so client writer pipe fills and times out.
                await Task.Delay(TimeSpan.FromSeconds(60));
                return 0;
            }
        }
        else if (msg.Method == "$/cancelRequest" && msg.Params.HasValue)
        {
            var cancel = msg.Params.Value.Deserialize(LspJsonSerializerContext.Default.CancelParams);
            if (cancel is not null)
            {
                canceledIds.Enqueue(cancel.Id.ToString());
            }
        }
        else if (msg.Method == "exit")
        {
            return shutdownRequested ? 0 : 1;
        }

        continue;
    }

    if (!msg.IsRequest || !msg.Id.HasValue || msg.Method is null)
    {
        continue;
    }

    var reqId = msg.Id.Value;
    var method = msg.Method;
    var reqParams = msg.Params;

    if (method == "initialize")
    {
        if (string.Equals(mode, "stderr-blast", StringComparison.OrdinalIgnoreCase))
        {
            await BlastStderrAsync(stderr, 64 * 1024);
        }

        var initParams = reqParams?.Deserialize(LspJsonSerializerContext.Default.InitializeParams);
        var hasUtf16 = initParams?.Capabilities.General.PositionEncodings
            .Contains("utf-16", StringComparer.OrdinalIgnoreCase) ?? false;

        var result = new InitializeResult
        {
            Capabilities = new ServerCapabilities
            {
                PositionEncoding = hasUtf16 ? "utf-16" : "utf-8",
                HoverProvider = JsonDocument.Parse("true").RootElement.Clone(),
                DefinitionProvider = JsonDocument.Parse("true").RootElement.Clone(),
                DiagnosticProvider = JsonDocument.Parse("{\"interFileDependencies\":false,\"workspaceDiagnostics\":false}").RootElement.Clone()
            },
            ServerInfo = new LspServerInfo { Name = "WorkFunny.Lsp.MockServer", Version = "1.0.0" }
        };

        await SendResponseAsync(reqId, LspJsonSerializerContext.SerializeToElement(result, LspJsonSerializerContext.Default.InitializeResult));
        continue;
    }

    if (method == "shutdown")
    {
        shutdownRequested = true;
        await SendResponseAsync(reqId, null);
        continue;
    }

    // Handle remaining requests concurrently so reverse requests and $/cancelRequest can be read while a request is active.
    _ = Task.Run(() => HandleRequestAsync(reqId, method, reqParams));
}

async Task HandleRequestAsync(JsonRpcId reqId, string method, JsonElement? reqParams)
{
    try
    {
        if (method == "textDocument/hover")
        {
            if (string.Equals(mode, "stderr-blast", StringComparison.OrdinalIgnoreCase))
            {
                await BlastStderrAsync(stderr, 64 * 1024);
            }

            string extra = string.Empty;
            if (string.Equals(mode, "reverse-request", StringComparison.OrdinalIgnoreCase))
            {
                var revId = new JsonRpcId($"rev-{Interlocked.Increment(ref reverseReqSeq)}");
                var tcs = new TaskCompletionSource<JsonRpcResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
                pendingReverseResponses[revId] = tcs;

                var cfgParams = new ConfigurationParams
                {
                    Items = [new ConfigurationItem { Section = "workfunny.mock" }]
                };

                await SendRequestToClientAsync(
                    revId,
                    "workspace/configuration",
                    LspJsonSerializerContext.SerializeToElement(cfgParams, LspJsonSerializerContext.Default.ConfigurationParams));

                var revResp = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(10));
                var revText = revResp.Result?.GetRawText() ?? "null";
                extra = $"|reverse={revText}";
            }
            else if (string.Equals(mode, "cancel-and-retry", StringComparison.OrdinalIgnoreCase))
            {
                extra = $"|canceled={string.Join(",", canceledIds.ToArray())}";
            }

            var hover = new Hover
            {
                Contents = LspJsonSerializerContext.SerializeToElement(
                    new MarkupContent { Kind = "markdown", Value = $"mock-hover:{mode}{extra}" },
                    LspJsonSerializerContext.Default.MarkupContent)
            };

            await SendResponseAsync(reqId, LspJsonSerializerContext.SerializeToElement(hover, LspJsonSerializerContext.Default.Hover));
            return;
        }

        if (method == "textDocument/definition")
        {
            if (string.Equals(mode, "cancel-and-retry", StringComparison.OrdinalIgnoreCase))
            {
                await Task.Delay(500);
                await SendErrorAsync(reqId, LspErrorCodes.RequestCancelled, "Request was cancelled.");
                return;
            }

            var posParams = reqParams?.Deserialize(LspJsonSerializerContext.Default.TextDocumentPositionParams);
            var locs = new[]
            {
                new Location
                {
                    Uri = posParams?.TextDocument.Uri ?? "file:///unknown",
                    Range = new LspRange(new Position(0, 0), new Position(0, 5))
                }
            };
            await SendResponseAsync(reqId, LspJsonSerializerContext.SerializeToElement(locs, LspJsonSerializerContext.Default.LocationArray));
            return;
        }

        if (method == "textDocument/diagnostic")
        {
            var diagParams = reqParams?.Deserialize(LspJsonSerializerContext.Default.DocumentDiagnosticParams);
            if (string.Equals(diagParams?.PreviousResultId, "slow-pull", StringComparison.Ordinal))
            {
                await Task.Delay(250);
            }

            if (string.Equals(mode, "cancel-and-retry", StringComparison.OrdinalIgnoreCase))
            {
                var attempt = Interlocked.Increment(ref diagAttempt);
                if (attempt == 1)
                {
                    await SendErrorAsync(reqId, LspErrorCodes.ServerCancelled, "Transient server cancellation.");
                    return;
                }
            }

            var report = new DocumentDiagnosticReport
            {
                Kind = "full",
                ResultId = $"diag-{Interlocked.Increment(ref diagAttempt)}",
                Items =
                [
                    new Diagnostic
                    {
                        Severity = DiagnosticSeverity.Error,
                        Source = "mock-lsp",
                        Message = "Mock diagnostic error",
                        Range = new LspRange(new Position(0, 0), new Position(0, 3))
                    }
                ]
            };

            await SendResponseAsync(reqId, LspJsonSerializerContext.SerializeToElement(report, LspJsonSerializerContext.Default.DocumentDiagnosticReport));
            return;
        }

        if (method == "textDocument/completion")
        {
            if (string.Equals(mode, "cancel-and-retry", StringComparison.OrdinalIgnoreCase))
            {
                await SendErrorAsync(reqId, LspErrorCodes.ContentModified, "Content modified.");
                return;
            }

            var list = new CompletionList { IsIncomplete = false, Items = [new CompletionItem { Label = "MockSymbol" }] };
            await SendResponseAsync(reqId, LspJsonSerializerContext.SerializeToElement(list, LspJsonSerializerContext.Default.CompletionList));
            return;
        }

        if (method == "workspace/symbol")
        {
            var symParams = reqParams?.Deserialize(LspJsonSerializerContext.Default.WorkspaceSymbolParams);
            if (string.Equals(symParams?.Query, "crash", StringComparison.OrdinalIgnoreCase))
            {
                Environment.Exit(42);
                return;
            }

            if (string.Equals(symParams?.Query, "cancel", StringComparison.OrdinalIgnoreCase))
            {
                await SendErrorAsync(reqId, LspErrorCodes.RequestCancelled, "Request cancelled.");
                return;
            }

            await SendResponseAsync(reqId, LspJsonSerializerContext.SerializeToElement(Array.Empty<SymbolInformation>(), LspJsonSerializerContext.Default.SymbolInformationArray));
            return;
        }

        await SendErrorAsync(reqId, LspErrorCodes.MethodNotFound, $"Unknown method '{method}'.");
    }
    catch (Exception ex)
    {
        await SendErrorAsync(reqId, LspErrorCodes.InternalError, ex.Message);
    }
}

async Task SendResponseAsync(JsonRpcId id, JsonElement? result)
{
    var resp = new JsonRpcResponse { Id = id, Result = result };
    var bytes = JsonSerializer.SerializeToUtf8Bytes(resp, LspJsonSerializerContext.Default.JsonRpcResponse);
    await writeLock.WaitAsync();
    try
    {
        await LspMessageFraming.WriteFrameAsync(stdout, bytes);
    }
    finally
    {
        writeLock.Release();
    }
}

async Task SendErrorAsync(JsonRpcId id, int code, string message)
{
    var resp = new JsonRpcResponse
    {
        Id = id,
        Error = new LspJsonRpcError { Code = code, Message = message }
    };
    var bytes = JsonSerializer.SerializeToUtf8Bytes(resp, LspJsonSerializerContext.Default.JsonRpcResponse);
    await writeLock.WaitAsync();
    try
    {
        await LspMessageFraming.WriteFrameAsync(stdout, bytes);
    }
    finally
    {
        writeLock.Release();
    }
}

async Task SendRequestToClientAsync(JsonRpcId id, string method, JsonElement? @params)
{
    var req = new JsonRpcRequest { Id = id, Method = method, Params = @params };
    var bytes = JsonSerializer.SerializeToUtf8Bytes(req, LspJsonSerializerContext.Default.JsonRpcRequest);
    await writeLock.WaitAsync();
    try
    {
        await LspMessageFraming.WriteFrameAsync(stdout, bytes);
    }
    finally
    {
        writeLock.Release();
    }
}

static async Task BlastStderrAsync(Stream stderrStream, int totalBytes)
{
    var line = Encoding.UTF8.GetBytes("[mock-lsp stderr log] 0123456789abcdef0123456789abcdef0123456789abcdef\n");
    var written = 0;
    while (written < totalBytes)
    {
        await stderrStream.WriteAsync(line);
        written += line.Length;
    }
    await stderrStream.FlushAsync();
}
