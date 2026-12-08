using System.Buffers;
using System.Globalization;
using System.Text;

namespace WorkFunny.Engine.Lsp;

public sealed class LspFramingException : Exception
{
    public LspFramingException(string message, bool sessionRebuildRequired = true, Exception? innerException = null)
        : base(message, innerException)
    {
        SessionRebuildRequired = sessionRebuildRequired;
    }

    public bool SessionRebuildRequired { get; }
}

/// <summary>
/// Byte-level UTF-8 LSP <c>Content-Length</c> frame reader and writer over raw <see cref="Stream"/>s.
/// Never buffers across the header/body boundary with <see cref="StreamReader"/>.
/// </summary>
public static class LspMessageFraming
{
    public const int DefaultMaxHeaderLength = 8192;
    public const int DefaultMaxBodyBytes = 16 * 1024 * 1024;

    public static async ValueTask<byte[]?> ReadFrameAsync(
        Stream stream,
        CancellationToken ct = default,
        int maxHeaderLength = DefaultMaxHeaderLength,
        int maxBodyBytes = DefaultMaxBodyBytes)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(maxHeaderLength, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(maxBodyBytes, 0);

        var singleByte = new byte[1];
        var lineBuffer = new List<byte>(128);
        var totalHeaderBytes = 0;
        var sawAnyHeaderField = false;
        long? contentLength = null;

        while (true)
        {
            lineBuffer.Clear();
            var eof = false;

            while (true)
            {
                var read = await stream.ReadAsync(singleByte.AsMemory(0, 1), ct).ConfigureAwait(false);
                if (read == 0)
                {
                    eof = true;
                    break;
                }

                totalHeaderBytes++;
                if (totalHeaderBytes > maxHeaderLength)
                {
                    throw new LspFramingException(
                        $"LSP frame header exceeded maximum allowed length of {maxHeaderLength} bytes.",
                        sessionRebuildRequired: true);
                }

                var b = singleByte[0];
                if (b == (byte)'\n')
                {
                    break;
                }

                lineBuffer.Add(b);
            }

            if (eof && lineBuffer.Count == 0 && !sawAnyHeaderField)
            {
                return null;
            }

            if (eof)
            {
                throw new LspFramingException(
                    "Unexpected end of stream while reading LSP frame header.",
                    sessionRebuildRequired: true);
            }

            // Strip optional trailing '\r' in CRLF line endings.
            if (lineBuffer.Count > 0 && lineBuffer[^1] == (byte)'\r')
            {
                lineBuffer.RemoveAt(lineBuffer.Count - 1);
            }

            if (lineBuffer.Count == 0)
            {
                if (!sawAnyHeaderField)
                {
                    // Tolerate leading blank lines before headers.
                    continue;
                }

                break;
            }

            sawAnyHeaderField = true;
            var headerLine = Encoding.ASCII.GetString(lineBuffer.ToArray());
            var colonIndex = headerLine.IndexOf(':');
            if (colonIndex <= 0)
            {
                throw new LspFramingException(
                    $"Corrupted LSP header line: '{headerLine}'.",
                    sessionRebuildRequired: true);
            }

            var headerName = headerLine[..colonIndex].Trim();
            var headerValue = headerLine[(colonIndex + 1)..].Trim();

            if (string.Equals(headerName, "Content-Length", StringComparison.OrdinalIgnoreCase))
            {
                if (!long.TryParse(headerValue, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedLength))
                {
                    throw new LspFramingException(
                        $"Invalid LSP Content-Length header value '{headerValue}'.",
                        sessionRebuildRequired: true);
                }

                if (parsedLength > maxBodyBytes)
                {
                    throw new LspFramingException(
                        $"LSP frame body length {parsedLength} bytes exceeds maximum {maxBodyBytes} bytes.",
                        sessionRebuildRequired: true);
                }

                if (contentLength.HasValue && contentLength.Value != parsedLength)
                {
                    throw new LspFramingException(
                        $"Conflicting duplicate Content-Length headers ({contentLength.Value} vs {parsedLength}).",
                        sessionRebuildRequired: true);
                }

                contentLength = parsedLength;
            }
            // Extra headers such as Content-Type are ignored per LSP specification.
        }

        if (!contentLength.HasValue)
        {
            throw new LspFramingException(
                "Missing Content-Length header in LSP frame.",
                sessionRebuildRequired: true);
        }

        var bodyLength = (int)contentLength.Value;
        var body = new byte[bodyLength];
        var offset = 0;

        while (offset < bodyLength)
        {
            var read = await stream.ReadAsync(body.AsMemory(offset, bodyLength - offset), ct).ConfigureAwait(false);
            if (read == 0)
            {
                throw new LspFramingException(
                    $"Unexpected end of stream after reading {offset} of {bodyLength} LSP frame body bytes.",
                    sessionRebuildRequired: true);
            }

            offset += read;
        }

        return body;
    }

    public static async ValueTask WriteFrameAsync(
        Stream stream,
        ReadOnlyMemory<byte> payload,
        CancellationToken ct = default,
        int maxBodyBytes = DefaultMaxBodyBytes)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(maxBodyBytes, 0);

        if (payload.Length > maxBodyBytes)
        {
            throw new LspFramingException(
                $"Outbound LSP payload ({payload.Length} bytes) exceeds maximum {maxBodyBytes} bytes.",
                sessionRebuildRequired: true);
        }

        var headerText = string.Create(CultureInfo.InvariantCulture, $"Content-Length: {payload.Length}\r\n\r\n");
        var headerByteCount = Encoding.ASCII.GetByteCount(headerText);
        var totalBytes = headerByteCount + payload.Length;

        if (totalBytes <= 1024 * 1024)
        {
            var rented = ArrayPool<byte>.Shared.Rent(totalBytes);
            try
            {
                var writtenHeader = Encoding.ASCII.GetBytes(headerText, rented.AsSpan(0, headerByteCount));
                payload.Span.CopyTo(rented.AsSpan(writtenHeader, payload.Length));
                await stream.WriteAsync(rented.AsMemory(0, writtenHeader + payload.Length), ct).ConfigureAwait(false);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
        else
        {
            var headerBytes = Encoding.ASCII.GetBytes(headerText);
            await stream.WriteAsync(headerBytes, ct).ConfigureAwait(false);
            await stream.WriteAsync(payload, ct).ConfigureAwait(false);
        }

        await stream.FlushAsync(ct).ConfigureAwait(false);
    }
}
