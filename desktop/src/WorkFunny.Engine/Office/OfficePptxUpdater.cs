using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Presentation;
using WorkFunny.Contracts.Dto;
using WorkFunny.Engine.Hooks;
using WorkFunny.Engine.Tools;
using A = DocumentFormat.OpenXml.Drawing;
using P = DocumentFormat.OpenXml.Presentation;

namespace WorkFunny.Engine.Office;

/// <summary>
/// Lossless PowerPoint (.pptx) template updater supporting cross-run DrawingML text replacement,
/// shape text updates with auto-fit protection, table cell updates, deep slide cloning with
/// relationship remapping, slide deletion/reordering, speaker notes, and image replacement.
/// </summary>
public sealed class OfficePptxUpdater
{
    public PptxUpdateResult Update(PptxUpdateRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Path))
        {
            throw new ArgumentException("Source path is required.", nameof(request));
        }

        if (!File.Exists(request.Path))
        {
            throw new FileNotFoundException($"PowerPoint file not found: {request.Path}", request.Path);
        }

        var destinationPath = OfficeDocxUpdater.ResolveDestinationPath(request.Path, request.OutputPath);
        var stagingPath = OfficeDocxUpdater.CreateStagingCopy(request.Path, destinationPath);
        var details = new List<string>();
        var placeholdersReplaced = 0;
        var shapesUpdated = 0;
        var tablesUpdated = 0;
        var slidesCloned = 0;
        var slidesDeleted = 0;
        var reordered = false;
        var notesUpdated = 0;
        var imagesReplaced = 0;

        try
        {
            using (var doc = PresentationDocument.Open(stagingPath, isEditable: true, OfficeEngine.SafeOpenSettings))
            {
                var presPart = doc.PresentationPart
                    ?? throw new InvalidDataException($"Presentation has no PresentationPart: {destinationPath}");
                var presentation = presPart.Presentation
                    ?? throw new InvalidDataException($"Presentation has no root Presentation element: {destinationPath}");
                var slideIdList = presentation.SlideIdList ??= new SlideIdList();

                // 1. Structural slide operations first (clone -> delete -> reorder) or handle in predictable order.
                if (request.CloneSlides is { Count: > 0 })
                {
                    foreach (var cloneOp in request.CloneSlides)
                    {
                        CloneSlide(presPart, slideIdList, cloneOp);
                        slidesCloned++;
                        details.Add($"Cloned slide {cloneOp.SourceSlideNumber}");
                    }
                }

                if (request.DeleteSlides is { Count: > 0 })
                {
                    var slideIds = GetSlideIds(slideIdList);
                    var uniqueToDelete = request.DeleteSlides.Distinct().OrderByDescending(n => n).ToList();
                    foreach (var slideNum in uniqueToDelete)
                    {
                        if (slideNum < 1 || slideNum > slideIds.Count)
                        {
                            throw new ToolExecutionException(
                                ToolErrorCode.OFFICE_ANCHOR_NOT_FOUND,
                                retryable: false,
                                summary: $"Slide {slideNum} not found for deletion.",
                                diagnostics: $"Valid slide numbers: 1..{slideIds.Count}.",
                                nextAction: "Provide valid 1-based slide numbers.");
                        }
                    }

                    foreach (var slideNum in uniqueToDelete)
                    {
                        var sid = slideIds[slideNum - 1];
                        var relId = sid.RelationshipId?.Value;
                        sid.Remove();
                        if (!string.IsNullOrEmpty(relId) && presPart.GetPartById(relId) is SlidePart sp)
                        {
                            presPart.DeletePart(sp);
                        }
                        slidesDeleted++;
                        details.Add($"Deleted slide {slideNum}");
                    }
                }

                if (request.ReorderSlides is { Count: > 0 })
                {
                    ReorderSlides(slideIdList, request.ReorderSlides);
                    reordered = true;
                    details.Add($"Reordered slides: [{string.Join(", ", request.ReorderSlides)}]");
                }

                // 2. Placeholder replacements across slides
                if (request.ReplacePlaceholders is { Count: > 0 })
                {
                    var slides = GetOrderedSlideParts(presPart, slideIdList);
                    foreach (var rep in request.ReplacePlaceholders)
                    {
                        if (string.IsNullOrEmpty(rep.Find))
                        {
                            throw new ArgumentException("Placeholder 'Find' string cannot be empty.");
                        }

                        IEnumerable<(int Num, SlidePart Part)> targets;
                        if (rep.SlideNumber is not null)
                        {
                            var s = ResolveSlide(slides, rep.SlideNumber.Value);
                            targets = [(rep.SlideNumber.Value, s)];
                        }
                        else
                        {
                            targets = slides.Select((s, idx) => (idx + 1, s));
                        }

                        var matchCount = 0;
                        var comparison = rep.MatchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
                        foreach (var (_, slidePart) in targets)
                        {
                            var tree = slidePart.Slide?.CommonSlideData?.ShapeTree;
                            if (tree is null)
                            {
                                continue;
                            }

                            foreach (var shape in EnumerateShapesRecursive(tree))
                            {
                                if (shape.TextBody is null)
                                {
                                    continue;
                                }
                                var replacedInShape = ReplaceInDrawingTextBody(shape.TextBody, rep.Find, rep.Replace, comparison);
                                if (replacedInShape > 0 && rep.Replace.Length > rep.Find.Length)
                                {
                                    EnsureNormalAutoFit(shape.TextBody);
                                }
                                matchCount += replacedInShape;
                            }

                            foreach (var table in tree.Descendants<A.Table>())
                            {
                                foreach (var cell in table.Descendants<A.TableCell>())
                                {
                                    if (cell.TextBody is not null)
                                    {
                                        matchCount += ReplaceInDrawingTextBody(cell.TextBody, rep.Find, rep.Replace, comparison);
                                    }
                                }
                            }

                            slidePart.Slide?.Save();
                        }

                        placeholdersReplaced += matchCount;
                        details.Add($"Placeholder '{rep.Find}' -> '{rep.Replace}': {matchCount} match(es)");
                    }
                }

                // 3. Targeted shape text updates
                if (request.SetShapeTexts is { Count: > 0 })
                {
                    var slides = GetOrderedSlideParts(presPart, slideIdList);
                    foreach (var op in request.SetShapeTexts)
                    {
                        var slidePart = ResolveSlide(slides, op.SlideNumber);
                        var shape = ResolveShape(slidePart, op.SlideNumber, op.ShapeId, op.ShapeName);
                        var textBody = GetOrInsertShapeTextBody(shape);

                        if (!string.IsNullOrEmpty(op.Find))
                        {
                            var count = ReplaceInDrawingTextBody(textBody, op.Find, op.Replace ?? string.Empty, StringComparison.Ordinal);
                            if (count == 0)
                            {
                                throw new ToolExecutionException(
                                    ToolErrorCode.OFFICE_ANCHOR_NOT_FOUND,
                                    retryable: false,
                                    summary: $"Text '{op.Find}' not found in shape on slide {op.SlideNumber}.",
                                    diagnostics: $"Shape text: \"{shape.InnerText}\"",
                                    nextAction: "Verify the text in the shape before replacing.");
                            }
                            if ((op.Replace?.Length ?? 0) > op.Find.Length)
                            {
                                EnsureNormalAutoFit(textBody);
                            }
                        }
                        else
                        {
                            var lines = op.Lines is { Count: > 0 }
                                ? op.Lines
                                : (op.Text ?? string.Empty).Replace("\r\n", "\n").Split('\n');
                            var prevLen = shape.InnerText.Length;
                            var newLen = lines.Sum(l => l?.Length ?? 0);
                            SetDrawingTextBodyLines(textBody, lines);
                            if (newLen > prevLen || lines.Count > 2)
                            {
                                EnsureNormalAutoFit(textBody);
                            }
                        }

                        slidePart.Slide?.Save();
                        shapesUpdated++;
                        details.Add($"Updated shape on slide {op.SlideNumber}");
                    }
                }

                // 4. Table updates
                if (request.UpdateTables is { Count: > 0 })
                {
                    var slides = GetOrderedSlideParts(presPart, slideIdList);
                    foreach (var op in request.UpdateTables)
                    {
                        var slidePart = ResolveSlide(slides, op.SlideNumber);
                        var table = ResolveTable(slidePart, op.SlideNumber, op.TableIndex, op.ShapeId, op.ShapeName);
                        var rows = table.Elements<A.TableRow>().ToList();
                        if (op.RowIndex < 0 || op.RowIndex >= rows.Count)
                        {
                            throw new ToolExecutionException(
                                ToolErrorCode.OFFICE_ANCHOR_NOT_FOUND,
                                retryable: false,
                                summary: $"Table row {op.RowIndex} not found on slide {op.SlideNumber}.",
                                diagnostics: $"Valid rowIndex range: 0..{Math.Max(0, rows.Count - 1)} (total {rows.Count} rows).",
                                nextAction: "Provide a valid rowIndex.");
                        }

                        var cells = rows[op.RowIndex].Elements<A.TableCell>().ToList();
                        if (op.ColumnIndex < 0 || op.ColumnIndex >= cells.Count)
                        {
                            throw new ToolExecutionException(
                                ToolErrorCode.OFFICE_ANCHOR_NOT_FOUND,
                                retryable: false,
                                summary: $"Table column {op.ColumnIndex} not found on slide {op.SlideNumber}.",
                                diagnostics: $"Valid columnIndex range: 0..{Math.Max(0, cells.Count - 1)} (total {cells.Count} columns).",
                                nextAction: "Provide a valid columnIndex.");
                        }

                        var cell = cells[op.ColumnIndex];
                        var tb = cell.TextBody ?? cell.PrependChild(new A.TextBody(new A.BodyProperties(), new A.ListStyle()));
                        SetDrawingTextBodyLines(tb, [op.Value ?? string.Empty]);

                        slidePart.Slide?.Save();
                        tablesUpdated++;
                        details.Add($"Updated table[{op.TableIndex}]({op.RowIndex},{op.ColumnIndex}) on slide {op.SlideNumber}");
                    }
                }

                // 5. Speaker notes updates
                if (request.SetNotes is { Count: > 0 })
                {
                    var slides = GetOrderedSlideParts(presPart, slideIdList);
                    foreach (var op in request.SetNotes)
                    {
                        var slidePart = ResolveSlide(slides, op.SlideNumber);
                        SetSlideNotes(presPart, slidePart, op.Notes ?? string.Empty);
                        notesUpdated++;
                        details.Add($"Updated speaker notes on slide {op.SlideNumber}");
                    }
                }

                // 6. Image replacements
                if (request.ReplaceImages is { Count: > 0 })
                {
                    var slides = GetOrderedSlideParts(presPart, slideIdList);
                    foreach (var op in request.ReplaceImages)
                    {
                        var safeImagePath = EnsureSafeImagePath(op.ImagePath);
                        if (!File.Exists(safeImagePath))
                        {
                            throw new FileNotFoundException($"Replacement image not found: {op.ImagePath}", op.ImagePath);
                        }

                        var slidePart = ResolveSlide(slides, op.SlideNumber);
                        ReplacePictureImage(slidePart, op, safeImagePath);
                        slidePart.Slide?.Save();
                        imagesReplaced++;
                        details.Add($"Replaced image on slide {op.SlideNumber}");
                    }
                }

                presentation.Save();
            }

            OfficeDocxUpdater.CommitStagingFile(stagingPath, destinationPath);
        }
        finally
        {
            OfficeDocxUpdater.TryDeleteTempFile(stagingPath);
        }

        return new PptxUpdateResult(
            OutputPath: destinationPath,
            PlaceholdersReplaced: placeholdersReplaced,
            ShapesUpdated: shapesUpdated,
            TablesUpdated: tablesUpdated,
            SlidesCloned: slidesCloned,
            SlidesDeleted: slidesDeleted,
            Reordered: reordered,
            NotesUpdated: notesUpdated,
            ImagesReplaced: imagesReplaced,
            Details: details);
    }

    internal static void SetSlideNotes(PresentationPart presPart, SlidePart slidePart, string notesText)
    {
        var notesPart = slidePart.NotesSlidePart;
        if (notesPart is null)
        {
            var notesMasterPart = EnsureNotesMasterPart(presPart);
            notesPart = slidePart.AddNewPart<NotesSlidePart>();
            notesPart.AddPart(notesMasterPart);
            notesPart.NotesSlide = BuildMinimalNotesSlide(notesText);
            notesPart.NotesSlide.Save();
            return;
        }

        var notesTree = notesPart.NotesSlide?.CommonSlideData?.ShapeTree;
        if (notesTree is null)
        {
            notesPart.NotesSlide = BuildMinimalNotesSlide(notesText);
            notesPart.NotesSlide.Save();
            return;
        }

        var bodyShape = notesTree.Descendants<P.Shape>()
            .FirstOrDefault(s =>
                s.NonVisualShapeProperties?.ApplicationNonVisualDrawingProperties?.PlaceholderShape?.Type?.Value == PlaceholderValues.Body)
            ?? notesTree.Descendants<P.Shape>().Skip(1).FirstOrDefault()
            ?? notesTree.Descendants<P.Shape>().FirstOrDefault();

        if (bodyShape is null)
        {
            notesPart.NotesSlide = BuildMinimalNotesSlide(notesText);
        }
        else
        {
            var tb = bodyShape.TextBody ?? bodyShape.AppendChild(new P.TextBody(new A.BodyProperties(), new A.ListStyle()));
            var lines = notesText.Replace("\r\n", "\n").Split('\n');
            SetDrawingTextBodyLines(tb, lines);
        }

        notesPart.NotesSlide?.Save();
    }

    internal static NotesMasterPart EnsureNotesMasterPart(PresentationPart presPart)
    {
        if (presPart.NotesMasterPart is not null)
        {
            return presPart.NotesMasterPart;
        }

        var notesMasterPart = presPart.AddNewPart<NotesMasterPart>();
        var slideMasterTheme = presPart.SlideMasterParts.FirstOrDefault()?.ThemePart;
        if (slideMasterTheme is not null)
        {
            notesMasterPart.AddPart(slideMasterTheme);
        }

        notesMasterPart.NotesMaster = new NotesMaster(
            new CommonSlideData(new ShapeTree(
                new P.NonVisualGroupShapeProperties(
                    new P.NonVisualDrawingProperties { Id = 1U, Name = "" },
                    new P.NonVisualGroupShapeDrawingProperties(),
                    new ApplicationNonVisualDrawingProperties()),
                new GroupShapeProperties(new A.TransformGroup()))),
            new P.ColorMap
            {
                Background1 = A.ColorSchemeIndexValues.Light1,
                Text1 = A.ColorSchemeIndexValues.Dark1,
                Background2 = A.ColorSchemeIndexValues.Light2,
                Text2 = A.ColorSchemeIndexValues.Dark2,
                Accent1 = A.ColorSchemeIndexValues.Accent1,
                Accent2 = A.ColorSchemeIndexValues.Accent2,
                Accent3 = A.ColorSchemeIndexValues.Accent3,
                Accent4 = A.ColorSchemeIndexValues.Accent4,
                Accent5 = A.ColorSchemeIndexValues.Accent5,
                Accent6 = A.ColorSchemeIndexValues.Accent6,
                Hyperlink = A.ColorSchemeIndexValues.Hyperlink,
                FollowedHyperlink = A.ColorSchemeIndexValues.FollowedHyperlink
            });
        notesMasterPart.NotesMaster.Save();

        var pres = presPart.Presentation!;
        pres.NotesMasterIdList ??= new NotesMasterIdList();
        if (!pres.NotesMasterIdList.Elements<NotesMasterId>().Any())
        {
            pres.NotesMasterIdList.AppendChild(new NotesMasterId
            {
                Id = presPart.GetIdOfPart(notesMasterPart)
            });
        }

        return notesMasterPart;
    }

    private static NotesSlide BuildMinimalNotesSlide(string notesText)
    {
        var lines = (notesText ?? string.Empty).Replace("\r\n", "\n").Split('\n');
        var textBody = new P.TextBody(new A.BodyProperties(), new A.ListStyle());
        foreach (var line in lines)
        {
            textBody.AppendChild(new A.Paragraph(
                new A.Run(
                    new A.RunProperties { Language = "zh-CN", FontSize = 1200 },
                    new A.Text(line))));
        }

        var notesShape = new P.Shape(
            new P.NonVisualShapeProperties(
                new P.NonVisualDrawingProperties { Id = 2U, Name = "Notes Placeholder" },
                new P.NonVisualShapeDrawingProperties(new A.ShapeLocks { NoGrouping = true }),
                new ApplicationNonVisualDrawingProperties(new PlaceholderShape { Type = PlaceholderValues.Body, Index = 1U })),
            new P.ShapeProperties(),
            textBody);

        return new NotesSlide(
            new CommonSlideData(new ShapeTree(
                new P.NonVisualGroupShapeProperties(
                    new P.NonVisualDrawingProperties { Id = 1U, Name = "" },
                    new P.NonVisualGroupShapeDrawingProperties(),
                    new ApplicationNonVisualDrawingProperties()),
                new GroupShapeProperties(new A.TransformGroup()),
                notesShape)),
            new P.ColorMapOverride(new A.MasterColorMapping()));
    }

    private static void CloneSlide(PresentationPart presPart, SlideIdList slideIdList, PptxSlideCloneOp op)
    {
        var slideIds = GetSlideIds(slideIdList);
        if (op.SourceSlideNumber < 1 || op.SourceSlideNumber > slideIds.Count)
        {
            throw new ToolExecutionException(
                ToolErrorCode.OFFICE_ANCHOR_NOT_FOUND,
                retryable: false,
                summary: $"Source slide {op.SourceSlideNumber} not found for cloning.",
                diagnostics: $"Valid slide numbers: 1..{slideIds.Count}.",
                nextAction: "Specify a valid 1-based sourceSlideNumber.");
        }

        var sourceSid = slideIds[op.SourceSlideNumber - 1];
        var sourceRelId = sourceSid.RelationshipId?.Value
            ?? throw new InvalidDataException($"Slide {op.SourceSlideNumber} has no relationship ID.");
        var sourceSlidePart = (SlidePart)presPart.GetPartById(sourceRelId);

        var clonedSlidePart = presPart.AddNewPart<SlidePart>();
        clonedSlidePart.Slide = (P.Slide)sourceSlidePart.Slide!.CloneNode(true);

        // Remap all child parts (SlideLayoutPart, ImagePart, ChartPart, NotesSlidePart, SlideCommentsPart, etc.) preserving rIds
        foreach (var pair in sourceSlidePart.Parts)
        {
            CloneSlideChildPart(presPart, clonedSlidePart, pair);
        }

        foreach (var extRel in sourceSlidePart.ExternalRelationships)
        {
            clonedSlidePart.AddExternalRelationship(extRel.RelationshipType, extRel.Uri, extRel.Id);
        }

        foreach (var hlink in sourceSlidePart.HyperlinkRelationships)
        {
            clonedSlidePart.AddHyperlinkRelationship(hlink.Uri, hlink.IsExternal, hlink.Id);
        }

        clonedSlidePart.Slide.Save();

        var maxId = slideIds.Count > 0 ? slideIds.Max(s => s.Id?.Value ?? 255U) : 255U;
        var newSlideId = new SlideId
        {
            Id = Math.Max(256U, maxId + 1U),
            RelationshipId = presPart.GetIdOfPart(clonedSlidePart)
        };

        var insertAfter = op.InsertAfterSlideNumber ?? op.SourceSlideNumber;
        if (insertAfter <= 0)
        {
            slideIdList.PrependChild(newSlideId);
        }
        else if (insertAfter >= slideIds.Count)
        {
            slideIdList.AppendChild(newSlideId);
        }
        else
        {
            slideIds[insertAfter - 1].InsertAfterSelf(newSlideId);
        }
    }

    private static void ReorderSlides(SlideIdList slideIdList, IReadOnlyList<int> newOrder)
    {
        var existing = GetSlideIds(slideIdList);
        if (newOrder.Count != existing.Count
            || newOrder.Distinct().Count() != existing.Count
            || newOrder.Any(n => n < 1 || n > existing.Count))
        {
            throw new ToolExecutionException(
                ToolErrorCode.OFFICE_ANCHOR_NOT_FOUND,
                retryable: false,
                summary: $"Invalid slide reorder permutation [{string.Join(", ", newOrder)}].",
                diagnostics: $"Expected a complete permutation of 1..{existing.Count}.",
                nextAction: $"Pass every slide index from 1 to {existing.Count} exactly once.");
        }

        var reorderedElements = newOrder.Select(n => (SlideId)existing[n - 1].CloneNode(true)).ToList();
        slideIdList.RemoveAllChildren<SlideId>();
        foreach (var sid in reorderedElements)
        {
            slideIdList.AppendChild(sid);
        }
    }

    private static void ReplacePictureImage(SlidePart slidePart, PptxImageReplaceOp op, string safeImagePath)
    {
        var tree = slidePart.Slide?.CommonSlideData?.ShapeTree
            ?? throw new InvalidDataException($"Slide {op.SlideNumber} has no ShapeTree.");

        var pics = EnumeratePicturesRecursive(tree).ToList();
        P.Picture? target = null;
        if (op.ShapeId is not null)
        {
            target = pics.FirstOrDefault(p => p.NonVisualPictureProperties?.NonVisualDrawingProperties?.Id?.Value == op.ShapeId.Value);
        }
        else if (!string.IsNullOrWhiteSpace(op.ShapeName))
        {
            target = pics.FirstOrDefault(p => string.Equals(
                p.NonVisualPictureProperties?.NonVisualDrawingProperties?.Name?.Value,
                op.ShapeName,
                StringComparison.OrdinalIgnoreCase));
        }
        else if (pics.Count == 1)
        {
            target = pics[0];
        }

        if (target is null)
        {
            var available = pics.Select(p =>
            {
                var nv = p.NonVisualPictureProperties?.NonVisualDrawingProperties;
                return $"(Id={nv?.Id?.Value}, Name=\"{nv?.Name?.Value}\")";
            });
            throw new ToolExecutionException(
                ToolErrorCode.OFFICE_ANCHOR_NOT_FOUND,
                retryable: false,
                summary: $"Picture shape not found on slide {op.SlideNumber}.",
                diagnostics: pics.Count == 0
                    ? $"Slide {op.SlideNumber} contains 0 picture shapes."
                    : $"Available pictures on slide {op.SlideNumber}: {string.Join(", ", available)}",
                nextAction: "Inspect slide inventory via office_read (mode='inventory') and provide a valid shapeId or shapeName.");
        }

        var blip = target.BlipFill?.Blip
            ?? throw new InvalidDataException($"Target picture on slide {op.SlideNumber} has no Blip element.");

        var partType = GetImagePartType(safeImagePath);
        var oldRelId = blip.Embed?.Value;
        var newImgPart = slidePart.AddImagePart(partType);
        using (var fs = File.OpenRead(safeImagePath))
        {
            newImgPart.FeedData(fs);
        }

        blip.Embed = slidePart.GetIdOfPart(newImgPart);

        // Clean up old ImagePart only if no other element on this slide (including <p:bg>) still references it
        if (!string.IsNullOrEmpty(oldRelId))
        {
            var stillReferenced = slidePart.Slide!.Descendants<A.Blip>().Any(b =>
                string.Equals(b.Embed?.Value, oldRelId, StringComparison.Ordinal) ||
                string.Equals(b.Link?.Value, oldRelId, StringComparison.Ordinal));
            if (!stillReferenced && slidePart.TryGetPartById(oldRelId, out var oldPart))
            {
                slidePart.DeletePart(oldPart);
            }
        }
    }

    private static readonly PartTypeInfo WebpPartType = new("image/webp", ".webp");

    private static readonly HashSet<string> L0SensitiveSegments = new(StringComparer.OrdinalIgnoreCase)
    {
        ".ssh", ".aws", ".gnupg"
    };

    private static readonly HashSet<string> L0SensitiveFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "id_rsa", "id_ed25519", "id_ecdsa", "id_dsa", "credentials"
    };

    private static readonly HashSet<string> L0PrivateKeyExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".pem", ".key", ".p12", ".pfx"
    };

    internal static string EnsureSafeImagePath(string? imagePath)
    {
        if (string.IsNullOrWhiteSpace(imagePath))
        {
            throw new ArgumentException("Image path cannot be empty.", nameof(imagePath));
        }

        var resolver = new SafePathResolver();
        var info = resolver.ResolveAndClassify(imagePath);
        if (info.IsL0Forbidden)
        {
            throw new ToolExecutionException(
                ToolErrorCode.PERMISSION_DENIED,
                retryable: false,
                summary: info.ForbiddenReason ?? $"Access to L0 protected path '{imagePath}' is blocked.",
                nextAction: "Provide an allowed image path inside the workspace or approved directories.");
        }

        if (SecretAndPathGuardHook.TryDetectL0SensitivePath(imagePath, out var hookReason) ||
            SecretAndPathGuardHook.TryDetectL0SensitivePath(info.CanonicalPath, out hookReason))
        {
            throw new ToolExecutionException(
                ToolErrorCode.PERMISSION_DENIED,
                retryable: false,
                summary: hookReason,
                nextAction: "Provide an allowed image path.");
        }

        if (IsAdditionalL0SensitivePath(imagePath, out var extraReason) ||
            IsAdditionalL0SensitivePath(info.CanonicalPath, out extraReason))
        {
            throw new ToolExecutionException(
                ToolErrorCode.PERMISSION_DENIED,
                retryable: false,
                summary: extraReason,
                nextAction: "Provide an allowed image path.");
        }

        return info.CanonicalPath;
    }

    private static bool IsAdditionalL0SensitivePath(string path, out string reason)
    {
        var normalized = path.Trim().Replace('/', '\\');
        var segments = normalized.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < segments.Length; i++)
        {
            var seg = segments[i].TrimEnd('.', ' ');
            if (L0SensitiveSegments.Contains(seg))
            {
                reason = $"L0 Forbidden Zone: sensitive directory '{seg}' is strictly blocked.";
                return true;
            }

            if (string.Equals(seg, ".git", StringComparison.OrdinalIgnoreCase) &&
                i + 1 < segments.Length &&
                string.Equals(segments[i + 1].TrimEnd('.', ' '), "config", StringComparison.OrdinalIgnoreCase))
            {
                reason = "L0 Forbidden Zone: '.git/config' is strictly blocked.";
                return true;
            }
        }

        var fileName = Path.GetFileName(normalized).TrimEnd('.', ' ');
        if (!string.IsNullOrEmpty(fileName))
        {
            if (L0SensitiveFileNames.Contains(fileName) ||
                fileName.StartsWith("id_rsa.", StringComparison.OrdinalIgnoreCase) ||
                fileName.StartsWith("id_ed25519.", StringComparison.OrdinalIgnoreCase))
            {
                reason = $"L0 Forbidden Zone: credential/key file '{fileName}' is strictly blocked.";
                return true;
            }

            var ext = Path.GetExtension(fileName);
            if (!string.IsNullOrEmpty(ext) && L0PrivateKeyExtensions.Contains(ext))
            {
                reason = $"L0 Forbidden Zone: key/certificate file '{fileName}' is strictly blocked.";
                return true;
            }
        }

        reason = string.Empty;
        return false;
    }

    internal static PartTypeInfo GetImagePartType(string imagePath)
    {
        var safePath = EnsureSafeImagePath(imagePath);
        if (!File.Exists(safePath))
        {
            throw new FileNotFoundException($"Image file not found: {imagePath}", imagePath);
        }

        Span<byte> header = stackalloc byte[16];
        int bytesRead;
        using (var fs = new FileStream(safePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            bytesRead = fs.Read(header);
        }

        var slice = header[..bytesRead];

        // PNG: 89 50 4E 47 0D 0A 1A 0A
        if (slice.Length >= 8 &&
            slice[0] == 0x89 && slice[1] == 0x50 && slice[2] == 0x4E && slice[3] == 0x47 &&
            slice[4] == 0x0D && slice[5] == 0x0A && slice[6] == 0x1A && slice[7] == 0x0A)
        {
            return ImagePartType.Png;
        }

        // JPEG: FF D8 FF
        if (slice.Length >= 3 && slice[0] == 0xFF && slice[1] == 0xD8 && slice[2] == 0xFF)
        {
            return ImagePartType.Jpeg;
        }

        // GIF: GIF87a or GIF89a
        if (slice.Length >= 6 &&
            slice[0] == (byte)'G' && slice[1] == (byte)'I' && slice[2] == (byte)'F' &&
            slice[3] == (byte)'8' && (slice[4] == (byte)'7' || slice[4] == (byte)'9') && slice[5] == (byte)'a')
        {
            return ImagePartType.Gif;
        }

        // BMP: BM
        if (slice.Length >= 2 && slice[0] == (byte)'B' && slice[1] == (byte)'M')
        {
            return ImagePartType.Bmp;
        }

        // WebP: RIFF....WEBP
        if (slice.Length >= 12 &&
            slice[0] == (byte)'R' && slice[1] == (byte)'I' && slice[2] == (byte)'F' && slice[3] == (byte)'F' &&
            slice[8] == (byte)'W' && slice[9] == (byte)'E' && slice[10] == (byte)'B' && slice[11] == (byte)'P')
        {
            return WebpPartType;
        }

        throw new ToolExecutionException(
            ToolErrorCode.SCHEMA_VALIDATION,
            retryable: false,
            summary: $"Rejected image '{Path.GetFileName(imagePath)}': file header magic bytes do not match PNG, JPEG, GIF, BMP, or WebP.",
            nextAction: "Provide a genuine PNG, JPEG, GIF, BMP, or WebP image file.");
    }

    internal static P.TextBody GetOrInsertShapeTextBody(P.Shape shape)
    {
        if (shape.TextBody is { } existing)
        {
            return existing;
        }

        var textBody = new P.TextBody(new A.BodyProperties(), new A.ListStyle());
        var extLst = shape.GetFirstChild<P.ExtensionListWithModification>() as OpenXmlElement
            ?? shape.Elements().FirstOrDefault(e => e.LocalName == "extLst");
        if (extLst is not null)
        {
            return shape.InsertBefore(textBody, extLst);
        }

        return shape.AppendChild(textBody);
    }

    private static void CloneSlideChildPart(PresentationPart presPart, SlidePart clonedSlidePart, IdPartPair pair)
    {
        switch (pair.OpenXmlPart)
        {
            case NotesSlidePart srcNotesPart:
            {
                var notesMaster = EnsureNotesMasterPart(presPart);
                var clonedNotes = clonedSlidePart.AddNewPart<NotesSlidePart>(pair.RelationshipId);
                var linkedMaster = false;
                foreach (var childPair in srcNotesPart.Parts)
                {
                    if (childPair.OpenXmlPart is NotesMasterPart)
                    {
                        clonedNotes.AddPart(notesMaster, childPair.RelationshipId);
                        linkedMaster = true;
                    }
                    else
                    {
                        clonedNotes.AddPart(childPair.OpenXmlPart, childPair.RelationshipId);
                    }
                }
                if (!linkedMaster)
                {
                    clonedNotes.AddPart(notesMaster);
                }

                CopyRelationships(srcNotesPart, clonedNotes);
                if (srcNotesPart.NotesSlide is not null)
                {
                    clonedNotes.NotesSlide = (NotesSlide)srcNotesPart.NotesSlide.CloneNode(true);
                    clonedNotes.NotesSlide.Save();
                }
                break;
            }

            case ChartPart srcChart:
            {
                var clonedChart = clonedSlidePart.AddNewPart<ChartPart>(pair.RelationshipId);
                using (var stream = srcChart.GetStream(FileMode.Open, FileAccess.Read))
                {
                    clonedChart.FeedData(stream);
                }
                CloneChartChildren(srcChart, clonedChart);
                CopyRelationships(srcChart, clonedChart);
                break;
            }

            case ExtendedChartPart srcExtChart:
            {
                var clonedExtChart = clonedSlidePart.AddNewPart<ExtendedChartPart>(pair.RelationshipId);
                using (var stream = srcExtChart.GetStream(FileMode.Open, FileAccess.Read))
                {
                    clonedExtChart.FeedData(stream);
                }
                CloneChartChildren(srcExtChart, clonedExtChart);
                CopyRelationships(srcExtChart, clonedExtChart);
                break;
            }

            case SlideCommentsPart srcComments:
            {
                var clonedComments = clonedSlidePart.AddNewPart<SlideCommentsPart>(pair.RelationshipId);
                using (var stream = srcComments.GetStream(FileMode.Open, FileAccess.Read))
                {
                    clonedComments.FeedData(stream);
                }
                CopyRelationships(srcComments, clonedComments);
                break;
            }

            case UserDefinedTagsPart srcTags:
            {
                var clonedTags = clonedSlidePart.AddNewPart<UserDefinedTagsPart>(pair.RelationshipId);
                using (var stream = srcTags.GetStream(FileMode.Open, FileAccess.Read))
                {
                    clonedTags.FeedData(stream);
                }
                break;
            }

            default:
                clonedSlidePart.AddPart(pair.OpenXmlPart, pair.RelationshipId);
                break;
        }
    }

    private static void CloneChartChildren(OpenXmlPart srcParent, OpenXmlPart dstParent)
    {
        foreach (var childPair in srcParent.Parts)
        {
            switch (childPair.OpenXmlPart)
            {
                case ChartColorStylePart srcColor:
                {
                    var dst = dstParent.AddNewPart<ChartColorStylePart>(childPair.RelationshipId);
                    using var s = srcColor.GetStream(FileMode.Open, FileAccess.Read);
                    dst.FeedData(s);
                    break;
                }
                case ChartStylePart srcStyle:
                {
                    var dst = dstParent.AddNewPart<ChartStylePart>(childPair.RelationshipId);
                    using var s = srcStyle.GetStream(FileMode.Open, FileAccess.Read);
                    dst.FeedData(s);
                    break;
                }
                case EmbeddedPackagePart srcPkg:
                {
                    var dst = dstParent.AddNewPart<EmbeddedPackagePart>(srcPkg.ContentType, childPair.RelationshipId);
                    using var s = srcPkg.GetStream(FileMode.Open, FileAccess.Read);
                    dst.FeedData(s);
                    break;
                }
                case ThemeOverridePart srcTheme:
                {
                    var dst = dstParent.AddNewPart<ThemeOverridePart>(childPair.RelationshipId);
                    using var s = srcTheme.GetStream(FileMode.Open, FileAccess.Read);
                    dst.FeedData(s);
                    break;
                }
                default:
                    dstParent.AddPart(childPair.OpenXmlPart, childPair.RelationshipId);
                    break;
            }
        }
    }

    private static void CopyRelationships(OpenXmlPart source, OpenXmlPart dest)
    {
        foreach (var extRel in source.ExternalRelationships)
        {
            dest.AddExternalRelationship(extRel.RelationshipType, extRel.Uri, extRel.Id);
        }

        foreach (var hlink in source.HyperlinkRelationships)
        {
            dest.AddHyperlinkRelationship(hlink.Uri, hlink.IsExternal, hlink.Id);
        }
    }

    private static List<SlideId> GetSlideIds(SlideIdList slideIdList)
        => slideIdList.Elements<SlideId>().ToList();

    private static List<SlidePart> GetOrderedSlideParts(PresentationPart presPart, SlideIdList slideIdList)
    {
        var result = new List<SlidePart>();
        foreach (var sid in slideIdList.Elements<SlideId>())
        {
            if (!string.IsNullOrEmpty(sid.RelationshipId?.Value)
                && presPart.GetPartById(sid.RelationshipId.Value) is SlidePart sp)
            {
                result.Add(sp);
            }
        }
        return result;
    }

    private static SlidePart ResolveSlide(IReadOnlyList<SlidePart> slides, int slideNumber)
    {
        if (slideNumber < 1 || slideNumber > slides.Count)
        {
            throw new ToolExecutionException(
                ToolErrorCode.OFFICE_ANCHOR_NOT_FOUND,
                retryable: false,
                summary: $"Slide {slideNumber} not found.",
                diagnostics: $"Valid slide numbers: 1..{slides.Count} (total {slides.Count} slides).",
                nextAction: "Use a 1-based slideNumber within the presentation bounds.");
        }
        return slides[slideNumber - 1];
    }

    private static P.Shape ResolveShape(SlidePart slidePart, int slideNumber, uint? shapeId, string? shapeName)
    {
        var tree = slidePart.Slide?.CommonSlideData?.ShapeTree
            ?? throw new InvalidDataException($"Slide {slideNumber} has no ShapeTree.");
        var shapes = EnumerateShapesRecursive(tree).ToList();

        P.Shape? match = null;
        if (shapeId is not null)
        {
            match = shapes.FirstOrDefault(s =>
                s.NonVisualShapeProperties?.NonVisualDrawingProperties?.Id?.Value == shapeId.Value);
        }
        else if (!string.IsNullOrWhiteSpace(shapeName))
        {
            match = shapes.FirstOrDefault(s => string.Equals(
                s.NonVisualShapeProperties?.NonVisualDrawingProperties?.Name?.Value,
                shapeName,
                StringComparison.OrdinalIgnoreCase));
        }

        if (match is null)
        {
            var available = shapes.Select(s =>
            {
                var nv = s.NonVisualShapeProperties?.NonVisualDrawingProperties;
                return $"(Id={nv?.Id?.Value}, Name=\"{nv?.Name?.Value}\")";
            });
            throw new ToolExecutionException(
                ToolErrorCode.OFFICE_ANCHOR_NOT_FOUND,
                retryable: false,
                summary: $"Shape (Id={shapeId}, Name=\"{shapeName}\") not found on slide {slideNumber}.",
                diagnostics: $"Available shapes on slide {slideNumber}: {string.Join(", ", available)}",
                nextAction: "Call office_read with mode='inventory' to get exact shapeId and shapeName values.");
        }
        return match;
    }

    private static A.Table ResolveTable(SlidePart slidePart, int slideNumber, int tableIndex, uint? shapeId, string? shapeName)
    {
        var tree = slidePart.Slide?.CommonSlideData?.ShapeTree
            ?? throw new InvalidDataException($"Slide {slideNumber} has no ShapeTree.");

        var frames = EnumerateGraphicFramesRecursive(tree)
            .Where(gf => gf.Descendants<A.Table>().Any())
            .ToList();

        P.GraphicFrame? frame = null;
        if (shapeId is not null)
        {
            frame = frames.FirstOrDefault(f =>
                f.NonVisualGraphicFrameProperties?.NonVisualDrawingProperties?.Id?.Value == shapeId.Value);
        }
        else if (!string.IsNullOrWhiteSpace(shapeName))
        {
            frame = frames.FirstOrDefault(f => string.Equals(
                f.NonVisualGraphicFrameProperties?.NonVisualDrawingProperties?.Name?.Value,
                shapeName,
                StringComparison.OrdinalIgnoreCase));
        }
        else if (tableIndex >= 0 && tableIndex < frames.Count)
        {
            frame = frames[tableIndex];
        }

        var table = frame?.Descendants<A.Table>().FirstOrDefault();
        if (table is null)
        {
            throw new ToolExecutionException(
                ToolErrorCode.OFFICE_ANCHOR_NOT_FOUND,
                retryable: false,
                summary: $"Table (index={tableIndex}, Id={shapeId}, Name=\"{shapeName}\") not found on slide {slideNumber}.",
                diagnostics: $"Slide {slideNumber} contains {frames.Count} table(s).",
                nextAction: "Specify a valid tableIndex (0-based) or shapeId/shapeName from slide inventory.");
        }

        return table;
    }

    internal static IEnumerable<P.Shape> EnumerateShapesRecursive(OpenXmlCompositeElement container)
    {
        foreach (var child in container.ChildElements)
        {
            if (child is P.Shape s)
            {
                yield return s;
            }
            else if (child is P.GroupShape g)
            {
                foreach (var inner in EnumerateShapesRecursive(g))
                {
                    yield return inner;
                }
            }
        }
    }

    internal static IEnumerable<P.Picture> EnumeratePicturesRecursive(OpenXmlCompositeElement container)
    {
        foreach (var child in container.ChildElements)
        {
            if (child is P.Picture p)
            {
                yield return p;
            }
            else if (child is P.GroupShape g)
            {
                foreach (var inner in EnumeratePicturesRecursive(g))
                {
                    yield return inner;
                }
            }
        }
    }

    internal static IEnumerable<P.GraphicFrame> EnumerateGraphicFramesRecursive(OpenXmlCompositeElement container)
    {
        foreach (var child in container.ChildElements)
        {
            if (child is P.GraphicFrame gf)
            {
                yield return gf;
            }
            else if (child is P.GroupShape g)
            {
                foreach (var inner in EnumerateGraphicFramesRecursive(g))
                {
                    yield return inner;
                }
            }
        }
    }

    private sealed record DrawingCharEntry(A.Text TextNode, int OffsetInNode, char Ch);

    private static int ReplaceInDrawingTextBody(
        OpenXmlCompositeElement textBody,
        string find,
        string replace,
        StringComparison comparison)
    {
        var total = 0;
        foreach (var para in textBody.Elements<A.Paragraph>())
        {
            var charMap = new List<DrawingCharEntry>();
            foreach (var run in para.Elements<A.Run>())
            {
                var t = run.Text;
                if (t is null || string.IsNullOrEmpty(t.Text))
                {
                    continue;
                }
                for (var i = 0; i < t.Text.Length; i++)
                {
                    charMap.Add(new DrawingCharEntry(t, i, t.Text[i]));
                }
            }

            if (charMap.Count == 0)
            {
                continue;
            }

            var fullText = new string(charMap.Select(c => c.Ch).ToArray());
            var matches = new List<(int Start, int Length)>();
            var idx = 0;
            while (idx <= fullText.Length - find.Length)
            {
                var pos = fullText.IndexOf(find, idx, comparison);
                if (pos < 0)
                {
                    break;
                }
                matches.Add((pos, find.Length));
                idx = pos + find.Length;
            }

            if (matches.Count == 0)
            {
                continue;
            }

            for (var i = matches.Count - 1; i >= 0; i--)
            {
                var (start, length) = matches[i];
                var first = charMap[start];
                var last = charMap[start + length - 1];
                var prefix = first.TextNode.Text[..first.OffsetInNode];
                var suffix = last.TextNode.Text[(last.OffsetInNode + 1)..];

                if (ReferenceEquals(first.TextNode, last.TextNode))
                {
                    first.TextNode.Text = prefix + replace + suffix;
                }
                else
                {
                    first.TextNode.Text = prefix + replace;
                    var seen = new HashSet<A.Text>();
                    for (var k = start; k < start + length; k++)
                    {
                        var tn = charMap[k].TextNode;
                        if (!ReferenceEquals(tn, first.TextNode) && !ReferenceEquals(tn, last.TextNode) && seen.Add(tn))
                        {
                            tn.Text = string.Empty;
                        }
                    }
                    last.TextNode.Text = suffix;
                }
            }

            // Prune emptied runs
            foreach (var run in para.Elements<A.Run>().ToList())
            {
                if (string.IsNullOrEmpty(run.Text?.Text))
                {
                    run.Remove();
                }
            }

            total += matches.Count;
        }
        return total;
    }

    private static void SetDrawingTextBodyLines(OpenXmlCompositeElement textBody, IReadOnlyList<string> lines)
    {
        var firstPara = textBody.Elements<A.Paragraph>().FirstOrDefault();
        var pPrTemplate = firstPara?.ParagraphProperties?.CloneNode(true) as A.ParagraphProperties;
        var rPrTemplate = firstPara?.Elements<A.Run>().FirstOrDefault()?.RunProperties?.CloneNode(true) as A.RunProperties;

        foreach (var existing in textBody.Elements<A.Paragraph>().ToList())
        {
            existing.Remove();
        }

        var effectiveLines = lines.Count > 0 ? lines : [string.Empty];
        foreach (var line in effectiveLines)
        {
            var para = new A.Paragraph();
            if (pPrTemplate is not null)
            {
                para.AppendChild(pPrTemplate.CloneNode(true));
            }
            var run = new A.Run();
            if (rPrTemplate is not null)
            {
                run.AppendChild(rPrTemplate.CloneNode(true));
            }
            run.AppendChild(new A.Text(line ?? string.Empty));
            para.AppendChild(run);
            textBody.AppendChild(para);
        }
    }

    internal static void EnsureNormalAutoFit(OpenXmlCompositeElement textBody)
    {
        var bodyPr = textBody.GetFirstChild<A.BodyProperties>();
        if (bodyPr is null)
        {
            bodyPr = textBody.PrependChild(new A.BodyProperties());
        }

        bodyPr.GetFirstChild<A.NoAutoFit>()?.Remove();
        bodyPr.GetFirstChild<A.ShapeAutoFit>()?.Remove();

        if (bodyPr.GetFirstChild<A.NormalAutoFit>() is null)
        {
            var anchor = bodyPr.GetFirstChild<A.Scene3DType>() as OpenXmlElement
                ?? bodyPr.GetFirstChild<A.Shape3DType>() as OpenXmlElement
                ?? bodyPr.GetFirstChild<A.FlatText>() as OpenXmlElement
                ?? bodyPr.GetFirstChild<A.ExtensionList>();
            if (anchor is not null)
            {
                bodyPr.InsertBefore(new A.NormalAutoFit(), anchor);
            }
            else
            {
                bodyPr.AppendChild(new A.NormalAutoFit());
            }
        }
    }
}
