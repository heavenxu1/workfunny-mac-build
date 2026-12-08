using System.Text;
using System.Text.Json;
using WorkFunny.Engine.Lsp.Protocol;
using LspRange = WorkFunny.Engine.Lsp.Protocol.Range;

namespace WorkFunny.Engine.Lsp.Tests;

public sealed class LspFramingAndProtocolTests
{
    [Fact]
    public async Task ReadFrameAsync_ParsesMultiByteUtf8AcrossFragmentedReads_WithLeadingBlankLinesAndExtraHeaders()
    {
        var bodyJson = """{"jsonrpc":"2.0","id":1,"method":"textDocument/hover","params":{"text":"中文🚀测试"}}""";
        var bodyBytes = Encoding.UTF8.GetBytes(bodyJson);
        var headerBytes = Encoding.ASCII.GetBytes(
            $"\r\n\nContent-Type: application/vscode-jsonrpc; charset=utf-8\r\ncontent-length: {bodyBytes.Length}\r\n\r\n");

        var combined = new byte[headerBytes.Length + bodyBytes.Length];
        Buffer.BlockCopy(headerBytes, 0, combined, 0, headerBytes.Length);
        Buffer.BlockCopy(bodyBytes, 0, combined, headerBytes.Length, bodyBytes.Length);

        // Force tiny 1-3 byte fragmented reads across UTF-8 multi-byte boundaries.
        await using var stream = new FragmentedReadStream(combined, maxChunkBytes: 2);

        var frame = await LspMessageFraming.ReadFrameAsync(stream);
        Assert.NotNull(frame);
        Assert.Equal(bodyJson, Encoding.UTF8.GetString(frame!));

        // Subsequent EOF returns null cleanly.
        var eofFrame = await LspMessageFraming.ReadFrameAsync(stream);
        Assert.Null(eofFrame);
    }

