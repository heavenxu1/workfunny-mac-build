using System.Net.Http.Json;
using System.Text.Json;
using WorkFunny.Contracts.Dto;
using WorkFunny.Contracts.Protocol;
using WorkFunny.Engine.Cloud;

namespace WorkFunny.Engine.Extensions;

/// <summary>
/// Fetches curated MCP/Skill/Expert marketplace items from api/ with rich Chinese ecosystem MCP & built-in offline catalog.
/// </summary>
public sealed class MarketplaceService
{
    private readonly HttpClient _http;
    private readonly DpapiTokenStore _store;
    private readonly McpManager _mcp;
    private readonly SkillLoader _skills;
    private readonly ExpertManager _experts;

    public MarketplaceService(
        HttpClient http,
        DpapiTokenStore store,
        McpManager mcp,
        SkillLoader skills,
        ExpertManager experts)
    {
        _http = http;
        _store = store;
        _mcp = mcp;
        _skills = skills;
        _experts = experts;
    }

    public async Task<IReadOnlyList<MarketplaceItemDto>> GetItemsAsync(CancellationToken ct = default)
    {
        try
        {
            var settings = await _store.LoadSettingsAsync(ct).ConfigureAwait(false);
            var url = $"{settings.ApiBaseUrl.TrimEnd('/')}/api/v1/marketplace/items";
            using var resp = await _http.GetAsync(url, ct).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode)
            {
                var remote = await resp.Content.ReadFromJsonAsync<List<MarketplaceItemDto>>(RpcJsonOptions.Default, ct).ConfigureAwait(false);
                if (remote is { Count: > 0 })
                {
                    var merged = new List<MarketplaceItemDto>(BuiltInCatalog);
                    var seen = new HashSet<string>(BuiltInCatalog.Select(x => x.Id), StringComparer.OrdinalIgnoreCase);
                    foreach (var item in remote)
                    {
                        if (seen.Add(item.Id))
                        {
                            merged.Add(item);
                        }
                    }
                    return merged;
                }
            }
        }
        catch
        {
            // Fall back to built-in catalog when offline.
        }

