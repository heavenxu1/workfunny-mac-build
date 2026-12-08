using System.Text;
using System.Text.RegularExpressions;
using WorkFunny.Engine.Context;
using WorkFunny.Engine.Extensions;

namespace WorkFunny.Engine.Memory;

public sealed record KnowledgeChunk(
    int ChunkIndex,
    string? Heading,
    string Content,
    string ContentHash,
    string SearchTokens);

/// <summary>
/// Structure-aware sliding chunker for Markdown headings and Office sections/paragraphs.
/// Produces 400-600 character chunks with ~80-character overlap, SHA-256 content hashes,
/// and mixed CJK bigram + English tokens.
/// </summary>
public sealed partial class KnowledgeChunker
{
    public const int DefaultMinChunkChars = 400;
    public const int DefaultTargetChunkChars = 500;
    public const int DefaultMaxChunkChars = 600;
    public const int DefaultOverlapChars = 80;

    private readonly int _minChunkChars;
    private readonly int _targetChunkChars;
    private readonly int _maxChunkChars;
    private readonly int _overlapChars;

    public KnowledgeChunker(
        int minChunkChars = DefaultMinChunkChars,
        int targetChunkChars = DefaultTargetChunkChars,
        int maxChunkChars = DefaultMaxChunkChars,
        int overlapChars = DefaultOverlapChars)
    {
        if (minChunkChars < 50)
        {
            throw new ArgumentOutOfRangeException(nameof(minChunkChars), minChunkChars, "minChunkChars must be at least 50.");
        }

        if (maxChunkChars < minChunkChars)
        {
            throw new ArgumentOutOfRangeException(nameof(maxChunkChars), maxChunkChars, "maxChunkChars must be >= minChunkChars.");
        }

        if (targetChunkChars < minChunkChars || targetChunkChars > maxChunkChars)
        {
            targetChunkChars = (minChunkChars + maxChunkChars) / 2;
        }

        if (overlapChars < 0 || overlapChars >= minChunkChars || overlapChars > maxChunkChars - 4)
        {
            throw new ArgumentOutOfRangeException(
                nameof(overlapChars),
                overlapChars,
                $"overlapChars must be >= 0, < minChunkChars ({minChunkChars}), and <= maxChunkChars - 4 ({maxChunkChars - 4}).");
        }

        _minChunkChars = minChunkChars;
        _targetChunkChars = targetChunkChars;
        _maxChunkChars = maxChunkChars;
        _overlapChars = overlapChars;
    }

    public static string ComputeDocumentHash(string content)
        => CanonicalJsonSerializer.ComputeSha256HexFromText(content ?? string.Empty);

    public IReadOnlyList<KnowledgeChunk> ChunkDocument(string content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return [];
        }

        var normalized = content.Replace("\r\n", "\n", StringComparison.Ordinal)
                                .Replace('\r', '\n')
                                .Trim();
        if (normalized.Length == 0)
        {
            return [];
        }

        if (normalized.Length <= _maxChunkChars)
        {
            var singleHeading = ExtractFirstHeading(normalized);
            return [BuildChunk(0, singleHeading, normalized)];
        }

        var blocks = ParseBlocks(normalized);
        var chunks = new List<KnowledgeChunk>();
        var currentText = new StringBuilder();
        string? currentHeading = null;
        string? overlapSeed = null;

        void FlushCurrent(bool carryOverlap)
        {
            var text = currentText.ToString().Trim();
            currentText.Clear();
            if (text.Length == 0)
            {
                overlapSeed = null;
                return;
            }

            chunks.Add(BuildChunk(chunks.Count, currentHeading, text));
            overlapSeed = carryOverlap ? ExtractOverlapTail(text, _overlapChars) : null;
        }

        void EnsureOverlapApplied(string? blockHeading)
        {
            if (currentText.Length == 0)
            {
                currentHeading = blockHeading ?? currentHeading;
                if (!string.IsNullOrEmpty(overlapSeed))
                {
                    currentText.Append(overlapSeed);
                    overlapSeed = null;
                }
            }
        }

        foreach (var block in blocks)
        {
            if (block.IsHeading && currentText.Length >= _minChunkChars)
            {
                FlushCurrent(carryOverlap: true);
                currentHeading = block.Heading;
            }

            var remaining = block.Text;
            while (remaining.Length > 0)
            {
                EnsureOverlapApplied(block.Heading);
                if (currentHeading is null && block.Heading is not null)
                {
                    currentHeading = block.Heading;
                }

                var separator = currentText.Length > 0 ? "\n\n" : string.Empty;
                var available = _maxChunkChars - currentText.Length - separator.Length;

                if (available <= 0)
                {
                    FlushCurrent(carryOverlap: true);
                    EnsureOverlapApplied(block.Heading);
                    separator = currentText.Length > 0 ? "\n\n" : string.Empty;
                    available = _maxChunkChars - currentText.Length - separator.Length;
                    if (available <= 0)
                    {
                        currentText.Clear();
                        overlapSeed = null;
                        separator = string.Empty;
                        available = _maxChunkChars;
                    }
                }

                if (remaining.Length <= available)
                {
                    currentText.Append(separator).Append(remaining);
                    remaining = string.Empty;
                    if (currentText.Length >= _targetChunkChars)
                    {
                        FlushCurrent(carryOverlap: true);
                    }
                    break;
                }

                // Need to split remaining so chunk ends in [_minChunkChars, _maxChunkChars] when possible.
                var minTake = Math.Max(1, _minChunkChars - currentText.Length - separator.Length);
                var targetTake = Math.Max(minTake, _targetChunkChars - currentText.Length - separator.Length);
                var maxTake = Math.Max(1, available);

                var take = Math.Max(1, FindSplitLength(remaining, minTake, Math.Min(targetTake, maxTake), maxTake));
                var piece = remaining[..take].TrimEnd();
                if (piece.Length > 0)
                {
                    currentText.Append(separator).Append(piece);
                }

                if (currentText.Length >= _minChunkChars || take == maxTake)
                {
                    FlushCurrent(carryOverlap: true);
                }

                remaining = remaining[take..].TrimStart();
            }
        }

