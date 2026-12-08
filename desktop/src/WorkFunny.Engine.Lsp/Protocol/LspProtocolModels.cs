using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace WorkFunny.Engine.Lsp.Protocol;

public static class LspErrorCodes
{
    public const int ParseError = -32700;
    public const int InvalidRequest = -32600;
    public const int MethodNotFound = -32601;
    public const int InvalidParams = -32602;
    public const int InternalError = -32603;
    public const int ServerNotInitialized = -32002;
    public const int UnknownErrorCode = -32001;
    public const int RequestFailed = -32803;
    public const int ServerCancelled = -32801;
    public const int ContentModified = -32802;
    public const int RequestCancelled = -32800;
}

/// <summary>
/// AOT-safe JSON-RPC 2.0 request/response identifier supporting integer or string IDs.
/// </summary>
[JsonConverter(typeof(JsonRpcIdConverter))]
public readonly struct JsonRpcId : IEquatable<JsonRpcId>
{
    private readonly long _numberValue;
    private readonly string? _stringValue;
    private readonly byte _kind; // 0 = unset, 1 = number, 2 = string

    public JsonRpcId(long value)
    {
        _numberValue = value;
        _stringValue = null;
        _kind = 1;
    }

    public JsonRpcId(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        _numberValue = 0;
        _stringValue = value;
        _kind = 2;
    }

    public bool IsSet => _kind != 0;
    public bool IsNumber => _kind == 1;
    public bool IsString => _kind == 2;

    public bool TryGetInt64(out long value)
    {
        if (_kind == 1)
        {
            value = _numberValue;
            return true;
        }

        value = 0;
        return false;
    }

    public bool TryGetString([NotNullWhen(true)] out string? value)
    {
        if (_kind == 2 && _stringValue is not null)
        {
            value = _stringValue;
            return true;
        }

        value = null;
        return false;
    }

    public bool Equals(JsonRpcId other)
    {
        if (_kind != other._kind)
        {
            return false;
        }

        return _kind switch
        {
            0 => true,
            1 => _numberValue == other._numberValue,
            2 => string.Equals(_stringValue, other._stringValue, StringComparison.Ordinal),
            _ => false
        };
    }

    public override bool Equals(object? obj) => obj is JsonRpcId other && Equals(other);

    public override int GetHashCode() => _kind switch
    {
        1 => HashCode.Combine(1, _numberValue),
        2 => HashCode.Combine(2, StringComparer.Ordinal.GetHashCode(_stringValue ?? string.Empty)),
        _ => 0
    };

    public override string ToString() => _kind switch
    {
        1 => _numberValue.ToString(CultureInfo.InvariantCulture),
        2 => _stringValue ?? string.Empty,
        _ => string.Empty
    };

    public static bool operator ==(JsonRpcId left, JsonRpcId right) => left.Equals(right);
    public static bool operator !=(JsonRpcId left, JsonRpcId right) => !left.Equals(right);

    public static implicit operator JsonRpcId(long value) => new(value);
    public static implicit operator JsonRpcId(int value) => new(value);
    public static implicit operator JsonRpcId(string value) => new(value);
}

public sealed class JsonRpcIdConverter : JsonConverter<JsonRpcId>
{
    public override JsonRpcId Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        return reader.TokenType switch
        {
            JsonTokenType.Number => new JsonRpcId(reader.GetInt64()),
            JsonTokenType.String => new JsonRpcId(reader.GetString() ?? string.Empty),
            _ => throw new JsonException($"Unexpected JSON token '{reader.TokenType}' for JSON-RPC id.")
        };
    }

    public override void Write(Utf8JsonWriter writer, JsonRpcId value, JsonSerializerOptions options)
    {
        if (value.TryGetInt64(out var number))
        {
            writer.WriteNumberValue(number);
        }
        else if (value.TryGetString(out var str))
        {
            writer.WriteStringValue(str);
        }
        else
        {
            writer.WriteNullValue();
        }
    }
}

