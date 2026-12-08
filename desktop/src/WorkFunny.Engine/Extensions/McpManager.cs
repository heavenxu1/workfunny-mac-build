using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using WorkFunny.Contracts.Dto;
using WorkFunny.Contracts.Protocol;
using WorkFunny.Engine.Cloud;
using WorkFunny.Engine.Context;
using WorkFunny.Engine.Tools;

namespace WorkFunny.Engine.Extensions;

/// <summary>
/// Manages Claude/Cursor-compatible mcp.json configuration, persistent/in-memory tool catalog,
/// lazy ModelContextProtocol client connections, and BM25F deferred tool discovery.
/// </summary>
public sealed class McpManager : IAsyncDisposable
{
    private const string DefaultSchemaJson = "{\"properties\":{},\"type\":\"object\"}";

    private readonly string _mcpJsonPath;
    private readonly IMcpToolCatalogStore _catalogStore;
    private readonly object _fileLock = new();
    private readonly ConcurrentDictionary<string, McpClient> _clients = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _connectLocks = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, (string ServerName, string ToolName)> _toolRouting = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, IReadOnlyList<(string ToolName, string Description, string SchemaJson)>> _inMemoryServerTools = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Func<string, JsonElement, CancellationToken, Task<CallToolResult>>> _inMemoryToolExecutors = new(StringComparer.OrdinalIgnoreCase);
    private Task? _backgroundRefreshTask;

    internal Func<McpServerConfigDto, CancellationToken, Task<McpClient>>? ConnectClientOverride { get; init; }

