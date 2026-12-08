using System.Text;
using System.Text.Json;
using System.Windows;
using WorkFunny.Contracts.Protocol;

namespace WorkFunny.Host.Views;

/// <summary>
/// Standard native WPF modal confirmation window for capability-scoped privileged RPC elevation.
/// Never sets AllowsTransparency=True and never embeds WebView2.
/// </summary>
public partial class ElevationConfirmWindow : Window
{
    public ElevationConfirmWindow(RpcElevationRequest request, string? currentApiBaseUrl = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        InitializeComponent();

        MethodText.Text = request.Method;
        SourceText.Text = $"{request.TrustLevel} (connection: {request.ConnectionId}, class: {request.CapabilityClass})";
        DescriptionText.Text = request.Description;
        SummaryTextBox.Text = FormatTargetAndRiskSummary(request, currentApiBaseUrl);
    }

    public static string FormatTargetAndRiskSummary(RpcElevationRequest request, string? currentApiBaseUrl = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateNoDuplicateCaseInsensitiveKeys(request.Params);

        var sb = new StringBuilder();
        var p = request.Params;

        switch (request.Method)
        {
            case "app.saveSettings":
            {
                var requested = GetStringProp(p, "apiBaseUrl");
                var currentDisplay = string.IsNullOrWhiteSpace(currentApiBaseUrl) ? "(未配置)" : currentApiBaseUrl;
                sb.AppendLine($"当前服务地址 (apiBaseUrl): {currentDisplay}");
                if (requested is null)
                {
                    sb.AppendLine("请求服务地址 (apiBaseUrl): (未解析到或格式异常)");
                }
                else
                {
                    sb.AppendLine($"变更后服务地址 (apiBaseUrl): {(string.IsNullOrWhiteSpace(requested) ? "(空)" : requested)}");
                }
                sb.Append("风险提示：变更云端服务端点将重定向登录认证、模型调用及更新清单地址，请确认新端点完全可信。");
                break;
            }

            case "ext.saveMcp":
            {
                var name = GetStringProp(p, "name") ?? "(未命名)";
                var transport = GetStringProp(p, "transport") ?? "(未知)";
                var command = GetStringProp(p, "command");
                var args = GetStringArraySummary(p, "args");
                var url = GetStringProp(p, "url");
                var enabled = GetBoolProp(p, "enabled");

                sb.AppendLine($"MCP 名称: {name}");
                sb.AppendLine($"传输方式: {transport}");
                if (!string.IsNullOrWhiteSpace(command))
                {
                    sb.AppendLine($"执行命令: {command}{(string.IsNullOrWhiteSpace(args) ? string.Empty : " " + args)}");
                }
                if (!string.IsNullOrWhiteSpace(url))
                {
                    sb.AppendLine($"服务 URL: {url}");
                }
                if (enabled.HasValue)
                {
                    sb.AppendLine($"启用状态: {(enabled.Value ? "启用" : "禁用")}");
                }
                sb.Append("风险提示：保存或启用 MCP 服务器可能在本地启动外部命令或向远程服务发送工具上下文。");
                break;
            }

            case "ext.importMcpJson":
            {
                var jsonProp = GetStringProp(p, "json");
                var mcpJsonProp = GetStringProp(p, "mcpJson");
                if (jsonProp is not null && mcpJsonProp is not null)
                {
                    throw new ArgumentException("Ambiguous parameters: both 'json' and 'mcpJson' were provided.");
                }

                var rawJson = jsonProp ?? mcpJsonProp;
                sb.AppendLine("操作类型: 批量导入 MCP JSON 配置");
                if (!string.IsNullOrWhiteSpace(rawJson))
                {
                    sb.AppendLine(FormatImportedMcpSummary(rawJson));
                }
                else
                {
                    sb.AppendLine("配置内容: (空)");
                }
                sb.Append("风险提示：导入配置可能新增本地可执行命令或远程 MCP 端点。");
                break;
            }

            case "ext.toggleMcp":
            {
                var name = GetStringProp(p, "name") ?? "(未命名)";
                var enabled = GetBoolProp(p, "enabled");
                sb.AppendLine($"MCP 名称: {name}");
                sb.AppendLine($"目标状态: {(enabled == true ? "启用" : "未明确禁用（按提权处理）")}");
                sb.Append("风险提示：启用后将连接该 MCP 服务器并可执行其声明命令或远程调用。");
                break;
            }

            case "ext.installMarketplaceItem":
            {
                var id = GetStringProp(p, "id") ?? "(未知 ID)";
                var kind = GetStringProp(p, "kind");
                sb.AppendLine($"市场项目 ID: {id}");
                if (!string.IsNullOrWhiteSpace(kind))
                {
                    sb.AppendLine($"项目类型: {kind}");
                }
                sb.Append("风险提示：安装扩展市场项目将写入本地扩展配置、技能或 MCP 服务定义。");
                break;
            }

            case "ext.installPlugin":
            {
                var packId = GetStringProp(p, "builtInPackId");
                var sourceDir = GetStringProp(p, "sourceDir");
                if (!string.IsNullOrWhiteSpace(packId))
                {
                    sb.AppendLine($"内置能力包 ID: {packId}");
                }
                if (!string.IsNullOrWhiteSpace(sourceDir))
                {
                    sb.AppendLine($"本地插件目录: {sourceDir}");
                }
                if (string.IsNullOrWhiteSpace(packId) && string.IsNullOrWhiteSpace(sourceDir))
                {
                    sb.AppendLine("插件目标: (未指定)");
                }
                sb.Append("风险提示：安装插件将加载其中的专家、技能、MCP 配置及插件清单。");
                break;
            }

            case "ext.togglePlugin":
            {
                var id = GetStringProp(p, "id") ?? "(未知插件 ID)";
                var enabled = GetBoolProp(p, "enabled");
                sb.AppendLine($"插件 ID: {id}");
                sb.AppendLine($"目标状态: {(enabled == true ? "启用" : "未明确禁用（按提权处理）")}");
                sb.Append("风险提示：启用插件后将激活其内置技能、MCP 与声明能力。");
                break;
            }

            case "ext.trustPluginHooks":
            {
                var id = GetStringProp(p, "id") ?? "(未知插件 ID)";
                var sha256 = GetStringProp(p, "sha256Hash") ?? "(未提供)";
                sb.AppendLine($"插件 ID: {id}");
                sb.AppendLine($"Hooks SHA-256: {sha256}");
                sb.Append("风险提示：授予插件 Hooks 信任后，插件声明的本地 Shell 命令将在对应生命周期自动运行。");
                break;
            }

            case "hooks.trustWorkspace":
            {
                var workspacePath = GetStringProp(p, "workspacePath") ?? "(未指定)";
                var hooksFilePath = GetStringProp(p, "hooksFilePath") ?? "(未指定)";
                var sha256 = GetStringProp(p, "sha256Hash") ?? "(未提供)";
                sb.AppendLine($"工作区路径: {workspacePath}");
                sb.AppendLine($"Hooks 文件路径: {hooksFilePath}");
                sb.AppendLine($"Hooks SHA-256: {sha256}");
                sb.Append("风险提示：授予工作区 Hooks 信任后，该工作区配置文件中的本地命令将在会话/工具事件触发时自动执行。");
                break;
            }

            case "workspace.trust":
            {
                var workspacePath = GetStringProp(p, "workspacePath") ?? "(未指定)";
                var trusted = GetBoolProp(p, "trusted");
                var note = GetStringProp(p, "note");
                sb.AppendLine($"工作区路径: {workspacePath}");
                sb.AppendLine($"目标信任状态: {(trusted == true ? "授予信任" : trusted == false ? "撤销信任" : "(未明确)")}");
                if (!string.IsNullOrWhiteSpace(note))
                {
                    sb.AppendLine($"备注: {note}");
                }
                sb.Append("风险提示：授予工作区信任后，将允许在该工作区启动受控语言服务器（LSP）、加载工作区 Hooks 与激活工作区扩展配置。");
                break;
            }

            case "app.installUpdate":
            {
                var version = GetStringProp(p, "version");
                if (!string.IsNullOrWhiteSpace(version))
                {
                    sb.AppendLine($"目标更新版本: {version}");
                }
                sb.Append("风险提示：即将启动已校验签名的桌面安装程序并退出当前 WorkFunny 进程。");
                break;
            }

            default:
            {
                var raw = p is JsonElement el && el.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)
                    ? el.GetRawText()
                    : "(无参数)";
                if (raw.Length > 600)
                {
                    raw = raw[..600] + "...";
                }
                sb.AppendLine($"请求参数: {raw}");
                sb.Append("风险提示：该请求属于高权限配置或扩展操作，请确认后再允许。");
                break;
            }
        }