public sealed record LspJsonRpcError
{
    public int Code { get; init; }
    public string Message { get; init; } = string.Empty;
    public JsonElement? Data { get; init; }
}

public sealed record JsonRpcMessage
{
    [JsonPropertyName("jsonrpc")]
    public string JsonRpc { get; init; } = "2.0";

    public JsonRpcId? Id { get; init; }
    public string? Method { get; init; }
    public JsonElement? Params { get; init; }
    public JsonElement? Result { get; init; }
    public LspJsonRpcError? Error { get; init; }

    [JsonIgnore]
    public bool IsRequest => Id.HasValue && !string.IsNullOrEmpty(Method);

    [JsonIgnore]
    public bool IsNotification => !Id.HasValue && !string.IsNullOrEmpty(Method);

    [JsonIgnore]
    public bool IsResponse => Id.HasValue && string.IsNullOrEmpty(Method);
}

public sealed record JsonRpcRequest
{
    [JsonPropertyName("jsonrpc")]
    public string JsonRpc { get; init; } = "2.0";

    public JsonRpcId Id { get; init; }
    public required string Method { get; init; }
    public JsonElement? Params { get; init; }
}

public sealed record JsonRpcNotification
{
    [JsonPropertyName("jsonrpc")]
    public string JsonRpc { get; init; } = "2.0";

    public required string Method { get; init; }
    public JsonElement? Params { get; init; }
}

public sealed record JsonRpcResponse
{
    [JsonPropertyName("jsonrpc")]
    public string JsonRpc { get; init; } = "2.0";

    public JsonRpcId Id { get; init; }
    public JsonElement? Result { get; init; }
    public LspJsonRpcError? Error { get; init; }
}

public sealed record CancelParams
{
    public JsonRpcId Id { get; init; }
}

public sealed record LspClientInfo
{
    public required string Name { get; init; }
    public string? Version { get; init; }
}

public sealed record LspServerInfo
{
    public required string Name { get; init; }
    public string? Version { get; init; }
}

public sealed record WorkspaceFolder
{
    public required string Uri { get; init; }
    public required string Name { get; init; }
}

public sealed record GeneralClientCapabilities
{
    public IReadOnlyList<string> PositionEncodings { get; init; } = ["utf-16"];
}

public sealed record TextDocumentSyncClientCapabilities
{
    public bool? DynamicRegistration { get; init; }
    public bool? WillSave { get; init; }
    public bool? WillSaveWaitUntil { get; init; }
    public bool? DidSave { get; init; }
}

public sealed record HoverClientCapabilities
{
    public bool? DynamicRegistration { get; init; }
    public IReadOnlyList<string>? ContentFormat { get; init; }
}

public sealed record CompletionItemClientCapabilities
{
    public bool? SnippetSupport { get; init; }
    public bool? CommitCharactersSupport { get; init; }
    public IReadOnlyList<string>? DocumentationFormat { get; init; }
    public bool? DeprecatedSupport { get; init; }
    public bool? PreselectSupport { get; init; }
}

public sealed record CompletionClientCapabilities
{
    public bool? DynamicRegistration { get; init; }
    public CompletionItemClientCapabilities? CompletionItem { get; init; }
}

public sealed record DefinitionClientCapabilities
{
    public bool? DynamicRegistration { get; init; }
    public bool? LinkSupport { get; init; }
}

public sealed record ReferencesClientCapabilities
{
    public bool? DynamicRegistration { get; init; }
}

public sealed record DocumentSymbolClientCapabilities
{
    public bool? DynamicRegistration { get; init; }
    public bool? HierarchicalDocumentSymbolSupport { get; init; }
}

public sealed record PublishDiagnosticsClientCapabilities
{
    public bool? RelatedInformation { get; init; }
    public bool? VersionSupport { get; init; }
    public bool? CodeDescriptionSupport { get; init; }
    public bool? DataSupport { get; init; }
}