        if (currentText.Length > 0)
        {
            var tail = currentText.ToString().Trim();
            if (tail.Length > 0 && !IsPureOverlapTail(chunks, tail))
            {
                chunks.Add(BuildChunk(chunks.Count, currentHeading, tail));
            }
        }

        return chunks;
    }

    private static bool IsPureOverlapTail(List<KnowledgeChunk> chunks, string tail)
    {
        if (chunks.Count == 0)
        {
            return false;
        }

        var prev = chunks[^1].Content;
        return prev.EndsWith(tail, StringComparison.Ordinal);
    }

    private static KnowledgeChunk BuildChunk(int index, string? heading, string content)
    {
        var hash = CanonicalJsonSerializer.ComputeSha256HexFromText(content);
        var tokenSource = string.IsNullOrWhiteSpace(heading) ? content : $"{heading}\n{content}";
        var tokens = string.Join(' ', ToolSearchIndex.Tokenize(tokenSource));
        return new KnowledgeChunk(index, heading, content, hash, tokens);
    }

    private static int FindSplitLength(string text, int minLen, int targetLen, int maxLen)
    {
        if (text.Length <= maxLen)
        {
            return text.Length;
        }

        var lo = Math.Clamp(minLen, 1, text.Length);
        var hi = Math.Clamp(maxLen, lo, text.Length);
        var ideal = Math.Clamp(targetLen, lo, hi);

        var bestIndex = -1;
        var bestDist = int.MaxValue;

        for (var i = lo; i <= hi; i++)
        {
            var prev = text[i - 1];
            var isBoundary = prev is '\n' or '。' or '！' or '？' or '；' or '.' or '!' or '?' or ';' or ' ' or '\t';
            if (!isBoundary)
            {
                continue;
            }

            // Prefer newline / sentence end over plain whitespace when distances are close.
            var penalty = prev is '\n' or '。' or '.' ? 0 : 12;
            var dist = Math.Abs(i - ideal) + penalty;
            if (dist < bestDist)
            {
                bestDist = dist;
                bestIndex = i;
            }
        }

        return bestIndex > 0 ? bestIndex : ideal;
    }

    private static string ExtractOverlapTail(string text, int overlapChars)
    {
        if (overlapChars <= 0 || text.Length == 0)
        {
            return string.Empty;
        }

        if (text.Length <= overlapChars)
        {
            return text;
        }

        var start = text.Length - overlapChars;
        // Snap forward slightly to avoid starting mid-ASCII-word if a whitespace is close by.
        var searchLimit = Math.Min(text.Length - 1, start + 16);
        for (var i = start; i < searchLimit; i++)
        {
            if (char.IsWhiteSpace(text[i]) && i + 1 < text.Length)
            {
                return text[(i + 1)..].TrimStart();
            }
        }

        return text[start..].TrimStart();
    }

    private static string? ExtractFirstHeading(string text)
    {
        foreach (var line in text.Split('\n'))
        {
            var trimmed = line.Trim();
            if (MarkdownHeadingRegex().IsMatch(trimmed))
            {
                return trimmed;
            }
        }
        return null;
    }

    private static List<TextBlock> ParseBlocks(string normalized)
    {
        var lines = normalized.Split('\n');
        var blocks = new List<TextBlock>();
        string? activeHeading = null;
        var paraBuf = new StringBuilder();

        void FlushParagraph(bool isHeadingBlock)
        {
            var text = paraBuf.ToString().Trim();
            paraBuf.Clear();
            if (text.Length > 0)
            {
                blocks.Add(new TextBlock(activeHeading, text, isHeadingBlock));
            }
        }

        foreach (var rawLine in lines)
        {
            var line = rawLine.TrimEnd();
            var trimmed = line.Trim();

            if (MarkdownHeadingRegex().IsMatch(trimmed))
            {
                FlushParagraph(isHeadingBlock: false);
                activeHeading = trimmed;
                paraBuf.AppendLine(trimmed);
                FlushParagraph(isHeadingBlock: true);
                continue;
            }

            if (trimmed.Length == 0)
            {
                FlushParagraph(isHeadingBlock: false);
                continue;
            }

            if (paraBuf.Length > 0)
            {
                paraBuf.Append('\n');
            }
            paraBuf.Append(trimmed);
        }

        FlushParagraph(isHeadingBlock: false);
        return blocks;
    }

    [GeneratedRegex(@"^#{1,6}\s+\S")]
    private static partial Regex MarkdownHeadingRegex();

    private sealed record TextBlock(string? Heading, string Text, bool IsHeading);
}