        return sb.ToString();
    }

    private void AllowButton_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }

    private void DenyButton_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    public static bool HasDuplicateCaseInsensitiveKeys(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
            {
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var prop in element.EnumerateObject())
                {
                    if (!seen.Add(prop.Name) || HasDuplicateCaseInsensitiveKeys(prop.Value))
                    {
                        return true;
                    }
                }
                return false;
            }
            case JsonValueKind.Array:
            {
                foreach (var item in element.EnumerateArray())
                {
                    if (HasDuplicateCaseInsensitiveKeys(item))
                    {
                        return true;
                    }
                }
                return false;
            }
            default:
                return false;
        }
    }

    public static void ValidateNoDuplicateCaseInsensitiveKeys(JsonElement? paramsElement)
    {
        if (paramsElement is JsonElement el && HasDuplicateCaseInsensitiveKeys(el))
        {
            throw new ArgumentException(
                "Duplicate case-insensitive JSON property keys detected in elevation confirmation parameters.",
                nameof(paramsElement));
        }
    }

    private static string FormatImportedMcpSummary(string rawJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            ValidateNoDuplicateCaseInsensitiveKeys(doc.RootElement);

            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                TryGetSinglePropertyCaseInsensitive(doc.RootElement, "mcpServers", out var servers) &&
                servers.ValueKind == JsonValueKind.Object)
            {
                var sb = new StringBuilder();
                var count = 0;
                foreach (var prop in servers.EnumerateObject())
                {
                    count++;
                    if (count <= 8)
                    {
                        var cmd = GetStringProp(prop.Value, "command");
                        var url = GetStringProp(prop.Value, "url");
                        var target = !string.IsNullOrWhiteSpace(cmd) ? $"command={cmd}" : (!string.IsNullOrWhiteSpace(url) ? $"url={url}" : "custom");
                        sb.AppendLine($"- {prop.Name} ({target})");
                    }
                }
                if (count == 0)
                {
                    return "MCP 服务器列表: (空)";
                }
                if (count > 8)
                {
                    sb.AppendLine($"... 共 {count} 个服务器");
                }
                return sb.ToString().TrimEnd();
            }
        }
        catch (JsonException)
        {
            // Fall back to truncated preview below for unparseable JSON text.
        }

        var preview = rawJson.Length > 300 ? rawJson[..300] + "..." : rawJson;
        return $"原始 JSON 预览: {preview}";
    }

    private static bool TryGetSinglePropertyCaseInsensitive(
        JsonElement obj,
        string propertyName,
        out JsonElement value)
    {
        value = default;
        if (obj.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var count = 0;
        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, propertyName, StringComparison.OrdinalIgnoreCase))
            {
                count++;
                if (count > 1)
                {
                    throw new ArgumentException($"Duplicate case-insensitive JSON property '{propertyName}' detected.");
                }
                value = prop.Value;
            }
        }

        return count == 1;
    }

    private static string? GetStringProp(JsonElement? element, string propertyName)
    {
        if (element is not JsonElement el || el.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (!TryGetSinglePropertyCaseInsensitive(el, propertyName, out var propValue))
        {
            return null;
        }

        return propValue.ValueKind == JsonValueKind.String
            ? propValue.GetString()
            : null;
    }

    private static bool? GetBoolProp(JsonElement? element, string propertyName)
    {
        if (element is not JsonElement el || el.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (!TryGetSinglePropertyCaseInsensitive(el, propertyName, out var propValue))
        {
            return null;
        }

        return propValue.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? propValue.GetBoolean()
            : null;
    }

    private static string? GetStringArraySummary(JsonElement? element, string propertyName)
    {
        if (element is not JsonElement el || el.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (!TryGetSinglePropertyCaseInsensitive(el, propertyName, out var propValue) ||
            propValue.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var items = new List<string>();
        foreach (var item in propValue.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                items.Add(item.GetString() ?? string.Empty);
            }
        }
        return string.Join(" ", items);
    }
}
