using WorkFunny.Contracts.Dto;

namespace WorkFunny.Engine.Extensions;

/// <summary>
/// Thread-safe registry of built-in, plugin-contributed, and skill-derived quick commands
/// replacing the hardcoded quickCmdCatalog in ChatWorkspace.vue.
/// </summary>
public sealed class QuickCommandRegistry
{
    private static readonly IReadOnlyList<QuickCommandDto> DefaultCommands =
    [
        new("o-xl-1", "office", "Excel 表格", "检验表整理成趋势与周报", "解析多 Sheet 检验表，输出良率趋势与异常批次", "请读取当前工作区的 Excel 检验表，统计各批次良率趋势、定位异常记录，并生成一份结构化周报。", "builtin"),
        new("o-xl-2", "office", "Excel 表格", "原表保留样式追加数据", "在不破坏公式与格式的前提下更新单元格", "请帮我检查工作区中的 Excel 模板，保留原有样式和公式，将最新数据追加写入到指定工作表中。", "builtin"),
        new("o-xl-3", "office", "Excel 表格", "多表合并与数据清洗", "去重、核对差异并输出汇总表", "请扫描工作区中的 Excel 文件，完成数据清洗、去重与核对，并输出一份新的汇总 Excel 表格。", "builtin"),
        new("o-doc-1", "office", "Word 文档", "商务合同条款核对", "排查付款周期、违约责任与隐藏风险点", "请阅读工作区中的 Word/PDF 合同文件，重点核对付款条件、交付周期与违约条款，列出风险点与修改建议。", "builtin"),
        new("o-doc-2", "office", "Word 文档", "会议纪要转正式汇报", "生成规范可编辑的 .docx 报告", "请根据当前资料整理一份结构清晰、带多级标题的正式项目汇报，并导出为 Word (.docx) 文档。", "builtin"),
        new("o-ppt-1", "office", "PPT 汇报", "生成经营复盘 PPT", "自动提炼核心指标并输出原生 .pptx", "请根据工作区里的业务数据与文档，提炼核心结论，生成一份 8-10 页的原生可编辑 PPT (.pptx) 汇报。", "builtin"),
        new("o-ocr-1", "office", "OCR 识图", "扫描件 / 发票本地识别", "调用本地离线 OCR 提取文字并入表", "请使用本地 OCR 识别工作区中的图片或扫描版 PDF 单据，提取关键字段并整理成表格。", "builtin"),
        new("d-arch-1", "dev", "架构分析", "阅读项目并评估进度", "结合 AST 与全文检索快速梳理核心模块", "请先检索当前工作区目录结构与关键文档，评估项目当前进度、核心模块边界与潜在技术债。", "builtin"),
        new("d-arch-2", "dev", "架构分析", "梳理接口契约与调用链", "定位关键类/方法定义与上下游依赖", "请使用 AST 大纲与全文检索，帮我梳理当前项目的核心接口调用链和数据流向。", "builtin"),
        new("d-rev-1", "dev", "代码审查", "审查近期改动与安全隐患", "检查并发、空指针、权限边界与性能", "请检查当前工作区最近的代码改动，重点审查安全性、边界条件、性能瓶颈并给出最小修改建议。", "builtin"),
        new("d-fix-1", "dev", "排障重构", "Plan 模式先规划再重构", "先输出分步方案，批准后再动手修改", "请先只读调研需要重构的模块，制定清晰的分步实施计划并列出涉及文件和测试方案，等我批准后再修改。", "builtin"),
        new("d-fix-2", "dev", "排障重构", "运行构建与单元测试自检", "自动执行编译测试并定位失败原因", "请在当前工作区运行项目构建和单元测试，如果存在失败项请精准定位根因并给出修复方案。", "builtin")
    ];

    private readonly SkillLoader? _skillLoader;
    private readonly Dictionary<string, IReadOnlyList<QuickCommandDto>> _pluginCommands = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _sync = new();

    public QuickCommandRegistry(SkillLoader? skillLoader = null)
    {
        _skillLoader = skillLoader;
    }

    public IReadOnlyList<QuickCommandDto> BuiltInCommands => DefaultCommands;