public sealed record DiagnosticClientCapabilities
{
    public bool? DynamicRegistration { get; init; }
    public bool? RelatedDocumentSupport { get; init; }
}

public sealed record TextDocumentClientCapabilities
{
    public TextDocumentSyncClientCapabilities? Synchronization { get; init; }
    public CompletionClientCapabilities? Completion { get; init; }
    public HoverClientCapabilities? Hover { get; init; }
    public DefinitionClientCapabilities? Definition { get; init; }
    public ReferencesClientCapabilities? References { get; init; }
    public DocumentSymbolClientCapabilities? DocumentSymbol { get; init; }
    public PublishDiagnosticsClientCapabilities? PublishDiagnostics { get; init; }
    public DiagnosticClientCapabilities? Diagnostic { get; init; }
}

public sealed record WorkspaceEditClientCapabilities
{
    public bool? DocumentChanges { get; init; }
    public IReadOnlyList<string>? ResourceOperations { get; init; }
}

public sealed record DidChangeWatchedFilesClientCapabilities
{
    public bool? DynamicRegistration { get; init; }
}

public sealed record WorkspaceClientCapabilities
{
    public bool? ApplyEdit { get; init; }
    public WorkspaceEditClientCapabilities? WorkspaceEdit { get; init; }
    public bool? Configuration { get; init; }
    public bool? WorkspaceFolders { get; init; }
    public DidChangeWatchedFilesClientCapabilities? DidChangeWatchedFiles { get; init; }
}

public sealed record WindowClientCapabilities
{
    public bool? WorkDoneProgress { get; init; }
}

public sealed record ClientCapabilities
{
    public GeneralClientCapabilities General { get; init; } = new();
    public TextDocumentClientCapabilities? TextDocument { get; init; }
    public WorkspaceClientCapabilities? Workspace { get; init; }
    public WindowClientCapabilities? Window { get; init; }

    public static ClientCapabilities CreateDefault() => new()
    {
        General = new GeneralClientCapabilities { PositionEncodings = ["utf-16"] },
        TextDocument = new TextDocumentClientCapabilities
        {
            Synchronization = new TextDocumentSyncClientCapabilities
            {
                DynamicRegistration = false,
                DidSave = true
            },
            Hover = new HoverClientCapabilities
            {
                DynamicRegistration = false,
                ContentFormat = ["markdown", "plaintext"]
            },
            Completion = new CompletionClientCapabilities
            {
                DynamicRegistration = false,
                CompletionItem = new CompletionItemClientCapabilities
                {
                    SnippetSupport = false,
                    DocumentationFormat = ["markdown", "plaintext"],
                    DeprecatedSupport = true
                }
            },
            Definition = new DefinitionClientCapabilities
            {
                DynamicRegistration = false,
                LinkSupport = false
            },
            References = new ReferencesClientCapabilities
            {
                DynamicRegistration = false
            },
            DocumentSymbol = new DocumentSymbolClientCapabilities
            {
                DynamicRegistration = false,
                HierarchicalDocumentSymbolSupport = true
            },
            PublishDiagnostics = new PublishDiagnosticsClientCapabilities
            {
                RelatedInformation = true,
                VersionSupport = true,
                CodeDescriptionSupport = true,
                DataSupport = true
            },
            Diagnostic = new DiagnosticClientCapabilities
            {
                DynamicRegistration = false,
                RelatedDocumentSupport = false
            }
        },
        Workspace = new WorkspaceClientCapabilities
        {
            ApplyEdit = true,
            WorkspaceEdit = new WorkspaceEditClientCapabilities
            {
                DocumentChanges = true,
                ResourceOperations = ["create", "rename", "delete"]
            },
            Configuration = true,
            WorkspaceFolders = true,
            DidChangeWatchedFiles = new DidChangeWatchedFilesClientCapabilities
            {
                DynamicRegistration = false
            }
        },
        Window = new WindowClientCapabilities
        {
            WorkDoneProgress = true
        }
    };
}

