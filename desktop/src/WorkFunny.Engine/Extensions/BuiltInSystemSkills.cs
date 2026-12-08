namespace WorkFunny.Engine.Extensions;

/// <summary>
/// Read-only built-in platform guidance skills resolved on demand via <c>load_skill(name)</c>.
/// Keeping them out of disk <see cref="SkillLoader.ListSkills"/> avoids polluting the user's
/// skill list and lets any user or workspace <c>SKILL.md</c> with the same name override them.
/// </summary>
public static class BuiltInSystemSkills
{
    public const string WorkFunnyHooksSkillName = "workfunny-hooks";

    private static readonly SkillMetadata WorkFunnyHooksSkill = new(
        Name: WorkFunnyHooksSkillName,
        Description: "WorkFunny 本地生命周期钩子（hooks.json）与热重载声明式规则（rules/*.local.md）开放注册与配置规范。",
        FilePath: string.Empty,
        SkillDir: string.Empty,
        Location: "builtin",
        AllowedTools: Array.Empty<string>(),
        Context: "inline",
        Model: null,
        DisableModelInvocation: false,
        Hooks: null,
        HooksJson: null,
        Body: """
            # WorkFunny 本地 Hooks 钩子函数与声明式规则配置规范

            WorkFunny 本地引擎原生支持开放注册生命周期钩子与声明式拦截规则，**无需可视化界面，直接读写配置文件即可生效**。

            ---

            ## 1. 配置文件路径与生效范围

            ### A. 生命周期钩子（`hooks.json`）
            - **全局用户级（所有工作区生效，自动信任）**：`%APPDATA%\WorkFunny\hooks.json`
            - **当前工作区级（仅当前项目生效）**：`<workspace>\.workfunny\hooks.json`
              - **安全信任机制（重要）**：工作区内的 `command` 钩子与 `PermissionRequest` 钩子受内容 SHA-256 信任保护。写入或修改 `<workspace>\.workfunny\hooks.json` 后，**必须明确提醒用户点击 WorkFunny 顶部横幅的「信任此工作区 Hooks」按钮**（或在工作区信任中放行），否则命令类钩子会被拦截不执行；后续每次改动该文件内容都需重新信任。

            ### B. 免脚本声明式规则（Hookify，零重启热重载）
            - **全局规则目录**：`%APPDATA%\WorkFunny\rules\*.local.md`
            - **工作区规则目录**：`<workspace>\.workfunny\rules\*.local.md`
            - 适合无需执行外部脚本的正则警告、二次确认或直接阻断场景，保存文件后引擎自动热重载。

            ---

            ## 2. 支持的 12 个生命周期事件（精确名称）

            1. `SessionStart` — 会话启动时
            2. `UserPromptSubmit` — 用户提交消息前
            3. `PreToolUse` — 工具调用执行前（可拦截/改写入参/注入提示）
            4. `PermissionRequest` — 触发工具权限确认时
            5. `PostToolUse` — 工具调用成功后（可运行校验或注入反馈上下文）
            6. `PostToolUseFailure` — 工具调用失败后
            7. `SubagentStart` — 子代理启动前
            8. `SubagentStop` — 子代理结束时
            9. `PreCompact` — 上下文压缩前
            10. `Stop` — 本轮 Agent 即将结束输出时（可用于质量门禁，支持阻止提前收工）
            11. `Notification` — 发出通知事件时
            12. `SessionEnd` — 会话结束时

            ---

            ## 3. `hooks.json` 支持的两种 JSON 格式

            ### 格式一：Claude Code 兼容的嵌套事件映射格式（推荐）
            ```json
            {
              "hooks": {
                "PreToolUse": [
                  {
                    "matcher": "run_command",
                    "hooks": [
                      {
                        "id": "guard-dangerous-cmd",
                        "type": "command",
                        "command": "node",
                        "args": ["./scripts/guard.mjs"],
                        "timeoutMs": 15000,
                        "failurePolicy": "FailOpenWithWarning"
                      }
                    ]
                  }
                ],
                "Stop": [
                  {
                    "hooks": [
                      {
                        "id": "stop-quality-gate",
                        "type": "command",
                        "command": "pwsh",
                        "args": ["-NoProfile", "-File", "./scripts/check.ps1"],
                        "timeoutSeconds": 60
                      }
                    ]
                  }
                ]
              }
            }
            ```

            ### 格式二：WorkFunny 扁平数组格式
            ```json
            {
              "hooks": [
                {
                  "id": "post-edit-lint",
                  "event": "PostToolUse",
                  "matcher": "write_file|edit_file",
                  "type": "command",
                  "command": "node ./scripts/post-edit-check.mjs",
                  "timeoutMs": 15000,
                  "failurePolicy": "FailOpenWithWarning",
                  "enabled": true
                }
              ]
            }
            ```

            ### 常用字段说明
            - `type`（或 `executor`）：
              - `"command"`（默认）：执行本地命令行/脚本，必填 `command`，可选 `args`、`workingDirectory`（或 `cwd`，工作区钩子不得逃逸出工作区根目录）。
              - `"prompt"`：单轮轻量模型评估，必填 `prompt`（或 `promptTemplate`），可选 `modelTier` / `estimatedCredits`。
              - `"agent"`：子代理评估，必填 `prompt`（或 `promptTemplate`）。
            - `matcher`：匹配目标工具名（支持精确匹配、`|` 多选如 `write_file|edit_file`、`*` 通配符或正则）；省略则匹配该事件下全部调用。
            - `timeoutMs` / `timeoutSeconds`（或 `timeout`）：超时时间，默认 15 秒（范围 `50ms` ~ `300s`）。
            - `failurePolicy`：`FailOpen` | `FailOpenWithWarning`（command 默认）| `FailClosedDeny` | `FailClosedAsk`。
            - `enabled`：布尔值，默认 `true`，设为 `false` 可临时停用。

            ---

            ## 4. `command` 钩子的输入与返回协议

            ### 标准输入（stdin）
            引擎通过 UTF-8 JSON 向子进程 stdin 写入当前钩子上下文，核心字段包括：
            `hook_event_name`、`session_id`、`turn_id`、`cwd`、`permission_mode`、`work_mode`、`stop_hook_active`、`tool_name`、`tool_call_id`、`target`、`tool_input`、`tool_response`、`tool_succeeded`、`tool_error_code`、`user_prompt`、`subagent_id`、`subagent_role`、`notification_message`。

            ### 退出码与标准输出（stdout）
            - **退出码 `0`**：允许继续。
              - 若 stdout 为纯文本，将自动作为 `additionalContext` 注入对话上下文提醒 Agent。
              - 若 stdout 为 JSON 对象，支持字段：
                - `decision`：`"allow"` | `"ask"` | `"deny"`
                - `reason` / `stopReason`：决策说明
                - `additionalContext` / `systemMessage`：注入给 Agent 的上下文提醒
                - `continue`：设为 `false` 等价于阻断（`deny`）
                - `updatedInput`：仅 `PreToolUse` 下可改写工具入参 JSON 对象
                - `hookSpecificOutput`：兼容 Claude Code 格式，支持 `permissionDecision`、`permissionDecisionReason`、`additionalContext`、`updatedInput`
            - **退出码 `2`**：**明确阻断（`Deny`）**，stderr（为空则取 stdout）文本作为阻断原因直接反馈给 Agent。
            - **其他非 0 退出码或超时**：按 `failurePolicy` 降级处理（默认记录告警并放行，不卡死主流程）。

            ---

            ## 5. 声明式规则（`rules/*.local.md`）写法示例

            无需写任何脚本，在 `%APPDATA%\WorkFunny\rules\` 或 `<workspace>\.workfunny\rules\` 下新建 `*.local.md`：

            ```markdown
            ---
            name: block-force-push
            event: PreToolUse
            tool: run_command
            pattern: git\s+push\s+.*(--force|-f)\b
            action: deny
            enabled: true
            ---
            禁止直接执行 git force push，请先向用户确认后再手动操作。
            ```

            - `event`：支持单个事件、逗号/竖线分隔多个事件，或 `*` / `all`。
            - `tool`：工具匹配器（如 `run_command`、`write_file|edit_file`）。
            - `pattern`：不区分大小写的正则表达式，匹配工具参数/目标路径/用户输入等负载。
            - `action`：`warn`（默认，仅注入告警）| `ask`（弹窗要求用户确认）| `deny` / `block`（直接阻断）| `allow`（放行；注意工作区规则禁止在 `PermissionRequest` 上返回 `allow`）。

            ---

            ## 6. 协助用户注册钩子时的操作准则

            1. **先选最简方案**：简单正则拦命令/文件提醒优先用 `rules/*.local.md`；需要跑构建、单测、脚本检查时再用 `hooks.json` 的 `command` 钩子。
            2. **合并而非覆盖**：修改已存在的 `hooks.json` 前，务必先 `read_file` 读取原配置，保留已有条目后再追加或更新。
            3. **明确告知生效步骤**：
               - 写入 `%APPDATA%\WorkFunny\hooks.json` 或 `rules/*.local.md` 后可直接生效（`hooks.json` 在下次对话/重开工作区自动加载，`*.local.md` 自动热重载）；
               - 写入 `<workspace>\.workfunny\hooks.json` 后，务必提醒用户点击页面顶部的 **「信任此工作区 Hooks」** 按钮完成信任授权。
            """);

    private static readonly IReadOnlyDictionary<string, SkillMetadata> ByName =
        new Dictionary<string, SkillMetadata>(StringComparer.OrdinalIgnoreCase)
        {
            [WorkFunnyHooksSkill.Name] = WorkFunnyHooksSkill
        };

    public static IReadOnlyList<SkillMetadata> All { get; } = [WorkFunnyHooksSkill];

    public static SkillMetadata? TryGet(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        return ByName.TryGetValue(name.Trim(), out var meta) ? meta : null;
    }
}
