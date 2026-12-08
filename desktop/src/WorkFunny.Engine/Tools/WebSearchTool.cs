using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using WorkFunny.Contracts.Dto;
using WorkFunny.Contracts.Protocol;
using WorkFunny.Engine.Cloud;

namespace WorkFunny.Engine.Tools;

public sealed record WebSearchToolResult(
    WebSearchResponseDto Response,
    string FormattedText);

/// <summary>
/// Authenticated cloud web search tool calling POST /api/tools/web-search on WrokAdmin.
/// </summary>
public sealed class WebSearchTool
{
    private readonly HttpClient _http;
    private readonly Func<CancellationToken, Task<(string ApiBaseUrl, string? BearerToken)>> _authContextProvider;

    public WebSearchTool(HttpClient httpClient, DpapiTokenStore tokenStore)
    {
        _http = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        ArgumentNullException.ThrowIfNull(tokenStore);

        _authContextProvider = async ct =>
        {
            var settings = await tokenStore.LoadSettingsAsync(ct).ConfigureAwait(false);
            var session = await tokenStore.LoadSessionAsync(ct).ConfigureAwait(false);
            return (settings.ApiBaseUrl, session?.Token);
        };
    }

    public WebSearchTool(
        HttpClient httpClient,
        Func<CancellationToken, Task<(string ApiBaseUrl, string? BearerToken)>> authContextProvider)
    {
        _http = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _authContextProvider = authContextProvider ?? throw new ArgumentNullException(nameof(authContextProvider));
    }

    public async Task<WebSearchToolResult> SearchAsync(
        string query,
        int maxResults = 5,
        IReadOnlyList<string>? allowedDomains = null,
        IReadOnlyList<string>? blockedDomains = null,
        string? freshness = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            throw new ToolExecutionException(
                ToolErrorCode.SCHEMA_VALIDATION,
                retryable: true,
                summary: "Search query is required for web_search.",
                nextAction: "Provide a non-empty 'query' string and retry.");
        }

        var (baseUrl, token) = await _authContextProvider(ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(token))
        {
            throw new ToolExecutionException(
                ToolErrorCode.PERMISSION_DENIED,
                retryable: false,
                summary: "web_search requires signing in to WorkFunny Cloud (UNAUTHORIZED).",
                diagnostics: "No active cloud auth token in DPAPI token store.",
                nextAction: "Ask the user to sign in, or use web_fetch / browser_navigate if you already have a direct URL.");
        }

        var normalizedBaseUrl = string.IsNullOrWhiteSpace(baseUrl)
            ? "https://work.funny.gs.cn"
            : baseUrl.Trim().TrimEnd('/');

        if (!Uri.TryCreate(normalizedBaseUrl, UriKind.Absolute, out var baseUri))
        {
            throw new ToolExecutionException(
                ToolErrorCode.SCHEMA_VALIDATION,
                retryable: false,
                summary: $"Invalid Cloud API base URL '{normalizedBaseUrl}' for web_search.");
        }