public sealed record InitializeParams
{
    public int? ProcessId { get; init; }
    public LspClientInfo? ClientInfo { get; init; }
    public string? Locale { get; init; }
    public string? RootPath { get; init; }
    public string? RootUri { get; init; }
    public JsonElement? InitializationOptions { get; init; }
    public ClientCapabilities Capabilities { get; init; } = ClientCapabilities.CreateDefault();
    public IReadOnlyList<WorkspaceFolder>? WorkspaceFolders { get; init; }
}

public sealed record InitializedParams;

public sealed record TextDocumentSyncOptions
{
    public bool? OpenClose { get; init; }
    public int? Change { get; init; }
    public bool? Save { get; init; }
}

public sealed record CompletionOptions
{
    public IReadOnlyList<string>? TriggerCharacters { get; init; }
    public bool? ResolveProvider { get; init; }
}

public sealed record DiagnosticOptions
{
    public string? Identifier { get; init; }
    public bool InterFileDependencies { get; init; }
    public bool WorkspaceDiagnostics { get; init; }
}

public sealed record ServerCapabilities
{
    public string? PositionEncoding { get; init; }
    public JsonElement? TextDocumentSync { get; init; }
    public CompletionOptions? CompletionProvider { get; init; }
    public JsonElement? HoverProvider { get; init; }
    public JsonElement? DefinitionProvider { get; init; }
    public JsonElement? ReferencesProvider { get; init; }
    public JsonElement? DocumentSymbolProvider { get; init; }
    public JsonElement? WorkspaceSymbolProvider { get; init; }
    public JsonElement? RenameProvider { get; init; }
    public JsonElement? DiagnosticProvider { get; init; }

    public bool SupportsPullDiagnostics => IsCapabilityEnabled(DiagnosticProvider);
    public bool SupportsHover => IsCapabilityEnabled(HoverProvider);
    public bool SupportsDefinition => IsCapabilityEnabled(DefinitionProvider);
    public bool SupportsReferences => IsCapabilityEnabled(ReferencesProvider);
    public bool SupportsDocumentSymbol => IsCapabilityEnabled(DocumentSymbolProvider);
    public bool SupportsRename => IsCapabilityEnabled(RenameProvider);

    private static bool IsCapabilityEnabled(JsonElement? capability)
    {
        if (!capability.HasValue)
        {
            return false;
        }

        return capability.Value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.Object => true,
            _ => false
        };
    }
}

public sealed record InitializeResult
{
    public ServerCapabilities Capabilities { get; init; } = new();
    public LspServerInfo? ServerInfo { get; init; }
}

public readonly record struct Position(int Line, int Character);

public readonly record struct Range(Position Start, Position End);

public sealed record Location
{
    public required string Uri { get; init; }
    public Range Range { get; init; }
}

public sealed record TextDocumentIdentifier
{
    public required string Uri { get; init; }
}

public sealed record VersionedTextDocumentIdentifier
{
    public required string Uri { get; init; }
    public int Version { get; init; }
}

public sealed record OptionalVersionedTextDocumentIdentifier
{
    public required string Uri { get; init; }
    public int? Version { get; init; }
}

public sealed record TextDocumentItem
{
    public required string Uri { get; init; }
    public required string LanguageId { get; init; }
    public int Version { get; init; }
    public required string Text { get; init; }
}

public sealed record TextDocumentContentChangeEvent
{
    public Range? Range { get; init; }
    public int? RangeLength { get; init; }
    public required string Text { get; init; }
}

public sealed record DidOpenTextDocumentParams
{
    public required TextDocumentItem TextDocument { get; init; }
}