    public McpManager(string? mcpJsonPath = null, IMcpToolCatalogStore? catalogStore = null)
    {
        _mcpJsonPath = string.IsNullOrWhiteSpace(mcpJsonPath)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "WorkFunny", "mcp.json")
            : mcpJsonPath;
        _catalogStore = catalogStore ?? new InMemoryMcpToolCatalogStore();
    }

    public string McpJsonPath => _mcpJsonPath;

    internal int ConnectedClientCount => _clients.Count;

    public IReadOnlyList<McpServerConfigDto> ListMcps()
    {
        lock (_fileLock)
        {
            return LoadServersLocked().OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }
    }

    public IReadOnlyList<McpServerConfigDto> SaveMcp(McpSaveRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Name))
        {
            throw new ArgumentException("MCP server name is required.", nameof(request));
        }

        var transport = string.IsNullOrWhiteSpace(request.Transport)
            ? (!string.IsNullOrWhiteSpace(request.Url) ? "sse" : "stdio")
            : request.Transport.Trim().ToLowerInvariant();

        var dto = new McpServerConfigDto(
            request.Name.Trim(),
            transport,
            request.Command,
            request.Args,
            request.Env,
            request.Url,
            request.Headers,
            request.Enabled);

        McpServerConfigDto? previous = null;
        lock (_fileLock)
        {
            var servers = LoadServersLocked().ToDictionary(s => s.Name, StringComparer.OrdinalIgnoreCase);
            servers.TryGetValue(dto.Name, out previous);
            servers[dto.Name] = dto;
            SaveServersLocked(servers.Values);
        }

        if ((previous is not null && HasServerConfigChanged(previous, dto)) || !dto.Enabled)
        {
            InvalidateServerCacheAndDisconnect(dto.Name, deleteCatalog: true);
        }
        else
        {
            _ = DisconnectClientAsync(dto.Name);
        }

        return ListMcps();
    }

    public IReadOnlyList<McpServerConfigDto> ToggleMcp(string name, bool enabled)
    {
        lock (_fileLock)
        {
            var servers = LoadServersLocked().ToDictionary(s => s.Name, StringComparer.OrdinalIgnoreCase);
            if (!servers.TryGetValue(name, out var existing))
            {
                throw new KeyNotFoundException($"MCP server '{name}' not found.");
            }
            servers[name] = existing with { Enabled = enabled };
            SaveServersLocked(servers.Values);
        }

        if (!enabled)
        {
            RemoveToolRoutingForServer(name);
            _ = DisconnectClientAsync(name);
        }

        return ListMcps();
    }

    public IReadOnlyList<McpServerConfigDto> DeleteMcp(string name)
    {
        lock (_fileLock)
        {
            var servers = LoadServersLocked().ToDictionary(s => s.Name, StringComparer.OrdinalIgnoreCase);
            servers.Remove(name);
            SaveServersLocked(servers.Values);
        }

        InvalidateServerCacheAndDisconnect(name, deleteCatalog: true);
        return ListMcps();
    }

    public IReadOnlyList<McpServerConfigDto> ImportMcpJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            throw new ArgumentException("JSON content is required.", nameof(json));
        }

        var imported = ParseMcpJson(json);
        var invalidatedNames = new List<string>();
        lock (_fileLock)
        {
            var servers = LoadServersLocked().ToDictionary(s => s.Name, StringComparer.OrdinalIgnoreCase);
            foreach (var item in imported)
            {
                if (servers.TryGetValue(item.Name, out var previous) &&
                    (HasServerConfigChanged(previous, item) || !item.Enabled))
                {
                    invalidatedNames.Add(item.Name);
                }
                else if (!item.Enabled)
                {
                    invalidatedNames.Add(item.Name);
                }
                servers[item.Name] = item;
            }
            SaveServersLocked(servers.Values);
        }

        foreach (var serverName in invalidatedNames.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            InvalidateServerCacheAndDisconnect(serverName, deleteCatalog: true);
        }

        return ListMcps();
    }

    public async Task<McpTestResultDto> TestMcpAsync(string name, CancellationToken ct = default)
    {
        var server = ListMcps().FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase))
            ?? throw new KeyNotFoundException($"MCP server '{name}' not found.");

        try
        {
            await using var client = await ConnectClientAsync(server, ct).ConfigureAwait(false);
            var tools = await client.ListToolsAsync(cancellationToken: ct).ConfigureAwait(false);
            var entries = BuildCatalogEntries(server.Name, tools);
            _catalogStore.DeleteByServer(server.Name);
            _catalogStore.UpsertEntries(entries);
            foreach (var entry in entries)
            {
                _toolRouting[entry.QualifiedName] = (entry.ServerName, entry.ToolName);
            }
            var names = tools.Select(t => t.Name).ToList();
            return new McpTestResultDto(server.Name, true, names);
        }
        catch (Exception ex)
        {
            return new McpTestResultDto(server.Name, false, [], ex.Message);
        }
    }

    internal void RegisterInMemoryTools(string serverName, params (string ToolName, string Description)[] tools)
        => RegisterInMemoryTools(
            serverName,
            tools.Select(t => (t.ToolName, t.Description, (string?)null)).ToArray());

    internal void RegisterInMemoryTools(string serverName, params (string ToolName, string Description, string? SchemaJson)[] tools)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverName);

        var normalized = tools
            .Where(t => !string.IsNullOrWhiteSpace(t.ToolName))
            .Select(t => (t.ToolName.Trim(), t.Description ?? string.Empty, NormalizeSchemaJson(t.SchemaJson)))
            .ToList();

        _inMemoryServerTools[serverName] = normalized;
        _catalogStore.DeleteByServer(serverName);

        var now = DateTimeOffset.UtcNow;
        var entries = new List<McpToolCatalogEntry>(normalized.Count);
        foreach (var (toolName, description, schemaJson) in normalized)
        {
            var qualified = BuildQualifiedToolName(serverName, toolName);
            _toolRouting[qualified] = (serverName, toolName);
            entries.Add(new McpToolCatalogEntry(
                qualified,
                serverName,
                toolName,
                description,
                schemaJson,
                CanonicalJsonSerializer.ComputeSha256HexFromText(schemaJson),
                ExtractParamNames(schemaJson),
                ReadOnlyHint: false,
                DestructiveHint: false,
                UpdatedAt: now));
        }

        if (entries.Count > 0)
        {
            _catalogStore.UpsertEntries(entries);
        }
    }

    internal void RegisterInMemoryToolExecutor(
        string serverName,
        Func<string, JsonElement, CancellationToken, Task<CallToolResult>> executor)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverName);
        ArgumentNullException.ThrowIfNull(executor);
        _inMemoryToolExecutors[serverName] = executor;
    }

    public void RegisterCatalogEntries(IEnumerable<McpToolCatalogEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var list = entries.Where(e => !string.IsNullOrWhiteSpace(e.QualifiedName)).ToList();
        if (list.Count == 0)
        {
            return;
        }

        _catalogStore.UpsertEntries(list);
        foreach (var entry in list)
        {
            _toolRouting[entry.QualifiedName] = (entry.ServerName, entry.ToolName);
        }
    }

    /// <summary>
    /// Reads the cached tool catalog in 0ms without opening any MCP process or network connection.
    /// </summary>
    public IReadOnlyList<McpToolCatalogEntry> GetCatalogEntries(IReadOnlyCollection<string>? allowedServers = null)
    {
        var allowedSet = BuildAllowedServerSet(allowedServers);
        var enabledConfiguredServers = ListMcps()
            .Where(s => s.Enabled)
            .Select(s => s.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var result = new List<McpToolCatalogEntry>();
        foreach (var entry in _catalogStore.ListEntries())
        {
            var isInMemory = _inMemoryServerTools.ContainsKey(entry.ServerName);
            if (!isInMemory && !enabledConfiguredServers.Contains(entry.ServerName))
            {
                continue;
            }

            if (allowedSet is not null &&
                !allowedSet.Contains(entry.ServerName) &&
                !allowedSet.Contains(SanitizeToolSegment(entry.ServerName)))
            {
                continue;
            }

            _toolRouting[entry.QualifiedName] = (entry.ServerName, entry.ToolName);
            result.Add(entry);
        }

        return result;
    }

    public bool ShouldUseDeferredMode(IReadOnlyCollection<string>? allowedServers = null)
    {
        var entries = GetCatalogEntries(allowedServers);
        var estimatedTokens = ToolSearchIndex.EstimateSchemaTokens(entries);
        return ToolSearchIndex.ShouldUseDeferredMode(entries.Count, estimatedTokens);
    }

    public string BuildZoneBServerInventory(IReadOnlyCollection<string>? allowedServers = null)
        => ToolSearchIndex.BuildZoneBServerInventory(GetCatalogEntries(allowedServers));

    public ToolSearchIndex BuildToolSearchIndex(IReadOnlyCollection<string>? allowedServers = null)
        => new(GetCatalogEntries(allowedServers));

    public IReadOnlyList<ToolSearchHit> SearchTools(
        string query,
        int maxResults = ToolSearchIndex.DefaultMaxResults,
        IReadOnlyCollection<string>? allowedServers = null)
        => BuildToolSearchIndex(allowedServers).Search(query, maxResults);

    public ToolDefinition? GetToolDefinitionByQualifiedName(string qualifiedToolName)
    {
        if (string.IsNullOrWhiteSpace(qualifiedToolName))
        {
            return null;
        }

        var entry = GetCatalogEntries()
            .FirstOrDefault(e => string.Equals(e.QualifiedName, qualifiedToolName.Trim(), StringComparison.OrdinalIgnoreCase));
        return entry is null ? null : ToToolDefinition(entry);
    }

    /// <summary>
    /// Explicitly connects to enabled MCP servers to refresh the tool catalog.
    /// </summary>
    public async Task<int> RefreshCatalogAsync(CancellationToken ct = default)
    {
        var enabled = ListMcps().Where(s => s.Enabled).ToList();
        var refreshedCount = 0;

        foreach (var server in enabled)
        {
            ct.ThrowIfCancellationRequested();
            McpClient? client = null;
            try
            {
                client = await GetOrConnectAsync(server, ct).ConfigureAwait(false);
                var tools = await client.ListToolsAsync(cancellationToken: ct).ConfigureAwait(false);
                var entries = BuildCatalogEntries(server.Name, tools);
                _catalogStore.DeleteByServer(server.Name);
                _catalogStore.UpsertEntries(entries);
                foreach (var entry in entries)
                {
                    _toolRouting[entry.QualifiedName] = (entry.ServerName, entry.ToolName);
                }
                refreshedCount += entries.Count;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                if (client is not null)
                {
                    await EvictAndDisposeClientAsync(server.Name, client).ConfigureAwait(false);
                }
                // Keep previously cached catalog entries if a server is temporarily unreachable.
            }
        }

        return refreshedCount;
    }

    public Task StartBackgroundCatalogRefresh(CancellationToken ct = default)
    {
        var task = Task.Run(async () =>
        {
            try
            {
                await RefreshCatalogAsync(ct).ConfigureAwait(false);
            }
            catch
            {
                // Background refresh must never fault unobserved.
            }
        }, CancellationToken.None);
        _backgroundRefreshTask = task;
        return task;
    }

    internal static string BuildQualifiedToolName(string serverName, string toolName)
        => $"mcp__{SanitizeToolSegment(serverName)}__{SanitizeToolSegment(toolName)}";

    internal static bool IsToolFromAllowedServers(string qualifiedToolName, IReadOnlyCollection<string> allowedServers)
    {
        if (allowedServers.Count == 0)
        {
            return true;
        }

        foreach (var server in allowedServers)
        {
            if (string.IsNullOrWhiteSpace(server))
            {
                continue;
            }
            var prefix = $"mcp__{SanitizeToolSegment(server)}__";
            if (qualifiedToolName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    public Task<IReadOnlyList<ToolDefinition>> GetEnabledToolDefinitionsAsync(CancellationToken ct = default)
        => GetEnabledToolDefinitionsAsync(allowedServers: null, ct);

    /// <summary>
    /// Returns enabled MCP tool definitions from the 0ms catalog store (true lazy connection:
    /// does NOT spawn or connect to MCP servers until TryInvokeMcpToolAsync or RefreshCatalogAsync).
    /// </summary>
    public Task<IReadOnlyList<ToolDefinition>> GetEnabledToolDefinitionsAsync(
        IReadOnlyCollection<string>? allowedServers,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var entries = GetCatalogEntries(allowedServers);
        var defs = entries.Select(ToToolDefinition).ToList();
        return Task.FromResult<IReadOnlyList<ToolDefinition>>(defs);
    }

    public async Task<(bool Handled, string Output)> TryInvokeMcpToolAsync(
        string qualifiedToolName,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(qualifiedToolName))
        {
            return (false, string.Empty);
        }

        if (!_toolRouting.TryGetValue(qualifiedToolName, out var route))
        {
            var catalogEntry = _catalogStore.ListEntries()
                .FirstOrDefault(e => string.Equals(e.QualifiedName, qualifiedToolName, StringComparison.OrdinalIgnoreCase));
            if (catalogEntry is null)
            {
                if (qualifiedToolName.StartsWith("mcp__", StringComparison.OrdinalIgnoreCase))
                {
                    throw new ToolExecutionException(
                        ToolErrorCode.MCP_UNAVAILABLE,
                        retryable: false,
                        summary: $"MCP tool '{qualifiedToolName}' is unavailable because its server is missing, disabled, or not in the active catalog.",
                        nextAction: "Verify the MCP server configuration is enabled and refreshed before retrying.");
                }

                return (false, string.Empty);
            }
            route = (catalogEntry.ServerName, catalogEntry.ToolName);
            _toolRouting[catalogEntry.QualifiedName] = route;
        }

        if (_inMemoryToolExecutors.TryGetValue(route.ServerName, out var inMemoryExecutor))
        {
            var inMemoryResult = await inMemoryExecutor(route.ToolName, arguments, ct).ConfigureAwait(false);
            return (true, UnpackCallToolResultOrThrow(qualifiedToolName, inMemoryResult));
        }

        if (_inMemoryServerTools.ContainsKey(route.ServerName))
        {
            return (true, $"[in-memory MCP:{route.ServerName}.{route.ToolName}] ok");
        }

        var server = ListMcps().FirstOrDefault(s => string.Equals(s.Name, route.ServerName, StringComparison.OrdinalIgnoreCase));
        if (server is null || !server.Enabled)
        {
            throw new ToolExecutionException(
                ToolErrorCode.MCP_UNAVAILABLE,
                retryable: false,
                summary: $"MCP server '{route.ServerName}' is disabled or missing.",
                nextAction: $"Enable or configure MCP server '{route.ServerName}' before invoking '{qualifiedToolName}'.");
        }

        var client = await GetOrConnectAsync(server, ct).ConfigureAwait(false);
        var argDict = new Dictionary<string, object?>();
        if (arguments.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in arguments.EnumerateObject())
            {
                argDict[prop.Name] = prop.Value;
            }
        }

        CallToolResult result;
        try
        {
            result = await client.CallToolAsync(route.ToolName, argDict, cancellationToken: ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            await EvictAndDisposeClientAsync(server.Name, client).ConfigureAwait(false);
            throw;
        }

        if (result is null)
        {
            await EvictAndDisposeClientAsync(server.Name, client).ConfigureAwait(false);
        }

        return (true, UnpackCallToolResultOrThrow(qualifiedToolName, result));
    }

    internal static string UnpackCallToolResultOrThrow(string qualifiedToolName, CallToolResult? result)
    {
        if (result is null)
        {
            throw new ToolExecutionException(
                ToolErrorCode.MCP_UNAVAILABLE,
                retryable: true,
                summary: $"MCP tool '{qualifiedToolName}' returned a null result.",
                nextAction: "Retry once or verify the MCP server process state.");
        }

        var parts = new List<string>();
        if (result.Content is { Count: > 0 })
        {
            foreach (var block in result.Content)
            {
                var formatted = FormatContentBlock(block);
                if (!string.IsNullOrWhiteSpace(formatted))
                {
                    parts.Add(formatted);
                }
            }
        }

        if (parts.Count == 0 && result.StructuredContent is { ValueKind: not JsonValueKind.Undefined and not JsonValueKind.Null } structured)
        {
            parts.Add(structured.GetRawText());
        }

        var unpacked = string.Join('\n', parts);

        if (result.IsError == true)
        {
            var detail = string.IsNullOrWhiteSpace(unpacked)
                ? "MCP server flagged isError=true without error message."
                : unpacked;
            throw new ToolExecutionException(
                ToolErrorCode.MCP_UNAVAILABLE,
                retryable: true,
                summary: $"MCP tool '{qualifiedToolName}' reported an error: {TruncateForSummary(detail, 240)}",
                diagnostics: detail,
                nextAction: "Inspect the MCP diagnostics, adjust arguments, or verify whether the MCP server is healthy before retrying.");
        }

        return string.IsNullOrWhiteSpace(unpacked) ? "(empty MCP result)" : unpacked;
    }

    private static string FormatContentBlock(ContentBlock? block)
    {
        if (block is null)
        {
            return string.Empty;
        }

        switch (block)
        {
            case TextContentBlock textBlock:
                return textBlock.Text ?? string.Empty;

            case ImageContentBlock imageBlock:
                return $"[image mimeType={imageBlock.MimeType ?? "unknown"} bytes={imageBlock.DecodedData.Length}]";

            case AudioContentBlock audioBlock:
                return $"[audio mimeType={audioBlock.MimeType ?? "unknown"} bytes={audioBlock.DecodedData.Length}]";

            case EmbeddedResourceBlock embedded:
                return embedded.Resource switch
                {
                    TextResourceContents textRes =>
                        $"[resource uri={textRes.Uri} mimeType={textRes.MimeType ?? "text/plain"}]\n{textRes.Text}",
                    BlobResourceContents blobRes =>
                        $"[resource uri={blobRes.Uri} mimeType={blobRes.MimeType ?? "application/octet-stream"} bytes={blobRes.DecodedData.Length}]",
                    not null => JsonSerializer.Serialize(embedded.Resource, embedded.Resource.GetType(), RpcJsonOptions.Default),
                    _ => "[resource (empty)]"
                };

            case ResourceLinkBlock link:
                return string.IsNullOrWhiteSpace(link.Description)
                    ? $"[resource_link name={link.Name} uri={link.Uri} mimeType={link.MimeType ?? "unknown"}]"
                    : $"[resource_link name={link.Name} uri={link.Uri} mimeType={link.MimeType ?? "unknown"}]: {link.Description}";

            default:
                return JsonSerializer.Serialize(block, block.GetType(), RpcJsonOptions.Default);
        }
    }

    private static string TruncateForSummary(string text, int maxLen)
        => text.Length <= maxLen ? text : string.Concat(text.AsSpan(0, maxLen), "...");

    private static HashSet<string>? BuildAllowedServerSet(IReadOnlyCollection<string>? allowedServers)
    {
        if (allowedServers is not { Count: > 0 })
        {
            return null;
        }

        var allowedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in allowedServers)
        {
            if (!string.IsNullOrWhiteSpace(s))
            {
                allowedSet.Add(s.Trim());
                allowedSet.Add(SanitizeToolSegment(s.Trim()));
            }
        }
        return allowedSet;
    }

    private static IReadOnlyList<McpToolCatalogEntry> BuildCatalogEntries(string serverName, IList<McpClientTool> tools)
    {
        var now = DateTimeOffset.UtcNow;
        var entries = new List<McpToolCatalogEntry>(tools.Count);

        foreach (var tool in tools)
        {
            var qualified = BuildQualifiedToolName(serverName, tool.Name);
            var schemaJson = tool.JsonSchema.ValueKind == JsonValueKind.Object
                ? CanonicalJsonSerializer.CanonicalizeJson(tool.JsonSchema.GetRawText())
                : DefaultSchemaJson;
            var annotations = tool.ProtocolTool?.Annotations;

            entries.Add(new McpToolCatalogEntry(
                qualified,
                serverName,
                tool.Name,
                tool.Description ?? tool.Name,
                schemaJson,
                CanonicalJsonSerializer.ComputeSha256HexFromText(schemaJson),
                ExtractParamNames(schemaJson),
                annotations?.ReadOnlyHint ?? false,
                annotations?.DestructiveHint ?? false,
                now));
        }

        return entries;
    }

    private static ToolDefinition ToToolDefinition(McpToolCatalogEntry entry)
    {
        object schema;
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(entry.SchemaJson) ? DefaultSchemaJson : entry.SchemaJson);
            schema = doc.RootElement.ValueKind == JsonValueKind.Object
                ? doc.RootElement.Clone()
                : JsonDocument.Parse(DefaultSchemaJson).RootElement.Clone();
        }
        catch (JsonException)
        {
            schema = new { type = "object", properties = new { } };
        }

        return new ToolDefinition(
            "function",
            new ToolFunctionDefinition(
                entry.QualifiedName,
                $"[MCP:{entry.ServerName}] {entry.Description}",
                schema));
    }

    private static string NormalizeSchemaJson(string? rawSchemaJson)
    {
        if (string.IsNullOrWhiteSpace(rawSchemaJson))
        {
            return DefaultSchemaJson;
        }

        try
        {
            return CanonicalJsonSerializer.CanonicalizeJson(rawSchemaJson);
        }
        catch (JsonException)
        {
            return DefaultSchemaJson;
        }
    }

    private static string ExtractParamNames(string schemaJson)
    {
        if (string.IsNullOrWhiteSpace(schemaJson))
        {
            return string.Empty;
        }

        try
        {
            using var doc = JsonDocument.Parse(schemaJson);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("properties", out var props) &&
                props.ValueKind == JsonValueKind.Object)
            {
                return string.Join(' ', props.EnumerateObject().Select(p => p.Name));
            }
        }
        catch (JsonException)
        {
        }

        return string.Empty;
    }

    internal static IReadOnlyList<McpServerConfigDto> ParseMcpJson(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        EnsureNoDuplicateCaseInsensitiveKeys(root, "$");
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("mcpServers", out var serversEl) ||
            serversEl.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException("Invalid mcp.json: missing 'mcpServers' object.");
        }

        var list = new List<McpServerConfigDto>();
        foreach (var prop in serversEl.EnumerateObject())
        {
            var val = prop.Value;
            if (val.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var command = val.TryGetProperty("command", out var cmdEl) && cmdEl.ValueKind == JsonValueKind.String ? cmdEl.GetString() : null;
            var url = val.TryGetProperty("url", out var urlEl) && urlEl.ValueKind == JsonValueKind.String ? urlEl.GetString() : null;
            var transport = val.TryGetProperty("transport", out var trEl) && trEl.ValueKind == JsonValueKind.String
                ? trEl.GetString()!
                : (!string.IsNullOrWhiteSpace(url) ? "sse" : "stdio");

            List<string>? args = null;
            if (val.TryGetProperty("args", out var argsEl) && argsEl.ValueKind == JsonValueKind.Array)
            {
                args = argsEl.EnumerateArray()
                    .Where(a => a.ValueKind == JsonValueKind.String)
                    .Select(a => a.GetString()!)
                    .ToList();
            }

            Dictionary<string, string>? env = null;
            if (val.TryGetProperty("env", out var envEl) && envEl.ValueKind == JsonValueKind.Object)
            {
                env = envEl.EnumerateObject()
                    .Where(e => e.Value.ValueKind == JsonValueKind.String)
                    .ToDictionary(e => e.Name, e => e.Value.GetString()!);
            }

            Dictionary<string, string>? headers = null;
            if (val.TryGetProperty("headers", out var hdrEl) && hdrEl.ValueKind == JsonValueKind.Object)
            {
                headers = hdrEl.EnumerateObject()
                    .Where(e => e.Value.ValueKind == JsonValueKind.String)
                    .ToDictionary(e => e.Name, e => e.Value.GetString()!);
            }

            var enabled = true;
            if (val.TryGetProperty("disabled", out var disEl) && disEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                enabled = !disEl.GetBoolean();
            }
            else if (val.TryGetProperty("enabled", out var enEl) && enEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                enabled = enEl.GetBoolean();
            }

            list.Add(new McpServerConfigDto(prop.Name, transport, command, args, env, url, headers, enabled));
        }

        return list;
    }

    private static void EnsureNoDuplicateCaseInsensitiveKeys(JsonElement element, string contextPath)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var prop in element.EnumerateObject())
            {
                if (!seen.Add(prop.Name))
                {
                    throw new ArgumentException(
                        $"Invalid mcp.json: duplicate JSON key '{prop.Name}' (case-insensitive) at '{contextPath}'.");
                }

                EnsureNoDuplicateCaseInsensitiveKeys(prop.Value, $"{contextPath}.{prop.Name}");
            }

            return;
        }

        if (element.ValueKind == JsonValueKind.Array)
        {
            var index = 0;
            foreach (var item in element.EnumerateArray())
            {
                EnsureNoDuplicateCaseInsensitiveKeys(item, $"{contextPath}[{index}]");
                index++;
            }
        }
    }

    private IReadOnlyList<McpServerConfigDto> LoadServersLocked()
    {
        if (!File.Exists(_mcpJsonPath))
        {
            return [];
        }

        try
        {
            var json = File.ReadAllText(_mcpJsonPath, Encoding.UTF8);
            return string.IsNullOrWhiteSpace(json) ? [] : ParseMcpJson(json);
        }
        catch
        {
            return [];
        }
    }

    private void SaveServersLocked(IEnumerable<McpServerConfigDto> servers)
    {
        var dir = Path.GetDirectoryName(_mcpJsonPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var serversNode = new JsonObject();
        foreach (var s in servers.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
        {
            var entry = new JsonObject();
            if (!string.IsNullOrWhiteSpace(s.Command))
            {
                entry["command"] = s.Command;
            }
            if (s.Args is { Count: > 0 })
            {
                var arr = new JsonArray();
                foreach (var a in s.Args)
                {
                    arr.Add(a);
                }
                entry["args"] = arr;
            }
            if (s.Env is { Count: > 0 })
            {
                var envObj = new JsonObject();
                foreach (var kv in s.Env)
                {
                    envObj[kv.Key] = kv.Value;
                }
                entry["env"] = envObj;
            }
            if (!string.IsNullOrWhiteSpace(s.Url))
            {
                entry["url"] = s.Url;
            }
            if (s.Headers is { Count: > 0 })
            {
                var hdrObj = new JsonObject();
                foreach (var kv in s.Headers)
                {
                    hdrObj[kv.Key] = kv.Value;
                }
                entry["headers"] = hdrObj;
            }
            entry["disabled"] = !s.Enabled;
            serversNode[s.Name] = entry;
        }

        var root = new JsonObject { ["mcpServers"] = serversNode };
        var json = root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(_mcpJsonPath, json, new UTF8Encoding(false));
    }

    internal async Task<McpClient> GetOrConnectAsync(McpServerConfigDto server, CancellationToken ct)
    {
        if (_clients.TryGetValue(server.Name, out var existing))
        {
            return existing;
        }

        var gate = _connectLocks.GetOrAdd(server.Name, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_clients.TryGetValue(server.Name, out existing))
            {
                return existing;
            }

            var created = ConnectClientOverride is not null
                ? await ConnectClientOverride(server, ct).ConfigureAwait(false)
                : await ConnectClientAsync(server, ct).ConfigureAwait(false);
            _clients[server.Name] = created;
            return created;
        }
        finally
        {
            gate.Release();
        }
    }

    internal static Dictionary<string, string?> BuildScrubbedStdioEnvironment(IReadOnlyDictionary<string, string>? serverEnv)
    {
        var psi = new ProcessStartInfo();
        if (serverEnv is not null)
        {
            foreach (var kv in serverEnv)
            {
                if (!string.IsNullOrWhiteSpace(kv.Key))
                {
                    psi.Environment[kv.Key] = kv.Value;
                }
            }
        }

        var scrubResult = EnvironmentScrubber.Scrub(
            psi,
            workspaceRoot: null,
            allowlist: serverEnv?.Keys);

        var envVars = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in psi.Environment)
        {
            envVars[kv.Key] = kv.Value;
        }

        foreach (var removed in scrubResult.RemovedVariables)
        {
            envVars[removed] = null;
        }

        return envVars;
    }

    private static async Task<McpClient> ConnectClientAsync(McpServerConfigDto server, CancellationToken ct)
    {
        if (string.Equals(server.Transport, "stdio", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(server.Command))
            {
                throw new InvalidOperationException($"MCP server '{server.Name}' has no command.");
            }

            var transport = new StdioClientTransport(new StdioClientTransportOptions
            {
                Name = server.Name,
                Command = server.Command,
                Arguments = server.Args?.ToList() ?? [],
                EnvironmentVariables = BuildScrubbedStdioEnvironment(server.Env)
            });
            return await McpClient.CreateAsync(transport, cancellationToken: ct).ConfigureAwait(false);
        }

        if (string.IsNullOrWhiteSpace(server.Url))
        {
            throw new InvalidOperationException($"MCP server '{server.Name}' has no url.");
        }

        var httpTransport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Name = server.Name,
            Endpoint = new Uri(server.Url),
            AdditionalHeaders = server.Headers
        });
        return await McpClient.CreateAsync(httpTransport, cancellationToken: ct).ConfigureAwait(false);
    }

    private void InvalidateServerCacheAndDisconnect(string serverName, bool deleteCatalog)
    {
        if (deleteCatalog)
        {
            _catalogStore.DeleteByServer(serverName);
        }
        RemoveToolRoutingForServer(serverName);
        _ = DisconnectClientAsync(serverName);
    }

    private void RemoveToolRoutingForServer(string serverName)
    {
        if (string.IsNullOrWhiteSpace(serverName))
        {
            return;
        }

        foreach (var kv in _toolRouting)
        {
            if (string.Equals(kv.Value.ServerName, serverName, StringComparison.OrdinalIgnoreCase))
            {
                _toolRouting.TryRemove(kv.Key, out _);
            }
        }
    }

    private static bool HasServerConfigChanged(McpServerConfigDto previous, McpServerConfigDto current)
    {
        if (!string.Equals(previous.Transport, current.Transport, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(previous.Command, current.Command, StringComparison.Ordinal) ||
            !string.Equals(previous.Url, current.Url, StringComparison.Ordinal) ||
            previous.Enabled != current.Enabled)
        {
            return true;
        }

        var prevArgs = previous.Args ?? [];
        var currArgs = current.Args ?? [];
        if (!prevArgs.SequenceEqual(currArgs, StringComparer.Ordinal))
        {
            return true;
        }

        if (!DictionaryEquals(previous.Env, current.Env) ||
            !DictionaryEquals(previous.Headers, current.Headers))
        {
            return true;
        }

        return false;
    }

    private static bool DictionaryEquals(IReadOnlyDictionary<string, string>? a, IReadOnlyDictionary<string, string>? b)
    {
        var countA = a?.Count ?? 0;
        var countB = b?.Count ?? 0;
        if (countA != countB)
        {
            return false;
        }
        if (countA == 0)
        {
            return true;
        }

        foreach (var kv in a!)
        {
            if (!b!.TryGetValue(kv.Key, out var val) || !string.Equals(kv.Value, val, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private async Task EvictAndDisposeClientAsync(string name, McpClient expectedClient)
    {
        if (_clients.TryRemove(new KeyValuePair<string, McpClient>(name, expectedClient)))
        {
            try
            {
                await expectedClient.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
            }
        }
    }

    private async Task DisconnectClientAsync(string name)
    {
        if (_clients.TryRemove(name, out var client))
        {
            try
            {
                await client.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
            }
        }
    }

    private static string SanitizeToolSegment(string name)
        => new(name.Select(c => char.IsLetterOrDigit(c) || c == '_' ? c : '_').ToArray());

    public async ValueTask DisposeAsync()
    {
        if (_backgroundRefreshTask is { IsCompleted: false } bg)
        {
            try
            {
                await bg.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        foreach (var client in _clients.Values)
        {
            try
            {
                await client.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
            }
        }
        _clients.Clear();

        foreach (var gate in _connectLocks.Values)
        {
            gate.Dispose();
        }
        _connectLocks.Clear();
    }
}
