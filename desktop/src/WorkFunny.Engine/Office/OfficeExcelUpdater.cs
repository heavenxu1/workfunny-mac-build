using System.Globalization;
using System.Text.RegularExpressions;
using ClosedXML.Excel;
using WorkFunny.Contracts.Dto;
using WorkFunny.Engine.Tools;

namespace WorkFunny.Engine.Office;

/// <summary>
/// Lossless Excel (.xlsx) updater preserving workbook formatting, themes, charts, and formulas,
/// with explicit Formula vs Value updates, style inheritance, relative formula row shifting,
/// and sheet management (add/clone/delete/rename).
/// </summary>
public sealed partial class OfficeExcelUpdater
{
    [GeneratedRegex(
        @"""(?:""""|[^""])*""|\[(?:[^\[\]]|\[[^\[\]]*\])*\]|(?<![A-Za-z0-9_$.!'\p{L}])((?:'(?:''|[^'])+'!|[A-Za-z0-9_\.\p{L}]+!)?\$?[A-Z]{1,3})(\$?)([1-9][0-9]*)(?![A-Za-z0-9_(\[!.$])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex FormulaCellRefRegex();

    private static readonly char[] InvalidSheetNameChars = [':', '\\', '/', '?', '*', '[', ']'];

    public ExcelUpdateResult Update(ExcelUpdateRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Path))
        {
            throw new ArgumentException("Source path is required.", nameof(request));
        }

        if (!File.Exists(request.Path))
        {
            throw new FileNotFoundException($"Excel file not found: {request.Path}", request.Path);
        }

        var destinationPath = OfficeDocxUpdater.ResolveDestinationPath(request.Path, request.OutputPath);
        var stagingPath = OfficeDocxUpdater.CreateStagingCopy(request.Path, destinationPath);
        var details = new List<string>();
        var updatedCells = 0;
        var appendedRows = 0;
        var sheetOpsApplied = 0;

        try
        {
            using (var wb = new XLWorkbook(stagingPath))
            {
                if (request.SheetOps is { Count: > 0 })
                {
                    foreach (var op in request.SheetOps)
                    {
                        ApplySheetOp(wb, op, request.SheetName);
                        sheetOpsApplied++;
                        details.Add($"SheetOp {op.Action} '{op.SheetName}'");
                    }
                }

                var hasCellOrRowOps = (request.CellUpdates is { Count: > 0 })
                    || (request.AppendRows is { Rows.Count: > 0 });

                if (hasCellOrRowOps)
                {
                    var ws = ResolveWorksheetOrThrow(wb, request.SheetName);

                    if (request.CellUpdates is { Count: > 0 })
                    {
                        foreach (var u in request.CellUpdates)
                        {
                            if (string.IsNullOrWhiteSpace(u.Cell))
                            {
                                throw new ArgumentException("Cell reference cannot be empty.");
                            }

                            var cell = ws.Cell(u.Cell.Trim());
                            if (!string.IsNullOrWhiteSpace(u.Formula))
                            {
                                var f = u.Formula.Trim();
                                cell.FormulaA1 = f.StartsWith('=') ? f : "=" + f;
                            }
                            else if (u.Value is not null)
                            {
                                OfficeEngine.SetCellValuePreservingStyle(cell, u.Value);
                            }

                            if (!string.IsNullOrWhiteSpace(u.NumberFormat))
                            {
                                cell.Style.NumberFormat.Format = u.NumberFormat;
                            }

                            updatedCells++;
                        }

                        details.Add($"Updated {updatedCells} cell(s) in '{ws.Name}'");
                    }

                    if (request.AppendRows is { Rows.Count: > 0 } appendSpec)
                    {
                        var nextRow = (ws.LastRowUsed()?.RowNumber() ?? 0) + 1;
                        var templateRowNum = appendSpec.InheritStyleFromRow;
                        var templateLastCol = 0;
                        if (templateRowNum is not null)
                        {
                            if (templateRowNum.Value < 1)
                            {
                                throw new ArgumentException($"InheritStyleFromRow must be >= 1 (got {templateRowNum.Value}).");
                            }
                            templateLastCol = ws.Row(templateRowNum.Value).LastCellUsed()?.Address.ColumnNumber ?? 0;
                        }

                        foreach (var row in appendSpec.Rows)
                        {
                            var maxCol = Math.Max(row.Count, templateLastCol);
                            for (var c = 0; c < maxCol; c++)
                            {
                                var targetCell = ws.Cell(nextRow, c + 1);
                                IXLCell? templateCell = templateRowNum is not null
                                    ? ws.Cell(templateRowNum.Value, c + 1)
                                    : null;

                                if (templateCell is not null)
                                {
                                    targetCell.Style = templateCell.Style;
                                }

                                var rawVal = c < row.Count ? row[c] : null;
                                if (!string.IsNullOrEmpty(rawVal))
                                {
                                    OfficeEngine.SetCellValuePreservingStyle(targetCell, rawVal);
                                }
                                else if (templateCell is not null && templateCell.HasFormula && appendSpec.AdjustRelativeFormulas)
                                {
                                    var rowDelta = nextRow - templateRowNum!.Value;
                                    var shifted = ShiftFormulaRowReferences(templateCell.FormulaA1, rowDelta);
                                    targetCell.FormulaA1 = shifted.StartsWith('=') ? shifted : "=" + shifted;
                                }
                            }

                            nextRow++;
                            appendedRows++;
                        }

                        details.Add($"Appended {appendedRows} row(s) to '{ws.Name}'");
                    }
                }

                wb.Save();
            }

            OfficeDocxUpdater.CommitStagingFile(stagingPath, destinationPath);
        }
        finally
        {
            OfficeDocxUpdater.TryDeleteTempFile(stagingPath);
        }

        return new ExcelUpdateResult(
            OutputPath: destinationPath,
            UpdatedCells: updatedCells,
            AppendedRows: appendedRows,
            SheetOpsApplied: sheetOpsApplied,
            Details: details);
    }