public sealed record DidChangeTextDocumentParams
{
    public required VersionedTextDocumentIdentifier TextDocument { get; init; }
    public required IReadOnlyList<TextDocumentContentChangeEvent> ContentChanges { get; init; }
}

public sealed record DidSaveTextDocumentParams
{
    public required TextDocumentIdentifier TextDocument { get; init; }
    public string? Text { get; init; }
}

public sealed record DidCloseTextDocumentParams
{
    public required TextDocumentIdentifier TextDocument { get; init; }
}

public enum FileChangeType
{
    Created = 1,
    Changed = 2,
    Deleted = 3
}

public sealed record FileEvent
{
    public required string Uri { get; init; }
    public int Type { get; init; }
}

public sealed record DidChangeWatchedFilesParams
{
    public required IReadOnlyList<FileEvent> Changes { get; init; }
}

public sealed record TextDocumentPositionParams
{
    public required TextDocumentIdentifier TextDocument { get; init; }
    public Position Position { get; init; }
}

public sealed record ReferenceContext
{
    public bool IncludeDeclaration { get; init; }
}

public sealed record ReferenceParams
{
    public required TextDocumentIdentifier TextDocument { get; init; }
    public Position Position { get; init; }
    public ReferenceContext Context { get; init; } = new() { IncludeDeclaration = true };
}

public sealed record DocumentSymbolParams
{
    public required TextDocumentIdentifier TextDocument { get; init; }
}

public sealed record WorkspaceSymbolParams
{
    public required string Query { get; init; }
}

public sealed record CompletionContext
{
    public int TriggerKind { get; init; } = 1;
    public string? TriggerCharacter { get; init; }
}

public sealed record CompletionParams
{
    public required TextDocumentIdentifier TextDocument { get; init; }
    public Position Position { get; init; }
    public CompletionContext? Context { get; init; }
}

public sealed record RenameParams
{
    public required TextDocumentIdentifier TextDocument { get; init; }
    public Position Position { get; init; }
    public required string NewName { get; init; }
}

public enum DiagnosticSeverity
{
    Error = 1,
    Warning = 2,
    Information = 3,
    Hint = 4
}

public sealed record CodeDescription
{
    public required string Href { get; init; }
}

public sealed record DiagnosticRelatedInformation
{
    public required Location Location { get; init; }
    public required string Message { get; init; }
}

public sealed record Diagnostic
{
    public Range Range { get; init; }
    public DiagnosticSeverity? Severity { get; init; }
    public JsonElement? Code { get; init; }
    public CodeDescription? CodeDescription { get; init; }
    public string? Source { get; init; }
    public required string Message { get; init; }
    public IReadOnlyList<int>? Tags { get; init; }
    public IReadOnlyList<DiagnosticRelatedInformation>? RelatedInformation { get; init; }
    public JsonElement? Data { get; init; }
}

public sealed record PublishDiagnosticsParams
{
    public required string Uri { get; init; }
    public int? Version { get; init; }
    public IReadOnlyList<Diagnostic> Diagnostics { get; init; } = [];
}

public sealed record DocumentDiagnosticParams
{
    public required TextDocumentIdentifier TextDocument { get; init; }
    public string? Identifier { get; init; }
    public string? PreviousResultId { get; init; }
}

public sealed record DocumentDiagnosticReport
{
    public required string Kind { get; init; } // "full" or "unchanged"
    public string? ResultId { get; init; }
    public IReadOnlyList<Diagnostic>? Items { get; init; }
    public IReadOnlyDictionary<string, DocumentDiagnosticReport>? RelatedDocuments { get; init; }
}

public sealed record DocumentSymbol
{
    public required string Name { get; init; }
    public string? Detail { get; init; }
    public int Kind { get; init; }
    public IReadOnlyList<int>? Tags { get; init; }
    public bool? Deprecated { get; init; }
    public Range Range { get; init; }
    public Range SelectionRange { get; init; }
    public IReadOnlyList<DocumentSymbol>? Children { get; init; }
}