        var isLoopbackHost = baseUri.IsLoopback
            || baseUri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase);
        if (!baseUri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) &&
            !(isLoopbackHost && baseUri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase)))
        {
            throw new ToolExecutionException(
                ToolErrorCode.PERMISSION_DENIED,
                retryable: false,
                summary: $"Insecure web_search endpoint '{normalizedBaseUrl}' blocked: HTTPS is required for non-localhost API URLs.",
                nextAction: "Configure an https:// Cloud API base URL in Settings.");
        }

        var requestDto = new WebSearchRequestDto(
            query.Trim(),
            Math.Clamp(maxResults, 1, 10),
            allowedDomains,
            blockedDomains,
            string.IsNullOrWhiteSpace(freshness) ? null : freshness.Trim());

        using var req = new HttpRequestMessage(HttpMethod.Post, $"{normalizedBaseUrl}/api/tools/web-search");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Content = new StringContent(
            JsonSerializer.Serialize(requestDto, RpcJsonOptions.Default),
            Encoding.UTF8,
            "application/json");

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(req, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            throw new ToolExecutionException(
                ToolErrorCode.TRANSIENT_IO,
                retryable: true,
                summary: $"web_search network request failed: {ex.Message}",
                diagnostics: ex.GetType().Name,
                nextAction: "Check network connectivity or retry once.",
                innerException: ex);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                throw MapHttpFailure(response.StatusCode, body);
            }

            WebSearchResponseDto? payload;
            try
            {
                payload = await response.Content.ReadFromJsonAsync<WebSearchResponseDto>(RpcJsonOptions.Default, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is JsonException or NotSupportedException)
            {
                throw new ToolExecutionException(
                    ToolErrorCode.TRANSIENT_IO,
                    retryable: true,
                    summary: $"web_search received invalid JSON response: {ex.Message}",
                    diagnostics: ex.GetType().Name,
                    nextAction: "Retry once or verify the Cloud API server endpoint.",
                    innerException: ex);
            }

            if (payload is null)
            {
                throw new ToolExecutionException(
                    ToolErrorCode.TRANSIENT_IO,
                    retryable: true,
                    summary: "web_search returned an empty response payload.");
            }

            var formatted = FormatResults(requestDto.Query, payload);
            return new WebSearchToolResult(payload, formatted);
        }
    }

    public static string FormatResults(string query, WebSearchResponseDto response)
    {
        ArgumentNullException.ThrowIfNull(response);

        if (response.Results.Count == 0)
        {
            return $"No web search results found for \"{query}\" (provider: {response.Provider}).";
        }

        var sb = new StringBuilder();
        sb.AppendLine($"Search query: \"{query}\" | Provider: {response.Provider} | Results: {response.Results.Count}");
        sb.AppendLine();

        for (var i = 0; i < response.Results.Count; i++)
        {
            var item = response.Results[i];
            var title = string.IsNullOrWhiteSpace(item.Title) ? item.Url : item.Title.Trim();
            sb.Append(i + 1).Append(". [").Append(title).Append("](").Append(item.Url).AppendLine(")");

            var metaParts = new List<string>(2);
            if (!string.IsNullOrWhiteSpace(item.Domain))
            {
                metaParts.Add($"Domain: {item.Domain}");
            }
            if (!string.IsNullOrWhiteSpace(item.Date))
            {
                metaParts.Add($"Date: {item.Date}");
            }
            if (metaParts.Count > 0)
            {
                sb.Append("   ").AppendLine(string.Join(" | ", metaParts));
            }

            if (!string.IsNullOrWhiteSpace(item.Snippet))
            {
                sb.Append("   ").AppendLine(item.Snippet.Trim());
            }
        }

        return sb.ToString().TrimEnd();
    }

    private static ToolExecutionException MapHttpFailure(HttpStatusCode statusCode, string body)
    {
        var (code, message) = ParseErrorBody(statusCode, body);

        return statusCode switch
        {
            HttpStatusCode.Unauthorized => new ToolExecutionException(
                ToolErrorCode.PERMISSION_DENIED,
                retryable: false,
                summary: $"web_search authentication failed ({code}): {message}",
                diagnostics: $"HTTP 401 ({code})",
                nextAction: "Ask the user to sign in again, or use web_fetch / browser_navigate on a known URL."),

            HttpStatusCode.PaymentRequired => new ToolExecutionException(
                ToolErrorCode.PERMISSION_DENIED,
                retryable: false,
                summary: $"web_search quota/credits insufficient ({code}): {message}",
                diagnostics: $"HTTP 402 ({code})",
                nextAction: "Inform the user about insufficient credits instead of retrying."),

            HttpStatusCode.ServiceUnavailable => new ToolExecutionException(
                ToolErrorCode.MCP_UNAVAILABLE,
                retryable: false,
                summary: $"web_search unavailable ({code}): {message}",
                diagnostics: $"HTTP 503 ({code})",
                nextAction: code == "SEARCH_PROVIDER_NOT_CONFIGURED"
                    ? "Inform the user that no search provider API key is configured on the server (SEARCH_PROVIDER_NOT_CONFIGURED)."
                    : "Do not fabricate results. Inform the user or fall back to web_fetch with a known URL."),

            HttpStatusCode.NotFound => new ToolExecutionException(
                ToolErrorCode.MCP_UNAVAILABLE,
                retryable: false,
                summary: $"web_search endpoint not available on server ({code}): {message}",
                diagnostics: $"HTTP 404 ({code})",
                nextAction: "Do not retry web_search; immediately use web_fetch or browser_navigate on official/known URLs instead."),

            HttpStatusCode.BadRequest => new ToolExecutionException(
                ToolErrorCode.SCHEMA_VALIDATION,
                retryable: true,
                summary: $"web_search invalid request ({code}): {message}",
                diagnostics: $"HTTP 400 ({code})",
                nextAction: "Fix query/filter arguments and retry."),

            _ => new ToolExecutionException(
                ToolErrorCode.TRANSIENT_IO,
                retryable: true,
                summary: $"web_search failed with HTTP {(int)statusCode} ({code}): {message}",
                diagnostics: $"HTTP {(int)statusCode} ({code})",
                nextAction: "Retry once or use web_fetch / browser_navigate on a direct URL.")
        };
    }

    private static (string Code, string Message) ParseErrorBody(HttpStatusCode statusCode, string body)
    {
        var defaultCode = statusCode switch
        {
            HttpStatusCode.Unauthorized => "UNAUTHORIZED",
            HttpStatusCode.PaymentRequired => "INSUFFICIENT_CREDITS",
            HttpStatusCode.Forbidden => "FORBIDDEN",
            HttpStatusCode.ServiceUnavailable => "SERVICE_UNAVAILABLE",
            _ => $"HTTP_{(int)statusCode}"
        };

        if (string.IsNullOrWhiteSpace(body))
        {
            return (defaultCode, $"Request failed with HTTP {(int)statusCode}.");
        }

        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.Object)
            {
                var c = err.TryGetProperty("code", out var cEl) ? cEl.GetString() : null;
                var m = err.TryGetProperty("message", out var mEl) ? mEl.GetString() : null;
                return (c ?? defaultCode, m ?? $"Request failed with HTTP {(int)statusCode}.");
            }

            var topCode = root.TryGetProperty("code", out var tc) ? tc.GetString() : null;
            var topMsg = root.TryGetProperty("message", out var tm) ? tm.GetString()
                : root.TryGetProperty("detail", out var td) ? td.GetString() : null;
            return (topCode ?? defaultCode, topMsg ?? body);
        }
        catch (JsonException)
        {
            return (defaultCode, body);
        }
    }
}
