using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using WorkFunny.Contracts.Dto;
using WorkFunny.Engine.Lsp;
using WorkFunny.Engine.Lsp.Protocol;
using WorkFunny.Platform.Abstractions;
using LspRange = WorkFunny.Engine.Lsp.Protocol.Range;

namespace WorkFunny.Engine.Tools;

public sealed record LspRenamePreviewResult(
    bool Allowed,
    string OldName,
    string NewName,
    string PreviewText,
    string Source,
    bool BufferDirty,
    int AffectedFileCount,
    int EditCount,
    string? RejectedReason = null);

/// <summary>
/// Unified Engine coordinator for the 6 read-only Agent LSP tools (<c>lsp_diagnostics</c>,
/// <c>lsp_definition</c>, <c>lsp_references</c>, <c>lsp_hover</c>, <c>lsp_symbols</c>,
/// <c>lsp_rename_preview</c>) and Editor-facing LSP document sync / completion RPCs.
/// Enforces point-of-use workspace trust gating, L0/L1 path safety, 1-based coordinate conversion,
/// dual-writer ownership arbitration, and automatic fallback to <see cref="CodeAstAnalyzer"/> / <see cref="RgSearchTool"/>.
/// </summary>
public sealed partial class LspToolHandler
{
    private static readonly string[] KnownLanguageProbeList =
    [
        "csharp",
        "typescript",
        "typescriptreact",
        "javascript",
        "javascriptreact",
        "vue",
        "python",
        "go",
        "rust",
        "json",
        "css",
        "html"
    ];

    private readonly LspService _lspService;
    private readonly SafePathResolver _pathResolver;
    private readonly CodeAstAnalyzer _astAnalyzer;
    private readonly RgSearchTool _rgSearchTool;
    private readonly IWorkspaceTrustChecker _workspaceTrustChecker;

    public LspToolHandler(
        LspService lspService,
        SafePathResolver pathResolver,
        CodeAstAnalyzer astAnalyzer,
        RgSearchTool rgSearchTool,
        IWorkspaceTrustChecker workspaceTrustChecker)
    {
        _lspService = lspService ?? throw new ArgumentNullException(nameof(lspService));
        _pathResolver = pathResolver ?? throw new ArgumentNullException(nameof(pathResolver));
        _astAnalyzer = astAnalyzer ?? throw new ArgumentNullException(nameof(astAnalyzer));
        _rgSearchTool = rgSearchTool ?? throw new ArgumentNullException(nameof(rgSearchTool));
        _workspaceTrustChecker = workspaceTrustChecker ?? throw new ArgumentNullException(nameof(workspaceTrustChecker));
    }

    // --- 6 Read-Only Agent Tools ---

    public async Task<LspDiagnosticsResult> DiagnosticsAsync(
        string? workspaceRoot,
        string path,
        string? previousResultId = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException(
                "Specific file path is required; workspace-wide blind diagnostics queries are not supported.",
                nameof(path));
        }

        var (canonicalWorkspace, canonicalFile, relativePath) = ValidateFilePathInWorkspace(
            workspaceRoot,
            path,
            requireFileExists: true);

        var isEditorDirty = IsEditorBufferDirty(canonicalFile);
        var trust = _workspaceTrustChecker.CheckTrust(canonicalWorkspace);
        if (!trust.IsTrusted)
        {
            return new LspDiagnosticsResult(
                Path: relativePath,
                Freshness: "unknown",
                BufferDirty: isEditorDirty,
                ResultId: null,
                Diagnostics: [],
                Summary: new LspDiagnosticsSummaryDto(0, 0, 0, 0),
                Source: "untrusted_workspace");
        }

        var languageId = ResolveLanguageId(canonicalFile, explicitLanguageId: null);
        var session = await TryGetReadySessionAsync(canonicalWorkspace, languageId, ct).ConfigureAwait(false);
        if (session is null)
        {
            return new LspDiagnosticsResult(
                Path: relativePath,
                Freshness: "unknown",
                BufferDirty: isEditorDirty,
                ResultId: null,
                Diagnostics: [],
                Summary: new LspDiagnosticsSummaryDto(0, 0, 0, 0),
                Source: "unavailable");
        }