public sealed record SymbolInformation
{
    public required string Name { get; init; }
    public int Kind { get; init; }
    public IReadOnlyList<int>? Tags { get; init; }
    public bool? Deprecated { get; init; }
    public required Location Location { get; init; }
    public string? ContainerName { get; init; }
}

public sealed record MarkupContent
{
    public required string Kind { get; init; } // "plaintext" | "markdown"
    public required string Value { get; init; }
}

public sealed record Hover
{
    public JsonElement Contents { get; init; }
    public Range? Range { get; init; }

    public string GetDisplayText()
    {
        return ExtractMarkupText(Contents);
    }

    private static string ExtractMarkupText(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                return element.GetString() ?? string.Empty;
            case JsonValueKind.Object:
                if (element.TryGetProperty("value", out var valueProp) && valueProp.ValueKind == JsonValueKind.String)
                {
                    return valueProp.GetString() ?? string.Empty;
                }
                return string.Empty;
            case JsonValueKind.Array:
                var parts = new List<string>();
                foreach (var item in element.EnumerateArray())
                {
                    var text = ExtractMarkupText(item);
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        parts.Add(text);
                    }
                }
                return string.Join("\n\n", parts);
            default:
                return string.Empty;
        }
    }
}

public sealed record TextEdit
{
    public Range Range { get; init; }
    public required string NewText { get; init; }
}

public sealed record CompletionItem
{
    public required string Label { get; init; }
    public int? Kind { get; init; }
    public string? Detail { get; init; }
    public JsonElement? Documentation { get; init; }
    public bool? Deprecated { get; init; }
    public string? SortText { get; init; }
    public string? FilterText { get; init; }
    public string? InsertText { get; init; }
    public int? InsertTextFormat { get; init; }
    public TextEdit? TextEdit { get; init; }
    public IReadOnlyList<TextEdit>? AdditionalTextEdits { get; init; }
}

public sealed record CompletionList
{
    public bool IsIncomplete { get; init; }
    public IReadOnlyList<CompletionItem> Items { get; init; } = [];
}

public sealed record TextDocumentEdit
{
    public required OptionalVersionedTextDocumentIdentifier TextDocument { get; init; }
    public required IReadOnlyList<TextEdit> Edits { get; init; }
}

public sealed record CreateFileOptions
{
    public bool? Overwrite { get; init; }
    public bool? IgnoreIfExists { get; init; }
}

public sealed record CreateFile
{
    public string Kind { get; init; } = "create";
    public required string Uri { get; init; }
    public CreateFileOptions? Options { get; init; }
}

public sealed record RenameFileOptions
{
    public bool? Overwrite { get; init; }
    public bool? IgnoreIfExists { get; init; }
}

public sealed record RenameFile
{
    public string Kind { get; init; } = "rename";
    public required string OldUri { get; init; }
    public required string NewUri { get; init; }
    public RenameFileOptions? Options { get; init; }
}

public sealed record DeleteFileOptions
{
    public bool? Recursive { get; init; }
    public bool? IgnoreIfNotExists { get; init; }
}

public sealed record DeleteFile
{
    public string Kind { get; init; } = "delete";
    public required string Uri { get; init; }
    public DeleteFileOptions? Options { get; init; }
}

[JsonConverter(typeof(DocumentChangeConverter))]
public sealed record DocumentChange
{
    public TextDocumentEdit? TextDocumentEdit { get; init; }
    public CreateFile? CreateFile { get; init; }
    public RenameFile? RenameFile { get; init; }
    public DeleteFile? DeleteFile { get; init; }

    public static DocumentChange FromTextDocumentEdit(TextDocumentEdit edit) => new() { TextDocumentEdit = edit };
    public static DocumentChange FromCreateFile(CreateFile op) => new() { CreateFile = op };
    public static DocumentChange FromRenameFile(RenameFile op) => new() { RenameFile = op };
    public static DocumentChange FromDeleteFile(DeleteFile op) => new() { DeleteFile = op };
}

