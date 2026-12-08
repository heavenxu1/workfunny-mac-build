using System.Text;
using WorkFunny.Engine.Lsp.Protocol;
using LspRange = WorkFunny.Engine.Lsp.Protocol.Range;

namespace WorkFunny.Engine.Lsp;

public readonly record struct OneBasedPosition(int Line, int Column);

public readonly record struct OneBasedRange(OneBasedPosition Start, OneBasedPosition End);

/// <summary>
/// Single-point conversion between LSP 0-based UTF-16 coordinates and 1-based editor/UI coordinates.
/// </summary>
public static class LspCoordinateConverter
{
    public static OneBasedPosition ToOneBased(Position position)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(position.Line);
        ArgumentOutOfRangeException.ThrowIfNegative(position.Character);
        return new OneBasedPosition(position.Line + 1, position.Character + 1);
    }

    public static Position ToZeroBased(int oneBasedLine, int oneBasedColumn)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(oneBasedLine, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(oneBasedColumn, 1);
        return new Position(oneBasedLine - 1, oneBasedColumn - 1);
    }

    public static Position ToZeroBased(OneBasedPosition position)
        => ToZeroBased(position.Line, position.Column);

    public static OneBasedRange ToOneBased(LspRange range)
        => new(ToOneBased(range.Start), ToOneBased(range.End));

    public static LspRange ToZeroBased(OneBasedRange range)
        => new(ToZeroBased(range.Start), ToZeroBased(range.End));

    /// <summary>
    /// Clamps a 0-based UTF-16 position to the bounds of <paramref name="lineText"/> without splitting surrogate pairs.
    /// </summary>
    public static Position ClampToLineUtf16(Position position, ReadOnlySpan<char> lineText)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(position.Line);
        ArgumentOutOfRangeException.ThrowIfNegative(position.Character);

        var clamped = Math.Min(position.Character, lineText.Length);
        if (clamped > 0 && clamped < lineText.Length &&
            char.IsLowSurrogate(lineText[clamped]) &&
            char.IsHighSurrogate(lineText[clamped - 1]))
        {
            clamped--;
        }

        return new Position(position.Line, clamped);
    }

    /// <summary>
    /// Converts a Unicode scalar (Rune) offset on a line into a 0-based UTF-16 code-unit column.
    /// </summary>
    public static int ScalarOffsetToUtf16Column(ReadOnlySpan<char> lineText, int scalarOffset)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(scalarOffset);

        var utf16Index = 0;
        var scalars = 0;
        foreach (var rune in lineText.EnumerateRunes())
        {
            if (scalars >= scalarOffset)
            {
                break;
            }

            utf16Index += rune.Utf16SequenceLength;
            scalars++;
        }

        return utf16Index;
    }

    /// <summary>
    /// Converts a 0-based UTF-16 code-unit column into a Unicode scalar (Rune) offset on the line.
    /// </summary>
    public static int Utf16ColumnToScalarOffset(ReadOnlySpan<char> lineText, int utf16Column)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(utf16Column);

        var utf16Index = 0;
        var scalars = 0;
        foreach (var rune in lineText.EnumerateRunes())
        {
            var nextUtf16 = utf16Index + rune.Utf16SequenceLength;
            if (nextUtf16 > utf16Column)
            {
                break;
            }

            utf16Index = nextUtf16;
            scalars++;
        }

        return scalars;
    }
}
