using System.Net;
using ClosedXML.Excel;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using DocumentFormat.OpenXml.Wordprocessing;
using WorkFunny.Contracts.Dto;
using WorkFunny.Engine.Cloud;
using WorkFunny.Engine.Extensions;
using WorkFunny.Engine.Office;
using WorkFunny.Engine.Storage;
using WorkFunny.Engine.Tools;

namespace WorkFunny.Engine.Tests;

public sealed class M3ExtensionsAndOfficeTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"wf_m3_test_{Guid.NewGuid():N}");

    public M3ExtensionsAndOfficeTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void SkillLoader_ParsesYamlFrontmatter_AndManagesCrud()
    {
        var loader = new SkillLoader(Path.Combine(_tempDir, "skills"));
        var saved = loader.SaveSkill(new SkillSaveRequest(
            "SQL Reviewer",
            "Review PostgreSQL migrations and queries",
            "# Rules\n- Always use parameterized queries."));

        Assert.True(File.Exists(saved.FilePath));
        var list = loader.ListSkills();
        Assert.Single(list);
        Assert.Equal("SQL Reviewer", list[0].Name);
        Assert.Equal("Review PostgreSQL migrations and queries", list[0].Description);

        var detail = loader.GetSkillContent("SQL Reviewer");
        Assert.Contains("parameterized queries", detail.Content);

        var summary = loader.BuildSystemPromptSummary();
        Assert.Contains("SQL Reviewer", summary);

        Assert.True(loader.DeleteSkill("SQL Reviewer"));
        Assert.Empty(loader.ListSkills());
    }

    [Fact]
    public void McpManager_ImportsAndPersistsClaudeCursorSchema()
    {
        var mcpPath = Path.Combine(_tempDir, "mcp.json");
        var mgr = new McpManager(mcpPath);

        var importJson = """
            {
              "mcpServers": {
                "fs": {
                  "command": "npx",
                  "args": ["-y", "@modelcontextprotocol/server-filesystem", "."],
                  "env": { "NODE_ENV": "production" },
                  "disabled": false
                },
                "remote": {
                  "url": "https://mcp.example.com/sse",
                  "disabled": true
                }
              }
            }
            """;

        var imported = mgr.ImportMcpJson(importJson);
        Assert.Equal(2, imported.Count);
        Assert.True(File.Exists(mcpPath));

        var fs = imported.Single(s => s.Name == "fs");
        Assert.Equal("stdio", fs.Transport);
        Assert.True(fs.Enabled);

        var remote = imported.Single(s => s.Name == "remote");
        Assert.Equal("sse", remote.Transport);
        Assert.False(remote.Enabled);

        var toggled = mgr.ToggleMcp("remote", true);
        Assert.True(toggled.Single(s => s.Name == "remote").Enabled);

        var afterDel = mgr.DeleteMcp("fs");
        Assert.Single(afterDel);
    }

    [Fact]
    public async Task ExpertManager_AndMarketplace_CrudAndOfflineInstall()
    {
        var db = new AppDatabase(Path.Combine(_tempDir, "m3.db"));
        var experts = new ExpertManager(db);
        var mcp = new McpManager(Path.Combine(_tempDir, "mcp.json"));
        var skills = new SkillLoader(Path.Combine(_tempDir, "skills"));
        var store = new DpapiTokenStore(_tempDir);

        var savedExpert = experts.SaveExpert(new ExpertSaveRequest(
            null,
            "Security Auditor",
            "Audits auth & permissions",
            "Check every boundary.",
            "glm-5.3-high",
            ["code-review"],
            ["fs"],
            "workspace"));

        Assert.Single(experts.ListExperts());
        Assert.Equal("Security Auditor", experts.GetExpert(savedExpert.Id)?.Name);

        using var http = new HttpClient(new StubHttpMessageHandler((_, _) => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));
        var market = new MarketplaceService(http, store, mcp, skills, experts);

        var items = await market.GetItemsAsync();
        Assert.True(items.Count >= 5);

        var installSkill = await market.InstallItemAsync("skill-code-review");
        Assert.True(installSkill.Installed);
        Assert.Single(skills.ListSkills());

        var installExpert = await market.InstallItemAsync("expert-excel-analyst");
        Assert.True(installExpert.Installed);
        Assert.Equal(2, experts.ListExperts().Count);

        Assert.True(experts.DeleteExpert(savedExpert.Id));
    }

    [Fact]
    public void OfficeEngine_XlsxAndDocx_WriteAndReadRoundtrip()
    {
        var engine = new OfficeEngine();

        var xlsxPath = Path.Combine(_tempDir, "report.xlsx");
        engine.WriteExcel(xlsxPath,
        [
            new ExcelSheetSpec("Summary", ["Item", "Qty", "Amount"], [["Widget", "10", "99.5"], ["Gadget", "5", "40"]])
        ]);
        var xlsxMd = engine.ReadAsMarkdown(xlsxPath);
        Assert.Contains("## Sheet: Summary", xlsxMd);
        Assert.Contains("| Item | Qty | Amount |", xlsxMd);
        Assert.Contains("Widget", xlsxMd);

        var fileTools = new WorkspaceFileTools();
        var preview = fileTools.ReadFile(_tempDir, "report.xlsx");
        Assert.Equal("office-markdown", preview.EncodingName);
        Assert.Contains("Widget", preview.Content);

        var docxPath = Path.Combine(_tempDir, "spec.docx");
        engine.WriteDocx(docxPath,
        [
            new DocxBlockSpec("heading", "Project Overview", 1),
            new DocxBlockSpec("paragraph", "This is a native .NET 10 OpenXML document."),
            new DocxBlockSpec("table", Rows: [["Key", "Value"], ["Version", "3.0"]])
        ]);
        var docxMd = engine.ReadAsMarkdown(docxPath);
        Assert.Contains("# Project Overview", docxMd);
        Assert.Contains("native .NET 10 OpenXML document", docxMd);
        Assert.Contains("| Key | Value |", docxMd);
        Assert.Contains("| Version | 3.0 |", docxMd);
    }

    [Fact]
    public void WriteExcel_PreservesFormulas_LongIds_AndLeadingZeros()
    {
        var engine = new OfficeEngine();
        var xlsxPath = Path.Combine(_tempDir, "safe-values.xlsx");

        engine.WriteExcel(xlsxPath,
        [
            new ExcelSheetSpec(
                "Payroll",
                ["IdCard", "Amount", "StaffNo"],
                [
                    ["110101199003071234", "10", "001245"],
                    ["110101199003075678", "20", "000089"],
                    ["310101199501019999", "30", "012340"],
                    ["Total", "=SUM(B2:B4)", "'007777"]
                ])
        ]);

        using var wb = new XLWorkbook(xlsxPath);
        var ws = wb.Worksheet("Payroll");

        // Formula cell must be real Excel formula
        var formulaCell = ws.Cell("B5");
        Assert.True(formulaCell.HasFormula);
        Assert.Contains("SUM(B2:B4)", formulaCell.FormulaA1, StringComparison.OrdinalIgnoreCase);

        // 18-digit ID card must remain exact string, never scientific notation
        var idCell = ws.Cell("A2");
        Assert.Equal(XLDataType.Text, idCell.DataType);
        Assert.Equal("110101199003071234", idCell.GetString());

        // Leading-zero staff number must preserve all leading zeros
        var staffCell = ws.Cell("C2");
        Assert.Equal(XLDataType.Text, staffCell.DataType);
        Assert.Equal("001245", staffCell.GetString());

        // Explicit apostrophe text also preserved cleanly
        var explicitTextCell = ws.Cell("C5");
        Assert.Equal(XLDataType.Text, explicitTextCell.DataType);
        Assert.Equal("007777", explicitTextCell.GetString());

        // Normal numeric cells remain numeric
        Assert.Equal(XLDataType.Number, ws.Cell("B2").DataType);
        Assert.Equal(10.0, ws.Cell("B2").GetDouble());
    }

    [Fact]
    public void WriteDocx_CreatesValidStylesXmlWithHeadingsAndYaHeiFont()
    {
        var engine = new OfficeEngine();
        var docxPath = Path.Combine(_tempDir, "styled-report.docx");

        engine.WriteDocx(docxPath,
        [
            new DocxBlockSpec("heading", "一级标题：项目总结", 1),
            new DocxBlockSpec("heading", "二级标题：核心指标", 2),
            new DocxBlockSpec("heading", "三级标题：明细说明", 3),
            new DocxBlockSpec("paragraph", "中文正文排版验证段落。"),
            new DocxBlockSpec("table", Rows: [["项目", "数值"], ["收入", "100万"]])
        ]);

        using var doc = WordprocessingDocument.Open(docxPath, isEditable: false);
        var stylesPart = doc.MainDocumentPart?.StyleDefinitionsPart;
        Assert.NotNull(stylesPart);
        Assert.NotNull(stylesPart!.Styles);

        var styleIds = stylesPart.Styles!.Elements<Style>().Select(s => s.StyleId?.Value).ToList();
        Assert.Contains("Normal", styleIds);
        Assert.Contains("Heading1", styleIds);
        Assert.Contains("Heading2", styleIds);
        Assert.Contains("Heading3", styleIds);

        var yaHeiFonts = stylesPart.Styles
            .Descendants<RunFonts>()
            .Where(rf => string.Equals(rf.EastAsia?.Value, "Microsoft YaHei", StringComparison.Ordinal))
            .ToList();
        Assert.NotEmpty(yaHeiFonts);

        var validator = new OpenXmlValidator(FileFormatVersions.Office2021);
        var errors = validator.Validate(doc).ToList();
        Assert.True(errors.Count == 0, string.Join(Environment.NewLine, errors.Select(e => $"{e.Path?.XPath}: {e.Description}")));
    }
}