        var lease = await AcquireDocumentLeaseAsync(session, canonicalFile, languageId, ct).ConfigureAwait(false);
        try
        {
            if (session.InitializeResult?.Capabilities.SupportsPullDiagnostics != false)
            {
                try
                {
                    var pull = await _lspService.QueryPullDiagnosticsAsync(
                        session,
                        canonicalFile,
                        lease.DocVersion,
                        previousResultId,
                        ct).ConfigureAwait(false);

                    var items = MapDiagnosticsToDtos(pull.Diagnostics);
                    var freshness = pull.Freshness switch
                    {
                        DiagnosticFreshness.Fresh => "fresh",
                        DiagnosticFreshness.Stale => "stale",
                        _ => "unknown"
                    };

                    return new LspDiagnosticsResult(
                        Path: relativePath,
                        Freshness: freshness,
                        BufferDirty: pull.BufferDirty,
                        ResultId: pull.ResultId,
                        Diagnostics: items,
                        Summary: new LspDiagnosticsSummaryDto(
                            pull.Summary.ErrorCount,
                            pull.Summary.WarningCount,
                            pull.Summary.InformationCount,
                            pull.Summary.HintCount),
                        Source: "lsp");
                }
                catch (LspJsonRpcException rpcEx) when (rpcEx.Code == LspErrorCodes.MethodNotFound)
                {
                    // Fall back to cached push diagnostics below when server lacks pull diagnostics.
                }
            }

            var pushed = _lspService.GetFileDiagnostics(canonicalFile);
            var pushItems = MapDiagnosticsToDtos(pushed);
            var pushSummary = DiagnosticsSummary.FromDiagnostics(pushed);
            return new LspDiagnosticsResult(
                Path: relativePath,
                Freshness: pushed.Count > 0 ? "fresh" : "unknown",
                BufferDirty: IsEditorBufferDirty(canonicalFile),
                ResultId: null,
                Diagnostics: pushItems,
                Summary: new LspDiagnosticsSummaryDto(
                    pushSummary.ErrorCount,
                    pushSummary.WarningCount,
                    pushSummary.InformationCount,
                    pushSummary.HintCount),
                Source: "lsp_push");
        }
        finally
        {
            await ReleaseDocumentLeaseAsync(session, canonicalFile, lease).ConfigureAwait(false);
        }
    }

    public async Task<LspLocationsResult> DefinitionAsync(
        string? workspaceRoot,
        string path,
        int line1Based,
        int character1Based,
        CancellationToken ct = default)
    {
        var (canonicalWorkspace, canonicalFile, _) = ValidateFilePathInWorkspace(
            workspaceRoot,
            path,
            requireFileExists: true);
        var zeroBased = LspCoordinateConverter.ToZeroBased(line1Based, character1Based);
        var isEditorDirty = IsEditorBufferDirty(canonicalFile);

        var trust = _workspaceTrustChecker.CheckTrust(canonicalWorkspace);
        if (trust.IsTrusted)
        {
            var languageId = ResolveLanguageId(canonicalFile, explicitLanguageId: null);
            var session = await TryGetReadySessionAsync(canonicalWorkspace, languageId, ct).ConfigureAwait(false);
            if (session is not null && session.InitializeResult?.Capabilities.SupportsDefinition != false)
            {
                var lease = await AcquireDocumentLeaseAsync(session, canonicalFile, languageId, ct).ConfigureAwait(false);
                try
                {
                    var raw = await session.SendRequestAsync(
                        "textDocument/definition",
                        new TextDocumentPositionParams
                        {
                            TextDocument = new TextDocumentIdentifier { Uri = LspUri.FromPath(canonicalFile) },
                            Position = zeroBased
                        },
                        LspJsonSerializerContext.Default.TextDocumentPositionParams,
                        LspJsonSerializerContext.Default.JsonElement,
                        ct).ConfigureAwait(false);

                    var locations = ParseLspLocations(raw, canonicalWorkspace);
                    return new LspLocationsResult(locations, Source: "lsp", BufferDirty: lease.BufferDirty);
                }
                catch (LspJsonRpcException rpcEx) when (rpcEx.Code is LspErrorCodes.MethodNotFound or LspErrorCodes.RequestFailed)
                {
                    // Fall through to AST/ripgrep fallback.
                }
                finally
                {
                    await ReleaseDocumentLeaseAsync(session, canonicalFile, lease).ConfigureAwait(false);
                }
            }
        }

        var symbol = ExtractIdentifierAtPosition(canonicalFile, line1Based, character1Based, out _);
        if (string.IsNullOrWhiteSpace(symbol))
        {
            return new LspLocationsResult(
                [],
                Source: trust.IsTrusted ? "fallback_ast" : "untrusted_fallback",
                BufferDirty: isEditorDirty);
        }

        var fallbackMatches = _astAnalyzer.FindSymbol(canonicalWorkspace, symbol, maxMatches: 40);
        var definitions = fallbackMatches.Where(m => m.IsDefinition).ToList();
        var chosen = definitions.Count > 0 ? definitions : fallbackMatches.ToList();

        var items = new List<LspLocationItemDto>();
        foreach (var match in chosen)
        {
            var fullCandidate = Path.Combine(canonicalWorkspace, match.RelativePath.Replace('/', Path.DirectorySeparatorChar));
            if (!IsSafeWorkspaceReadableFile(fullCandidate, canonicalWorkspace))
            {
                continue;
            }

            items.Add(new LspLocationItemDto(
                Path: match.RelativePath,
                StartLine: match.StartLine,
                StartCharacter: 1,
                EndLine: match.EndLine,
                EndCharacter: 1,
                Preview: match.Signature));
        }

        if (items.Count == 0)
        {
            var rg = await _rgSearchTool.SearchAsync(
                canonicalWorkspace,
                $@"\b{Regex.Escape(symbol)}\b",
                new RgSearchOptions(MaxMatches: 25),
                ct).ConfigureAwait(false);

            items.AddRange(ConvertRgMatchesToLocations(rg.Matches, canonicalWorkspace, symbol));
        }

        return new LspLocationsResult(
            items,
            Source: trust.IsTrusted ? "fallback_ast" : "untrusted_fallback",
            BufferDirty: isEditorDirty);
    }

    public async Task<LspLocationsResult> ReferencesAsync(
        string? workspaceRoot,
        string path,
        int line1Based,
        int character1Based,
        bool includeDeclaration = true,
        CancellationToken ct = default)
    {
        var (canonicalWorkspace, canonicalFile, _) = ValidateFilePathInWorkspace(
            workspaceRoot,
            path,
            requireFileExists: true);
        var zeroBased = LspCoordinateConverter.ToZeroBased(line1Based, character1Based);
        var isEditorDirty = IsEditorBufferDirty(canonicalFile);

        var trust = _workspaceTrustChecker.CheckTrust(canonicalWorkspace);
        if (trust.IsTrusted)
        {
            var languageId = ResolveLanguageId(canonicalFile, explicitLanguageId: null);
            var session = await TryGetReadySessionAsync(canonicalWorkspace, languageId, ct).ConfigureAwait(false);
            if (session is not null && session.InitializeResult?.Capabilities.SupportsReferences != false)
            {
                var lease = await AcquireDocumentLeaseAsync(session, canonicalFile, languageId, ct).ConfigureAwait(false);
                try
                {
                    var raw = await session.SendRequestAsync(
                        "textDocument/references",
                        new ReferenceParams
                        {
                            TextDocument = new TextDocumentIdentifier { Uri = LspUri.FromPath(canonicalFile) },
                            Position = zeroBased,
                            Context = new ReferenceContext { IncludeDeclaration = includeDeclaration }
                        },
                        LspJsonSerializerContext.Default.ReferenceParams,
                        LspJsonSerializerContext.Default.JsonElement,
                        ct).ConfigureAwait(false);

                    var locations = ParseLspLocations(raw, canonicalWorkspace);
                    return new LspLocationsResult(locations, Source: "lsp", BufferDirty: lease.BufferDirty);
                }
                catch (LspJsonRpcException rpcEx) when (rpcEx.Code is LspErrorCodes.MethodNotFound or LspErrorCodes.RequestFailed)
                {
                    // Fall through to ripgrep/AST fallback.
                }
                finally
                {
                    await ReleaseDocumentLeaseAsync(session, canonicalFile, lease).ConfigureAwait(false);
                }
            }
        }

        var symbol = ExtractIdentifierAtPosition(canonicalFile, line1Based, character1Based, out _);
        if (string.IsNullOrWhiteSpace(symbol))
        {
            return new LspLocationsResult(
                [],
                Source: trust.IsTrusted ? "fallback_rg" : "untrusted_fallback",
                BufferDirty: isEditorDirty);
        }

        var rg = await _rgSearchTool.SearchAsync(
            canonicalWorkspace,
            $@"\b{Regex.Escape(symbol)}\b",
            new RgSearchOptions(MaxMatches: 100),
            ct).ConfigureAwait(false);

        var items = ConvertRgMatchesToLocations(rg.Matches, canonicalWorkspace, symbol);
        if (items.Count == 0)
        {
            foreach (var match in _astAnalyzer.FindSymbol(canonicalWorkspace, symbol, maxMatches: 60))
            {
                var fullCandidate = Path.Combine(canonicalWorkspace, match.RelativePath.Replace('/', Path.DirectorySeparatorChar));
                if (!IsSafeWorkspaceReadableFile(fullCandidate, canonicalWorkspace))
                {
                    continue;
                }

                items.Add(new LspLocationItemDto(
                    Path: match.RelativePath,
                    StartLine: match.StartLine,
                    StartCharacter: 1,
                    EndLine: match.EndLine,
                    EndCharacter: 1,
                    Preview: match.Signature));
            }
        }

        return new LspLocationsResult(
            items,
            Source: trust.IsTrusted ? "fallback_rg" : "untrusted_fallback",
            BufferDirty: isEditorDirty);
    }

    public async Task<LspHoverResult> HoverAsync(
        string? workspaceRoot,
        string path,
        int line1Based,
        int character1Based,
        CancellationToken ct = default)
    {
        var (canonicalWorkspace, canonicalFile, relativePath) = ValidateFilePathInWorkspace(
            workspaceRoot,
            path,
            requireFileExists: true);
        var zeroBased = LspCoordinateConverter.ToZeroBased(line1Based, character1Based);
        var isEditorDirty = IsEditorBufferDirty(canonicalFile);

        var trust = _workspaceTrustChecker.CheckTrust(canonicalWorkspace);
        if (trust.IsTrusted)
        {
            var languageId = ResolveLanguageId(canonicalFile, explicitLanguageId: null);
            var session = await TryGetReadySessionAsync(canonicalWorkspace, languageId, ct).ConfigureAwait(false);
            if (session is not null && session.InitializeResult?.Capabilities.SupportsHover != false)
            {
                var lease = await AcquireDocumentLeaseAsync(session, canonicalFile, languageId, ct).ConfigureAwait(false);
                try
                {
                    var hover = await session.SendRequestAsync(
                        "textDocument/hover",
                        new TextDocumentPositionParams
                        {
                            TextDocument = new TextDocumentIdentifier { Uri = LspUri.FromPath(canonicalFile) },
                            Position = zeroBased
                        },
                        LspJsonSerializerContext.Default.TextDocumentPositionParams,
                        LspJsonSerializerContext.Default.Hover,
                        ct).ConfigureAwait(false);

                    var display = hover?.GetDisplayText() ?? string.Empty;
                    return new LspHoverResult(
                        Found: !string.IsNullOrWhiteSpace(display),
                        Markdown: display,
                        Source: "lsp",
                        BufferDirty: lease.BufferDirty);
                }
                catch (LspJsonRpcException rpcEx) when (rpcEx.Code is LspErrorCodes.MethodNotFound or LspErrorCodes.RequestFailed)
                {
                    // Fall through to AST fallback.
                }
                finally
                {
                    await ReleaseDocumentLeaseAsync(session, canonicalFile, lease).ConfigureAwait(false);
                }
            }
        }

        var symbol = ExtractIdentifierAtPosition(canonicalFile, line1Based, character1Based, out var lineText);
        var fallbackSource = trust.IsTrusted ? "fallback_ast" : "untrusted_fallback";

        try
        {
            var outline = _astAnalyzer.GetOutline(canonicalWorkspace, canonicalFile);
            CodeSymbolDto? matchedSymbol = null;
            if (!string.IsNullOrWhiteSpace(symbol))
            {
                matchedSymbol = outline.Symbols.FirstOrDefault(s =>
                    string.Equals(s.Name, symbol, StringComparison.Ordinal) &&
                    line1Based >= s.StartLine &&
                    line1Based <= s.EndLine);
            }

            matchedSymbol ??= outline.Symbols
                .Where(s => line1Based >= s.StartLine && line1Based <= s.EndLine)
                .OrderBy(s => s.EndLine - s.StartLine)
                .FirstOrDefault();

            if (matchedSymbol is not null)
            {
                var md = $"```{outline.Language}\n{matchedSymbol.Signature}\n```\n`{matchedSymbol.Kind}` in `{relativePath}` (L{matchedSymbol.StartLine}-L{matchedSymbol.EndLine})";
                return new LspHoverResult(Found: true, Markdown: md, Source: fallbackSource, BufferDirty: isEditorDirty);
            }
        }
        catch (NotSupportedException)
        {
            // Extension not supported by CodeAstAnalyzer; try FindSymbol below.
        }

        if (!string.IsNullOrWhiteSpace(symbol))
        {
            var def = _astAnalyzer.FindSymbol(canonicalWorkspace, symbol, maxMatches: 10)
                .FirstOrDefault(m => m.IsDefinition);
            if (def is not null)
            {
                var md = $"```\n{def.Signature}\n```\n`{def.Kind}` in `{def.RelativePath}` (L{def.StartLine}-L{def.EndLine})";
                return new LspHoverResult(Found: true, Markdown: md, Source: fallbackSource, BufferDirty: isEditorDirty);
            }

            if (!string.IsNullOrWhiteSpace(lineText))
            {
                return new LspHoverResult(
                    Found: true,
                    Markdown: $"`{symbol}` at `{relativePath}:{line1Based}:{character1Based}` — `{lineText.Trim()}`",
                    Source: fallbackSource,
                    BufferDirty: isEditorDirty);
            }
        }

        return new LspHoverResult(Found: false, Markdown: string.Empty, Source: fallbackSource, BufferDirty: isEditorDirty);
    }

    public async Task<LspSymbolsResult> SymbolsAsync(
        string? workspaceRoot,
        string? path = null,
        string? query = null,
        CancellationToken ct = default)
    {
        var canonicalWorkspace = ValidateWorkspacePath(workspaceRoot);
        string? canonicalFile = null;
        string? relativePath = null;

        if (!string.IsNullOrWhiteSpace(path))
        {
            (_, canonicalFile, relativePath) = ValidateFilePathInWorkspace(
                canonicalWorkspace,
                path,
                requireFileExists: true);
        }

        var trimmedQuery = string.IsNullOrWhiteSpace(query) ? null : query.Trim();
        var trust = _workspaceTrustChecker.CheckTrust(canonicalWorkspace);

        if (trust.IsTrusted)
        {
            if (!string.IsNullOrWhiteSpace(canonicalFile) && !string.IsNullOrWhiteSpace(relativePath))
            {
                var languageId = ResolveLanguageId(canonicalFile, explicitLanguageId: null);
                var session = await TryGetReadySessionAsync(canonicalWorkspace, languageId, ct).ConfigureAwait(false);
                if (session is not null && session.InitializeResult?.Capabilities.SupportsDocumentSymbol != false)
                {
                    var lease = await AcquireDocumentLeaseAsync(session, canonicalFile, languageId, ct).ConfigureAwait(false);
                    try
                    {
                        var raw = await session.SendRequestAsync(
                            "textDocument/documentSymbol",
                            new DocumentSymbolParams
                            {
                                TextDocument = new TextDocumentIdentifier { Uri = LspUri.FromPath(canonicalFile) }
                            },
                            LspJsonSerializerContext.Default.DocumentSymbolParams,
                            LspJsonSerializerContext.Default.JsonElement,
                            ct).ConfigureAwait(false);

                        var symbols = ParseDocumentSymbols(raw, canonicalWorkspace, relativePath, trimmedQuery);
                        return new LspSymbolsResult(symbols, Source: "lsp");
                    }
                    catch (LspJsonRpcException rpcEx) when (rpcEx.Code is LspErrorCodes.MethodNotFound or LspErrorCodes.RequestFailed)
                    {
                        // Fall through to CodeAstAnalyzer fallback.
                    }
                    finally
                    {
                        await ReleaseDocumentLeaseAsync(session, canonicalFile, lease).ConfigureAwait(false);
                    }
                }
            }
            else
            {
                var activeSession = TryGetAnyReadySession(canonicalWorkspace);
                if (activeSession is not null)
                {
                    try
                    {
                        var raw = await activeSession.SendRequestAsync(
                            "workspace/symbol",
                            new WorkspaceSymbolParams { Query = trimmedQuery ?? string.Empty },
                            LspJsonSerializerContext.Default.WorkspaceSymbolParams,
                            LspJsonSerializerContext.Default.JsonElement,
                            ct).ConfigureAwait(false);

                        var symbols = ParseWorkspaceSymbols(raw, canonicalWorkspace, trimmedQuery);
                        return new LspSymbolsResult(symbols, Source: "lsp");
                    }
                    catch (LspJsonRpcException rpcEx) when (rpcEx.Code is LspErrorCodes.MethodNotFound or LspErrorCodes.RequestFailed)
                    {
                        // Fall through to CodeAstAnalyzer fallback.
                    }
                }
            }
        }

        var fallbackSource = trust.IsTrusted ? "fallback_ast" : "untrusted_fallback";
        var fallbackItems = new List<LspSymbolItemDto>();

        if (!string.IsNullOrWhiteSpace(canonicalFile))
        {
            try
            {
                var outline = _astAnalyzer.GetOutline(canonicalWorkspace, canonicalFile);
                foreach (var sym in outline.Symbols)
                {
                    if (trimmedQuery is not null &&
                        !sym.Name.Contains(trimmedQuery, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    fallbackItems.Add(new LspSymbolItemDto(
                        Name: sym.Name,
                        Kind: sym.Kind,
                        Path: outline.RelativePath,
                        StartLine: sym.StartLine,
                        StartCharacter: 1,
                        EndLine: sym.EndLine,
                        EndCharacter: 1,
                        ContainerName: sym.ParentName));
                }
            }
            catch (NotSupportedException)
            {
                // Unsupported extension for AST outline; return empty cleanly.
            }
        }
        else if (trimmedQuery is not null)
        {
            foreach (var match in _astAnalyzer.FindSymbol(canonicalWorkspace, trimmedQuery, maxMatches: 80))
            {
                var fullCandidate = Path.Combine(canonicalWorkspace, match.RelativePath.Replace('/', Path.DirectorySeparatorChar));
                if (!IsSafeWorkspaceReadableFile(fullCandidate, canonicalWorkspace))
                {
                    continue;
                }

                fallbackItems.Add(new LspSymbolItemDto(
                    Name: match.Name,
                    Kind: match.Kind,
                    Path: match.RelativePath,
                    StartLine: match.StartLine,
                    StartCharacter: 1,
                    EndLine: match.EndLine,
                    EndCharacter: 1,
                    ContainerName: null));
            }
        }

        return new LspSymbolsResult(fallbackItems, Source: fallbackSource);
    }

    public async Task<LspRenamePreviewResult> RenamePreviewAsync(
        string? workspaceRoot,
        string path,
        int line1Based,
        int character1Based,
        string newName,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(newName))
        {
            throw new ArgumentException("Target symbol name is required for rename preview.", nameof(newName));
        }

        var (canonicalWorkspace, canonicalFile, relativePath) = ValidateFilePathInWorkspace(
            workspaceRoot,
            path,
            requireFileExists: true);
        var zeroBased = LspCoordinateConverter.ToZeroBased(line1Based, character1Based);
        var isEditorDirty = IsEditorBufferDirty(canonicalFile);
        var trimmedNewName = newName.Trim();
        var oldName = ExtractIdentifierAtPosition(canonicalFile, line1Based, character1Based, out _);

        if (!IsValidIdentifier(trimmedNewName))
        {
            return new LspRenamePreviewResult(
                Allowed: false,
                OldName: oldName,
                NewName: trimmedNewName,
                PreviewText: $"Rejected invalid target identifier '{trimmedNewName}'.",
                Source: "rejected",
                BufferDirty: isEditorDirty,
                AffectedFileCount: 0,
                EditCount: 0,
                RejectedReason: $"'{trimmedNewName}' is not a valid symbol identifier.");
        }

        var trust = _workspaceTrustChecker.CheckTrust(canonicalWorkspace);
        if (trust.IsTrusted)
        {
            var languageId = ResolveLanguageId(canonicalFile, explicitLanguageId: null);
            var session = await TryGetReadySessionAsync(canonicalWorkspace, languageId, ct).ConfigureAwait(false);
            if (session is not null && session.InitializeResult?.Capabilities.SupportsRename != false)
            {
                var lease = await AcquireDocumentLeaseAsync(session, canonicalFile, languageId, ct).ConfigureAwait(false);
                try
                {
                    var canPrepare = true;
                    try
                    {
                        var prep = await session.SendRequestAsync(
                            "textDocument/prepareRename",
                            new TextDocumentPositionParams
                            {
                                TextDocument = new TextDocumentIdentifier { Uri = LspUri.FromPath(canonicalFile) },
                                Position = zeroBased
                            },
                            LspJsonSerializerContext.Default.TextDocumentPositionParams,
                            LspJsonSerializerContext.Default.JsonElement,
                            ct).ConfigureAwait(false);

                        if (prep.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
                        {
                            canPrepare = false;
                        }
                    }
                    catch (LspJsonRpcException rpcEx) when (rpcEx.Code == LspErrorCodes.MethodNotFound)
                    {
                        // Server doesn't implement prepareRename; proceed to textDocument/rename.
                    }
                    catch (LspJsonRpcException rpcEx) when (rpcEx.Code is LspErrorCodes.RequestFailed or LspErrorCodes.InvalidParams)
                    {
                        return new LspRenamePreviewResult(
                            Allowed: false,
                            OldName: oldName,
                            NewName: trimmedNewName,
                            PreviewText: $"Symbol at {relativePath}:{line1Based}:{character1Based} cannot be renamed: {rpcEx.RpcMessage}",
                            Source: "lsp_rejected",
                            BufferDirty: lease.BufferDirty,
                            AffectedFileCount: 0,
                            EditCount: 0,
                            RejectedReason: rpcEx.RpcMessage);
                    }

                    if (!canPrepare)
                    {
                        return new LspRenamePreviewResult(
                            Allowed: false,
                            OldName: oldName,
                            NewName: trimmedNewName,
                            PreviewText: $"Symbol at {relativePath}:{line1Based}:{character1Based} is not renamable.",
                            Source: "lsp_rejected",
                            BufferDirty: lease.BufferDirty,
                            AffectedFileCount: 0,
                            EditCount: 0,
                            RejectedReason: "prepareRename returned null.");
                    }

                    var edit = await session.SendRequestAsync(
                        "textDocument/rename",
                        new RenameParams
                        {
                            TextDocument = new TextDocumentIdentifier { Uri = LspUri.FromPath(canonicalFile) },
                            Position = zeroBased,
                            NewName = trimmedNewName
                        },
                        LspJsonSerializerContext.Default.RenameParams,
                        LspJsonSerializerContext.Default.WorkspaceEdit,
                        ct).ConfigureAwait(false);

                    if (edit is null)
                    {
                        return new LspRenamePreviewResult(
                            Allowed: true,
                            OldName: oldName,
                            NewName: trimmedNewName,
                            PreviewText: "No workspace edits returned for rename preview.",
                            Source: "lsp",
                            BufferDirty: lease.BufferDirty,
                            AffectedFileCount: 0,
                            EditCount: 0);
                    }

                    var plan = _lspService.ValidateAndPlanWorkspaceEdit(edit, canonicalWorkspace);
                    if (!plan.IsValid)
                    {
                        return new LspRenamePreviewResult(
                            Allowed: false,
                            OldName: oldName,
                            NewName: trimmedNewName,
                            PreviewText: $"Rename preview rejected unsafe WorkspaceEdit ({plan.RejectedUri}): {plan.RejectedReason}",
                            Source: "lsp_rejected",
                            BufferDirty: lease.BufferDirty,
                            AffectedFileCount: 0,
                            EditCount: 0,
                            RejectedReason: plan.RejectedReason);
                    }

                    return FormatPlannedWorkspaceEditPreview(plan, canonicalWorkspace, oldName, trimmedNewName, lease.BufferDirty);
                }
                catch (LspJsonRpcException rpcEx) when (rpcEx.Code is LspErrorCodes.MethodNotFound or LspErrorCodes.RequestFailed)
                {
                    // Fall through to read-only AST/ripgrep fallback.
                }
                finally
                {
                    await ReleaseDocumentLeaseAsync(session, canonicalFile, lease).ConfigureAwait(false);
                }
            }
        }

        // Read-only fallback preview (NEVER writes to disk).
        var fallbackSource = trust.IsTrusted ? "fallback_ast" : "untrusted_fallback";
        if (string.IsNullOrWhiteSpace(oldName))
        {
            return new LspRenamePreviewResult(
                Allowed: false,
                OldName: string.Empty,
                NewName: trimmedNewName,
                PreviewText: $"No symbol identifier found at {relativePath}:{line1Based}:{character1Based}.",
                Source: fallbackSource,
                BufferDirty: isEditorDirty,
                AffectedFileCount: 0,
                EditCount: 0,
                RejectedReason: "No identifier at target position.");
        }

        var rg = await _rgSearchTool.SearchAsync(
            canonicalWorkspace,
            $@"\b{Regex.Escape(oldName)}\b",
            new RgSearchOptions(MaxMatches: 120),
            ct).ConfigureAwait(false);

        var locations = ConvertRgMatchesToLocations(rg.Matches, canonicalWorkspace, oldName);
        if (locations.Count == 0)
        {
            foreach (var match in _astAnalyzer.FindSymbol(canonicalWorkspace, oldName, maxMatches: 80))
            {
                var fullCandidate = Path.Combine(canonicalWorkspace, match.RelativePath.Replace('/', Path.DirectorySeparatorChar));
                if (!IsSafeWorkspaceReadableFile(fullCandidate, canonicalWorkspace))
                {
                    continue;
                }

                locations.Add(new LspLocationItemDto(
                    Path: match.RelativePath,
                    StartLine: match.StartLine,
                    StartCharacter: 1,
                    EndLine: match.EndLine,
                    EndCharacter: 1,
                    Preview: match.Signature));
            }
        }

        var sb = new StringBuilder();
        var distinctFiles = locations.Select(l => l.Path).Distinct(PathKey.EqualityComparer).Count();
        sb.AppendLine($"# Read-Only Rename Preview ({fallbackSource}): `{oldName}` -> `{trimmedNewName}`");
        sb.AppendLine($"Affected files: {distinctFiles}, candidate occurrences: {locations.Count} (no files modified)");
        foreach (var loc in locations)
        {
            sb.AppendLine($"- {loc.Path}:L{loc.StartLine}:{loc.StartCharacter} — {loc.Preview}");
        }

        return new LspRenamePreviewResult(
            Allowed: true,
            OldName: oldName,
            NewName: trimmedNewName,
            PreviewText: sb.ToString().TrimEnd(),
            Source: fallbackSource,
            BufferDirty: isEditorDirty,
            AffectedFileCount: distinctFiles,
            EditCount: locations.Count);
    }

    // --- UI / Editor RPC Methods ---

    public async Task<LspDocumentSyncResult> DidOpenAsync(
        string? workspaceRoot,
        LspDidOpenRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var (canonicalWorkspace, canonicalFile, _) = ValidateFilePathInWorkspace(
            workspaceRoot,
            request.Path,
            requireFileExists: false);

        var trust = _workspaceTrustChecker.CheckTrust(canonicalWorkspace);
        if (!trust.IsTrusted)
        {
            return new LspDocumentSyncResult(
                Accepted: false,
                DocumentOwner: "none",
                Version: 0,
                DiagnosticsPending: false);
        }

        var languageId = ResolveLanguageId(canonicalFile, request.LanguageId);
        var decision = _lspService.Ownership.AcquireOpen(
            canonicalFile,
            DocumentOwner.Editor,
            languageId,
            request.Version,
            request.Text ?? string.Empty);

        if (!decision.Accepted)
        {
            return new LspDocumentSyncResult(
                Accepted: false,
                DocumentOwner: FormatOwner(decision.CurrentOwner),
                Version: decision.EffectiveServerVersion,
                DiagnosticsPending: false);
        }

        LspClientSession? session;
        try
        {
            session = await TryGetReadySessionAsync(canonicalWorkspace, languageId, ct).ConfigureAwait(false);
            if (session is null)
            {
                return new LspDocumentSyncResult(
                    Accepted: true,
                    DocumentOwner: FormatOwner(decision.CurrentOwner),
                    Version: decision.EffectiveServerVersion,
                    DiagnosticsPending: false);
            }

            var uri = LspUri.FromPath(canonicalFile);
            if (decision.ShouldSendDidOpen || !session.HasOpenedDocument(uri))
            {
                var didSendOpen = await session.EnsureDocumentOpenedAsync(
                    uri,
                    languageId,
                    decision.EffectiveServerVersion,
                    request.Text ?? string.Empty,
                    ct).ConfigureAwait(false);
                if (!didSendOpen && decision.ShouldSendDidChange)
                {
                    await session.SendNotificationAsync(
                        "textDocument/didChange",
                        new DidChangeTextDocumentParams
                        {
                            TextDocument = new VersionedTextDocumentIdentifier
                            {
                                Uri = uri,
                                Version = decision.EffectiveServerVersion
                            },
                            ContentChanges = [new TextDocumentContentChangeEvent { Text = request.Text ?? string.Empty }]
                        },
                        LspJsonSerializerContext.Default.DidChangeTextDocumentParams,
                        ct).ConfigureAwait(false);
                }
            }
            else if (decision.ShouldSendDidChange)
            {
                await session.SendNotificationAsync(
                    "textDocument/didChange",
                    new DidChangeTextDocumentParams
                    {
                        TextDocument = new VersionedTextDocumentIdentifier
                        {
                            Uri = uri,
                            Version = decision.EffectiveServerVersion
                        },
                        ContentChanges = [new TextDocumentContentChangeEvent { Text = request.Text ?? string.Empty }]
                    },
                    LspJsonSerializerContext.Default.DidChangeTextDocumentParams,
                    ct).ConfigureAwait(false);
            }
        }
        catch
        {
            _lspService.Ownership.ReleaseClose(canonicalFile, DocumentOwner.Editor);
            throw;
        }

        return new LspDocumentSyncResult(
            Accepted: true,
            DocumentOwner: FormatOwner(decision.CurrentOwner),
            Version: decision.EffectiveServerVersion,
            DiagnosticsPending: true);
    }

    public async Task<LspDocumentSyncResult> DidChangeAsync(
        string? workspaceRoot,
        LspDidChangeRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var (canonicalWorkspace, canonicalFile, _) = ValidateFilePathInWorkspace(
            workspaceRoot,
            request.Path,
            requireFileExists: false);

        var decision = _lspService.Ownership.RecordChange(
            canonicalFile,
            DocumentOwner.Editor,
            request.Version,
            request.Text);

        if (!decision.Accepted)
        {
            var currentOwner = _lspService.Ownership.TryGetSnapshot(canonicalFile, out var snap)
                ? FormatOwner(snap.Owner)
                : "none";
            return new LspDocumentSyncResult(
                Accepted: false,
                DocumentOwner: currentOwner,
                Version: decision.EffectiveServerVersion,
                DiagnosticsPending: false);
        }

        var trust = _workspaceTrustChecker.CheckTrust(canonicalWorkspace);
        if (!trust.IsTrusted || !decision.ShouldSendDidChange)
        {
            return new LspDocumentSyncResult(
                Accepted: true,
                DocumentOwner: "editor",
                Version: decision.EffectiveServerVersion,
                DiagnosticsPending: false);
        }

        var languageId = ResolveLanguageId(canonicalFile, request.LanguageId);
        var session = await TryGetReadySessionAsync(canonicalWorkspace, languageId, ct).ConfigureAwait(false);
        if (session is null)
        {
            return new LspDocumentSyncResult(
                Accepted: true,
                DocumentOwner: "editor",
                Version: decision.EffectiveServerVersion,
                DiagnosticsPending: false);
        }

        var uri = LspUri.FromPath(canonicalFile);
        var textToSync = request.Text ??
            (_lspService.Ownership.TryGetSnapshot(canonicalFile, out var latestSnap)
                ? latestSnap.LatestText
                : string.Empty);
        var didSendOpen = await session.EnsureDocumentOpenedAsync(
            uri,
            languageId,
            decision.EffectiveServerVersion,
            textToSync,
            ct).ConfigureAwait(false);
        if (!didSendOpen)
        {
            await session.SendNotificationAsync(
                "textDocument/didChange",
                new DidChangeTextDocumentParams
                {
                    TextDocument = new VersionedTextDocumentIdentifier
                    {
                        Uri = uri,
                        Version = decision.EffectiveServerVersion
                    },
                    ContentChanges = [new TextDocumentContentChangeEvent { Text = textToSync }]
                },
                LspJsonSerializerContext.Default.DidChangeTextDocumentParams,
                ct).ConfigureAwait(false);
        }

        return new LspDocumentSyncResult(
            Accepted: true,
            DocumentOwner: "editor",
            Version: decision.EffectiveServerVersion,
            DiagnosticsPending: true);
    }

    public async Task<LspDocumentCloseResult> DidCloseAsync(
        string? workspaceRoot,
        LspDidCloseRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var (canonicalWorkspace, canonicalFile, _) = ValidateFilePathInWorkspace(
            workspaceRoot,
            request.Path,
            requireFileExists: false);

        var languageBeforeClose = _lspService.Ownership.TryGetSnapshot(canonicalFile, out var snap)
            ? snap.LanguageId
            : ResolveLanguageId(canonicalFile, null);

        var decision = _lspService.Ownership.ReleaseClose(canonicalFile, DocumentOwner.Editor);
        if (!decision.Accepted)
        {
            return new LspDocumentCloseResult(
                Closed: false,
                DocumentOwner: FormatOwner(decision.RemainingOwner));
        }

        if (decision.ShouldSendDidClose &&
            _workspaceTrustChecker.IsTrusted(canonicalWorkspace) &&
            _lspService.TryGetActiveSession(canonicalWorkspace, languageBeforeClose, out var session) &&
            session.State == LspSessionState.Ready)
        {
            try
            {
                var uri = LspUri.FromPath(canonicalFile);
                await session.SendNotificationAsync(
                    "textDocument/didClose",
                    new DidCloseTextDocumentParams
                    {
                        TextDocument = new TextDocumentIdentifier { Uri = uri }
                    },
                    LspJsonSerializerContext.Default.DidCloseTextDocumentParams,
                    ct).ConfigureAwait(false);
                session.MarkDocumentClosed(uri);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Ignore transport teardown errors on didClose.
            }
        }

        return new LspDocumentCloseResult(
            Closed: true,
            DocumentOwner: FormatOwner(decision.RemainingOwner));
    }

    public async Task<LspCompletionResult> CompletionAsync(
        string? workspaceRoot,
        LspCompletionRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var (canonicalWorkspace, canonicalFile, _) = ValidateFilePathInWorkspace(
            workspaceRoot,
            request.Path,
            requireFileExists: false);

        var zeroBased = LspCoordinateConverter.ToZeroBased(request.Line, request.Character);

        DocumentOwnershipSnapshot? snap = null;
        if (_lspService.Ownership.TryGetSnapshot(canonicalFile, out var initialSnap))
        {
            snap = initialSnap;
            if (request.ExpectedVersion.HasValue)
            {
                if (snap.Version > request.ExpectedVersion.Value)
                {
                    return new LspCompletionResult([], IsIncomplete: false, Source: "stale_version", DocumentVersion: snap.Version);
                }

                // Wait briefly for in-flight Editor didChange to reach ExpectedVersion.
                var deadline = DateTime.UtcNow.AddMilliseconds(500);
                while (snap.Version < request.ExpectedVersion.Value && DateTime.UtcNow < deadline)
                {
                    ct.ThrowIfCancellationRequested();
                    await Task.Delay(15, ct).ConfigureAwait(false);
                    if (_lspService.Ownership.TryGetSnapshot(canonicalFile, out var updated))
                    {
                        snap = updated;
                    }
                }

                if (snap.Version < request.ExpectedVersion.Value)
                {
                    return new LspCompletionResult([], IsIncomplete: false, Source: "version_pending", DocumentVersion: snap.Version);
                }

                if (snap.Version > request.ExpectedVersion.Value)
                {
                    return new LspCompletionResult([], IsIncomplete: false, Source: "stale_version", DocumentVersion: snap.Version);
                }
            }
        }

        var trust = _workspaceTrustChecker.CheckTrust(canonicalWorkspace);
        if (!trust.IsTrusted)
        {
            return new LspCompletionResult([], IsIncomplete: false, Source: "untrusted_workspace", DocumentVersion: snap?.Version);
        }

        var languageId = ResolveLanguageId(canonicalFile, snap?.LanguageId);
        var session = await TryGetReadySessionAsync(canonicalWorkspace, languageId, ct).ConfigureAwait(false);
        if (session is null)
        {
            return new LspCompletionResult([], IsIncomplete: false, Source: "no_lsp", DocumentVersion: snap?.Version);
        }

        var uri = LspUri.FromPath(canonicalFile);
        if (snap is { EditorOpen: true })
        {
            await session.EnsureDocumentOpenedAsync(
                uri,
                snap.LanguageId,
                snap.ServerVersion,
                snap.LatestText,
                ct).ConfigureAwait(false);
        }

        var raw = await session.SendRequestAsync(
            "textDocument/completion",
            new CompletionParams
            {
                TextDocument = new TextDocumentIdentifier { Uri = uri },
                Position = zeroBased
            },
            LspJsonSerializerContext.Default.CompletionParams,
            LspJsonSerializerContext.Default.JsonElement,
            ct).ConfigureAwait(false);

        if (request.ExpectedVersion.HasValue &&
            _lspService.Ownership.TryGetSnapshot(canonicalFile, out var afterSnap) &&
            afterSnap.Version > request.ExpectedVersion.Value)
        {
            return new LspCompletionResult([], IsIncomplete: false, Source: "stale_version", DocumentVersion: afterSnap.Version);
        }

        var (items, isIncomplete) = ParseCompletions(raw);
        return new LspCompletionResult(
            Items: items,
            IsIncomplete: isIncomplete,
            Source: "lsp",
            DocumentVersion: snap?.Version);
    }

    public LspWorkspaceStatusDto GetStatus(string? workspaceRoot)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot) || !PathKey.TryNormalize(workspaceRoot, out var canonicalWorkspace))
        {
            return new LspWorkspaceStatusDto(WorkspacePath: null, WorkspaceTrusted: false, ActiveLanguages: []);
        }

        var trusted = _workspaceTrustChecker.IsTrusted(canonicalWorkspace);
        if (!trusted)
        {
            return new LspWorkspaceStatusDto(WorkspacePath: canonicalWorkspace, WorkspaceTrusted: false, ActiveLanguages: []);
        }

        var activeLangs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var doc in _lspService.Ownership.GetOpenDocuments())
        {
            if (PathKey.IsInsideDirectory(canonicalWorkspace, doc.PathKey.Value) &&
                _lspService.TryGetActiveSession(canonicalWorkspace, doc.LanguageId, out var docSess) &&
                docSess.State == LspSessionState.Ready)
            {
                activeLangs.Add(doc.LanguageId);
            }
        }

        foreach (var lang in KnownLanguageProbeList)
        {
            if (_lspService.TryGetActiveSession(canonicalWorkspace, lang, out var sess) &&
                sess.State == LspSessionState.Ready)
            {
                activeLangs.Add(lang);
            }
        }

        return new LspWorkspaceStatusDto(
            WorkspacePath: canonicalWorkspace,
            WorkspaceTrusted: true,
            ActiveLanguages: activeLangs.OrderBy(l => l, StringComparer.OrdinalIgnoreCase).ToArray());
    }

    // --- Shared Internal Helpers ---

    private static string ValidateWorkspacePath(string? workspaceRoot)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot))
        {
            throw new ArgumentException("Workspace root is required.", nameof(workspaceRoot));
        }

        return PathKey.Normalize(workspaceRoot);
    }

    private (string CanonicalWorkspace, string CanonicalFile, string RelativePath) ValidateFilePathInWorkspace(
        string? workspaceRoot,
        string path,
        bool requireFileExists)
    {
        var canonicalWorkspace = ValidateWorkspacePath(workspaceRoot);
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("File path is required.", nameof(path));
        }

        var resolved = _pathResolver.ResolveAndClassify(path, canonicalWorkspace);
        if (resolved.IsL0Forbidden || resolved.Zone == PathZone.L0Forbidden || resolved.IsUnresolvableReparsePoint)
        {
            throw new UnauthorizedAccessException(
                resolved.ForbiddenReason ?? $"Access to L0 forbidden path '{path}' is denied.");
        }

        if (resolved.Zone != PathZone.L1Workspace)
        {
            throw new UnauthorizedAccessException(
                $"Path '{path}' is outside active workspace '{canonicalWorkspace}'.");
        }

        if (Directory.Exists(resolved.CanonicalPath))
        {
            throw new ArgumentException(
                $"Path '{path}' is a directory; a specific file path is required.",
                nameof(path));
        }

        if (requireFileExists &&
            !File.Exists(resolved.CanonicalPath) &&
            !_lspService.Ownership.TryGetSnapshot(resolved.CanonicalPath, out _))
        {
            throw new FileNotFoundException($"File not found: '{path}'.", resolved.CanonicalPath);
        }

        var relativePath = Path.GetRelativePath(canonicalWorkspace, resolved.CanonicalPath).Replace('\\', '/');
        return (canonicalWorkspace, resolved.CanonicalPath, relativePath);
    }

    private bool IsSafeWorkspaceReadableFile(string candidatePath, string canonicalWorkspace)
    {
        var resolved = _pathResolver.ResolveAndClassify(candidatePath, canonicalWorkspace);
        return !resolved.IsL0Forbidden &&
               !resolved.IsUnresolvableReparsePoint &&
               resolved.Zone == PathZone.L1Workspace;
    }

    private bool IsEditorBufferDirty(string canonicalFile)
        => _lspService.Ownership.TryGetSnapshot(canonicalFile, out var snap) && snap.EditorOpen;

    private string ResolveLanguageId(string canonicalFile, string? explicitLanguageId)
    {
        if (!string.IsNullOrWhiteSpace(explicitLanguageId))
        {
            return explicitLanguageId.Trim();
        }

        if (_lspService.Ownership.TryGetSnapshot(canonicalFile, out var snap) &&
            !string.IsNullOrWhiteSpace(snap.LanguageId))
        {
            return snap.LanguageId;
        }

        return Path.GetExtension(canonicalFile).ToLowerInvariant() switch
        {
            ".cs" => "csharp",
            ".ts" => "typescript",
            ".tsx" => "typescriptreact",
            ".js" or ".mjs" or ".cjs" => "javascript",
            ".jsx" => "javascriptreact",
            ".vue" => "vue",
            ".py" => "python",
            ".go" => "go",
            ".rs" => "rust",
            ".json" => "json",
            ".css" => "css",
            ".html" or ".htm" => "html",
            _ => "plaintext"
        };
    }

    private async Task<LspClientSession?> TryGetReadySessionAsync(
        string canonicalWorkspace,
        string languageId,
        CancellationToken ct)
    {
        if (!_workspaceTrustChecker.IsTrusted(canonicalWorkspace))
        {
            return null;
        }

        if (_lspService.TryGetActiveSession(canonicalWorkspace, languageId, out var existing))
        {
            if (existing.State == LspSessionState.Ready)
            {
                return existing;
            }

            if (existing.State == LspSessionState.CircuitOpen)
            {
                return null;
            }
        }

        try
        {
            var started = await _lspService
                .StartServerAsync(canonicalWorkspace, languageId, ct: ct)
                .ConfigureAwait(false);
            return started.State == LspSessionState.Ready ? started : null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is KeyNotFoundException
                                       or LspServerVerificationException
                                       or LspWorkspaceUntrustedException
                                       or LspCircuitOpenException
                                       or InvalidOperationException
                                       or TimeoutException)
        {
            return null;
        }
    }

    private LspClientSession? TryGetAnyReadySession(string canonicalWorkspace)
    {
        foreach (var doc in _lspService.Ownership.GetOpenDocuments())
        {
            if (PathKey.IsInsideDirectory(canonicalWorkspace, doc.PathKey.Value) &&
                _lspService.TryGetActiveSession(canonicalWorkspace, doc.LanguageId, out var docSession) &&
                docSession.State == LspSessionState.Ready)
            {
                return docSession;
            }
        }

        foreach (var lang in KnownLanguageProbeList)
        {
            if (_lspService.TryGetActiveSession(canonicalWorkspace, lang, out var sess) &&
                sess.State == LspSessionState.Ready)
            {
                return sess;
            }
        }

        return null;
    }

    private async Task<(int DocVersion, bool BufferDirty, bool NeedsRelease)> AcquireDocumentLeaseAsync(
        LspClientSession session,
        string canonicalFile,
        string languageId,
        CancellationToken ct)
    {
        var uri = LspUri.FromPath(canonicalFile);
        if (_lspService.Ownership.TryGetSnapshot(canonicalFile, out var snap) && snap.EditorOpen)
        {
            await session.EnsureDocumentOpenedAsync(
                uri,
                snap.LanguageId,
                snap.ServerVersion,
                snap.LatestText,
                ct).ConfigureAwait(false);

            return (snap.Version, BufferDirty: true, NeedsRelease: false);
        }

        var text = File.Exists(canonicalFile)
            ? await File.ReadAllTextAsync(canonicalFile, ct).ConfigureAwait(false)
            : string.Empty;

        var openDecision = _lspService.Ownership.AcquireOpen(
            canonicalFile,
            DocumentOwner.Disk,
            languageId,
            version: 1,
            text);

        try
        {
            if (openDecision.ShouldSendDidOpen || !session.HasOpenedDocument(uri))
            {
                var openText = openDecision.CurrentOwner == DocumentOwner.Editor &&
                               _lspService.Ownership.TryGetSnapshot(canonicalFile, out var latestSnap)
                    ? latestSnap.LatestText
                    : text;
                await session.EnsureDocumentOpenedAsync(
                    uri,
                    languageId,
                    openDecision.EffectiveServerVersion,
                    openText,
                    ct).ConfigureAwait(false);
            }
        }
        catch
        {
            if (openDecision.Accepted)
            {
                _lspService.Ownership.ReleaseClose(canonicalFile, DocumentOwner.Disk);
            }
            throw;
        }

        return (
            openDecision.EffectiveServerVersion,
            BufferDirty: openDecision.CurrentOwner == DocumentOwner.Editor,
            NeedsRelease: openDecision.Accepted);
    }

    private async Task ReleaseDocumentLeaseAsync(
        LspClientSession session,
        string canonicalFile,
        (int DocVersion, bool BufferDirty, bool NeedsRelease) lease)
    {
        if (!lease.NeedsRelease)
        {
            return;
        }

        var closeDecision = _lspService.Ownership.ReleaseClose(canonicalFile, DocumentOwner.Disk);
        if (closeDecision.ShouldSendDidClose && session.State == LspSessionState.Ready)
        {
            try
            {
                var uri = LspUri.FromPath(canonicalFile);
                await session.SendNotificationAsync(
                    "textDocument/didClose",
                    new DidCloseTextDocumentParams
                    {
                        TextDocument = new TextDocumentIdentifier { Uri = uri }
                    },
                    LspJsonSerializerContext.Default.DidCloseTextDocumentParams,
                    CancellationToken.None).ConfigureAwait(false);
                session.MarkDocumentClosed(uri);
            }
            catch
            {
                // Ignore transport teardown errors while releasing Disk refcount.
            }
        }
    }

    private static IReadOnlyList<LspDiagnosticItemDto> MapDiagnosticsToDtos(IReadOnlyList<Diagnostic> diagnostics)
    {
        if (diagnostics.Count == 0)
        {
            return [];
        }

        var items = new List<LspDiagnosticItemDto>(diagnostics.Count);
        foreach (var diag in diagnostics)
        {
            var range = LspCoordinateConverter.ToOneBased(diag.Range);
            string? code = null;
            if (diag.Code.HasValue)
            {
                code = diag.Code.Value.ValueKind switch
                {
                    JsonValueKind.String => diag.Code.Value.GetString(),
                    JsonValueKind.Null or JsonValueKind.Undefined => null,
                    _ => diag.Code.Value.GetRawText()
                };
            }

            items.Add(new LspDiagnosticItemDto(
                StartLine: range.Start.Line,
                StartCharacter: range.Start.Column,
                EndLine: range.End.Line,
                EndCharacter: range.End.Column,
                Severity: (int)(diag.Severity ?? DiagnosticSeverity.Error),
                Message: diag.Message,
                Code: code,
                Source: diag.Source));
        }

        return items;
    }

    private IReadOnlyList<LspLocationItemDto> ParseLspLocations(JsonElement raw, string canonicalWorkspace)
    {
        var results = new List<LspLocationItemDto>();
        if (raw.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return results;
        }

        if (raw.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in raw.EnumerateArray())
            {
                TryAddLspLocationElement(item, canonicalWorkspace, results);
            }
        }
        else if (raw.ValueKind == JsonValueKind.Object)
        {
            TryAddLspLocationElement(raw, canonicalWorkspace, results);
        }

        return results;
    }

    private void TryAddLspLocationElement(
        JsonElement element,
        string canonicalWorkspace,
        List<LspLocationItemDto> results)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        string? uri = null;
        LspRange? range = null;

        if (element.TryGetProperty("targetUri", out var targetUriProp) &&
            targetUriProp.ValueKind == JsonValueKind.String)
        {
            uri = targetUriProp.GetString();
            if (element.TryGetProperty("targetSelectionRange", out var selRangeEl))
            {
                range = selRangeEl.Deserialize(LspJsonSerializerContext.Default.Range);
            }
            else if (element.TryGetProperty("targetRange", out var fullRangeEl))
            {
                range = fullRangeEl.Deserialize(LspJsonSerializerContext.Default.Range);
            }
        }
        else if (element.TryGetProperty("uri", out var uriProp) && uriProp.ValueKind == JsonValueKind.String)
        {
            uri = uriProp.GetString();
            if (element.TryGetProperty("range", out var rangeEl))
            {
                range = rangeEl.Deserialize(LspJsonSerializerContext.Default.Range);
            }
        }

        if (string.IsNullOrWhiteSpace(uri) ||
            !LspUri.TryToLocalPath(uri, allowUnc: false, out var localPath) ||
            !IsSafeWorkspaceReadableFile(localPath, canonicalWorkspace))
        {
            return;
        }

        var oneBased = LspCoordinateConverter.ToOneBased(range ?? default);
        var relPath = Path.GetRelativePath(canonicalWorkspace, localPath).Replace('\\', '/');
        var preview = TryReadSingleLine(localPath, oneBased.Start.Line);

        results.Add(new LspLocationItemDto(
            Path: relPath,
            StartLine: oneBased.Start.Line,
            StartCharacter: oneBased.Start.Column,
            EndLine: oneBased.End.Line,
            EndCharacter: oneBased.End.Column,
            Preview: preview));
    }

    private List<LspLocationItemDto> ConvertRgMatchesToLocations(
        IReadOnlyList<RgMatch> matches,
        string canonicalWorkspace,
        string symbol)
    {
        var items = new List<LspLocationItemDto>();
        foreach (var m in matches)
        {
            if (m.IsContext || m.Line <= 0)
            {
                continue;
            }

            var fullPath = Path.Combine(canonicalWorkspace, m.File.Replace('/', Path.DirectorySeparatorChar));
            if (!IsSafeWorkspaceReadableFile(fullPath, canonicalWorkspace))
            {
                continue;
            }

            var idx = m.Text.IndexOf(symbol, StringComparison.Ordinal);
            var startCol = idx >= 0 ? idx + 1 : 1;
            var endCol = idx >= 0 ? startCol + symbol.Length : 1;

            items.Add(new LspLocationItemDto(
                Path: m.File,
                StartLine: m.Line,
                StartCharacter: startCol,
                EndLine: m.Line,
                EndCharacter: endCol,
                Preview: m.Text.Trim()));
        }

        return items;
    }

    private IReadOnlyList<LspSymbolItemDto> ParseDocumentSymbols(
        JsonElement raw,
        string canonicalWorkspace,
        string relativePath,
        string? query)
    {
        var results = new List<LspSymbolItemDto>();
        if (raw.ValueKind != JsonValueKind.Array)
        {
            return results;
        }

        foreach (var el in raw.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            if (el.TryGetProperty("location", out _))
            {
                var symInfo = el.Deserialize(LspJsonSerializerContext.Default.SymbolInformation);
                if (symInfo is not null)
                {
                    AddSymbolInformationIfValid(symInfo, canonicalWorkspace, query, results);
                }
            }
            else
            {
                var docSym = el.Deserialize(LspJsonSerializerContext.Default.DocumentSymbol);
                if (docSym is not null)
                {
                    FlattenDocumentSymbol(docSym, relativePath, containerName: null, query, results);
                }
            }
        }

        return results;
    }

    private IReadOnlyList<LspSymbolItemDto> ParseWorkspaceSymbols(
        JsonElement raw,
        string canonicalWorkspace,
        string? query)
    {
        var results = new List<LspSymbolItemDto>();
        if (raw.ValueKind != JsonValueKind.Array)
        {
            return results;
        }

        foreach (var el in raw.EnumerateArray())
        {
            var symInfo = el.Deserialize(LspJsonSerializerContext.Default.SymbolInformation);
            if (symInfo is not null)
            {
                AddSymbolInformationIfValid(symInfo, canonicalWorkspace, query, results);
            }
        }

        return results;
    }

    private void AddSymbolInformationIfValid(
        SymbolInformation symInfo,
        string canonicalWorkspace,
        string? query,
        List<LspSymbolItemDto> results)
    {
        if (query is not null && !symInfo.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (!LspUri.TryToLocalPath(symInfo.Location.Uri, allowUnc: false, out var localPath) ||
            !IsSafeWorkspaceReadableFile(localPath, canonicalWorkspace))
        {
            return;
        }

        var relPath = Path.GetRelativePath(canonicalWorkspace, localPath).Replace('\\', '/');
        var range = LspCoordinateConverter.ToOneBased(symInfo.Location.Range);
        results.Add(new LspSymbolItemDto(
            Name: symInfo.Name,
            Kind: MapSymbolKind(symInfo.Kind),
            Path: relPath,
            StartLine: range.Start.Line,
            StartCharacter: range.Start.Column,
            EndLine: range.End.Line,
            EndCharacter: range.End.Column,
            ContainerName: symInfo.ContainerName));
    }

    private static void FlattenDocumentSymbol(
        DocumentSymbol sym,
        string relativePath,
        string? containerName,
        string? query,
        List<LspSymbolItemDto> results)
    {
        if (query is null || sym.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
        {
            var range = LspCoordinateConverter.ToOneBased(sym.Range);
            results.Add(new LspSymbolItemDto(
                Name: sym.Name,
                Kind: MapSymbolKind(sym.Kind),
                Path: relativePath,
                StartLine: range.Start.Line,
                StartCharacter: range.Start.Column,
                EndLine: range.End.Line,
                EndCharacter: range.End.Column,
                ContainerName: containerName));
        }

        if (sym.Children is { Count: > 0 })
        {
            var nextContainer = string.IsNullOrEmpty(containerName) ? sym.Name : $"{containerName}.{sym.Name}";
            foreach (var child in sym.Children)
            {
                FlattenDocumentSymbol(child, relativePath, nextContainer, query, results);
            }
        }
    }

    private static LspRenamePreviewResult FormatPlannedWorkspaceEditPreview(
        WorkspaceEditPlan plan,
        string canonicalWorkspace,
        string oldName,
        string newName,
        bool bufferDirty)
    {
        var sb = new StringBuilder();
        var editCount = plan.TextEdits.Sum(t => t.Edits.Count) + plan.ResourceOperations.Count;
        var fileCount = plan.TextEdits
            .Select(t => t.CanonicalPath)
            .Concat(plan.ResourceOperations.Select(r => r.CanonicalSourcePath))
            .Distinct(PathKey.EqualityComparer)
            .Count();

        sb.AppendLine($"# Read-Only Rename Preview (lsp): `{oldName}` -> `{newName}`");
        sb.AppendLine($"Affected files: {fileCount}, planned edits: {editCount} (no files modified)");

        foreach (var fileEdit in plan.TextEdits)
        {
            var relPath = Path.GetRelativePath(canonicalWorkspace, fileEdit.CanonicalPath).Replace('\\', '/');
            foreach (var textEdit in fileEdit.Edits)
            {
                var oneBased = LspCoordinateConverter.ToOneBased(textEdit.Range);
                sb.AppendLine($"- {relPath}:L{oneBased.Start.Line}:{oneBased.Start.Column}-L{oneBased.End.Line}:{oneBased.End.Column} => `{textEdit.NewText}`");
            }
        }

        foreach (var op in plan.ResourceOperations)
        {
            var srcRel = Path.GetRelativePath(canonicalWorkspace, op.CanonicalSourcePath).Replace('\\', '/');
            var dstRel = op.CanonicalDestinationPath is null
                ? null
                : Path.GetRelativePath(canonicalWorkspace, op.CanonicalDestinationPath).Replace('\\', '/');
            sb.AppendLine(dstRel is null
                ? $"- [{op.Kind}] {srcRel}"
                : $"- [{op.Kind}] {srcRel} -> {dstRel}");
        }

        return new LspRenamePreviewResult(
            Allowed: true,
            OldName: oldName,
            NewName: newName,
            PreviewText: sb.ToString().TrimEnd(),
            Source: "lsp",
            BufferDirty: bufferDirty,
            AffectedFileCount: fileCount,
            EditCount: editCount);
    }

    private static (IReadOnlyList<LspCompletionItemDto> Items, bool IsIncomplete) ParseCompletions(JsonElement raw)
    {
        if (raw.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return ([], false);
        }

        var isIncomplete = false;
        IEnumerable<CompletionItem> sourceItems;

        if (raw.ValueKind == JsonValueKind.Array)
        {
            sourceItems = raw.Deserialize(LspJsonSerializerContext.Default.CompletionItemArray) ?? [];
        }
        else if (raw.ValueKind == JsonValueKind.Object)
        {
            var list = raw.Deserialize(LspJsonSerializerContext.Default.CompletionList);
            if (list is null)
            {
                return ([], false);
            }

            isIncomplete = list.IsIncomplete;
            sourceItems = list.Items;
        }
        else
        {
            return ([], false);
        }

        var mapped = new List<LspCompletionItemDto>();
        foreach (var item in sourceItems)
        {
            string? docs = null;
            if (item.Documentation.HasValue)
            {
                docs = item.Documentation.Value.ValueKind switch
                {
                    JsonValueKind.String => item.Documentation.Value.GetString(),
                    JsonValueKind.Object when item.Documentation.Value.TryGetProperty("value", out var valProp) &&
                                              valProp.ValueKind == JsonValueKind.String => valProp.GetString(),
                    _ => null
                };
            }

            mapped.Add(new LspCompletionItemDto(
                Label: item.Label,
                Kind: item.Kind ?? 1,
                Detail: item.Detail,
                InsertText: item.InsertText,
                Documentation: docs));
        }

        return (mapped, isIncomplete);
    }

    private static string ExtractIdentifierAtPosition(
        string canonicalFile,
        int line1Based,
        int character1Based,
        out string lineText)
    {
        lineText = string.Empty;
        if (!File.Exists(canonicalFile) || line1Based < 1 || character1Based < 1)
        {
            return string.Empty;
        }

        try
        {
            var lines = File.ReadLines(canonicalFile).Skip(line1Based - 1).Take(1).ToList();
            if (lines.Count == 0)
            {
                return string.Empty;
            }

            lineText = lines[0];
            if (string.IsNullOrEmpty(lineText))
            {
                return string.Empty;
            }

            var index = Math.Clamp(character1Based - 1, 0, lineText.Length - 1);
            if (!IsIdentifierChar(lineText[index]) && index > 0 && IsIdentifierChar(lineText[index - 1]))
            {
                index--;
            }

            if (!IsIdentifierChar(lineText[index]))
            {
                return string.Empty;
            }

            var start = index;
            while (start > 0 && IsIdentifierChar(lineText[start - 1]))
            {
                start--;
            }

            var end = index;
            while (end + 1 < lineText.Length && IsIdentifierChar(lineText[end + 1]))
            {
                end++;
            }

            return lineText[start..(end + 1)];
        }
        catch
        {
            return string.Empty;
        }
    }

    private static string? TryReadSingleLine(string canonicalFile, int line1Based)
    {
        if (line1Based < 1 || !File.Exists(canonicalFile))
        {
            return null;
        }

        try
        {
            var line = File.ReadLines(canonicalFile).Skip(line1Based - 1).FirstOrDefault();
            return line?.Trim();
        }
        catch
        {
            return null;
        }
    }

    private static bool IsIdentifierChar(char ch)
        => char.IsLetterOrDigit(ch) || ch == '_';

    private static bool IsValidIdentifier(string candidate)
        => !string.IsNullOrWhiteSpace(candidate) && ValidIdentifierRegex().IsMatch(candidate);

    private static string FormatOwner(DocumentOwner owner) => owner switch
    {
        DocumentOwner.Editor => "editor",
        DocumentOwner.Disk => "disk",
        _ => "none"
    };

    private static string MapSymbolKind(int kind) => kind switch
    {
        1 => "file",
        2 => "module",
        3 => "namespace",
        4 => "package",
        5 => "class",
        6 => "method",
        7 => "property",
        8 => "field",
        9 => "constructor",
        10 => "enum",
        11 => "interface",
        12 => "function",
        13 => "variable",
        14 => "constant",
        15 => "string",
        16 => "number",
        17 => "boolean",
        18 => "array",
        19 => "object",
        20 => "key",
        21 => "null",
        22 => "enumMember",
        23 => "struct",
        24 => "event",
        25 => "operator",
        26 => "typeParameter",
        _ => "symbol"
    };

    [GeneratedRegex(@"^[\p{L}_][\p{L}\p{N}_]*$", RegexOptions.Compiled)]
    private static partial Regex ValidIdentifierRegex();
}
