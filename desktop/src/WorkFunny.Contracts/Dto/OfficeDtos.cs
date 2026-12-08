namespace WorkFunny.Contracts.Dto;

/// <summary>
/// Structured read request for office_read supporting Excel, Word, PowerPoint, and PDF.
/// </summary>
public sealed record OfficeReadRequest(
    string Path,
    string Mode = "content",
    string? SheetName = null,
    string? Range = null,
    int RowOffset = 0,
    int RowLimit = 200,
    bool IncludeFormulas = false,
    int ParagraphStart = 0,
    int ParagraphLimit = 200,
    int PageStart = 1,
    int PageLimit = 50);

// --- Excel Write Specs ---

public sealed record ExcelColumnFormat(
    int ColumnIndex = 0,
    string? ColumnLetter = null,
    string Format = "text",
    string? CustomNumberFormat = null,
    double? Width = null);

public sealed record ExcelChartSpec(
    string Type = "bar",
    string? Title = null,
    string? CategoryColumn = null,
    IReadOnlyList<string>? ValueColumns = null,
    int? CategoryColIndex = null,
    IReadOnlyList<int>? ValueColIndices = null,
    string? DataRange = null,
    int? AnchorRow = null,
    int? AnchorCol = null);

public sealed record ExcelSheetWriteSpec(
    string Name,
    IReadOnlyList<string> Headers,
    IReadOnlyList<IReadOnlyList<string>> Rows,
    string Theme = "corporate_blue",
    IReadOnlyList<ExcelColumnFormat>? ColumnFormats = null,
    bool FreezeTopRow = true,
    bool AutoFilter = true,
    bool TotalRow = false,
    string TotalRowFunction = "SUM",
    IReadOnlyList<int>? TotalColumns = null,
    ExcelChartSpec? Chart = null);

// --- Word (DOCX) Write Specs ---

public sealed record DocxConfigSpec(
    string PaperSize = "A4",
    double MarginTopInches = 1.0,
    double MarginBottomInches = 1.0,
    double MarginLeftInches = 1.0,
    double MarginRightInches = 1.0,
    string? HeaderText = null,
    bool FooterPageNumbers = false,
    string? FooterText = null,
    string Theme = "corporate_blue");

public sealed record DocxRichBlockSpec(
    string Type,
    string? Text = null,
    int Level = 1,
    IReadOnlyList<string>? Items = null,
    IReadOnlyList<IReadOnlyList<string>>? Rows = null,
    bool RepeatHeaderRow = true,
    IReadOnlyList<double>? ColumnWidthsPct = null,
    string? ImagePath = null,
    int? WidthPx = null,
    int? HeightPx = null,
    string? CalloutTitle = null,
    string? CalloutStyle = "info");

// --- PowerPoint (PPTX) Write Specs ---

public sealed record PptxKpiCardSpec(
    string Label,
    string Value,
    string? Delta = null);

public sealed record PptxRichSlideSpec(
    string Layout = "title_bullets",
    string? Title = null,
    string? Subtitle = null,
    IReadOnlyList<string>? Bullets = null,
    IReadOnlyList<string>? LeftColumn = null,
    IReadOnlyList<string>? RightColumn = null,
    string? LeftTitle = null,
    string? RightTitle = null,
    IReadOnlyList<PptxKpiCardSpec>? KpiCards = null,
    IReadOnlyList<IReadOnlyList<string>>? TableRows = null,
    string? ImagePath = null,
    string? Notes = null,
    string? ThemeName = null);

public sealed record PptxPresentationSpec(
    IReadOnlyList<PptxRichSlideSpec> Slides,
    string ThemeName = "corporate_blue",
    string? Title = null);

// --- DOCX Lossless Update Specs ---

public sealed record DocxTextReplacement(
    string Find,
    string Replace,
    bool MatchCase = true,
    bool WholeWord = false);

public sealed record DocxTableOp(
    string Action,
    int TableIndex,
    int? RowIndex = null,
    int? ColumnIndex = null,
    string? Value = null,
    IReadOnlyList<IReadOnlyList<string>>? Rows = null,
    int? TemplateRowIndex = null,
    int? InsertAfterRowIndex = null);

public sealed record DocxParagraphOp(
    string Action,
    int? ParagraphIndex = null,
    string? AnchorText = null,
    string? Text = null,
    string? StyleId = null);