    internal static IXLWorksheet ResolveWorksheetOrThrow(XLWorkbook wb, string? sheetName)
    {
        if (string.IsNullOrWhiteSpace(sheetName))
        {
            if (wb.Worksheets.Count == 0)
            {
                throw new ToolExecutionException(
                    ToolErrorCode.OFFICE_ANCHOR_NOT_FOUND,
                    retryable: false,
                    summary: "Workbook contains no worksheets.",
                    nextAction: "Add a worksheet before updating cells.");
            }
            return wb.Worksheets.First();
        }

        var trimmed = sheetName.Trim();
        if (wb.TryGetWorksheet(trimmed, out var ws))
        {
            return ws;
        }

        var realSheets = string.Join(", ", wb.Worksheets.Select(w => w.Name));
        throw new ToolExecutionException(
            ToolErrorCode.OFFICE_ANCHOR_NOT_FOUND,
            retryable: false,
            summary: $"Worksheet '{trimmed}' not found.",
            diagnostics: $"Available worksheets: [{realSheets}]",
            nextAction: "Retry with one of the exact worksheet names listed in diagnostics.");
    }

    private static void ApplySheetOp(XLWorkbook wb, ExcelSheetOp op, string? defaultSheetName)
    {
        var action = (op.Action ?? string.Empty).Trim().ToLowerInvariant();
        switch (action)
        {
            case "add":
            {
                if (string.IsNullOrWhiteSpace(op.SheetName))
                {
                    throw new ArgumentException("SheetName is required for 'add' action.");
                }
                var name = op.SheetName.Trim();
                ValidateExcelSheetName(name);
                if (wb.TryGetWorksheet(name, out _))
                {
                    throw new ArgumentException($"Worksheet '{name}' already exists.");
                }
                wb.Worksheets.Add(name);
                break;
            }

            case "clone":
            {
                var sourceName = !string.IsNullOrWhiteSpace(op.SourceSheetName)
                    ? op.SourceSheetName.Trim()
                    : (!string.IsNullOrWhiteSpace(op.SheetName) ? op.SheetName.Trim() : defaultSheetName);
                var sourceWs = ResolveWorksheetOrThrow(wb, sourceName);
                var targetName = !string.IsNullOrWhiteSpace(op.NewSheetName)
                    ? op.NewSheetName.Trim()
                    : (!string.IsNullOrWhiteSpace(op.SourceSheetName) && !string.IsNullOrWhiteSpace(op.SheetName)
                        ? op.SheetName.Trim()
                        : $"{sourceWs.Name}_Copy");
                ValidateExcelSheetName(targetName);
                if (wb.TryGetWorksheet(targetName, out _))
                {
                    throw new ArgumentException($"Worksheet '{targetName}' already exists.");
                }
                sourceWs.CopyTo(targetName);
                break;
            }

            case "delete":
            {
                var ws = ResolveWorksheetOrThrow(wb, op.SheetName);
                if (wb.Worksheets.Count <= 1)
                {
                    throw new ArgumentException($"Cannot delete the only remaining worksheet '{ws.Name}'.");
                }
                ws.Delete();
                break;
            }

            case "rename":
            {
                var sourceName = !string.IsNullOrWhiteSpace(op.SourceSheetName)
                    ? op.SourceSheetName.Trim()
                    : (!string.IsNullOrWhiteSpace(op.SheetName) ? op.SheetName.Trim() : defaultSheetName);
                var ws = ResolveWorksheetOrThrow(wb, sourceName);

                var newName = !string.IsNullOrWhiteSpace(op.NewSheetName)
                    ? op.NewSheetName.Trim()
                    : (!string.IsNullOrWhiteSpace(op.SourceSheetName) && !string.IsNullOrWhiteSpace(op.SheetName)
                        ? op.SheetName.Trim()
                        : null);
                if (string.IsNullOrWhiteSpace(newName))
                {
                    throw new ArgumentException("NewSheetName is required for 'rename' action.");
                }

                ValidateExcelSheetName(newName);
                if (wb.Worksheets.Any(w => !ReferenceEquals(w, ws) && string.Equals(w.Name, newName, StringComparison.OrdinalIgnoreCase)))
                {
                    throw new ArgumentException($"Worksheet '{newName}' already exists.");
                }

                ws.Name = newName;
                break;
            }

            default:
                throw new ArgumentException($"Unsupported Excel sheet action '{op.Action}'. Expected add, clone, delete, or rename.");
        }
    }

