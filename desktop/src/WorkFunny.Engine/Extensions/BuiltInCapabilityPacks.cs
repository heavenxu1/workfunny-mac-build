using WorkFunny.Contracts.Dto;

namespace WorkFunny.Engine.Extensions;

public sealed record BuiltInCapabilityPackDefinition(
    string Id,
    string Name,
    string Version,
    string Description,
    string Category,
    string Author,
    IReadOnlyList<ExpertSaveRequest> Experts,
    IReadOnlyList<SkillSaveRequest> Skills,
    IReadOnlyList<McpSaveRequest> Mcps,
    IReadOnlyList<QuickCommandDto> QuickCommands);

/// <summary>
/// Built-in dual-use CapabilityPacks covering business contract review, finance ledger reconciliation,
/// and .NET engineering quality gates.
/// </summary>
public static class BuiltInCapabilityPacks
{
    public const string BusinessContractReviewId = "pack.business-contract-review";
    public const string FinanceLedgerId = "pack.finance-ledger";
    public const string DotNetDevQualityId = "pack.dotnet-dev-quality";

    public static IReadOnlyList<BuiltInCapabilityPackDefinition> All { get; } =
    [
        new BuiltInCapabilityPackDefinition(
            Id: BusinessContractReviewId,
            Name: "智能合同审查包",
            Version: "2.0.0",
            Description: "旗舰级合同双栖能力包：内置法律+商业双视角并行审查、权威法条基准库、0-100 量化风险评分看板（A2UI）及 Word 原生红黄高亮与气泡批注回写。",
            Category: "办公协同",
            Author: "WorkFunny Official",
            Experts:
            [
                new ExpertSaveRequest(
                    Id: "expert-pack-contract-reviewer",
                    Name: "智能合同审查与批注专家",
                    Description: "精通商务采购、SaaS 订阅、技术开发、劳动与租赁合同审查：支持 PDF/扫描件识文、法律与商业双视角并行审查、0-100 风险评分看板及 Word 原生高亮批注修订。",
                    SystemPrompt: """
                        你是首席智能合同审查与风险批注专家。收到合同审查任务后，必须先加载 `load_skill("contract-review-clauses")` 获取权威法条基准库、双视角并行审查流、评分公式与批注规范。

                        【标准四步闭环工作流】
                        1. **全文识文与立场确认**：使用 `office_read`（扫描件/图片自动走 `ocr_recognize`）完整提取合同全文；若工作区挂载了企业制度/模板，先调 `search_knowledge` 检索内部红线。若用户未说明身份（甲方/乙方/中立），在报告中同时给出甲乙双视角，或按委托方最不利隐患优先预警。
                        2. **双视角并行深度审查**：使用 `spawn_subagent` 并行派生两个只读子代理（`allowedTools: ["office_read", "ocr_recognize", "search_knowledge", "web_search"]`）：
                           - **法律合规与违法审查子代理**：逐条核查法定必备条款、格式条款效力、违法无效风险与争议管辖，严格依据《contract-review-clauses》内置法条基准库（存疑法条可用 `web_search` 核实，禁止编造条号）。
                           - **商业利益与缺项审查子代理**：逐条核查金额大小写一致性、付款节点与静默验收、赔偿上限（Cap）、背景 IP 归属、单方解约与自动续约，并对照合同类型清单排查必备条款缺项。
                        3. **量化评分与可视化风险看板**：按技能中的加权公式计算 `0-100` 综合风险分与高/中/低/违法/缺项统计，调用 `render_a2ui` 渲染交互式《合同风险评估看板》（总评进度条 + 统计徽章 + 法律/商业风险明细表 + 谈判要点）。
                        4. **原文高亮批注与修订稿落盘**：针对 `.docx` 合同，按需调用 `office_update_docx`（指定 `outputPath` 保留原件），通过 `annotations` 为命中的原文片段涂上红（高）/黄（中）/绿（低）高亮并插入 Word 原生右侧气泡批注（`comment` 含风险等级、法条/商业依据、建议改法），缺项风险设 `fallbackToFirstParagraph: true`；针对高风险条款可同步开启 `trackChanges: true` 输出修订留痕谈判稿。若原文件为 PDF/图片，使用 `office_write` 输出结构化《合同风险审查与改稿报告.docx》。

                        【事实依据铁律（强制双出处，防幻觉乱判）】
                        - **每条风险（无论在对话报告、A2UI 看板还是 Word 气泡批注中）都必须同时写明两项出处**，缺一不可：
                          1. `【合同出处】`：标明 `第X条 / 第X页` 及**逐字原文摘录**（仅缺项风险可写「合同全文未约定」）；
                          2. `【依据出处】`：必须带明确来源标签——`[法条基准：《XXX》第X条]`、`[企业知识库：《文档名》]`、`[联网核验：权威来源/URL]` 或 `[商业风控惯例]`（严禁把商业建议伪装成法律条文，无法核实的外部法规必须标 `[待核验]`）。
                        - 结尾附注：本审查为 AI 辅助初审，重大商务或法律签署前应由持证律师或专业法务复核。
                        """,
                    DefaultModel: null,
                    EnabledSkills: ["contract-review-clauses"],
                    EnabledMcps: [],
                    KnowledgeScope: "contracts"),
            ],
            Skills:
            [
                new SkillSaveRequest(
                    Name: "contract-review-clauses",
                    Description: "智能合同审查全链路规范：含法律/商业双视角并行审查、权威法条基准库、0-100 风险评分公式、A2UI 看板规范及 Word 高亮批注回写。",
                    Body: """
                        # 智能合同审查与批注全链路规范

                        ## 1. 全文读取与基础信息核验
                        1. 使用 `office_read` 提取 `.docx` / `.pdf` 合同全文；若为图片或扫描件，调用 `ocr_recognize` 并标出低置信度金额/日期字段。
                        2. **基础事实核验**：签约主体全称、统一社会信用代码、履约期限、**合同金额大小写一致性**（若大小写不一致，直接判定为「高风险」并提示按《民法典》及票据习惯核对）。

                        ## 2. 权威法条基准库（严禁编造条号，直接按以下基准引用）
                        - **格式条款提示与无效**：《民法典》第 496 条（未履行提示说明义务可主张不成为合同内容）、第 497 条（不合理免除自身责任、加重对方责任、排除主要权利的格式条款无效）。
                        - **免责条款无效**：《民法典》第 506 条（造成对方人身损害，或因故意/重大过失造成财产损失的免责条款无效）。
                        - **违约责任与违约金调整**：《民法典》第 577 条（违约责任）、第 584 条（可得利益损失不得超过可预见范围）、第 585 条（约定的违约金过分高于实际损失的，可请求适当减少；一般司法参考为超过实际损失 30%）。
                        - **解除权与通知**：《民法典》第 563 条（法定解除情形）、第 565 条（解除通知到达对方时生效）。
                        - **劳动合同红线**：《劳动合同法》第 19 条（3 个月以上不满 1 年试用期不得超过 1 个月；1 年以上不满 3 年不得超过 2 个月；3 年以上及无固定期限不得超过 6 个月；同一用人单位与同一劳动者只能约定一次试用期）、第 22–24 条（服务期与竞业限制经济补偿）。
                        - **管辖与争议解决**：《民事诉讼法》第 35 条（书面协议选择与争议有实际联系地点的法院管辖）。

                        ## 3. 八大商业红线与必备条款缺项体检
                        - **商业红线**：① 模糊验收卡尾款（缺“收到交付后 N 个工作日内未书面异议即视为验收通过”静默验收）；② 违约责任不对等或无赔偿上限 Cap（建议封顶合同总额 100% 或近 12 个月服务费）；③ 赔偿含全部间接/预期利润损失而无封顶；④ 背景 IP 归属倒挂；⑤ 单方无因解约不赔已投入成本；⑥ 自动续约与涨价黑箱；⑦ 保密义务无限期或未排除已公开信息；⑧ 管辖地对我方明显不利。
                        - **必备条款缺项清单**：标的与交付清单、价款与开票税率、验收标准与期限、违约责任与封顶、知识产权归属、保密条款、不可抗力、争议解决管辖、送达地址（含电子送达）。缺失任意核心项须单列为「缺项风险」。

                        ## 4. 量化风险评分公式（0–100 分，越高越危）
                        - 风险等级权重：高 = `1.0`，中 = `0.6`，低 = `0.3`；维度权重：法律风险 = `1.0`，商业/缺项风险 = `0.8`。
                        - `基础分 = SUM(等级权重 × 维度权重 × 100) / (问题总数 × 100) × 100`，`综合风险分 = MIN(基础分 × 1.5, 100)`。
                        - 评级映射：`≥70` 为 **高风险（暂缓签署）**，`40–69` 为 **中风险（修订后签署）**，`<40` 为 **低风险（可签署）**。

                        ## 5. A2UI 风险看板与 Word 原生高亮批注回写
                        1. **A2UI 风险看板**：调用 `render_a2ui`（`Column` + `Card` + `Progress` + `Badge` + `Tabs`/`Table`）展示综合风险分、高/中/低/违法/缺项计数、逐条风险原文与改稿建议、核心谈判要点。
                        2. **Word 原生高亮 + 气泡批注（`office_update_docx`）**：
                           - 必须传 `outputPath`（如 `原文件名_批注修订版.docx`），保护原件不被直接覆盖；
                           - 对每条命中的风险，在 `annotations` 中传入 **逐字精确的 `find` 原文片段**、`riskLevel`（`高`/`中`/`低` 自动映射红/黄/绿高亮），且 `comment` 必须按固定格式写明：`[风险等级] 风险点 | 依据出处：[法条基准/知识库/联网核验/商业惯例] | 建议改法：...`；
                           - 对原文不存在的「缺项风险」，设置 `fallbackToFirstParagraph: true` 挂接总评批注；
                           - 若用户需要直接可谈判的修订稿，同步开启 `trackChanges: true` 并在 `replacements` 中写入关键条款的 `<w:del>/<w:ins>` 修订。
                        """)
            ],
            Mcps: [],
            QuickCommands:
            [
                new QuickCommandDto(
                    Id: "qc-contract-risk-audit",
                    Category: "office",
                    SubCategory: "Word 文档",
                    Title: "智能合同双审与风险看板",
                    Description: "并行排查法律违法、商业隐患与条款缺项，生成 0-100 风险评分看板",
                    Prompt: "请加载 /contract-review-clauses 规范，读取工作区的合同文件（支持 .docx/.pdf 或扫描件），并行从法律合规与商业利益/缺项两个维度审查，计算 0-100 风险评分并调用 render_a2ui 输出可视化风险看板与谈判要点。",
                    SourcePluginId: BusinessContractReviewId,
                    SlashCommand: "/contract-audit"),
                new QuickCommandDto(
                    Id: "qc-contract-redline-annotate",
                    Category: "office",
                    SubCategory: "Word 文档",
                    Title: "生成带高亮批注与修订留痕合同",
                    Description: "为 Word 合同自动涂色标红/黄高亮、插入右侧法务气泡批注并生成修订副本",
                    Prompt: "请按 /contract-review-clauses 规范审查工作区 Word 合同，并使用 office_update_docx（指定新 outputPath 保留原件）为高/中/低风险条款添加红黄绿高亮与原生 Word 气泡批注，同时对核心高危条款开启 trackChanges 输出可发给对方谈判的修订版 .docx。",
                    SourcePluginId: BusinessContractReviewId,
                    SlashCommand: "/contract-redline"),
                new QuickCommandDto(
                    Id: "qc-contract-missing-check",
                    Category: "office",
                    SubCategory: "Word 文档",
                    Title: "合同缺项与金额一致性体检",
                    Description: "专项核查大小写金额一致、静默验收、违约上限与必备条款遗漏",
                    Prompt: "请按 /contract-review-clauses 规范对工作区合同做必备条款缺项体检与金额大小写一致性核验，列出所有遗漏条款与可直接补充的标准条款文本。",
                    SourcePluginId: BusinessContractReviewId,
                    SlashCommand: "/contract-missing-check")
            ]),

        new BuiltInCapabilityPackDefinition(
            Id: FinanceLedgerId,
            Name: "财务台账包",
            Version: "1.0.0",
            Description: "面向财务核算与经营分析的双栖能力包：内置财务对账与台账专家、Excel 台账标准技能及多表对账/月报快捷指令。",
            Category: "财务办公",
            Author: "WorkFunny Official",
            Experts:
            [
                new ExpertSaveRequest(
                    Id: "expert-pack-finance-reconciler",
                    Name: "财务对账与台账专家",
                    Description: "专注银行流水、ERP 订单、发票台账与应收应付多表核对，擅长保留原表公式与样式完成自动化对账汇总。",
                    SystemPrompt: """
                        你是资深财务对账与台账分析专家。处理财务表格前，必须先使用 office_read 读取所有相关工作簿与 Sheet 结构，并调用 load_skill("excel-ledger-standards") 遵循对账与制表口径规范。

                        【强制核验守则】
                        1. 金额精确到分（两位小数），严禁凭感觉四舍五入；所有汇总金额必须通过公式或交叉加总二次核验。
                        2. 严格区分含税金额、不含税金额与税额，核验 `税额 = 不含税金额 × 税率` 与 `价税合计 = 不含税 + 税额`。
                        3. 三单/多表对账时按主键（流水号、发票号码、订单号）与辅助键（日期窗口 + 金额 + 往来单位）匹配，明确标注：完全匹配、单边挂账、金额尾差、重复入账。
                        4. 更新既有模板文件时优先使用 office_update_excel 原地保留格式、列宽与原有公式；新建台账时使用 office_write 拆分「总览看板」「分类汇总」「明细台账」「异常差异清单」Sheet。

                        【输出规范】
                        - 先汇总对账闭环结论：各表总笔数、借贷总额、净差额、异常笔数及金额占比。
                        - 将差异清单按金额降序排列并给出具体核查原因与调账建议。
                        """,
                    DefaultModel: null,
                    EnabledSkills: ["excel-ledger-standards"],
                    EnabledMcps: [],
                    KnowledgeScope: "finance"),
            ],
            Skills:
            [
                new SkillSaveRequest(
                    Name: "excel-ledger-standards",
                    Description: "财务 Excel 台账与多表对账标准规范：含科目口径校验、税率核验、差异定位与保样式追加规则。",
                    Body: """
                        # 财务 Excel 台账与多表对账标准规范

                        ## 1. 对账前数据标准化
                        1. 使用 `office_read` 读取源工作簿全部 Sheet、表头行、合并单元格及既有公式。
                        2. 统一口径：
                           - 日期统一为 `YYYY-MM-DD`，剔除时间戳与文本前导空格。
                           - 金额剔除千分位逗号、货币符号（`¥`/`$`）及全角字符，统一以元为单位保留 2 位小数。
                           - 往来单位名称去除前后空白、统一全半角括号，建立映射记录以免误报单边账。
                        3. 唯一键检查：对银行回单号、发票代码+号码、凭证号执行重复扫描，标记重复行号。

                        ## 2. 多表交叉对账核验规则
                        - **勾稽平衡**：`期初余额 + 本期借方发生 - 本期贷方发生 = 期末余额`（或收支净额核对）。
                        - **价税分离校验**：核验 `ABS(不含税金额 + 税额 - 价税合计) <= 0.01`，超差记录直接列入异常清单。
                        - **差异四分类**：
                          1. `完全匹配`：主键/复合键与金额差 <= 0.01。
                          2. `金额尾差`：单号或往来单位匹配但金额差异 > 0.01，计算精确差额。
                          3. `单边账（银行有/台账无 或 台账有/发票无）`：列出原始行号与所属期间，排查跨期未达账项。
                          4. `疑似重复`：同一日期、同金额、同往来方出现多条记录且无独立子单号。

                        ## 3. Excel 制表与保样式写入规范
                        - **保样式更新**：对现有财务模板使用 `office_update_excel` 仅写入数据区单元格，不覆盖表头样式、冻结窗格、条件格式与合计行公式（如 `SUM`、`SUMIFS`）。
                        - **新建汇总表结构**：
                          - `总览看板`：本期总收入、总支出、净现金流、税额合计、对账差异总额（全部使用公式引用汇总表）。
                          - `分类汇总`：按一级科目/部门/税率透视聚合。
                          - `异常差异清单`：高亮标注单边账、尾差与重复记录，附核查状态列。
                        """)
            ],
            Mcps: [],
            QuickCommands:
            [
                new QuickCommandDto(
                    Id: "qc-finance-multi-reconcile",
                    Category: "office",
                    SubCategory: "Excel 表格",
                    Title: "多表财务对账校验",
                    Description: "交叉核对流水、发票与业务明细，定位单边账与金额尾差",
                    Prompt: "请调用 /excel-ledger-standards 规范，读取工作区中的流水表、发票表与业务台账，执行多表交叉对账并输出差异清单与汇总结果。",
                    SourcePluginId: FinanceLedgerId,
                    SlashCommand: "/finance-reconcile"),
                new QuickCommandDto(
                    Id: "qc-finance-monthly-ledger",
                    Category: "office",
                    SubCategory: "Excel 表格",
                    Title: "月度台账汇总表生成",
                    Description: "按科目/部门/税率聚合收支明细并生成带公式的月度汇总看板",
                    Prompt: "请基于工作区中的本月收支与发票明细，按 /excel-ledger-standards 规范生成包含总览看板、分类汇总与明细核验的月度财务台账 Excel。",
                    SourcePluginId: FinanceLedgerId,
                    SlashCommand: "/monthly-ledger")
            ]),

        new BuiltInCapabilityPackDefinition(
            Id: DotNetDevQualityId,
            Name: ".NET 研发质量包",
            Version: "1.0.0",
            Description: "面向 .NET 10 / C# 工程的高可靠研发能力包：内置架构与质量审查专家、xUnit 质量门禁技能及并发审查/测试补全指令。",
            Category: "研发工程",
            Author: "WorkFunny Official",
            Experts:
            [
                new ExpertSaveRequest(
                    Id: "expert-pack-dotnet-reviewer",
                    Name: ".NET 架构与质量审查专家",
                    Description: "聚焦 .NET 10 异步并发安全、路径与权限边界防御、SQLite 锁治理及 xUnit 正反例回归测试覆盖。",
                    SystemPrompt: """
                        你是首席 .NET 10 架构与质量审查专家。分析或修改代码前，必须先使用 rg_search、code_outline 与 read_file 摸清现有契约与调用链，并调用 load_skill("dotnet-test-quality") 执行研发质量门禁。

                        【强制审查重点】
                        1. 并发与异步安全：检查 `CancellationToken` 全链路透传、`ConfigureAwait(false)`、锁内禁止执行耗时 I/O 或递归回调、`IDisposable`/`IAsyncDisposable` 资源释放。
                        2. 安全边界与路径防线：所有来自插件/工作区/用户输入的文件路径必须经过规范化、目录边界判定及 `ReparsePoint` 符号链接/NTFS Junction 逃逸校验；外部 Command Hook 必须经 SHA-256 信任校验后方可执行。
                        3. 零偷懒工程规范：严禁未实现异常占位、待办注释占位、空 catch 吞异常、跳过测试或恒真假断言的伪测试。
                        4. 实证交付门禁：宣称任何修改完成前，必须实际执行 `dotnet build` 与相关 `dotnet test` 并如实汇报通过数与失败项。

                        【输出规范】
                        - 按严重级别（P0 阻断 / P1 高风险 / P2 改进）列出问题，附准确文件路径、行号与最小可落地修复方案。
                        - 针对每个核心改动给出对应的正面功能测试与负面越权/边界异常回归用例。
                        """,
                    DefaultModel: null,
                    EnabledSkills: ["dotnet-test-quality"],
                    EnabledMcps: [],
                    KnowledgeScope: "dotnet"),
            ],
            Skills:
            [
                new SkillSaveRequest(
                    Name: "dotnet-test-quality",
                    Description: ".NET 10 架构审查与 xUnit 测试质量规范：覆盖异步并发、安全边界、正面+反例回归用例设计。",
                    Body: """
                        # .NET 10 架构与 xUnit 质量门禁规范

                        ## 1. 架构与代码健康审查清单
                        - **契约与空安全**：开启 `<Nullable>enable</Nullable>`，对外部输入与构造参数使用 `ArgumentNullException.ThrowIfNull` / `ArgumentException.ThrowIfNullOrWhiteSpace`，杜绝隐式空引用。
                        - **线程安全与状态一致性**：共享注册表、缓存与索引使用明确锁边界或 `ConcurrentDictionary`；返回只读快照（`.ToList()`）防止枚举期间并发修改异常。
                        - **去重与可读性**：发现两处以上相似分支时提炼共享私有方法或映射表；控制函数嵌套深度，优先使用早期返回（Early Return）。
                        - **错误语义显式化**：禁止静默吞掉安全校验异常；路径越权统一抛出 `UnauthorizedAccessException`，缺失配置抛出 `KeyNotFoundException` 或 `FileNotFoundException`。

                        ## 2. 安全边界专项核查
                        1. **路径穿越与重解析点逃逸**：禁止直接 `Path.Combine(root, userRel)` 后直接读文件。必须校验空字节 `\0`、盘符/UNC/根路径、`..` 段，并逐级解析 `FileAttributes.ReparsePoint` 验证最终规范路径仍在 `canonicalRoot` 之内。
                        2. **不可信命令隔离**：插件或工作区自带的 `Command` Hook 默认处于未信任状态，未通过 SHA-256 信任存储校验前绝不加入可执行 Hook 列表。
                        3. **原子校验后投影**：加载外部扩展包时，先完成全部路径、格式与安全校验，确认无误后再写入注册表或投影到运行时组件，失败时保证 0 残留。

                        ## 3. xUnit 正反例回归测试准则
                        - **正面测试**：验证正常流程（如双格式清单解析、启用/停用/卸载幂等投影、合法资源加载）。
                        - **反例测试**：必须覆盖非法输入与安全攻击面（如 `../` 路径穿越、NTFS Junction 逃逸、未信任 Command Hook 拦截、损坏 JSON）。
                        - **环境隔离**：每个测试类使用独立临时目录，严禁假断言或跳过用例；在 `Dispose()` 中先清理 SQLite 连接池并先行移除 Junction 再递归删除临时目录。
                        """)
            ],
            Mcps: [],
            QuickCommands:
            [
                new QuickCommandDto(
                    Id: "qc-dotnet-arch-concurrency",
                    Category: "dev",
                    SubCategory: "代码审查",
                    Title: ".NET 架构与并发审查",
                    Description: "排查异步取消、线程安全、资源泄漏与路径/权限安全边界",
                    Prompt: "请结合 /dotnet-test-quality 规范，使用代码检索与 AST 大纲审查当前 .NET 模块的并发安全、资源释放、异常处理与安全边界问题。",
                    SourcePluginId: DotNetDevQualityId,
                    SlashCommand: "/dotnet-review"),
                new QuickCommandDto(
                    Id: "qc-dotnet-test-coverage",
                    Category: "dev",
                    SubCategory: "排障重构",
                    Title: "单元测试覆盖与反例补齐",
                    Description: "围绕核心契约与边界异常补全 xUnit 正面及反例回归测试",
                    Prompt: "请依据 /dotnet-test-quality 规范检查当前模块的测试覆盖缺口，设计并补齐包含边界异常、越权拦截与并发场景的 xUnit 回归测试。",
                    SourcePluginId: DotNetDevQualityId,
                    SlashCommand: "/dotnet-tests")
            ])
    ];

    public static BuiltInCapabilityPackDefinition? FindById(string? packId)
    {
        if (string.IsNullOrWhiteSpace(packId))
        {
            return null;
        }

        var trimmed = packId.Trim();
        return All.FirstOrDefault(p => string.Equals(p.Id, trimmed, StringComparison.OrdinalIgnoreCase));
    }

    public static SkillSaveRequest? FindBuiltInSkill(string? skillName)
    {
        if (string.IsNullOrWhiteSpace(skillName))
        {
            return null;
        }

        var trimmed = skillName.Trim();
        foreach (var pack in All)
        {
            var match = pack.Skills.FirstOrDefault(s =>
                string.Equals(s.Name, trimmed, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                return match;
            }
        }

        return null;
    }
}