public sealed record DocxAnnotationOp(
    string Find,
    string? Comment = null,
    string? HighlightColor = null,
    string? RiskLevel = null,
    string? Author = null,
    string? Initials = null,
    bool MatchCase = false,
    bool FallbackToFirstParagraph = false);

public sealed record DocxUpdateRequest(
    string Path,
    string? OutputPath = null,
    bool TrackChanges = false,
    string Author = "WorkFunny",
    IReadOnlyList<DocxTextReplacement>? Replacements = null,
    IReadOnlyList<DocxTableOp>? TableOps = null,
    IReadOnlyList<DocxParagraphOp>? ParagraphOps = null,
    IReadOnlyList<DocxAnnotationOp>? Annotations = null);

public sealed record DocxUpdateResult(
    string OutputPath,
    int ReplacementsApplied,
    int TableOpsApplied,
    int ParagraphOpsApplied,
    bool TrackChangesEnabled,
    IReadOnlyList<string> Details,
    int AnnotationsApplied = 0);

// --- PPTX Lossless Update Specs ---

public sealed record PptxPlaceholderReplacement(
    string Find,
    string Replace,
    int? SlideNumber = null,
    bool MatchCase = true);

public sealed record PptxShapeTextOp(
    int SlideNumber,
    string? ShapeName = null,
    uint? ShapeId = null,
    string? Text = null,
    IReadOnlyList<string>? Lines = null,
    string? Find = null,
    string? Replace = null);

public sealed record PptxTableUpdateOp(
    int SlideNumber,
    int TableIndex = 0,
    string? ShapeName = null,
    uint? ShapeId = null,
    int RowIndex = 0,
    int ColumnIndex = 0,
    string Value = "");

public sealed record PptxSlideCloneOp(
    int SourceSlideNumber,
    int? InsertAfterSlideNumber = null);

public sealed record PptxSlideNotesOp(
    int SlideNumber,
    string Notes);

public sealed record PptxImageReplaceOp(
    int SlideNumber,
    string ImagePath,
    string? ShapeName = null,
    uint? ShapeId = null);

public sealed record PptxUpdateRequest(
    string Path,
    string? OutputPath = null,
    IReadOnlyList<PptxPlaceholderReplacement>? ReplacePlaceholders = null,
    IReadOnlyList<PptxShapeTextOp>? SetShapeTexts = null,
    IReadOnlyList<PptxTableUpdateOp>? UpdateTables = null,
    IReadOnlyList<PptxSlideCloneOp>? CloneSlides = null,
    IReadOnlyList<int>? DeleteSlides = null,
    IReadOnlyList<int>? ReorderSlides = null,
    IReadOnlyList<PptxSlideNotesOp>? SetNotes = null,
    IReadOnlyList<PptxImageReplaceOp>? ReplaceImages = null);

public sealed record PptxUpdateResult(
    string OutputPath,
    int PlaceholdersReplaced,
    int ShapesUpdated,
    int TablesUpdated,
    int SlidesCloned,
    int SlidesDeleted,
    bool Reordered,
    int NotesUpdated,
    int ImagesReplaced,
    IReadOnlyList<string> Details);

// --- Excel Lossless Update Specs ---

public sealed record ExcelCellUpdateSpec(
    string Cell,
    string? Value = null,
    string? Formula = null,
    string? NumberFormat = null);

public sealed record ExcelAppendRowsSpec(
    IReadOnlyList<IReadOnlyList<string>> Rows,
    int? InheritStyleFromRow = null,
    bool AdjustRelativeFormulas = true);

public sealed record ExcelSheetOp(
    string Action,
    string SheetName,
    string? SourceSheetName = null,
    string? NewSheetName = null);

public sealed record ExcelUpdateRequest(
    string Path,
    string? OutputPath = null,
    string? SheetName = null,
    IReadOnlyList<ExcelCellUpdateSpec>? CellUpdates = null,
    ExcelAppendRowsSpec? AppendRows = null,
    IReadOnlyList<ExcelSheetOp>? SheetOps = null);

public sealed record ExcelUpdateResult(
    string OutputPath,
    int UpdatedCells,
    int AppendedRows,
    int SheetOpsApplied,
    IReadOnlyList<string> Details);