public sealed class DocumentChangeConverter : JsonConverter<DocumentChange>
{
    public override DocumentChange? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            return null;
        }

        using var doc = JsonDocument.ParseValue(ref reader);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("WorkspaceEdit.documentChanges entry must be a JSON object.");
        }

        if (root.TryGetProperty("kind", out var kindProp) && kindProp.ValueKind == JsonValueKind.String)
        {
            var kind = kindProp.GetString();
            return kind switch
            {
                "create" => new DocumentChange
                {
                    CreateFile = root.Deserialize(LspJsonSerializerContext.Default.CreateFile)
                },
                "rename" => new DocumentChange
                {
                    RenameFile = root.Deserialize(LspJsonSerializerContext.Default.RenameFile)
                },
                "delete" => new DocumentChange
                {
                    DeleteFile = root.Deserialize(LspJsonSerializerContext.Default.DeleteFile)
                },
                _ => throw new JsonException($"Unsupported WorkspaceEdit resource operation kind '{kind}'.")
            };
        }

        return new DocumentChange
        {
            TextDocumentEdit = root.Deserialize(LspJsonSerializerContext.Default.TextDocumentEdit)
        };
    }

    public override void Write(Utf8JsonWriter writer, DocumentChange value, JsonSerializerOptions options)
    {
        if (value.TextDocumentEdit is not null)
        {
            JsonSerializer.Serialize(writer, value.TextDocumentEdit, LspJsonSerializerContext.Default.TextDocumentEdit);
        }
        else if (value.CreateFile is not null)
        {
            JsonSerializer.Serialize(writer, value.CreateFile, LspJsonSerializerContext.Default.CreateFile);
        }
        else if (value.RenameFile is not null)
        {
            JsonSerializer.Serialize(writer, value.RenameFile, LspJsonSerializerContext.Default.RenameFile);
        }
        else if (value.DeleteFile is not null)
        {
            JsonSerializer.Serialize(writer, value.DeleteFile, LspJsonSerializerContext.Default.DeleteFile);
        }
        else
        {
            writer.WriteNullValue();
        }
    }
}

public sealed record WorkspaceEdit
{
    public IReadOnlyDictionary<string, IReadOnlyList<TextEdit>>? Changes { get; init; }
    public IReadOnlyList<DocumentChange>? DocumentChanges { get; init; }
}

public sealed record ConfigurationItem
{
    public string? ScopeUri { get; init; }
    public string? Section { get; init; }
}

public sealed record ConfigurationParams
{
    public IReadOnlyList<ConfigurationItem> Items { get; init; } = [];
}

public sealed record WorkDoneProgressCreateParams
{
    public JsonRpcId Token { get; init; }
}

public sealed record Registration
{
    public required string Id { get; init; }
    public required string Method { get; init; }
    public JsonElement? RegisterOptions { get; init; }
}

public sealed record RegistrationParams
{
    public IReadOnlyList<Registration> Registrations { get; init; } = [];
}

public sealed record Unregistration
{
    public required string Id { get; init; }
    public required string Method { get; init; }
}

public sealed record UnregistrationParams
{
    public IReadOnlyList<Unregistration> Unregisterations { get; init; } = [];
}

public sealed record MessageActionItem
{
    public required string Title { get; init; }
}

public sealed record ShowMessageRequestParams
{
    public int Type { get; init; }
    public required string Message { get; init; }
    public IReadOnlyList<MessageActionItem>? Actions { get; init; }
}

public sealed record ShowMessageParams
{
    public int Type { get; init; }
    public required string Message { get; init; }
}

public sealed record LogMessageParams
{
    public int Type { get; init; }
    public required string Message { get; init; }
}

public sealed record ProgressParams
{
    public JsonRpcId Token { get; init; }
    public JsonElement Value { get; init; }
}