    [Fact]
    public async Task WriteAndReadFrameAsync_RoundTripsMultipleFramesBackToBack()
    {
        await using var ms = new MemoryStream();
        var msg1 = Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","id":1,"result":{"ok":true}}""");
        var msg2 = Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","method":"initialized","params":{}}""");

        await LspMessageFraming.WriteFrameAsync(ms, msg1);
        await LspMessageFraming.WriteFrameAsync(ms, msg2);
        ms.Position = 0;

        var read1 = await LspMessageFraming.ReadFrameAsync(ms);
        var read2 = await LspMessageFraming.ReadFrameAsync(ms);
        var read3 = await LspMessageFraming.ReadFrameAsync(ms);

        Assert.Equal(msg1, read1);
        Assert.Equal(msg2, read2);
        Assert.Null(read3);
    }

    [Fact]
    public async Task ReadFrameAsync_RejectsHeaderOverflowAbove8KB_WithSessionRebuildRequired()
    {
        var oversizedHeader = "X-Garbage: " + new string('a', LspMessageFraming.DefaultMaxHeaderLength + 64) + "\r\nContent-Length: 2\r\n\r\n{}";
        await using var ms = new MemoryStream(Encoding.ASCII.GetBytes(oversizedHeader));

        var ex = await Assert.ThrowsAsync<LspFramingException>(() => LspMessageFraming.ReadFrameAsync(ms).AsTask());
        Assert.True(ex.SessionRebuildRequired);
    }

    [Fact]
    public async Task ReadFrameAsync_RejectsBodyOverflowAbove16MB_WithSessionRebuildRequired()
    {
        var over16Mb = LspMessageFraming.DefaultMaxBodyBytes + 1;
        var header = Encoding.ASCII.GetBytes($"Content-Length: {over16Mb}\r\n\r\n");
        await using var ms = new MemoryStream(header);

        var ex = await Assert.ThrowsAsync<LspFramingException>(() => LspMessageFraming.ReadFrameAsync(ms).AsTask());
        Assert.True(ex.SessionRebuildRequired);
    }

    [Theory]
    [InlineData("BadHeaderWithoutColon\r\nContent-Length: 2\r\n\r\n{}")]
    [InlineData("Content-Type: application/json\r\n\r\n{}")]
    [InlineData("Content-Length: abc\r\n\r\n{}")]
    [InlineData("Content-Length: 2\r\nContent-Length: 4\r\n\r\n{}")]
    [InlineData("Content-Length: 10\r\n\r\n{}")]
    public async Task ReadFrameAsync_RejectsCorruptedOrTruncatedFrames_WithSessionRebuildRequired(string rawPayload)
    {
        await using var ms = new MemoryStream(Encoding.ASCII.GetBytes(rawPayload));

        var ex = await Assert.ThrowsAsync<LspFramingException>(() => LspMessageFraming.ReadFrameAsync(ms).AsTask());
        Assert.True(ex.SessionRebuildRequired);
    }

    [Fact]
    public void CoordinateConverter_ConvertsZeroAndOneBasedAndHandlesUtf16Surrogates()
    {
        var zero = new Position(0, 4);
        var one = LspCoordinateConverter.ToOneBased(zero);
        Assert.Equal(new OneBasedPosition(1, 5), one);
        Assert.Equal(zero, LspCoordinateConverter.ToZeroBased(one));

        var zeroRange = new LspRange(new Position(2, 0), new Position(2, 7));
        var oneRange = LspCoordinateConverter.ToOneBased(zeroRange);
        Assert.Equal(new OneBasedRange(new OneBasedPosition(3, 1), new OneBasedPosition(3, 8)), oneRange);
        Assert.Equal(zeroRange, LspCoordinateConverter.ToZeroBased(oneRange));

        // "a🚀b": 'a' (1 utf-16 unit), '🚀' (2 utf-16 units), 'b' (1 utf-16 unit)
        const string line = "a🚀b";
        Assert.Equal(3, LspCoordinateConverter.ScalarOffsetToUtf16Column(line, 2));
        Assert.Equal(2, LspCoordinateConverter.Utf16ColumnToScalarOffset(line, 3));
        // Clamping inside surrogate pair at index 2 backs off to index 1.
        Assert.Equal(new Position(0, 1), LspCoordinateConverter.ClampToLineUtf16(new Position(0, 2), line));

        // Negative counter-examples
        Assert.Throws<ArgumentOutOfRangeException>(() => LspCoordinateConverter.ToOneBased(new Position(-1, 0)));
        Assert.Throws<ArgumentOutOfRangeException>(() => LspCoordinateConverter.ToOneBased(new Position(0, -1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => LspCoordinateConverter.ToZeroBased(0, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => LspCoordinateConverter.ToZeroBased(1, 0));
    }

    [Fact]
    public void SourceGeneratedJsonContext_RoundTripsInitializeParamsAndWorkspaceEditWithoutReflection()
    {
        var init = new InitializeParams
        {
            ProcessId = 1234,
            RootUri = "file:///C:/repo",
            Capabilities = ClientCapabilities.CreateDefault(),
            WorkspaceFolders = [new WorkspaceFolder { Uri = "file:///C:/repo", Name = "repo" }]
        };

        var initBytes = JsonSerializer.SerializeToUtf8Bytes(init, LspJsonSerializerContext.Default.InitializeParams);
        var roundTrippedInit = JsonSerializer.Deserialize(initBytes, LspJsonSerializerContext.Default.InitializeParams);

        Assert.NotNull(roundTrippedInit);
        Assert.Equal(["utf-16"], roundTrippedInit!.Capabilities.General.PositionEncodings);
        Assert.Equal("repo", roundTrippedInit.WorkspaceFolders![0].Name);

        var edit = new WorkspaceEdit
        {
            Changes = new Dictionary<string, IReadOnlyList<TextEdit>>
            {
                ["file:///C:/repo/a.cs"] = [new TextEdit { Range = new LspRange(new Position(0, 0), new Position(0, 1)), NewText = "B" }]
            },
            DocumentChanges =
            [
                DocumentChange.FromTextDocumentEdit(new TextDocumentEdit
                {
                    TextDocument = new OptionalVersionedTextDocumentIdentifier { Uri = "file:///C:/repo/a.cs", Version = 3 },
                    Edits = [new TextEdit { Range = new LspRange(new Position(1, 0), new Position(1, 0)), NewText = "// hi\n" }]
                }),
                DocumentChange.FromCreateFile(new CreateFile { Uri = "file:///C:/repo/new.cs" }),
                DocumentChange.FromRenameFile(new RenameFile { OldUri = "file:///C:/repo/old.cs", NewUri = "file:///C:/repo/renamed.cs" }),
                DocumentChange.FromDeleteFile(new DeleteFile { Uri = "file:///C:/repo/del.cs" })
            ]
        };

        var editBytes = JsonSerializer.SerializeToUtf8Bytes(edit, LspJsonSerializerContext.Default.WorkspaceEdit);
        var roundTrippedEdit = JsonSerializer.Deserialize(editBytes, LspJsonSerializerContext.Default.WorkspaceEdit);

        Assert.NotNull(roundTrippedEdit);
        Assert.Single(roundTrippedEdit!.Changes!);
        Assert.Equal(4, roundTrippedEdit.DocumentChanges!.Count);
        Assert.NotNull(roundTrippedEdit.DocumentChanges[0].TextDocumentEdit);
        Assert.NotNull(roundTrippedEdit.DocumentChanges[1].CreateFile);
        Assert.NotNull(roundTrippedEdit.DocumentChanges[2].RenameFile);
        Assert.NotNull(roundTrippedEdit.DocumentChanges[3].DeleteFile);
    }

    private sealed class FragmentedReadStream(byte[] data, int maxChunkBytes) : Stream
    {
        private int _pos;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => data.Length;
        public override long Position { get => _pos; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).GetAwaiter().GetResult();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_pos >= data.Length)
            {
                return ValueTask.FromResult(0);
            }

            var toCopy = Math.Min(Math.Min(buffer.Length, maxChunkBytes), data.Length - _pos);
            data.AsSpan(_pos, toCopy).CopyTo(buffer.Span);
            _pos += toCopy;
            return ValueTask.FromResult(toCopy);
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
