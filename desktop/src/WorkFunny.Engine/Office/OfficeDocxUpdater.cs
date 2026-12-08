using System.Globalization;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using WorkFunny.Contracts.Dto;
using WorkFunny.Engine.Tools;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace WorkFunny.Engine.Office;

/// <summary>
/// Lossless Word (.docx) template updater with cross-run text replacement, native Track Changes
/// (&lt;w:del&gt;/&lt;w:ins&gt;), template row cloning, and structural paragraph operations.
/// </summary>
public sealed class OfficeDocxUpdater
{
    public DocxUpdateResult Update(DocxUpdateRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Path))
        {
            throw new ArgumentException("Source path is required.", nameof(request));
        }

        if (!File.Exists(request.Path))
        {
            throw new FileNotFoundException($"Word document not found: {request.Path}", request.Path);
        }

        var destinationPath = ResolveDestinationPath(request.Path, request.OutputPath);
        var stagingPath = CreateStagingCopy(request.Path, destinationPath);
        var details = new List<string>();
        var replacementsApplied = 0;
        var tableOpsApplied = 0;
        var paragraphOpsApplied = 0;
        var annotationsApplied = 0;
        var author = string.IsNullOrWhiteSpace(request.Author) ? "WorkFunny" : request.Author.Trim();

        try
        {
            using (var doc = WordprocessingDocument.Open(stagingPath, isEditable: true, OfficeEngine.SafeOpenSettings))
            {
                var mainPart = doc.MainDocumentPart
                    ?? throw new InvalidDataException($"Document has no MainDocumentPart: {destinationPath}");
                var body = mainPart.Document?.Body
                    ?? throw new InvalidDataException($"Document has no Body: {destinationPath}");

                var nextRevId = GetNextRevisionId(mainPart);

                if (request.Replacements is { Count: > 0 })
                {
                    var containers = EnumerateEditableContainers(mainPart, body);
                    foreach (var rep in request.Replacements)
                    {
                        if (string.IsNullOrEmpty(rep.Find))
                        {
                            throw new ArgumentException("Replacement 'Find' string cannot be empty.");
                        }

                        var countForRule = 0;
                        foreach (var container in containers)
                        {
                            var paragraphs = container.Descendants<W.Paragraph>().ToList();
                            foreach (var p in paragraphs)
                            {
                                countForRule += ReplaceInParagraph(p, rep, request.TrackChanges, author, ref nextRevId);
                            }
                        }

                        replacementsApplied += countForRule;
                        details.Add($"Replace '{rep.Find}' -> '{rep.Replace}': {countForRule} match(es)");
                    }
                }

                if (request.TableOps is { Count: > 0 })
                {
                    foreach (var op in request.TableOps)
                    {
                        var applied = ApplyTableOp(body, op, request.TrackChanges, author, ref nextRevId);
                        tableOpsApplied += applied;
                        details.Add($"Table[{op.TableIndex}] {op.Action}: {applied} change(s)");
                    }
                }

                if (request.ParagraphOps is { Count: > 0 })
                {
                    foreach (var op in request.ParagraphOps)
                    {
                        ApplyParagraphOp(body, op, request.TrackChanges, author, ref nextRevId);
                        paragraphOpsApplied++;
                        details.Add($"Paragraph {op.Action}");
                    }
                }

                if (request.Annotations is { Count: > 0 })
                {
                    var containers = EnumerateEditableContainers(mainPart, body);
                    foreach (var ann in request.Annotations)
                    {
                        if (string.IsNullOrWhiteSpace(ann.Find) && !ann.FallbackToFirstParagraph)
                        {
                            throw new ArgumentException("Annotation 'Find' string cannot be empty unless FallbackToFirstParagraph is true.");
                        }

                        var applied = ApplyAnnotation(mainPart, body, containers, ann, author);
                        annotationsApplied += applied;
                        var preview = string.IsNullOrWhiteSpace(ann.Find)
                            ? "<document>"
                            : (ann.Find.Length > 28 ? ann.Find[..28] + "..." : ann.Find);
                        details.Add(applied > 0
                            ? $"Annotate '{preview}': {applied} match(es)"
                            : $"Annotate '{preview}': Unmatched (0 match)");
                    }
                }

                mainPart.Document!.Save();
                foreach (var headerPart in mainPart.HeaderParts)
                {
                    headerPart.Header?.Save();
                }
                foreach (var footerPart in mainPart.FooterParts)
                {
                    footerPart.Footer?.Save();
                }
            }

            CommitStagingFile(stagingPath, destinationPath);
        }
        finally
        {
            TryDeleteTempFile(stagingPath);
        }

        return new DocxUpdateResult(
            OutputPath: destinationPath,
            ReplacementsApplied: replacementsApplied,
            TableOpsApplied: tableOpsApplied,
            ParagraphOpsApplied: paragraphOpsApplied,
            TrackChangesEnabled: request.TrackChanges,
            Details: details,
            AnnotationsApplied: annotationsApplied);
    }

    internal static string ResolveDestinationPath(string sourcePath, string? outputPath)
    {
        if (string.IsNullOrWhiteSpace(outputPath))
        {
            return sourcePath;
        }

        var fullSrc = Path.GetFullPath(sourcePath);
        var fullDst = Path.GetFullPath(outputPath);
        return string.Equals(fullSrc, fullDst, StringComparison.OrdinalIgnoreCase)
            ? sourcePath
            : outputPath;
    }

    internal static string CreateStagingCopy(string sourcePath, string destinationPath)
    {
        var fullSrc = Path.GetFullPath(sourcePath);
        var fullDst = Path.GetFullPath(destinationPath);
        var dir = Path.GetDirectoryName(fullDst);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var ext = Path.GetExtension(fullDst);
        var baseName = Path.GetFileNameWithoutExtension(fullDst);
        var stagingPath = Path.Combine(
            dir ?? Path.GetTempPath(),
            $".{baseName}.{Guid.NewGuid():N}{(string.IsNullOrEmpty(ext) ? ".tmp" : ext)}");
        File.Copy(fullSrc, stagingPath, overwrite: true);
        return stagingPath;
    }

    internal static void CommitStagingFile(string stagingPath, string destinationPath)
    {
        var fullDst = Path.GetFullPath(destinationPath);
        File.Move(stagingPath, fullDst, overwrite: true);
    }

    internal static void TryDeleteTempFile(string tempPath)
    {
        try
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
        catch
        {
            // Best-effort cleanup of staging temp file.
        }
    }

    private static List<OpenXmlElement> EnumerateEditableContainers(MainDocumentPart mainPart, W.Body body)
    {
        var list = new List<OpenXmlElement> { body };
        foreach (var hp in mainPart.HeaderParts)
        {
            if (hp.Header is not null)
            {
                list.Add(hp.Header);
            }
        }
        foreach (var fp in mainPart.FooterParts)
        {
            if (fp.Footer is not null)
            {
                list.Add(fp.Footer);
            }
        }
        return list;
    }

    private sealed record CharEntry(
        W.Text? TextNode,
        OpenXmlElement? SpecialNode,
        int OffsetInNode,
        W.Run OwnerRun,
        char Ch);

    private static int ReplaceInParagraph(
        W.Paragraph paragraph,
        DocxTextReplacement rep,
        bool trackChanges,
        string author,
        ref int nextRevId)
    {
        var charMap = BuildCharMap(paragraph);
        if (charMap.Count == 0)
        {
            return 0;
        }

        var fullText = new string(charMap.Select(c => c.Ch).ToArray());
        var comparison = rep.MatchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var matches = FindMatches(fullText, rep.Find, comparison, rep.WholeWord);
        if (matches.Count == 0)
        {
            return 0;
        }

        // Process matches in reverse order so earlier character indices remain valid.
        for (var i = matches.Count - 1; i >= 0; i--)
        {
            var (start, length) = matches[i];
            var endExclusive = start + length;
            var first = charMap[start];
            var last = charMap[endExclusive - 1];

            var firstText = first.TextNode;
            var lastText = last.TextNode;
            var prefix = firstText is not null ? firstText.Text[..first.OffsetInNode] : string.Empty;
            var suffix = lastText is not null ? lastText.Text[(last.OffsetInNode + 1)..] : string.Empty;
            var matchedText = fullText.Substring(start, length);

            if (!trackChanges)
            {
                if (firstText is not null && ReferenceEquals(firstText, lastText))
                {
                    firstText.Text = prefix + rep.Replace + suffix;
                    firstText.Space = SpaceProcessingModeValues.Preserve;
                }
                else
                {
                    RemoveIntermediateNodes(charMap, start, endExclusive, firstText, lastText);

                    if (firstText is not null)
                    {
                        firstText.Text = prefix + rep.Replace;
                        firstText.Space = SpaceProcessingModeValues.Preserve;
                        if (lastText is not null)
                        {
                            lastText.Text = suffix;
                            lastText.Space = SpaceProcessingModeValues.Preserve;
                        }
                    }
                    else if (lastText is not null)
                    {
                        lastText.Text = rep.Replace + suffix;
                        lastText.Space = SpaceProcessingModeValues.Preserve;
                    }
                    else
                    {
                        var insertedText = new W.Text(rep.Replace) { Space = SpaceProcessingModeValues.Preserve };
                        if (first.SpecialNode is not null && first.SpecialNode.Parent == first.OwnerRun)
                        {
                            first.SpecialNode.InsertBeforeSelf(insertedText);
                        }
                        else
                        {
                            first.OwnerRun.AppendChild(insertedText);
                        }
                    }
                }
            }
            else
            {
                var rPrTemplate = first.OwnerRun.RunProperties?.CloneNode(true) as W.RunProperties;
                var utcNow = DateTime.UtcNow;

                var delRun = new W.Run();
                if (rPrTemplate is not null)
                {
                    delRun.AppendChild(rPrTemplate.CloneNode(true));
                }
                delRun.AppendChild(new W.DeletedText(matchedText) { Space = SpaceProcessingModeValues.Preserve });

                var delElement = new W.DeletedRun(delRun)
                {
                    Id = nextRevId++.ToString(CultureInfo.InvariantCulture),
                    Author = author,
                    Date = utcNow
                };

                var insRun = new W.Run();
                if (rPrTemplate is not null)
                {
                    insRun.AppendChild(rPrTemplate.CloneNode(true));
                }
                insRun.AppendChild(new W.Text(rep.Replace) { Space = SpaceProcessingModeValues.Preserve });

                var insElement = new W.InsertedRun(insRun)
                {
                    Id = nextRevId++.ToString(CultureInfo.InvariantCulture),
                    Author = author,
                    Date = utcNow
                };

                var sameRun = ReferenceEquals(first.OwnerRun, last.OwnerRun);
                if (sameRun)
                {
                    var lastXmlNode = (OpenXmlElement?)lastText ?? last.SpecialNode;
                    var trailingSiblings = new List<OpenXmlElement>();
                    if (lastXmlNode is not null)
                    {
                        var sib = lastXmlNode.NextSibling();
                        while (sib is not null)
                        {
                            var next = sib.NextSibling();
                            sib.Remove();
                            trailingSiblings.Add(sib);
                            sib = next;
                        }
                    }

                    RemoveIntermediateNodes(charMap, start, endExclusive, firstText, lastText);

                    if (firstText is not null)
                    {
                        firstText.Text = prefix;
                        firstText.Space = SpaceProcessingModeValues.Preserve;
                    }

                    if (lastText is not null && !ReferenceEquals(firstText, lastText))
                    {
                        lastText.Remove();
                    }

                    OpenXmlElement anchor = first.OwnerRun;
                    if (anchor.Parent is W.Hyperlink hlink && trailingSiblings.Count == 0 && string.IsNullOrEmpty(suffix))
                    {
                        anchor = hlink;
                    }

                    anchor.InsertAfterSelf(delElement);
                    delElement.InsertAfterSelf(insElement);

                    if (suffix.Length > 0 || trailingSiblings.Count > 0)
                    {
                        var lastRPr = last.OwnerRun.RunProperties?.CloneNode(true) as W.RunProperties ?? rPrTemplate;
                        var suffixRun = new W.Run();
                        if (lastRPr is not null)
                        {
                            suffixRun.AppendChild(lastRPr.CloneNode(true));
                        }
                        if (suffix.Length > 0)
                        {
                            suffixRun.AppendChild(new W.Text(suffix) { Space = SpaceProcessingModeValues.Preserve });
                        }
                        foreach (var ts in trailingSiblings)
                        {
                            suffixRun.AppendChild(ts);
                        }
                        insElement.InsertAfterSelf(suffixRun);
                    }
                }
                else
                {
                    RemoveIntermediateNodes(charMap, start, endExclusive, firstText, lastText);

                    if (firstText is not null)
                    {
                        firstText.Text = prefix;
                        firstText.Space = SpaceProcessingModeValues.Preserve;
                    }
                    if (lastText is not null)
                    {
                        lastText.Text = suffix;
                        lastText.Space = SpaceProcessingModeValues.Preserve;
                    }

                    OpenXmlElement anchor = first.OwnerRun;
                    if (first.OwnerRun.Parent is W.Hyperlink firstHlink &&
                        !ReferenceEquals(last.OwnerRun.Parent, firstHlink))
                    {
                        anchor = firstHlink;
                    }

                    anchor.InsertAfterSelf(delElement);
                    delElement.InsertAfterSelf(insElement);
                }
            }
        }

        PruneEmptyRuns(paragraph);
        return matches.Count;
    }

    private static void RemoveIntermediateNodes(
        List<CharEntry> charMap,
        int start,
        int endExclusive,
        W.Text? firstText,
        W.Text? lastText)
    {
        var seenText = new HashSet<W.Text>();
        var seenSpecial = new HashSet<OpenXmlElement>();
        for (var k = start; k < endExclusive; k++)
        {
            var entry = charMap[k];
            if (entry.TextNode is { } tn)
            {
                if (!ReferenceEquals(tn, firstText) && !ReferenceEquals(tn, lastText) && seenText.Add(tn))
                {
                    tn.Text = string.Empty;
                }
            }
            else if (entry.SpecialNode is { } sn && seenSpecial.Add(sn))
            {
                if (sn.Parent is not null)
                {
                    sn.Remove();
                }
            }
        }
    }

    private static List<CharEntry> BuildCharMap(W.Paragraph paragraph)
    {
        var map = new List<CharEntry>();
        AppendContainerChars(paragraph, paragraph, map);
        return map;
    }

    private static void AppendContainerChars(W.Paragraph rootParagraph, OpenXmlElement container, List<CharEntry> map)
    {
        foreach (var child in container.ChildElements)
        {
            switch (child)
            {
                case W.DeletedRun:
                case W.Paragraph:
                case W.ParagraphProperties:
                    continue;

                case W.Run run:
                    foreach (var rc in run.ChildElements)
                    {
                        if (rc is W.Text textNode)
                        {
                            var text = textNode.Text ?? string.Empty;
                            for (var i = 0; i < text.Length; i++)
                            {
                                map.Add(new CharEntry(textNode, null, i, run, text[i]));
                            }
                        }
                        else if (rc is W.TabChar tab)
                        {
                            map.Add(new CharEntry(null, tab, 0, run, '\t'));
                        }
                        else if (rc is W.Break br && (br.Type is null || br.Type.Value == W.BreakValues.TextWrapping))
                        {
                            map.Add(new CharEntry(null, br, 0, run, '\n'));
                        }
                    }
                    break;

                case W.InsertedRun ins:
                    AppendContainerChars(rootParagraph, ins, map);
                    break;

                case W.Hyperlink hlink:
                    AppendContainerChars(rootParagraph, hlink, map);
                    break;
            }
        }
    }

    private static T? GetNearestAncestor<T>(OpenXmlElement node) where T : OpenXmlElement
    {
        var cur = node.Parent;
        while (cur is not null)
        {
            if (cur is T match)
            {
                return match;
            }
            cur = cur.Parent;
        }
        return null;
    }

    private static List<(int Start, int Length)> FindMatches(
        string text,
        string find,
        StringComparison comparison,
        bool wholeWord)
    {
        var results = new List<(int, int)>();
        var idx = 0;
        while (idx <= text.Length - find.Length)
        {
            var pos = text.IndexOf(find, idx, comparison);
            if (pos < 0)
            {
                break;
            }

            if (wholeWord && !IsWholeWordBoundary(text, pos, find.Length))
            {
                idx = pos + 1;
                continue;
            }

            results.Add((pos, find.Length));
            idx = pos + find.Length;
        }
        return results;
    }

    private static bool IsWholeWordBoundary(string text, int start, int length)
    {
        var leftOk = start == 0 || !IsWordChar(text[start - 1]);
        var rightIdx = start + length;
        var rightOk = rightIdx >= text.Length || !IsWordChar(text[rightIdx]);
        return leftOk && rightOk;
    }

    private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c == '_';

    private static void PruneEmptyRuns(W.Paragraph paragraph)
    {
        var runs = paragraph.Descendants<W.Run>()
            .Where(r => ReferenceEquals(GetNearestAncestor<W.Paragraph>(r), paragraph)
                && GetNearestAncestor<W.DeletedRun>(r) is null)
            .ToList();
        foreach (var run in runs)
        {
            var hasNonTextContent = run.ChildElements.Any(c =>
                c is not W.RunProperties and not W.Text and not W.DeletedText);
            if (hasNonTextContent)
            {
                continue;
            }

            var hasAnyNonEmptyText = run.Elements<W.Text>().Any(t => !string.IsNullOrEmpty(t.Text))
                || run.Elements<W.DeletedText>().Any(t => !string.IsNullOrEmpty(t.Text));
            if (!hasAnyNonEmptyText)
            {
                run.Remove();
            }
        }

        foreach (var hlink in paragraph.Elements<W.Hyperlink>().ToList())
        {
            if (!hlink.ChildElements.Any())
            {
                hlink.Remove();
            }
        }

        foreach (var ins in paragraph.Elements<W.InsertedRun>().ToList())
        {
            if (!ins.ChildElements.Any())
            {
                ins.Remove();
            }
        }
    }

    private static int ApplyTableOp(
        W.Body body,
        DocxTableOp op,
        bool trackChanges,
        string author,
        ref int nextRevId)
    {
        var tables = body.Descendants<W.Table>().ToList();
        if (op.TableIndex < 0 || op.TableIndex >= tables.Count)
        {
            throw new ToolExecutionException(
                ToolErrorCode.OFFICE_ANCHOR_NOT_FOUND,
                retryable: false,
                summary: $"Word table index {op.TableIndex} not found.",
                diagnostics: tables.Count == 0
                    ? "Document contains 0 tables."
                    : $"Valid tableIndex range: 0..{tables.Count - 1} (total {tables.Count} tables).",
                nextAction: "Inspect the document structure with office_read and specify a valid tableIndex.");
        }

        var table = tables[op.TableIndex];
        var rows = table.Elements<W.TableRow>().ToList();
        var action = (op.Action ?? string.Empty).Trim().ToLowerInvariant();

        switch (action)
        {
            case "set_cell":
            {
                if (op.RowIndex is null || op.RowIndex < 0 || op.RowIndex >= rows.Count)
                {
                    throw new ToolExecutionException(
                        ToolErrorCode.OFFICE_ANCHOR_NOT_FOUND,
                        retryable: false,
                        summary: $"Table[{op.TableIndex}] row index {op.RowIndex} not found.",
                        diagnostics: $"Valid rowIndex range: 0..{Math.Max(0, rows.Count - 1)} (total {rows.Count} rows).",
                        nextAction: "Provide a valid rowIndex within the table.");
                }

                var row = rows[op.RowIndex.Value];
                var cells = row.Elements<W.TableCell>().ToList();
                if (op.ColumnIndex is null || op.ColumnIndex < 0 || op.ColumnIndex >= cells.Count)
                {
                    throw new ToolExecutionException(
                        ToolErrorCode.OFFICE_ANCHOR_NOT_FOUND,
                        retryable: false,
                        summary: $"Table[{op.TableIndex}].Row[{op.RowIndex}] column index {op.ColumnIndex} not found.",
                        diagnostics: $"Valid columnIndex range: 0..{Math.Max(0, cells.Count - 1)} (total {cells.Count} columns).",
                        nextAction: "Provide a valid columnIndex within the row.");
                }

                SetTableCellText(cells[op.ColumnIndex.Value], op.Value ?? string.Empty, trackChanges, author, ref nextRevId);
                return 1;
            }

            case "append_rows":
            {
                if (op.Rows is null || op.Rows.Count == 0)
                {
                    return 0;
                }

                W.TableRow? template = null;
                if (op.TemplateRowIndex is not null)
                {
                    var tidx = op.TemplateRowIndex.Value;
                    if (tidx < 0 || tidx >= rows.Count)
                    {
                        throw new ToolExecutionException(
                            ToolErrorCode.OFFICE_ANCHOR_NOT_FOUND,
                            retryable: false,
                            summary: $"Table[{op.TableIndex}] templateRowIndex {tidx} not found.",
                            diagnostics: $"Valid templateRowIndex range: 0..{Math.Max(0, rows.Count - 1)}.",
                            nextAction: "Use a valid templateRowIndex.");
                    }
                    template = rows[tidx];
                }
                else if (rows.Count > 0)
                {
                    template = rows[^1];
                }

                var added = 0;
                foreach (var rowData in op.Rows)
                {
                    var newRow = CreateRowFromTemplateOrPlain(template, rowData, trackChanges, author, ref nextRevId);
                    table.AppendChild(newRow);
                    added++;
                }
                return added;
            }

            case "clone_template_row":
            {
                var tidx = op.TemplateRowIndex ?? op.RowIndex ?? -1;
                if (tidx < 0 || tidx >= rows.Count)
                {
                    throw new ToolExecutionException(
                        ToolErrorCode.OFFICE_ANCHOR_NOT_FOUND,
                        retryable: false,
                        summary: $"Table[{op.TableIndex}] templateRowIndex {tidx} not found.",
                        diagnostics: rows.Count == 0
                            ? "Table has 0 rows."
                            : $"Valid templateRowIndex range: 0..{rows.Count - 1} (total {rows.Count} rows).",
                        nextAction: "Provide a valid templateRowIndex to clone.");
                }

                var templateRow = rows[tidx];
                var dataRows = op.Rows is { Count: > 0 }
                    ? op.Rows
                    : [Array.Empty<string>()];

                OpenXmlElement insertAnchor;
                if (op.InsertAfterRowIndex is not null)
                {
                    var insIdx = op.InsertAfterRowIndex.Value;
                    if (insIdx < 0 || insIdx >= rows.Count)
                    {
                        throw new ToolExecutionException(
                            ToolErrorCode.OFFICE_ANCHOR_NOT_FOUND,
                            retryable: false,
                            summary: $"Table[{op.TableIndex}] insertAfterRowIndex {insIdx} not found.",
                            diagnostics: $"Valid insertAfterRowIndex range: 0..{rows.Count - 1}.",
                            nextAction: "Provide a valid insertAfterRowIndex.");
                    }
                    insertAnchor = rows[insIdx];
                }
                else
                {
                    insertAnchor = templateRow;
                }

                var clonedCount = 0;
                foreach (var rowData in dataRows)
                {
                    var cloned = CreateRowFromTemplateOrPlain(templateRow, rowData, trackChanges, author, ref nextRevId);
                    insertAnchor.InsertAfterSelf(cloned);
                    insertAnchor = cloned;
                    clonedCount++;
                }
                return clonedCount;
            }

            case "delete_row":
            {
                if (op.RowIndex is null || op.RowIndex < 0 || op.RowIndex >= rows.Count)
                {
                    throw new ToolExecutionException(
                        ToolErrorCode.OFFICE_ANCHOR_NOT_FOUND,
                        retryable: false,
                        summary: $"Table[{op.TableIndex}] row index {op.RowIndex} not found for deletion.",
                        diagnostics: $"Valid rowIndex range: 0..{Math.Max(0, rows.Count - 1)}.",
                        nextAction: "Provide a valid rowIndex.");
                }
                rows[op.RowIndex.Value].Remove();
                return 1;
            }

            default:
                throw new ArgumentException($"Unsupported Word table action '{op.Action}'. Expected set_cell, append_rows, clone_template_row, or delete_row.");
        }
    }

    private static W.TableRow CreateRowFromTemplateOrPlain(
        W.TableRow? templateRow,
        IReadOnlyList<string> rowData,
        bool trackChanges,
        string author,
        ref int nextRevId)
    {
        if (templateRow is not null)
        {
            var cloned = (W.TableRow)templateRow.CloneNode(true);
            var trPr = cloned.TableRowProperties;
            if (trPr is not null)
            {
                foreach (var hdr in trPr.Elements<W.TableHeader>().ToList())
                {
                    hdr.Remove();
                }
                foreach (var oldIns in trPr.Elements<W.Inserted>().ToList())
                {
                    oldIns.Remove();
                }
                foreach (var oldDel in trPr.Elements<W.Deleted>().ToList())
                {
                    oldDel.Remove();
                }
            }

            ReassignClonedIds(cloned, ref nextRevId);

            if (trackChanges)
            {
                trPr ??= cloned.PrependChild(new W.TableRowProperties());
                var rowIns = new W.Inserted
                {
                    Id = nextRevId++.ToString(CultureInfo.InvariantCulture),
                    Author = author,
                    Date = DateTime.UtcNow
                };
                var trPrChange = trPr.GetFirstChild<W.TableRowPropertiesChange>();
                if (trPrChange is not null)
                {
                    trPr.InsertBefore(rowIns, trPrChange);
                }
                else
                {
                    trPr.AppendChild(rowIns);
                }
            }

            var cells = cloned.Elements<W.TableCell>().ToList();
            for (var c = 0; c < cells.Count; c++)
            {
                var val = c < rowData.Count ? rowData[c] : string.Empty;
                SetTableCellText(cells[c], val ?? string.Empty, trackChanges, author, ref nextRevId);
            }
            return cloned;
        }

        var row = new W.TableRow();
        if (trackChanges)
        {
            row.AppendChild(new W.TableRowProperties(
                new W.Inserted
                {
                    Id = nextRevId++.ToString(CultureInfo.InvariantCulture),
                    Author = author,
                    Date = DateTime.UtcNow
                }));
        }

        var utcNow = DateTime.UtcNow;
        foreach (var val in rowData)
        {
            var run = new W.Run(new W.Text(val ?? string.Empty) { Space = SpaceProcessingModeValues.Preserve });
            if (trackChanges)
            {
                row.AppendChild(new W.TableCell(
                    new W.Paragraph(
                        new W.InsertedRun(run)
                        {
                            Id = nextRevId++.ToString(CultureInfo.InvariantCulture),
                            Author = author,
                            Date = utcNow
                        })));
            }
            else
            {
                row.AppendChild(new W.TableCell(new W.Paragraph(run)));
            }
        }
        return row;
    }

    private static void ReassignClonedIds(OpenXmlElement root, ref int nextRevId)
    {
        foreach (var ins in root.Descendants<W.InsertedRun>())
        {
            ins.Id = nextRevId++.ToString(CultureInfo.InvariantCulture);
        }
        foreach (var del in root.Descendants<W.DeletedRun>())
        {
            del.Id = nextRevId++.ToString(CultureInfo.InvariantCulture);
        }
        foreach (var ins in root.Descendants<W.Inserted>())
        {
            ins.Id = nextRevId++.ToString(CultureInfo.InvariantCulture);
        }
        foreach (var del in root.Descendants<W.Deleted>())
        {
            del.Id = nextRevId++.ToString(CultureInfo.InvariantCulture);
        }

        var bookmarkIdMap = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var bmStart in root.Descendants<W.BookmarkStart>())
        {
            var newId = nextRevId++.ToString(CultureInfo.InvariantCulture);
            if (!string.IsNullOrEmpty(bmStart.Id?.Value))
            {
                bookmarkIdMap[bmStart.Id.Value] = newId;
            }
            bmStart.Id = newId;
        }
        foreach (var bmEnd in root.Descendants<W.BookmarkEnd>())
        {
            if (!string.IsNullOrEmpty(bmEnd.Id?.Value) && bookmarkIdMap.TryGetValue(bmEnd.Id.Value, out var mapped))
            {
                bmEnd.Id = mapped;
            }
            else
            {
                bmEnd.Id = nextRevId++.ToString(CultureInfo.InvariantCulture);
            }
        }

        foreach (var el in root.Descendants())
        {
            if (el is W.InsertedRun or W.DeletedRun or W.Inserted or W.Deleted or W.BookmarkStart or W.BookmarkEnd)
            {
                continue;
            }

            if (el.HasAttributes)
            {
                var attrs = el.GetAttributes().ToList();
                for (var i = 0; i < attrs.Count; i++)
                {
                    var attr = attrs[i];
                    if (string.Equals(attr.LocalName, "id", StringComparison.Ordinal) &&
                        string.Equals(attr.NamespaceUri, "http://schemas.openxmlformats.org/wordprocessingml/2006/main", StringComparison.Ordinal))
                    {
                        el.SetAttribute(new OpenXmlAttribute(attr.Prefix, attr.LocalName, attr.NamespaceUri,
                            nextRevId++.ToString(CultureInfo.InvariantCulture)));
                    }
                }
            }
        }
    }

    private static void SetTableCellText(
        W.TableCell cell,
        string newValue,
        bool trackChanges,
        string author,
        ref int nextRevId)
    {
        var para = cell.Elements<W.Paragraph>().FirstOrDefault();
        if (para is null)
        {
            para = new W.Paragraph();
            cell.AppendChild(para);
        }

        var extraParas = cell.Elements<W.Paragraph>().Skip(1).ToList();
        foreach (var ep in extraParas)
        {
            ep.Remove();
        }

        var firstRun = para.Elements<W.Run>().FirstOrDefault();
        var rPr = firstRun?.RunProperties?.CloneNode(true) as W.RunProperties;
        var oldText = para.InnerText;

        if (trackChanges && !string.Equals(oldText, newValue, StringComparison.Ordinal))
        {
            RemoveNonPropertyChildren(para);
            var utcNow = DateTime.UtcNow;

            if (!string.IsNullOrEmpty(oldText))
            {
                var delRun = new W.Run();
                if (rPr is not null)
                {
                    delRun.AppendChild(rPr.CloneNode(true));
                }
                delRun.AppendChild(new W.DeletedText(oldText) { Space = SpaceProcessingModeValues.Preserve });
                para.AppendChild(new W.DeletedRun(delRun)
                {
                    Id = nextRevId++.ToString(CultureInfo.InvariantCulture),
                    Author = author,
                    Date = utcNow
                });
            }

            var insRun = new W.Run();
            if (rPr is not null)
            {
                insRun.AppendChild(rPr.CloneNode(true));
            }
            insRun.AppendChild(new W.Text(newValue) { Space = SpaceProcessingModeValues.Preserve });
            para.AppendChild(new W.InsertedRun(insRun)
            {
                Id = nextRevId++.ToString(CultureInfo.InvariantCulture),
                Author = author,
                Date = utcNow
            });
            return;
        }

        RemoveNonPropertyChildren(para);
        var run = new W.Run();
        if (rPr is not null)
        {
            run.AppendChild(rPr);
        }
        run.AppendChild(new W.Text(newValue) { Space = SpaceProcessingModeValues.Preserve });
        para.AppendChild(run);
    }

    private static void ApplyParagraphOp(
        W.Body body,
        DocxParagraphOp op,
        bool trackChanges,
        string author,
        ref int nextRevId)
    {
        // Align ParagraphIndex with office_read (top-level body paragraphs), while allowing AnchorText
        // to match paragraphs inside tables/textboxes as well.
        var topLevelParagraphs = body.Elements<W.Paragraph>().ToList();
        W.Paragraph target;

        if (!string.IsNullOrWhiteSpace(op.AnchorText))
        {
            var allParagraphs = body.Descendants<W.Paragraph>().ToList();
            target = allParagraphs.FirstOrDefault(p =>
                p.InnerText.Contains(op.AnchorText, StringComparison.OrdinalIgnoreCase))
                ?? throw new ToolExecutionException(
                    ToolErrorCode.OFFICE_ANCHOR_NOT_FOUND,
                    retryable: false,
                    summary: $"Paragraph containing anchor text '{op.AnchorText}' was not found.",
                    diagnostics: $"Document has {topLevelParagraphs.Count} body paragraphs ({allParagraphs.Count} total). First samples: {FormatParagraphSamples(topLevelParagraphs)}",
                    nextAction: "Inspect paragraph text via office_read and supply an exact anchorText or paragraphIndex.");
        }
        else if (op.ParagraphIndex is not null)
        {
            var idx = op.ParagraphIndex.Value;
            if (idx < 0 || idx >= topLevelParagraphs.Count)
            {
                throw new ToolExecutionException(
                    ToolErrorCode.OFFICE_ANCHOR_NOT_FOUND,
                    retryable: false,
                    summary: $"Paragraph index {idx} not found.",
                    diagnostics: $"Valid paragraphIndex range: 0..{Math.Max(0, topLevelParagraphs.Count - 1)} (total {topLevelParagraphs.Count}).",
                    nextAction: "Provide a valid paragraphIndex.");
            }
            target = topLevelParagraphs[idx];
        }
        else
        {
            throw new ArgumentException("ParagraphOp requires either 'ParagraphIndex' or 'AnchorText'.");
        }

        var action = (op.Action ?? string.Empty).Trim().ToLowerInvariant();
        switch (action)
        {
            case "insert_before":
            case "insert_after":
            {
                var newPara = CreateParagraph(op.Text ?? string.Empty, op.StyleId, target, trackChanges, author, ref nextRevId);
                if (action == "insert_before")
                {
                    target.InsertBeforeSelf(newPara);
                }
                else
                {
                    target.InsertAfterSelf(newPara);
                }
                break;
            }

            case "replace":
            {
                var newText = op.Text ?? string.Empty;
                var oldText = target.InnerText;
                var rPr = target.Elements<W.Run>().FirstOrDefault()?.RunProperties?.CloneNode(true) as W.RunProperties;

                if (!string.IsNullOrWhiteSpace(op.StyleId))
                {
                    var pPr = target.ParagraphProperties ?? target.PrependChild(new W.ParagraphProperties());
                    pPr.ParagraphStyleId = new W.ParagraphStyleId { Val = op.StyleId };
                }

                if (trackChanges && !string.Equals(oldText, newText, StringComparison.Ordinal))
                {
                    RemoveNonPropertyChildren(target);
                    var utcNow = DateTime.UtcNow;

                    if (!string.IsNullOrEmpty(oldText))
                    {
                        var delRun = new W.Run();
                        if (rPr is not null)
                        {
                            delRun.AppendChild(rPr.CloneNode(true));
                        }
                        delRun.AppendChild(new W.DeletedText(oldText) { Space = SpaceProcessingModeValues.Preserve });
                        target.AppendChild(new W.DeletedRun(delRun)
                        {
                            Id = nextRevId++.ToString(CultureInfo.InvariantCulture),
                            Author = author,
                            Date = utcNow
                        });
                    }

                    var insRun = new W.Run();
                    if (rPr is not null)
                    {
                        insRun.AppendChild(rPr.CloneNode(true));
                    }
                    insRun.AppendChild(new W.Text(newText) { Space = SpaceProcessingModeValues.Preserve });
                    target.AppendChild(new W.InsertedRun(insRun)
                    {
                        Id = nextRevId++.ToString(CultureInfo.InvariantCulture),
                        Author = author,
                        Date = utcNow
                    });
                }
                else
                {
                    RemoveNonPropertyChildren(target);
                    var run = new W.Run();
                    if (rPr is not null)
                    {
                        run.AppendChild(rPr);
                    }
                    run.AppendChild(new W.Text(newText) { Space = SpaceProcessingModeValues.Preserve });
                    target.AppendChild(run);
                }
                break;
            }

            case "delete":
            {
                if (trackChanges)
                {
                    var oldText = target.InnerText;
                    var rPr = target.Elements<W.Run>().FirstOrDefault()?.RunProperties?.CloneNode(true) as W.RunProperties;
                    RemoveNonPropertyChildren(target);
                    if (!string.IsNullOrEmpty(oldText))
                    {
                        var delRun = new W.Run();
                        if (rPr is not null)
                        {
                            delRun.AppendChild(rPr);
                        }
                        delRun.AppendChild(new W.DeletedText(oldText) { Space = SpaceProcessingModeValues.Preserve });
                        target.AppendChild(new W.DeletedRun(delRun)
                        {
                            Id = nextRevId++.ToString(CultureInfo.InvariantCulture),
                            Author = author,
                            Date = DateTime.UtcNow
                        });
                    }
                }
                else
                {
                    if (target.Parent is W.TableCell cell && cell.Elements<W.Paragraph>().Count() <= 1)
                    {
                        RemoveNonPropertyChildren(target);
                    }
                    else
                    {
                        target.Remove();
                    }
                }
                break;
            }

            default:
                throw new ArgumentException($"Unsupported Word paragraph action '{op.Action}'. Expected insert_before, insert_after, replace, or delete.");
        }
    }

    private static W.Paragraph CreateParagraph(
        string text,
        string? styleId,
        W.Paragraph templateParagraph,
        bool trackChanges,
        string author,
        ref int nextRevId)
    {
        var para = new W.Paragraph();
        if (!string.IsNullOrWhiteSpace(styleId))
        {
            para.AppendChild(new W.ParagraphProperties(new W.ParagraphStyleId { Val = styleId }));
        }
        else if (templateParagraph.ParagraphProperties is not null)
        {
            para.AppendChild(templateParagraph.ParagraphProperties.CloneNode(true));
        }

        var rPr = templateParagraph.Elements<W.Run>().FirstOrDefault()?.RunProperties?.CloneNode(true) as W.RunProperties;
        var run = new W.Run();
        if (rPr is not null)
        {
            run.AppendChild(rPr);
        }
        run.AppendChild(new W.Text(text) { Space = SpaceProcessingModeValues.Preserve });

        if (trackChanges)
        {
            para.AppendChild(new W.InsertedRun(run)
            {
                Id = nextRevId++.ToString(CultureInfo.InvariantCulture),
                Author = author,
                Date = DateTime.UtcNow
            });
        }
        else
        {
            para.AppendChild(run);
        }

        return para;
    }

    private static void RemoveNonPropertyChildren(W.Paragraph paragraph)
    {
        foreach (var child in paragraph.ChildElements.ToList())
        {
            if (child is not W.ParagraphProperties)
            {
                child.Remove();
            }
        }
    }

    private static int GetNextRevisionId(MainDocumentPart mainPart)
    {
        var maxId = 0;
        var elements = new List<OpenXmlElement>();
        if (mainPart.Document?.Body is not null)
        {
            elements.Add(mainPart.Document.Body);
        }
        foreach (var hp in mainPart.HeaderParts)
        {
            if (hp.Header is not null)
            {
                elements.Add(hp.Header);
            }
        }
        foreach (var fp in mainPart.FooterParts)
        {
            if (fp.Footer is not null)
            {
                elements.Add(fp.Footer);
            }
        }

        foreach (var root in elements)
        {
            foreach (var ins in root.Descendants<W.InsertedRun>())
            {
                if (int.TryParse(ins.Id?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) && id > maxId)
                {
                    maxId = id;
                }
            }
            foreach (var del in root.Descendants<W.DeletedRun>())
            {
                if (int.TryParse(del.Id?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) && id > maxId)
                {
                    maxId = id;
                }
            }
            foreach (var ins in root.Descendants<W.Inserted>())
            {
                if (int.TryParse(ins.Id?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) && id > maxId)
                {
                    maxId = id;
                }
            }
            foreach (var del in root.Descendants<W.Deleted>())
            {
                if (int.TryParse(del.Id?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) && id > maxId)
                {
                    maxId = id;
                }
            }
        }
        return maxId + 1;
    }

    private static int ApplyAnnotation(
        MainDocumentPart mainPart,
        W.Body body,
        IReadOnlyList<OpenXmlElement> containers,
        DocxAnnotationOp ann,
        string defaultAuthor)
    {
        var highlightColor = ResolveHighlightColor(ann.HighlightColor, ann.RiskLevel);
        var commentText = string.IsNullOrWhiteSpace(ann.Comment) ? null : ann.Comment.Trim();
        var author = string.IsNullOrWhiteSpace(ann.Author) ? defaultAuthor : ann.Author.Trim();
        var initials = string.IsNullOrWhiteSpace(ann.Initials)
            ? BuildInitials(author)
            : ann.Initials.Trim();

        var totalApplied = 0;
        if (!string.IsNullOrWhiteSpace(ann.Find))
        {
            var comparison = ann.MatchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            foreach (var container in containers)
            {
                var paragraphs = container.Descendants<W.Paragraph>().ToList();
                foreach (var p in paragraphs)
                {
                    totalApplied += AnnotateInParagraph(
                        mainPart,
                        p,
                        ann.Find,
                        comparison,
                        highlightColor,
                        commentText,
                        author,
                        initials);
                }
            }
        }

        if (totalApplied == 0 && ann.FallbackToFirstParagraph && !string.IsNullOrWhiteSpace(commentText))
        {
            var firstPara = body.Descendants<W.Paragraph>()
                .FirstOrDefault(p => !string.IsNullOrWhiteSpace(p.InnerText));
            if (firstPara is not null)
            {
                AttachParagraphComment(mainPart, firstPara, commentText, author, initials);
                totalApplied = 1;
            }
        }

        return totalApplied;
    }

    private static int AnnotateInParagraph(
        MainDocumentPart mainPart,
        W.Paragraph paragraph,
        string find,
        StringComparison comparison,
        W.HighlightColorValues? highlightColor,
        string? commentText,
        string author,
        string initials)
    {
        var charMap = BuildCharMap(paragraph);
        if (charMap.Count == 0)
        {
            return 0;
        }

        var fullText = new string(charMap.Select(c => c.Ch).ToArray());
        var matches = FindMatches(fullText, find, comparison, wholeWord: false);
        if (matches.Count == 0)
        {
            matches = FindNormalizedMatches(fullText, find, comparison);
        }

        if (matches.Count == 0)
        {
            return 0;
        }

        // Process in reverse order so earlier indices remain valid after Run splits.
        for (var i = matches.Count - 1; i >= 0; i--)
        {
            var (start, length) = matches[i];
            if (length <= 0)
            {
                continue;
            }

            // Rebuild charMap on subsequent iterations after run splitting.
            if (i < matches.Count - 1)
            {
                charMap = BuildCharMap(paragraph);
            }

            var endExclusive = start + length;
            if (start < 0 || endExclusive > charMap.Count)
            {
                continue;
            }

            var targetRuns = IsolateSpanRuns(charMap, start, endExclusive);
            if (targetRuns.Count == 0)
            {
                continue;
            }

            if (highlightColor.HasValue)
            {
                foreach (var run in targetRuns)
                {
                    ApplyRunHighlight(run, highlightColor.Value);
                }
            }

            if (!string.IsNullOrWhiteSpace(commentText))
            {
                AttachSpanComment(mainPart, paragraph, targetRuns[0], targetRuns[^1], commentText, author, initials);
            }
        }

        return matches.Count;
    }

    private static List<(int Start, int Length)> FindNormalizedMatches(
        string fullText,
        string find,
        StringComparison comparison)
    {
        var normFull = new System.Text.StringBuilder(fullText.Length);
        var normToOrig = new List<int>(fullText.Length);
        for (var i = 0; i < fullText.Length; i++)
        {
            var ch = fullText[i];
            if (char.IsWhiteSpace(ch))
            {
                continue;
            }
            normFull.Append(NormalizePunctuation(ch));
            normToOrig.Add(i);
        }

        var normFindSb = new System.Text.StringBuilder(find.Length);
        foreach (var ch in find)
        {
            if (char.IsWhiteSpace(ch))
            {
                continue;
            }
            normFindSb.Append(NormalizePunctuation(ch));
        }

        var normFind = normFindSb.ToString();
        if (normFind.Length == 0 || normFull.Length < normFind.Length)
        {
            return [];
        }

        var normText = normFull.ToString();
        var results = new List<(int Start, int Length)>();
        var idx = 0;
        while (idx <= normText.Length - normFind.Length)
        {
            var hit = normText.IndexOf(normFind, idx, comparison);
            if (hit < 0)
            {
                break;
            }

            var origStart = normToOrig[hit];
            var origEnd = normToOrig[hit + normFind.Length - 1] + 1;
            results.Add((origStart, origEnd - origStart));
            idx = hit + normFind.Length;
        }

        return results;
    }

    private static char NormalizePunctuation(char ch) => ch switch
    {
        '（' => '(',
        '）' => ')',
        '：' => ':',
        '，' => ',',
        '；' => ';',
        '“' or '”' => '"',
        '‘' or '’' => '\'',
        '【' => '[',
        '】' => ']',
        _ => ch
    };

    private static List<W.Run> IsolateSpanRuns(List<CharEntry> charMap, int start, int endExclusive)
    {
        var first = charMap[start];
        var last = charMap[endExclusive - 1];

        if (ReferenceEquals(first.OwnerRun, last.OwnerRun) &&
            first.TextNode is not null &&
            ReferenceEquals(first.TextNode, last.TextNode))
        {
            var textNode = first.TextNode;
            var full = textNode.Text ?? string.Empty;
            var s = first.OffsetInNode;
            var e = last.OffsetInNode + 1;

            if (s == 0 && e == full.Length && !HasOtherTextNodes(first.OwnerRun, textNode))
            {
                return [first.OwnerRun];
            }

            var before = full[..s];
            var middle = full[s..e];
            var after = full[e..];

            textNode.Text = middle;
            textNode.Space = SpaceProcessingModeValues.Preserve;

            if (!string.IsNullOrEmpty(before))
            {
                var beforeRun = CloneRunWithSingleText(first.OwnerRun, before);
                first.OwnerRun.InsertBeforeSelf(beforeRun);
            }

            if (!string.IsNullOrEmpty(after))
            {
                var afterRun = CloneRunWithSingleText(first.OwnerRun, after);
                first.OwnerRun.InsertAfterSelf(afterRun);
            }

            return [first.OwnerRun];
        }

        // Different runs (or different text nodes): split tail of last run first, then head of first run.
        W.Run firstRun = first.OwnerRun;
        W.Run lastRun = last.OwnerRun;

        if (last.TextNode is not null)
        {
            var lastText = last.TextNode;
            var fullLast = lastText.Text ?? string.Empty;
            var cutEnd = last.OffsetInNode + 1;
            if (cutEnd < fullLast.Length)
            {
                lastText.Text = fullLast[..cutEnd];
                lastText.Space = SpaceProcessingModeValues.Preserve;
                var tailRun = CloneRunWithSingleText(lastRun, fullLast[cutEnd..]);
                lastRun.InsertAfterSelf(tailRun);
            }
        }

        if (first.TextNode is not null && first.OffsetInNode > 0)
        {
            var firstText = first.TextNode;
            var fullFirst = firstText.Text ?? string.Empty;
            var cutStart = first.OffsetInNode;
            firstText.Text = fullFirst[..cutStart];
            firstText.Space = SpaceProcessingModeValues.Preserve;
            var headMatchedRun = CloneRunWithSingleText(firstRun, fullFirst[cutStart..]);
            firstRun.InsertAfterSelf(headMatchedRun);
            firstRun = headMatchedRun;
        }

        var result = new List<W.Run>();
        var collecting = false;
        foreach (var entry in charMap)
        {
            var candidateRun = ReferenceEquals(entry.OwnerRun, first.OwnerRun) && firstRun != first.OwnerRun
                ? firstRun
                : entry.OwnerRun;
            if (ReferenceEquals(candidateRun, firstRun))
            {
                collecting = true;
            }
            if (collecting && !result.Contains(candidateRun))
            {
                result.Add(candidateRun);
            }
            if (ReferenceEquals(entry.OwnerRun, lastRun))
            {
                break;
            }
        }

        if (!result.Contains(firstRun))
        {
            result.Insert(0, firstRun);
        }
        if (!result.Contains(lastRun))
        {
            result.Add(lastRun);
        }
        return result;
    }

    private static bool HasOtherTextNodes(W.Run run, W.Text current)
        => run.Elements<W.Text>().Any(t => !ReferenceEquals(t, current) && !string.IsNullOrEmpty(t.Text));

    private static W.Run CloneRunWithSingleText(W.Run templateRun, string text)
    {
        var run = new W.Run();
        if (templateRun.RunProperties is not null)
        {
            run.AppendChild(templateRun.RunProperties.CloneNode(true));
        }
        run.AppendChild(new W.Text(text) { Space = SpaceProcessingModeValues.Preserve });
        return run;
    }

    private static void ApplyRunHighlight(W.Run run, W.HighlightColorValues color)
    {
        var rPr = run.RunProperties ?? run.PrependChild(new W.RunProperties());
        foreach (var existing in rPr.Elements<W.Highlight>().ToList())
        {
            existing.Remove();
        }

        var highlight = new W.Highlight { Val = color };
        var insertBefore = rPr.ChildElements.FirstOrDefault(e =>
            e is W.Underline or W.TextEffect or W.Border or W.Shading or W.FitText
                or W.VerticalTextAlignment or W.RightToLeftText or W.ComplexScript
                or W.Emphasis or W.Languages or W.EastAsianLayout or W.SpecVanish or W.OfficeMath);

        if (insertBefore is not null)
        {
            rPr.InsertBefore(highlight, insertBefore);
        }
        else
        {
            rPr.AppendChild(highlight);
        }
    }

    private static W.HighlightColorValues? ResolveHighlightColor(string? highlightColor, string? riskLevel)
    {
        var key = !string.IsNullOrWhiteSpace(highlightColor)
            ? highlightColor.Trim().ToLowerInvariant()
            : (riskLevel ?? string.Empty).Trim().ToLowerInvariant();

        return key switch
        {
            "none" or "transparent" => null,
            "red" or "high" or "高" or "高风险" => W.HighlightColorValues.Red,
            "orange" or "darkyellow" => W.HighlightColorValues.DarkYellow,
            "yellow" or "medium" or "中" or "中风险" => W.HighlightColorValues.Yellow,
            "green" or "low" or "低" or "低风险" => W.HighlightColorValues.Green,
            "cyan" or "blue" or "info" => W.HighlightColorValues.Cyan,
            _ => W.HighlightColorValues.Yellow
        };
    }

    private static void AttachSpanComment(
        MainDocumentPart mainPart,
        W.Paragraph paragraph,
        W.Run firstRun,
        W.Run lastRun,
        string commentText,
        string author,
        string initials)
    {
        var commentId = AddCommentToPart(mainPart, commentText, author, initials);
        OpenXmlElement startAnchor = firstRun.Parent == paragraph ? firstRun : FindParagraphChildAncestor(paragraph, firstRun);
        OpenXmlElement endAnchor = lastRun.Parent == paragraph ? lastRun : FindParagraphChildAncestor(paragraph, lastRun);

        startAnchor.InsertBeforeSelf(new W.CommentRangeStart { Id = commentId });
        var rangeEnd = endAnchor.InsertAfterSelf(new W.CommentRangeEnd { Id = commentId });
        rangeEnd.InsertAfterSelf(new W.Run(new W.CommentReference { Id = commentId }));
    }

    private static void AttachParagraphComment(
        MainDocumentPart mainPart,
        W.Paragraph paragraph,
        string commentText,
        string author,
        string initials)
    {
        var commentId = AddCommentToPart(mainPart, commentText, author, initials);
        var firstContent = paragraph.ChildElements.FirstOrDefault(e => e is not W.ParagraphProperties);
        if (firstContent is not null)
        {
            firstContent.InsertBeforeSelf(new W.CommentRangeStart { Id = commentId });
        }
        else
        {
            paragraph.AppendChild(new W.CommentRangeStart { Id = commentId });
        }

        paragraph.AppendChild(new W.CommentRangeEnd { Id = commentId });
        paragraph.AppendChild(new W.Run(new W.CommentReference { Id = commentId }));
    }

    private static OpenXmlElement FindParagraphChildAncestor(W.Paragraph paragraph, OpenXmlElement node)
    {
        var cur = node;
        while (cur.Parent is not null && !ReferenceEquals(cur.Parent, paragraph))
        {
            cur = cur.Parent;
        }
        return cur;
    }

    private static string AddCommentToPart(
        MainDocumentPart mainPart,
        string commentText,
        string author,
        string initials)
    {
        var commentsPart = mainPart.WordprocessingCommentsPart ?? mainPart.AddNewPart<WordprocessingCommentsPart>();
        commentsPart.Comments ??= new W.Comments();

        var maxId = 0;
        foreach (var existing in commentsPart.Comments.Elements<W.Comment>())
        {
            if (int.TryParse(existing.Id?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) && id > maxId)
            {
                maxId = id;
            }
        }

        var nextId = (maxId + 1).ToString(CultureInfo.InvariantCulture);
        var lines = commentText.Replace("\r\n", "\n").Split('\n');
        var comment = new W.Comment
        {
            Id = nextId,
            Author = author,
            Initials = initials,
            Date = DateTime.UtcNow
        };

        foreach (var line in lines)
        {
            comment.AppendChild(new W.Paragraph(
                new W.Run(new W.Text(line) { Space = SpaceProcessingModeValues.Preserve })));
        }

        commentsPart.Comments.AppendChild(comment);
        commentsPart.Comments.Save();
        return nextId;
    }

    private static string BuildInitials(string author)
    {
        var trimmed = author.Trim();
        if (trimmed.Length == 0)
        {
            return "WF";
        }
        return trimmed.Length <= 2 ? trimmed.ToUpperInvariant() : trimmed[..2].ToUpperInvariant();
    }

    private static string FormatParagraphSamples(IReadOnlyList<W.Paragraph> paragraphs)
    {
        var samples = paragraphs
            .Select((p, idx) => (idx, txt: p.InnerText.Trim()))
            .Where(x => !string.IsNullOrEmpty(x.txt))
            .Take(5)
            .Select(x => $"[{x.idx}] \"{(x.txt.Length > 30 ? x.txt[..30] + "..." : x.txt)}\"");
        return string.Join(", ", samples);
    }
}