        return BuiltInCatalog;
    }

    public async Task<MarketplaceInstallResultDto> InstallItemAsync(string id, CancellationToken ct = default)
    {
        var items = await GetItemsAsync(ct).ConfigureAwait(false);
        var item = items.FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase))
            ?? throw new KeyNotFoundException($"Marketplace item '{id}' not found.");

        switch (item.Kind.ToLowerInvariant())
        {
            case "mcp":
            {
                var req = JsonSerializer.Deserialize<McpSaveRequest>(item.PayloadJson, RpcJsonOptions.Default)
                    ?? throw new InvalidOperationException("Invalid MCP payload.");
                _mcp.SaveMcp(req);
                return new MarketplaceInstallResultDto(true, "mcp", req.Name, $"Installed MCP server '{req.Name}'.");
            }
            case "skill":
            {
                var req = JsonSerializer.Deserialize<SkillSaveRequest>(item.PayloadJson, RpcJsonOptions.Default)
                    ?? throw new InvalidOperationException("Invalid Skill payload.");
                _skills.SaveSkill(req);
                return new MarketplaceInstallResultDto(true, "skill", req.Name, $"Installed skill '{req.Name}'.");
            }
            case "expert":
            {
                var req = JsonSerializer.Deserialize<ExpertSaveRequest>(item.PayloadJson, RpcJsonOptions.Default)
                    ?? throw new InvalidOperationException("Invalid Expert payload.");
                var saved = _experts.SaveExpert(req);
                return new MarketplaceInstallResultDto(true, "expert", saved.Name, $"Installed expert '{saved.Name}'.");
            }
            default:
                throw new NotSupportedException($"Unsupported marketplace item kind '{item.Kind}'.");
        }
    }

    public static IReadOnlyList<MarketplaceItemDto> BuiltInCatalog { get; } =
    [
        // --- 中文高频办公与生活生态 MCP ---
        CreateMcpCatalogItem(
            "mcp-tencent-docs",
            "腾讯文档 MCP",
            "连接腾讯文档在线表格、文档与权限管理，支持读写与检索。",
            "腾讯文档 / 生态",
            new McpSaveRequest("tencent-docs", "stdio", "npx", ["-y", "tencent-docs-mcp"], new Dictionary<string, string> { ["TENCENT_DOCS_TOKEN"] = "" }, Enabled: true),
            ["mcp", "办公协同", "中文生态"],
            "办公协同",
            [
                new McpTemplateParamDto("TENCENT_DOCS_TOKEN", "腾讯文档开放平台 Token / Cookie", "请输入 TENCENT_DOCS_TOKEN", Required: true, Secret: true),
                new McpTemplateParamDto("TENCENT_DOCS_APP_ID", "应用 AppID（可选）", "wx... 或 appId", Required: false, Secret: false)
            ]),
        CreateMcpCatalogItem(
            "mcp-feishu-lark",
            "飞书文档 / 多维表格 MCP",
            "读写飞书云文档、知识库 Wiki、多维表格(Bitable) 与群消息通知。",
            "Feishu / Lark",
            new McpSaveRequest("feishu", "stdio", "npx", ["-y", "@larksuiteoapi/lark-mcp", "mcp", "-a", "${FEISHU_APP_ID}", "-s", "${FEISHU_APP_SECRET}"], new Dictionary<string, string> { ["FEISHU_APP_ID"] = "", ["FEISHU_APP_SECRET"] = "" }, Enabled: true),
            ["mcp", "飞书", "文档", "中文生态"],
            "办公协同",
            [
                new McpTemplateParamDto("FEISHU_APP_ID", "飞书自建应用 App ID", "cli_xxxxxxxxxx", Required: true, Secret: false),
                new McpTemplateParamDto("FEISHU_APP_SECRET", "飞书自建应用 App Secret", "请输入 App Secret", Required: true, Secret: true)
            ]),
        CreateMcpCatalogItem(
            "mcp-dingtalk",
            "钉钉文档与审批 MCP",
            "接入钉钉组织通讯录、钉钉文档、日程待办与机器人通知。",
            "DingTalk",
            new McpSaveRequest("dingtalk", "stdio", "npx", ["-y", "dingtalk-mcp-server"], new Dictionary<string, string> { ["DINGTALK_APP_KEY"] = "", ["DINGTALK_APP_SECRET"] = "" }, Enabled: true),
            ["mcp", "钉钉", "审批", "中文生态"],
            "办公协同",
            [
                new McpTemplateParamDto("DINGTALK_APP_KEY", "钉钉 AppKey / ClientId", "dingxxxxxxxx", Required: true, Secret: false),
                new McpTemplateParamDto("DINGTALK_APP_SECRET", "钉钉 AppSecret", "请输入 AppSecret", Required: true, Secret: true)
            ]),
        CreateMcpCatalogItem(
            "mcp-wecom",
            "企业微信 MCP",
            "连接企业微信群机器人、客户联系、审批单与企业微盘文档。",
            "WeCom",
            new McpSaveRequest("wecom", "stdio", "npx", ["-y", "wecom-mcp-server"], new Dictionary<string, string> { ["WECOM_CORP_ID"] = "", ["WECOM_CORP_SECRET"] = "", ["WECOM_AGENT_ID"] = "" }, Enabled: true),
            ["mcp", "企业微信", "IM", "中文生态"],
            "办公协同",
            [
                new McpTemplateParamDto("WECOM_CORP_ID", "企业 CorpID", "wwxxxxxxxxxx", Required: true, Secret: false),
                new McpTemplateParamDto("WECOM_CORP_SECRET", "应用 Secret", "请输入 Secret", Required: true, Secret: true),
                new McpTemplateParamDto("WECOM_AGENT_ID", "应用 AgentId", "1000002", Required: false, Secret: false)
            ]),
        CreateMcpCatalogItem(
            "mcp-amap-maps",
            "高德地图 MCP",
            "国内地理编码、POI 检索、驾车/步行/公交路径规划与天气查询。",
            "高德开放平台",
            new McpSaveRequest("amap-maps", "stdio", "npx", ["-y", "@amap/amap-maps-mcp-server"], new Dictionary<string, string> { ["AMAP_MAPS_API_KEY"] = "" }, Enabled: true),
            ["mcp", "地图", "出行", "中文生态"],
            "生活与位置",
            [
                new McpTemplateParamDto("AMAP_MAPS_API_KEY", "高德 Web 服务 API Key", "请输入高德开放平台 Key", Required: true, Secret: true)
            ]),

        // --- 浏览器 / 数据库 / 开发基础设施 MCP ---
        CreateMcpCatalogItem(
            "mcp-playwright",
            "Playwright 浏览器自动化 MCP",
            "驱动无头/有头 Chromium 自动打开网页、截图、填表、点击与抓取动态渲染页面。",
            "Microsoft Official",
            new McpSaveRequest("playwright", "stdio", "npx", ["-y", "@playwright/mcp@latest"], new Dictionary<string, string>(), Enabled: true),
            ["mcp", "浏览器", "自动化"],
            "开发与自动化",
            []),
        CreateMcpCatalogItem(
            "mcp-postgres",
            "PostgreSQL 数据库 MCP",
            "安全只读/查询 PostgreSQL 表结构、执行 SQL 分析与慢查询诊断。",
            "MCP Official",
            new McpSaveRequest("postgres", "stdio", "npx", ["-y", "@modelcontextprotocol/server-postgres", "${POSTGRES_URL}"], new Dictionary<string, string> { ["POSTGRES_URL"] = "postgresql://user:pass@localhost:5432/dbname" }, Enabled: true),
            ["mcp", "数据库", "postgresql"],
            "数据库",
            [
                new McpTemplateParamDto("POSTGRES_URL", "PostgreSQL 连接串", "postgresql://user:password@127.0.0.1:5432/appdb", Required: true, Secret: true, DefaultValue: "postgresql://postgres:password@127.0.0.1:5432/postgres", Target: "arg")
            ]),
        CreateMcpCatalogItem(
            "mcp-mysql",
            "MySQL 数据库 MCP",
            "连接本地或云端 MySQL 实例，查看 Schema 并执行受控 SQL 查询。",
            "Community",
            new McpSaveRequest("mysql", "stdio", "npx", ["-y", "@benborla29/mcp-server-mysql"], new Dictionary<string, string> { ["MYSQL_HOST"] = "127.0.0.1", ["MYSQL_PORT"] = "3306", ["MYSQL_USER"] = "root", ["MYSQL_PASS"] = "", ["MYSQL_DB"] = "" }, Enabled: true),
            ["mcp", "数据库", "mysql"],
            "数据库",
            [
                new McpTemplateParamDto("MYSQL_HOST", "主机地址", "127.0.0.1", Required: true, Secret: false, DefaultValue: "127.0.0.1"),
                new McpTemplateParamDto("MYSQL_PORT", "端口", "3306", Required: true, Secret: false, DefaultValue: "3306"),
                new McpTemplateParamDto("MYSQL_USER", "用户名", "root", Required: true, Secret: false, DefaultValue: "root"),
                new McpTemplateParamDto("MYSQL_PASS", "密码", "请输入数据库密码", Required: true, Secret: true),
                new McpTemplateParamDto("MYSQL_DB", "数据库名", "app_db", Required: true, Secret: false)
            ]),
        CreateMcpCatalogItem(
            "mcp-sqlite",
            "SQLite 本地库 MCP",
            "直接连接本地 .db/.sqlite 文件进行表结构洞察与 SQL 查询。",
            "MCP Official",
            new McpSaveRequest("sqlite", "stdio", "uvx", ["mcp-server-sqlite", "--db-path", "${SQLITE_DB_PATH}"], new Dictionary<string, string> { ["SQLITE_DB_PATH"] = "" }, Enabled: true),
            ["mcp", "数据库", "sqlite"],
            "数据库",
            [
                new McpTemplateParamDto("SQLITE_DB_PATH", "SQLite 数据库文件路径", "D:\\Data\\app.db", Required: true, Secret: false, Target: "arg")
            ]),
        CreateMcpCatalogItem(
            "mcp-github",
            "GitHub 仓库与 PR MCP",
            "检索 GitHub 代码仓、Issue、Pull Request 与分支提交记录。",
            "GitHub Official",
            new McpSaveRequest("github", "stdio", "npx", ["-y", "@modelcontextprotocol/server-github"], new Dictionary<string, string> { ["GITHUB_PERSONAL_ACCESS_TOKEN"] = "" }, Enabled: true),
            ["mcp", "git", "code"],
            "开发与自动化",
            [
                new McpTemplateParamDto("GITHUB_PERSONAL_ACCESS_TOKEN", "GitHub Personal Access Token", "ghp_xxxxxxxxxxxxxxxxxxxx", Required: true, Secret: true)
            ]),
        CreateMcpCatalogItem(
            "mcp-filesystem",
            "本地文件系统 MCP",
            "标准官方本地目录沙箱读写与文件树检索 MCP Server（stdio）。",
            "MCP Official",
            new McpSaveRequest("filesystem", "stdio", "npx", ["-y", "@modelcontextprotocol/server-filesystem", "."], new Dictionary<string, string>(), Enabled: true),
            ["mcp", "files"],
            "开发与自动化",
            [
                new McpTemplateParamDto("WORKSPACE_DIR", "允许访问的目录路径", "D:\\Work", Required: false, Secret: false, DefaultValue: ".", Target: "arg")
            ]),
        CreateMcpCatalogItem(
            "mcp-fetch",
            "Web Fetch 网页抓取 MCP",
            "抓取任意网页并转换为干净 Markdown 供模型阅读分析。",
            "MCP Official",
            new McpSaveRequest("fetch", "stdio", "uvx", ["mcp-server-fetch"], new Dictionary<string, string>(), Enabled: true),
            ["mcp", "web"],
            "开发与自动化",
            []),

        // --- 内置精选 Skills & Experts ---
        new MarketplaceItemDto(
            "skill-code-review",
            "skill",
            "code-review",
            "代码审查技能：聚焦正确性、安全边界、性能与可维护性。",
            "WorkFunny Official",
            "1.0.0",
            JsonSerializer.Serialize(new SkillSaveRequest(
                "code-review",
                "代码审查技能：聚焦正确性、安全边界、性能与可维护性。",
                "# Code Review 规范\n1. 优先用 code_outline / rg_search 定位改动范围，核查逻辑正确性与边界条件。\n2. 重点检查输入校验、路径穿越、权限越权、并发竞态与资源泄漏。\n3. 标出严重等级（P0/P1/P2）并给出可直接落地的最小修改方案。"), RpcJsonOptions.Default),
            ["skill", "dev"],
            Category: "工程研发"),

        // --- 精选开源标准技能（源自 anthropics/skills · obra/superpowers · awesome-claude-skills 生态标准）---
        CreateSkillCatalogItem(
            "skill-xlsx-pro",
            "xlsx-pro",
            "Excel 深度分析与保样式更新（源自 anthropics/skills · xlsx）",
            "Anthropic Skills / WorkFunny",
            "# Excel 专业处理技能\n1. 先用 office_read 读取所有工作表结构、表头与示例行，确认公式列与汇总行位置。\n2. 统计计算前核对去重口径、空值与日期格式，汇总金额/良率务必二次交叉验算。\n3. 修改已有模板时优先使用 office_update_excel 原地更新单元格或追加行，严禁破坏原有公式、列宽与表头样式。\n4. 新建报表时用 office_write 分 Sheet 输出：明细表 + 汇总看板 + 异常清单。",
            ["skill", "office", "excel"],
            "办公文档"),
        CreateSkillCatalogItem(
            "skill-docx-pro",
            "docx-pro",
            "商务 Word 公文排版与深度编辑（源自 anthropics/skills · docx）",
            "Anthropic Skills / WorkFunny",
            "# Word 商务文档技能\n1. 先用 office_read 提取全文结构，保持原文档语气与层级编号一致。\n2. 撰写正式报告遵循「执行摘要 → 核心发现 → 数据支撑 → 落地建议 → 风险与时间表」结构。\n3. 使用 office_write 导出标准 .docx 时合理组织多级标题、要点列表与对比表格，确保可直接对外交付。",
            ["skill", "office", "word"],
            "办公文档"),
        CreateSkillCatalogItem(
            "skill-pptx-pro",
            "pptx-pro",
            "经营复盘与方案汇报 PPT 生成（源自 anthropics/skills · pptx）",
            "Anthropic Skills / WorkFunny",
            "# PPT 演示文稿技能\n1. 遵循金字塔原理：每页只讲 1 个核心观点，标题直接写结论而非名词。\n2. 每页正文控制在 3-5 条精炼要点，避免大段文字堆砌；关键数字突出呈现。\n3. 使用 office_write 输出标准 16:9 原生 .pptx，结构涵盖：封面 → 目录 → 核心指标 → 深度分析 → 行动计划 → 致谢页。",
            ["skill", "office", "ppt"],
            "办公文档"),
        CreateSkillCatalogItem(
            "skill-pdf-ocr-extract",
            "pdf-ocr-extract",
            "扫描版 PDF / 发票 / 检验单本地 OCR 提取与结构化",
            "Anthropic Skills / WorkFunny",
            "# PDF 与本地 OCR 识图技能\n1. 读取 PDF 时先调用 office_read；若检测到纯图片扫描件或图片单据，自动调用 ocr_recognize 进行离线高精度识别。\n2. 将识别出的非结构化文本清洗为标准 Markdown 表格或 JSON，标出低置信度字段提醒人工复核。\n3. 按需直接写入 Excel 台账，打通「拍照/扫描 → OCR → 入表」闭环。",
            ["skill", "office", "ocr", "pdf"],
            "办公文档"),
        CreateSkillCatalogItem(
            "skill-weekly-report",
            "weekly-report",
            "周报 / 月报自动汇总与趋势提炼",
            "WorkFunny Official",
            "# 周期汇报自动生成技能\n1. 扫描工作区本周文档、检验表或 Git 提交记录，提取已完成交付、关键指标环比、阻塞风险与下周计划。\n2. 统一输出结构：本周核心成果（量化）→ 指标趋势与异常归因 → 风险与需协调事项 → 下周重点计划。\n3. 语言精炼客观，可直接用于团队周会或高层邮件汇报。",
            ["skill", "office", "report"],
            "办公文档"),
        CreateSkillCatalogItem(
            "skill-contract-audit",
            "contract-audit",
            "商务合同条款审查与风险标注（支持双视角审查、0-100 风险评分与 Word 高亮批注）",
            "WorkFunny Official",
            "# 商务合同审查技能\n1. 完整阅读合同全文（支持 .docx/.pdf 及扫描件 OCR），核对主体、有效期与金额大小写一致性；优先加载 `contract-review-clauses` 技能执行双视角并行审查。\n2. 依据《民法典》《劳动合同法》等权威法条基准库，并行核查法律合规与商业/缺项风险，计算 0-100 风险评分并用 `render_a2ui` 渲染风险看板。\n3. 针对 .docx 合同优先调用 `office_update_docx`（指定新 outputPath）通过 `annotations` 添加红黄绿高亮与原生 Word 气泡批注，按需开启 `trackChanges`。\n4. 声明本审查为 AI 辅助初审，重大签署前应由持证律师复核。",
            ["skill", "office", "legal"],
            "办公文档"),
        CreateSkillCatalogItem(
            "skill-meeting-minutes",
            "meeting-minutes",
            "会议录音/纪要整理与 Action Items 拆解",
            "Composio Awesome Skills",
            "# 会议纪要与行动项技能\n1. 将零散记录或语音转写稿结构化为：会议主题与参会方 → 核心决议（已拍板）→ 讨论分歧与待确认项 → Action Items 表格（任务 | 负责人 | 截止时间 | 验收标准）。\n2. 剔除口语废话，保留关键数据、时间点与承诺口径。",
            ["skill", "office", "meeting"],
            "办公文档"),
        CreateSkillCatalogItem(
            "skill-data-cleaning",
            "data-cleaning",
            "多表数据清洗、去重、口径对齐与异常检测",
            "Composio Awesome Skills",
            "# 数据清洗与质量核查技能\n1. 先盘点字段类型、缺失率、重复主键与异常极值。\n2. 明确清洗规则（去重策略、时间格式标准化、金额单位统一、编码映射）并记录清洗前后行数对照。\n3. 输出清洗后数据表及《数据质量核查报告》。",
            ["skill", "office", "data"],
            "办公文档"),
        CreateSkillCatalogItem(
            "skill-systematic-debugging",
            "systematic-debugging",
            "系统化排障四步法：先证根因再动手（源自 obra/superpowers）",
            "obra/superpowers",
            "# 系统化排障技能（Systematic Debugging）\n1. 根因调查：严禁盲目猜修！先完整读取报错堆栈、复现步骤、相关日志与近期变更，用 rg_search + code_outline 沿调用链反推源头。\n2. 模式比对：对比正常路径与异常路径的输入/状态差异。\n3. 最小假设验证：提出单一明确假设并设计最小实验或单测验证。\n4. 根因修复与回归：修复后必须跑编译与全量相关测试，附真实通过证据。",
            ["skill", "dev", "debug"],
            "工程研发"),
        CreateSkillCatalogItem(
            "skill-tdd",
            "test-driven-development",
            "TDD 测试驱动开发红-绿-重构工作流（源自 obra/superpowers）",
            "obra/superpowers",
            "# TDD 测试驱动开发技能\n1. Red：先为新需求或 Bug 编写最小失败单元测试，运行 run_command 确认其因预期原因失败。\n2. Green：编写刚好让测试通过的最简洁实现代码，不提前过度设计。\n3. Refactor：在测试全绿保护下重构去重、提升可读性，并再次运行全量测试确认零回归。",
            ["skill", "dev", "testing"],
            "工程研发"),
        CreateSkillCatalogItem(
            "skill-writing-plans",
            "writing-plans",
            "复杂需求拆解与可执行实施计划（源自 obra/superpowers）",
            "obra/superpowers",
            "# 工程实施计划技能\n1. 先只读调研现有代码架构、依赖与测试体系，明确修改边界与非目标。\n2. 将任务拆分为 3-8 个原子可验证步骤，每步写明涉及文件、核心改动点与验证命令。\n3. 调用 update_plan 发布清单，等用户确认后再逐步推进执行。",
            ["skill", "dev", "planning"],
            "工程研发"),
        CreateSkillCatalogItem(
            "skill-verification-gate",
            "verification-before-completion",
            "交付前强制实测验证门禁（源自 obra/superpowers）",
            "obra/superpowers",
            "# 交付前强制验证技能\n1. 严禁在未运行真实构建/测试命令的情况下宣称“已修复/已完成”。\n2. 每次声称完成前必须执行对应构建、类型检查、单元测试与关键路径烟雾测试。\n3. 汇报时如实给出命令、通过数/失败数与关键输出摘要，不隐瞒任何警告或未测项。",
            ["skill", "dev", "qa"],
            "工程研发"),
        CreateSkillCatalogItem(
            "skill-frontend-design",
            "frontend-design",
            "高质感商业前端 UI/动效与设计系统（源自 anthropics/skills）",
            "Anthropic Skills / WorkFunny",
            "# 现代前端视觉与交互设计技能\n1. 拒绝廉价模板感：建立清晰的色彩层次（主画布/侧边栏/克制点缀色）、统一字阶、间距节奏与 1px 细腻边框。\n2. 动效克制丝滑（180-240ms 物理缓动），兼顾浅色与深色双主题对比度及键盘可访问性。\n3. 改动后执行 typecheck 与 build 验证产物体积和零类型错误。",
            ["skill", "dev", "ui", "frontend"],
            "工程研发"),
        CreateSkillCatalogItem(
            "skill-mcp-builder",
            "mcp-builder",
            "快速设计并构建标准 MCP Server（源自 anthropics/skills）",
            "Anthropic Skills / WorkFunny",
            "# MCP Server 构建技能\n1. 按 Model Context Protocol 规范设计清晰的工具名称、JSON Schema 参数与结构化错误返回。\n2. 支持 stdio 或 Streamable HTTP/SSE 传输，确保凭据通过环境变量注入、不硬编码。\n3. 提供标准 mcp.json 接入片段与连通性自检脚本。",
            ["skill", "dev", "mcp"],
            "工程研发"),
        CreateSkillCatalogItem(
            "skill-creator",
            "skill-creator",
            "技能编写器：将你的高频工作流沉淀为标准 SKILL.md",
            "Anthropic Skills / WorkFunny",
            "# SKILL.md 技能编写器\n1. 采访并提炼用户的重复性工作流：触发条件、输入材料、强制步骤、输出模板与避坑清单。\n2. 生成符合开放 Agent Skills 标准的精炼 SKILL.md（含 YAML frontmatter name/description 与可执行指令）。\n3. 保持指令简洁高信噪比，避免冗长套话浪费上下文积分。",
            ["skill", "meta", "workflow"],
            "效率工具"),
        CreateSkillCatalogItem(
            "skill-sql-optimizer",
            "sql-optimizer",
            "SQL 慢查询诊断、索引设计与零停机迁移审查",
            "Composio Awesome Skills",
            "# SQL 优化与数据库迁移技能\n1. 审查 SQL 时优先排查全表扫描、隐式类型转换、N+1 查询与大表锁表风险。\n2. 给出复合索引列顺序建议（高选择性/等值列在前、范围/排序列在后）。\n3. 迁移脚本必须保证幂等、可回滚且兼容线上灰度双写。",
            ["skill", "dev", "database"],
            "工程研发"),
        CreateSkillCatalogItem(
            "skill-security-audit",
            "security-audit",
            "OWASP 安全审计与敏感信息泄漏排查",
            "Composio Awesome Skills",
            "# 应用安全审计技能\n1. 重点扫描：SQL 注入、XSS、SSRF 内网探测、路径穿越、越权访问（IDOR）、硬编码密钥/Token 与不安全反序列化。\n2. 对每项风险标注严重级别、触发链路与最小修复代码。\n3. 修复后补充边界安全单元测试。",
            ["skill", "dev", "security"],
            "工程研发"),
        CreateSkillCatalogItem(
            "skill-git-commit-pro",
            "git-commit-pro",
            "规范 Git 提交说明与 PR 变更复盘生成",
            "Composio Awesome Skills",
            "# Git 提交与 PR 总结技能\n1. 先执行 git status 与 git diff 检查真实变更，不遗漏未跟踪文件或误改配置。\n2. 按 Conventional Commits（feat/fix/refactor/docs/perf）生成清晰中文提交说明与 PR 评审摘要（背景、改动点、验证结果、风险评估）。",
            ["skill", "dev", "git"],
            "工程研发"),
        CreateSkillCatalogItem(
            "skill-api-contract",
            "api-contract-design",
            "REST / OpenAPI 接口契约设计与前后端联调规范",
            "WorkFunny Official",
            "# API 契约设计技能\n1. 统一 REST 命名、分页结构、幂等键、HTTP 状态码与结构化错误码。\n2. 输出完整的请求/响应 JSON 示例、字段约束表与向后兼容升级策略。\n3. 同步给出后端 DTO 与前端 TypeScript 类型定义。",
            ["skill", "dev", "api"],
            "工程研发"),
        CreateSkillCatalogItem(
            "skill-docker-deploy",
            "docker-deploy",
            "Docker 多阶段瘦身构建与零停机发布脚本审查",
            "Composio Awesome Skills",
            "# 容器与发布运维技能\n1. 检查 Dockerfile 多阶段构建、.dockerignore 瘦身、非 root 运行与健康检查探针。\n2. 发布脚本必须遵循原子替换、校验哈希、保留回滚备份与外网实测验证四原则。",
            ["skill", "dev", "devops"],
            "工程研发"),
        CreateSkillCatalogItem(
            "skill-prd-writer",
            "prd-writer",
            "商业级 PRD 产品需求文档与用户故事撰写",
            "Composio Awesome Skills",
            "# PRD 需求文档技能\n1. 结构化产出：背景与目标指标 → 目标用户与核心痛点 → 功能范围（P0/P1/P2）→ 核心流程与状态机 → 异常边界 → 埋点与验收标准。\n2. 避免空泛形容词，每个需求均给出可测试的验收条件。",
            ["skill", "product", "office"],
            "产品与增长"),
        CreateSkillCatalogItem(
            "skill-competitor-research",
            "competitor-research",
            "竞品调研、功能矩阵对比与差异化策略报告",
            "Composio Awesome Skills",
            "# 竞品调研技能\n1. 结合 web_fetch 与本地资料，从产品定位、核心功能矩阵、定价模式、技术路线、用户口碑与短板六个维度横向对比。\n2. 输出结构化对比表与可执行的差异化切入建议，所有数据注明来源。",
            ["skill", "product", "research"],
            "产品与增长"),
        CreateSkillCatalogItem(
            "skill-copywriting-pro",
            "copywriting-pro",
            "商业官网、发布公告与新媒体转化文案打磨",
            "Composio Awesome Skills",
            "# 商业文案打磨技能\n1. 去 AI 味、去空洞口号：用具体数字、真实场景对比与用户痛点说话。\n2. 针对官网 Hero、产品发布说明、公众号/小红书/知乎分别匹配受众节奏与行动引导（CTA）。",
            ["skill", "marketing", "writing"],
            "产品与增长"),
        CreateSkillCatalogItem(
            "skill-doc-coauthoring",
            "doc-coauthoring",
            "深度长文档协同共创与多轮精修（源自 anthropics/skills）",
            "Anthropic Skills / WorkFunny",
            "# 长文档协同共创技能\n1. 三阶段协作：先对齐读者对象与核心目标 → 输出大纲待确认 → 逐章精写并做逻辑一致性、术语统一与删繁就简润色。\n2. 修改已有文档时保留原文优点，逐段标出优化理由。",
            ["skill", "writing", "office"],
            "办公文档"),
        new MarketplaceItemDto(
            "expert-excel-analyst",
            "expert",
            "Excel 数据分析专家",
            "擅长使用 office_read / office_write 解析复杂检验表、财务台账并生成汇总报表。",
            "WorkFunny Official",
            "1.0.0",
            JsonSerializer.Serialize(new ExpertSaveRequest(
                "expert-excel-analyst",
                "Excel 数据分析专家",
                "擅长使用 office_read / office_write 解析复杂检验表、财务台账并生成汇总报表。",
                "You are a senior Excel & Office data analyst. Always inspect spreadsheets with office_read before summarizing, verify totals, and write clean structured outputs with office_write.",
                EnabledSkills: [],
                EnabledMcps: []), RpcJsonOptions.Default),
            ["expert", "office"]),
        new MarketplaceItemDto(
            "expert-dotnet-architect",
            "expert",
            ".NET 10 架构师",
            "专注 C# / .NET 10 工程架构、性能优化与 xUnit 测试覆盖。",
            "WorkFunny Official",
            "1.0.0",
            JsonSerializer.Serialize(new ExpertSaveRequest(
                "expert-dotnet-architect",
                ".NET 10 架构师",
                "专注 C# / .NET 10 工程架构、性能优化与 xUnit 测试覆盖。",
                "You are a principal .NET 10 architect. Use rg_search, code_outline, and read_file to understand existing patterns before editing, keep functions concise, and verify changes with dotnet test.",
                EnabledSkills: ["code-review"],
                EnabledMcps: []), RpcJsonOptions.Default),
            ["expert", "dotnet"])
    ];

    private static MarketplaceItemDto CreateMcpCatalogItem(
        string id,
        string name,
        string description,
        string author,
        McpSaveRequest payload,
        IReadOnlyList<string> tags,
        string category,
        IReadOnlyList<McpTemplateParamDto> configSchema)
        => new(
            id,
            "mcp",
            name,
            description,
            author,
            "1.0.0",
            JsonSerializer.Serialize(payload, RpcJsonOptions.Default),
            tags,
            configSchema,
            category);

    private static MarketplaceItemDto CreateSkillCatalogItem(
        string id,
        string skillName,
        string description,
        string author,
        string content,
        IReadOnlyList<string> tags,
        string category)
        => new(
            id,
            "skill",
            skillName,
            description,
            author,
            "1.0.0",
            JsonSerializer.Serialize(new SkillSaveRequest(skillName, description, content), RpcJsonOptions.Default),
            tags,
            Category: category);
}
