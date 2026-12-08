using System.Collections.Concurrent;
using System.Text.Json;
using WorkFunny.Contracts.Protocol;

namespace WorkFunny.Engine.Daemon;

/// <summary>
/// Full-duplex NDJSON bridge over stdin/stdout between the native macOS Swift shell and the .NET 10 Engine Daemon.
/// All protocol frames are single-line UTF-8 JSON written exclusively to stdout; diagnostics go to stderr/log files.
/// </summary>
public sealed class DaemonHostBridge : IRpcElevationConfirmService
{
    private readonly TextWriter _stdout;
    private readonly Lock _writeLock = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement?>> _pendingHostCalls = new(StringComparer.Ordinal);

    public DaemonHostBridge(TextWriter stdout)
    {
        _stdout = stdout ?? throw new ArgumentNullException(nameof(stdout));
    }

    public void SendReady(string version, string logsDir, string platform)
    {
        WriteFrame(new
        {
            kind = "ready",
            version,
            logsDir,
            platform
        });
    }

    public void SendRpcResponse(string connectionId, string rawResponseJson)
    {
        using var doc = JsonDocument.Parse(rawResponseJson);
        WriteFrame(new
        {
            kind = "rpcRes",
            connectionId,
            payload = doc.RootElement.Clone()
        });
    }

    public void SendRpcResponse(string connectionId, RpcResponse response)
    {
        WriteFrame(new
        {
            kind = "rpcRes",
            connectionId,
            payload = response
        });
    }

    public void SendEvent(RpcEvent evt)
    {
        WriteFrame(new
        {
            kind = "evt",
            payload = evt
        });
    }

    public void NotifyHost(string action, object? parameters = null)
    {
        WriteFrame(new
        {
            kind = "hostNotify",
            action,
            @params = parameters
        });
    }

    public async Task<JsonElement?> InvokeHostAsync(
        string action,
        object? parameters = null,
        TimeSpan? timeout = null,
        CancellationToken ct = default)
    {
        var callId = $"hc_{Guid.NewGuid():N}"[..16];
        var tcs = new TaskCompletionSource<JsonElement?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingHostCalls[callId] = tcs;

        try
        {
            WriteFrame(new
            {
                kind = "hostReq",
                id = callId,
                action,
                @params = parameters
            });

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeout ?? TimeSpan.FromMinutes(2));
            return await tcs.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        finally
        {
            _pendingHostCalls.TryRemove(callId, out _);
        }
    }

    public void CompleteHostCall(string id, bool ok, JsonElement? data, string? errorMessage)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return;
        }

        if (_pendingHostCalls.TryRemove(id, out var tcs))
        {
            if (ok)
            {
                tcs.TrySetResult(data?.Clone());
            }
            else
            {
                tcs.TrySetResult(null);
            }
        }
    }

    public async Task<bool> ConfirmAsync(RpcElevationRequest request, CancellationToken ct = default)
    {
        var result = await InvokeHostAsync(
            "confirmElevation",
            new
            {
                method = request.Method,
                description = request.Description,
                capabilityClass = request.CapabilityClass.ToString(),
                @params = request.Params
            },
            timeout: TimeSpan.FromMinutes(2),
            ct: ct).ConfigureAwait(false);

        if (result is { ValueKind: JsonValueKind.Object } obj &&
            obj.TryGetProperty("confirmed", out var confirmedProp) &&
            confirmedProp.ValueKind == JsonValueKind.True)
        {
            return true;
        }

        return false;
    }

    private void WriteFrame(object frame)
    {
        var json = JsonSerializer.Serialize(frame, RpcJsonOptions.Default);
        lock (_writeLock)
        {
            _stdout.WriteLine(json);
            _stdout.Flush();
        }
    }
}