    internal static void ValidateExcelSheetName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("Excel worksheet name cannot be empty.");
        }

        if (name.Length > 31)
        {
            throw new ArgumentException($"Excel worksheet name '{name}' exceeds the 31-character limit (length={name.Length}).");
        }

        if (name.IndexOfAny(InvalidSheetNameChars) >= 0)
        {
            throw new ArgumentException($"Excel worksheet name '{name}' contains illegal character(s) (: \\ / ? * [ ]).");
        }
    }

    internal static string ShiftFormulaRowReferences(string formula, int rowDelta)
    {
        if (string.IsNullOrWhiteSpace(formula) || rowDelta == 0)
        {
            return formula;
        }

        return FormulaCellRefRegex().Replace(formula, match =>
        {
            // Group 1 is empty when the match was a string literal "..."
            if (!match.Groups[1].Success)
            {
                return match.Value;
            }

            var prefixAndCol = match.Groups[1].Value;
            var rowDollar = match.Groups[2].Value;
            var rowStr = match.Groups[3].Value;

            // If row has '$' lock, keep absolute row reference unchanged
            if (rowDollar == "$")
            {
                return match.Value;
            }

            // Verify column letters represent a valid Excel column (A..XFD)
            var bangIdx = prefixAndCol.LastIndexOf('!');
            var colPart = (bangIdx >= 0 ? prefixAndCol[(bangIdx + 1)..] : prefixAndCol).TrimStart('$');
            if (!IsValidExcelColumn(colPart))
            {
                return match.Value;
            }

            if (!int.TryParse(rowStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var rowNum))
            {
                return match.Value;
            }

            var newRow = Math.Max(1, rowNum + rowDelta);
            return $"{prefixAndCol}{newRow.ToString(CultureInfo.InvariantCulture)}";
        });
    }

    private static bool IsValidExcelColumn(string col)
    {
        if (string.IsNullOrEmpty(col) || col.Length > 3)
        {
            return false;
        }

        var value = 0;
        foreach (var rawCh in col)
        {
            var ch = char.ToUpperInvariant(rawCh);
            if (ch is < 'A' or > 'Z')
            {
                return false;
            }
            value = (value * 26) + (ch - 'A' + 1);
        }
        return value is >= 1 and <= 16384;
    }
}