    public void RegisterPluginCommands(string pluginId, IEnumerable<QuickCommandDto> commands)
    {
        if (string.IsNullOrWhiteSpace(pluginId))
        {
            throw new ArgumentException("Plugin ID is required.", nameof(pluginId));
        }

        ArgumentNullException.ThrowIfNull(commands);
        var normalizedPluginId = pluginId.Trim();

        var deduped = new List<QuickCommandDto>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var cmd in commands)
        {
            if (cmd is null || string.IsNullOrWhiteSpace(cmd.Id) || string.IsNullOrWhiteSpace(cmd.Title))
            {
                continue;
            }

            var id = cmd.Id.Trim();
            if (!seen.Add(id))
            {
                continue;
            }

            deduped.Add(cmd with
            {
                Id = id,
                Category = string.IsNullOrWhiteSpace(cmd.Category) ? "plugin" : cmd.Category.Trim(),
                SubCategory = string.IsNullOrWhiteSpace(cmd.SubCategory) ? normalizedPluginId : cmd.SubCategory.Trim(),
                Title = cmd.Title.Trim(),
                Description = cmd.Description?.Trim() ?? string.Empty,
                Prompt = cmd.Prompt ?? string.Empty,
                SourcePluginId = normalizedPluginId,
                SlashCommand = string.IsNullOrWhiteSpace(cmd.SlashCommand) ? null : cmd.SlashCommand.Trim()
            });
        }

        lock (_sync)
        {
            _pluginCommands[normalizedPluginId] = deduped;
        }
    }

    public bool UnregisterPluginCommands(string pluginId)
    {
        if (string.IsNullOrWhiteSpace(pluginId))
        {
            return false;
        }

        lock (_sync)
        {
            return _pluginCommands.Remove(pluginId.Trim());
        }
    }

    public IReadOnlyList<QuickCommandDto> ListCommands(
        string? category = null,
        string? subCategory = null,
        string? query = null)
    {
        var all = new List<QuickCommandDto>();
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        static void AddIfUnique(List<QuickCommandDto> target, HashSet<string> seen, QuickCommandDto cmd)
        {
            if (cmd is not null && !string.IsNullOrWhiteSpace(cmd.Id) && seen.Add(cmd.Id.Trim()))
            {
                target.Add(cmd);
            }
        }

        // Built-in default commands always take precedence over duplicate IDs from plugins or skills.
        foreach (var builtIn in DefaultCommands)
        {
            AddIfUnique(all, seenIds, builtIn);
        }

        lock (_sync)
        {
            foreach (var kv in _pluginCommands.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
            {
                foreach (var cmd in kv.Value)
                {
                    AddIfUnique(all, seenIds, cmd);
                }
            }
        }

        if (_skillLoader is not null)
        {
            foreach (var skill in _skillLoader.ListSkills())
            {
                var sub = string.Equals(skill.Location, "workspace", StringComparison.OrdinalIgnoreCase)
                    ? "工作区技能"
                    : "本地技能";
                var slash = $"/{skill.Name}";
                AddIfUnique(all, seenIds, new QuickCommandDto(
                    Id: $"sk-{skill.Name}",
                    Category: "skills",
                    SubCategory: sub,
                    Title: slash,
                    Description: string.IsNullOrWhiteSpace(skill.Description) ? "点击填入技能指令" : skill.Description,
                    Prompt: $"{slash} ",
                    SourcePluginId: "skill-loader",
                    SlashCommand: slash));
            }
        }

        IEnumerable<QuickCommandDto> seq = all;

        if (!string.IsNullOrWhiteSpace(category) &&
            !string.Equals(category.Trim(), "all", StringComparison.OrdinalIgnoreCase))
        {
            var cat = category.Trim();
            seq = seq.Where(c => string.Equals(c.Category, cat, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(subCategory) &&
            !string.Equals(subCategory.Trim(), "all", StringComparison.OrdinalIgnoreCase))
        {
            var sub = subCategory.Trim();
            seq = seq.Where(c => string.Equals(c.SubCategory, sub, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(query))
        {
            var q = query.Trim();
            seq = seq.Where(c =>
                c.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                c.Description.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                c.SubCategory.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                c.Category.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                c.Prompt.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                (c.SlashCommand?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false));
        }

        return seq.ToList();
    }

    public IReadOnlyList<string> ListCategories()
        => ListCommands()
            .Select(c => c.Category)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    public IReadOnlyList<string> ListSubCategories(string? category = null)
        => ListCommands(category: category)
            .Select(c => c.SubCategory)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
}
