using System.Buffers;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;

namespace WorkFunny.Engine.Tools;

public sealed record UnifiedDiffResult(
    string Diff,
    bool TimedOut,
    bool IsLargeFallback);

public static class UnifiedDiff
{
    internal const int DefaultTimeoutMs = 1500;
    internal const int LargeInputCharThreshold = 6_000_000;
    private const int ContextLines = 3;
    private const int MaxTimeoutFallbackLines = 2000;

    private readonly record struct LineSlice(int Start, int Length);
    private readonly record struct DiffOp(byte Kind, int OldIndex, int NewIndex);
    private readonly record struct InternSlot(int Hash, int Start, int Length, bool IsNewText, int Id);

    private sealed class DiffTimeoutException : Exception;

    public static string Generate(string relativePath, string oldText, string newText)
        => GenerateResult(relativePath, oldText, newText).Diff;

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static UnifiedDiffResult GenerateResult(
        string relativePath,
        string oldText,
        string newText,
        TimeSpan? timeout = null)
    {
        oldText ??= string.Empty;
        newText ??= string.Empty;

        if (string.Equals(oldText, newText, StringComparison.Ordinal))
        {
            return new UnifiedDiffResult(string.Empty, TimedOut: false, IsLargeFallback: false);
        }

        var normPath = (relativePath ?? string.Empty).Replace('\\', '/');
        var totalChars = (long)oldText.Length + newText.Length;
        if (totalChars > LargeInputCharThreshold)
        {
            var fallback = BuildSummaryFallbackDiff(normPath, oldText, newText, "large file diff omitted");
            return new UnifiedDiffResult(fallback, TimedOut: false, IsLargeFallback: true);
        }

        var effectiveTimeout = timeout ?? TimeSpan.FromMilliseconds(DefaultTimeoutMs);
        if (effectiveTimeout <= TimeSpan.Zero)
        {
            var timeoutFallback = BuildCoarseOrSummaryFallback(normPath, oldText, newText);
            return new UnifiedDiffResult(timeoutFallback, TimedOut: true, IsLargeFallback: false);
        }

        var oldCount = CountLines(oldText.AsSpan());
        var newCount = CountLines(newText.AsSpan());

        var oldSlices = oldCount > 0 ? ArrayPool<LineSlice>.Shared.Rent(oldCount) : [];
        var newSlices = newCount > 0 ? ArrayPool<LineSlice>.Shared.Rent(newCount) : [];

        try
        {
            if (oldCount > 0)
            {
                FillLineSlices(oldText.AsSpan(), oldSlices);
            }
            if (newCount > 0)
            {
                FillLineSlices(newText.AsSpan(), newSlices);
            }

            var minCount = Math.Min(oldCount, newCount);
            var prefixLen = 0;
            while (prefixLen < minCount &&
                   LineEquals(oldText, oldSlices[prefixLen], newText, newSlices[prefixLen]))
            {
                prefixLen++;
            }

            if (prefixLen == oldCount && prefixLen == newCount)
            {
                return new UnifiedDiffResult(string.Empty, TimedOut: false, IsLargeFallback: false);
            }

            var suffixLen = 0;
            while (prefixLen + suffixLen < minCount &&
                   LineEquals(
                       oldText,
                       oldSlices[oldCount - 1 - suffixLen],
                       newText,
                       newSlices[newCount - 1 - suffixLen]))
            {
                suffixLen++;
            }

            var midOldLen = oldCount - prefixLen - suffixLen;
            var midNewLen = newCount - prefixLen - suffixLen;

            var ops = new List<DiffOp>(Math.Min(Math.Max(oldCount, newCount) + midOldLen + midNewLen + 16, 1_048_576));

            if (midOldLen == 0 || midNewLen == 0)
            {
                AppendPrefix(ops, prefixLen);
                for (var i = 0; i < midOldLen; i++)
                {
                    ops.Add(new DiffOp((byte)'-', prefixLen + i, -1));
                }
                for (var j = 0; j < midNewLen; j++)
                {
                    ops.Add(new DiffOp((byte)'+', -1, prefixLen + j));
                }
                AppendSuffix(ops, oldCount, newCount, suffixLen);
            }
            else
            {
                var oldIds = ArrayPool<int>.Shared.Rent(midOldLen);
                var newIds = ArrayPool<int>.Shared.Rent(midNewLen);
                var maxD = (midOldLen + midNewLen + 1) / 2;
                var vLen = 2 * maxD + 4;
                var vf = ArrayPool<int>.Shared.Rent(vLen);
                var vb = ArrayPool<int>.Shared.Rent(vLen);

                try
                {
                    InternMiddleLines(
                        oldText,
                        oldSlices.AsSpan(prefixLen, midOldLen),
                        newText,
                        newSlices.AsSpan(prefixLen, midNewLen),
                        oldIds.AsSpan(0, midOldLen),
                        newIds.AsSpan(0, midNewLen));

                    var deadlineSeconds = Math.Min(effectiveTimeout.TotalSeconds, 3600.0);
                    var deadlineTimestamp = Stopwatch.GetTimestamp() + (long)(deadlineSeconds * Stopwatch.Frequency);

                    AppendPrefix(ops, prefixLen);
                    try
                    {
                        ComputeLinearMyers(
                            oldIds,
                            newIds,
                            prefixLen,
                            prefixLen,
                            0,
                            midOldLen,
                            0,
                            midNewLen,
                            vf,
                            vb,
                            deadlineTimestamp,
                            ops);
                    }
                    catch (DiffTimeoutException)
                    {
                        var fallback = BuildTrimmedCoarseFallback(
                            normPath,
                            oldText,
                            oldSlices.AsSpan(0, oldCount),
                            newText,
                            newSlices.AsSpan(0, newCount),
                            prefixLen,
                            suffixLen);
                        return new UnifiedDiffResult(fallback, TimedOut: true, IsLargeFallback: false);
                    }
                    AppendSuffix(ops, oldCount, newCount, suffixLen);
                }
                finally
                {
                    ArrayPool<int>.Shared.Return(oldIds);
                    ArrayPool<int>.Shared.Return(newIds);
                    ArrayPool<int>.Shared.Return(vf);
                    ArrayPool<int>.Shared.Return(vb);
                }
            }

            NormalizeAndShiftBoundaries(ops, oldText, oldSlices, newText, newSlices);

            var diff = FormatUnifiedDiff(normPath, ops, oldText, oldSlices, newText, newSlices);
            return new UnifiedDiffResult(diff, TimedOut: false, IsLargeFallback: false);
        }
        finally
        {
            if (oldSlices.Length > 0)
            {
                ArrayPool<LineSlice>.Shared.Return(oldSlices);
            }
            if (newSlices.Length > 0)
            {
                ArrayPool<LineSlice>.Shared.Return(newSlices);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static int CountLines(ReadOnlySpan<char> text)
    {
        if (text.IsEmpty)
        {
            return 0;
        }

        var count = 1;
        var pos = 0;
        while (pos < text.Length)
        {
            var rel = text[pos..].IndexOfAny('\r', '\n');
            if (rel < 0)
            {
                break;
            }

            var idx = pos + rel;
            if (text[idx] == '\r' && idx + 1 < text.Length && text[idx + 1] == '\n')
            {
                pos = idx + 2;
            }
            else
            {
                pos = idx + 1;
            }
            count++;
        }

        return count;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void FillLineSlices(ReadOnlySpan<char> text, LineSlice[] slices)
    {
        var count = 0;
        var lineStart = 0;
        var pos = 0;

        while (pos < text.Length)
        {
            var rel = text[pos..].IndexOfAny('\r', '\n');
            if (rel < 0)
            {
                break;
            }

            var idx = pos + rel;
            slices[count++] = new LineSlice(lineStart, idx - lineStart);
            if (text[idx] == '\r' && idx + 1 < text.Length && text[idx + 1] == '\n')
            {
                pos = idx + 2;
            }
            else
            {
                pos = idx + 1;
            }
            lineStart = pos;
        }

        slices[count] = new LineSlice(lineStart, text.Length - lineStart);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static bool LineEquals(string aText, LineSlice aSlice, string bText, LineSlice bSlice)
    {
        if (aSlice.Length != bSlice.Length)
        {
            return false;
        }

        return aText.AsSpan(aSlice.Start, aSlice.Length)
            .SequenceEqual(bText.AsSpan(bSlice.Start, bSlice.Length));
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void InternMiddleLines(
        string oldText,
        ReadOnlySpan<LineSlice> oldMidSlices,
        string newText,
        ReadOnlySpan<LineSlice> newMidSlices,
        Span<int> oldIds,
        Span<int> newIds)
    {
        var maxEntries = oldMidSlices.Length + newMidSlices.Length;
        if (maxEntries == 0)
        {
            return;
        }

        // Maintain load factor <= 0.5 with zero string allocations via pooled open-addressing hash buckets.
        var capacity = (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(16, maxEntries * 2));
        var mask = capacity - 1;
        var buckets = ArrayPool<int>.Shared.Rent(capacity);
        var slots = ArrayPool<InternSlot>.Shared.Rent(maxEntries);
        try
        {
            buckets.AsSpan(0, capacity).Clear();
            var nextId = 1;

            for (var i = 0; i < oldMidSlices.Length; i++)
            {
                oldIds[i] = InternSlice(
                    oldText,
                    oldMidSlices[i],
                    isNewText: false,
                    oldText,
                    newText,
                    buckets,
                    mask,
                    slots,
                    ref nextId);
            }

            for (var j = 0; j < newMidSlices.Length; j++)
            {
                newIds[j] = InternSlice(
                    newText,
                    newMidSlices[j],
                    isNewText: true,
                    oldText,
                    newText,
                    buckets,
                    mask,
                    slots,
                    ref nextId);
            }
        }
        finally
        {
            ArrayPool<int>.Shared.Return(buckets, clearArray: false);
            ArrayPool<InternSlot>.Shared.Return(slots, clearArray: false);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    private static int InternSlice(
        string sourceText,
        LineSlice slice,
        bool isNewText,
        string oldText,
        string newText,
        int[] buckets,
        int mask,
        InternSlot[] slots,
        ref int nextId)
    {
        var span = sourceText.AsSpan(slice.Start, slice.Length);
        var hash = string.GetHashCode(span);
        var bucketIdx = hash & mask;

        while (true)
        {
            var existingId = buckets[bucketIdx];
            if (existingId == 0)
            {
                var newId = nextId++;
                slots[newId - 1] = new InternSlot(hash, slice.Start, slice.Length, isNewText, newId);
                buckets[bucketIdx] = newId;
                return newId;
            }

            ref readonly var slot = ref slots[existingId - 1];
            if (slot.Hash == hash && slot.Length == slice.Length)
            {
                var slotText = slot.IsNewText ? newText : oldText;
                if (slotText.AsSpan(slot.Start, slot.Length).SequenceEqual(span))
                {
                    return slot.Id;
                }
            }

            bucketIdx = (bucketIdx + 1) & mask;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void AppendPrefix(List<DiffOp> ops, int prefixLen)
    {
        for (var i = 0; i < prefixLen; i++)
        {
            ops.Add(new DiffOp((byte)' ', i, i));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void AppendSuffix(List<DiffOp> ops, int oldCount, int newCount, int suffixLen)
    {
        var oldBase = oldCount - suffixLen;
        var newBase = newCount - suffixLen;
        for (var i = 0; i < suffixLen; i++)
        {
            ops.Add(new DiffOp((byte)' ', oldBase + i, newBase + i));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void ComputeLinearMyers(
        int[] a,
        int[] b,
        int oldBaseOffset,
        int newBaseOffset,
        int aStart,
        int aLen,
        int bStart,
        int bLen,
        int[] vf,
        int[] vb,
        long deadlineTimestamp,
        List<DiffOp> ops)
    {
        // Trim common prefix and suffix on integer IDs first
        var localPrefix = 0;
        var minLen = Math.Min(aLen, bLen);
        while (localPrefix < minLen && a[aStart + localPrefix] == b[bStart + localPrefix])
        {
            localPrefix++;
        }

        for (var i = 0; i < localPrefix; i++)
        {
            ops.Add(new DiffOp((byte)' ', oldBaseOffset + aStart + i, newBaseOffset + bStart + i));
        }

        var localSuffix = 0;
        while (localPrefix + localSuffix < minLen &&
               a[aStart + aLen - 1 - localSuffix] == b[bStart + bLen - 1 - localSuffix])
        {
            localSuffix++;
        }

        var remAStart = aStart + localPrefix;
        var remALen = aLen - localPrefix - localSuffix;
        var remBStart = bStart + localPrefix;
        var remBLen = bLen - localPrefix - localSuffix;

        if (remALen == 0)
        {
            for (var j = 0; j < remBLen; j++)
            {
                ops.Add(new DiffOp((byte)'+', -1, newBaseOffset + remBStart + j));
            }
        }
        else if (remBLen == 0)
        {
            for (var i = 0; i < remALen; i++)
            {
                ops.Add(new DiffOp((byte)'-', oldBaseOffset + remAStart + i, -1));
            }
        }
        else if (remALen == 1 && remBLen == 1)
        {
            ops.Add(new DiffOp((byte)'-', oldBaseOffset + remAStart, -1));
            ops.Add(new DiffOp((byte)'+', -1, newBaseOffset + remBStart));
        }
        else
        {
            FindMiddleSnake(
                a,
                remAStart,
                remALen,
                b,
                remBStart,
                remBLen,
                vf,
                vb,
                deadlineTimestamp,
                out var snakeStartX,
                out var snakeStartY,
                out var snakeEndX,
                out var snakeEndY);

            ComputeLinearMyers(
                a,
                b,
                oldBaseOffset,
                newBaseOffset,
                remAStart,
                snakeStartX,
                remBStart,
                snakeStartY,
                vf,
                vb,
                deadlineTimestamp,
                ops);

            for (var x = snakeStartX; x < snakeEndX; x++)
            {
                var y = snakeStartY + (x - snakeStartX);
                ops.Add(new DiffOp((byte)' ', oldBaseOffset + remAStart + x, newBaseOffset + remBStart + y));
            }

            ComputeLinearMyers(
                a,
                b,
                oldBaseOffset,
                newBaseOffset,
                remAStart + snakeEndX,
                remALen - snakeEndX,
                remBStart + snakeEndY,
                remBLen - snakeEndY,
                vf,
                vb,
                deadlineTimestamp,
                ops);
        }

        var suffixOldBase = oldBaseOffset + aStart + aLen - localSuffix;
        var suffixNewBase = newBaseOffset + bStart + bLen - localSuffix;
        for (var i = 0; i < localSuffix; i++)
        {
            ops.Add(new DiffOp((byte)' ', suffixOldBase + i, suffixNewBase + i));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void FindMiddleSnake(
        int[] a,
        int aStart,
        int aLen,
        int[] b,
        int bStart,
        int bLen,
        int[] vf,
        int[] vb,
        long deadlineTimestamp,
        out int snakeStartX,
        out int snakeStartY,
        out int snakeEndX,
        out int snakeEndY)
    {
        var maxD = (aLen + bLen + 1) / 2;
        var offset = maxD + 1;
        var delta = aLen - bLen;
        var odd = (delta & 1) != 0;

        vf[offset + 1] = 0;
        vb[offset - 1] = aLen;

        for (var d = 0; d <= maxD; d++)
        {
            if (Stopwatch.GetTimestamp() >= deadlineTimestamp)
            {
                throw new DiffTimeoutException();
            }

            // Forward pass
            for (var k = -d; k <= d; k += 2)
            {
                int x;
                if (k == -d || (k != d && vf[offset + k - 1] < vf[offset + k + 1]))
                {
                    x = vf[offset + k + 1];
                }
                else
                {
                    x = vf[offset + k - 1] + 1;
                }

                var y = x - k;
                var x0 = x;
                var y0 = y;
                while (x < aLen && y < bLen && a[aStart + x] == b[bStart + y])
                {
                    x++;
                    y++;
                }

                vf[offset + k] = x;

                if (odd && k >= delta - (d - 1) && k <= delta + (d - 1))
                {
                    if (x >= vb[offset + k - delta])
                    {
                        snakeStartX = x0;
                        snakeStartY = y0;
                        snakeEndX = x;
                        snakeEndY = y;
                        return;
                    }
                }
            }

            // Backward pass (c from d down to -d prefers delete-before-insert on ties)
            for (var c = d; c >= -d; c -= 2)
            {
                int xStep;
                if (c == d || (c != -d && vb[offset + c - 1] < vb[offset + c + 1]))
                {
                    xStep = vb[offset + c - 1];
                }
                else
                {
                    xStep = vb[offset + c + 1] - 1;
                }

                var yStep = bLen + (xStep - aLen) - c;
                var x = xStep;
                var y = yStep;
                while (x > 0 && y > 0 && a[aStart + x - 1] == b[bStart + y - 1])
                {
                    x--;
                    y--;
                }

                vb[offset + c] = x;

                if (!odd && c + delta >= -d && c + delta <= d)
                {
                    if (vf[offset + c + delta] >= x)
                    {
                        snakeStartX = x;
                        snakeStartY = y;
                        snakeEndX = xStep;
                        snakeEndY = yStep;
                        return;
                    }
                }
            }
        }

        // Fallback (should not be reached since maxD covers entire grid)
        snakeStartX = 0;
        snakeStartY = 0;
        snakeEndX = 0;
        snakeEndY = 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void NormalizeAndShiftBoundaries(
        List<DiffOp> ops,
        string oldText,
        LineSlice[] oldSlices,
        string newText,
        LineSlice[] newSlices)
    {
        if (ops.Count <= 1)
        {
            return;
        }

        // 1. Ensure deletions precede insertions within each contiguous change block.
        var idx = 0;
        while (idx < ops.Count)
        {
            if (ops[idx].Kind == (byte)' ')
            {
                idx++;
                continue;
            }

            var blockStart = idx;
            while (idx < ops.Count && ops[idx].Kind != (byte)' ')
            {
                idx++;
            }

            var blockEnd = idx;
            if (blockEnd - blockStart > 1)
            {
                var hasOutOfOrder = false;
                var seenInsert = false;
                for (var k = blockStart; k < blockEnd; k++)
                {
                    if (ops[k].Kind == (byte)'+')
                    {
                        seenInsert = true;
                    }
                    else if (seenInsert)
                    {
                        hasOutOfOrder = true;
                        break;
                    }
                }

                if (hasOutOfOrder)
                {
                    var temp = new List<DiffOp>(blockEnd - blockStart);
                    for (var k = blockStart; k < blockEnd; k++)
                    {
                        if (ops[k].Kind == (byte)'-')
                        {
                            temp.Add(ops[k]);
                        }
                    }
                    for (var k = blockStart; k < blockEnd; k++)
                    {
                        if (ops[k].Kind == (byte)'+')
                        {
                            temp.Add(ops[k]);
                        }
                    }
                    for (var k = 0; k < temp.Count; k++)
                    {
                        ops[blockStart + k] = temp[k];
                    }
                }
            }
        }

        // 2. Git-style boundary shifting: slide pure '+' or '-' groups down to align
        //    on blank lines or block closings while preserving exact text equivalence.
        var changed = true;
        var passes = 0;
        while (changed && passes < 4)
        {
            changed = false;
            passes++;
            var i = 0;
            while (i < ops.Count)
            {
                var kind = ops[i].Kind;
                if (kind == (byte)' ')
                {
                    i++;
                    continue;
                }

                var groupStart = i;
                while (i < ops.Count && ops[i].Kind == kind)
                {
                    i++;
                }
                var groupEnd = i - 1;

                // Only shift pure insertion or pure deletion groups bounded by equal lines.
                var hasAdjacentOtherEdit =
                    (groupStart > 0 && ops[groupStart - 1].Kind != (byte)' ') ||
                    (groupEnd + 1 < ops.Count && ops[groupEnd + 1].Kind != (byte)' ');
                if (hasAdjacentOtherEdit)
                {
                    continue;
                }

                // Slide down while first op in group equals the next equal op,
                // picking the position with the highest boundary score (blank lines / closings).
                var bestStart = groupStart;
                var bestEnd = groupEnd;
                var curStart = groupStart;
                var curEnd = groupEnd;
                var bestBlankScore = ScoreGroupBoundary(ops, curStart, curEnd, oldText, oldSlices, newText, newSlices);

                while (curEnd + 1 < ops.Count && ops[curEnd + 1].Kind == (byte)' ')
                {
                    var nextEqual = ops[curEnd + 1];
                    var firstEdit = ops[curStart];
                    if (!OpLinesEqual(kind, firstEdit, nextEqual, oldText, oldSlices, newText, newSlices))
                    {
                        break;
                    }

                    var shiftedEqual = kind == (byte)'+'
                        ? new DiffOp((byte)' ', nextEqual.OldIndex, firstEdit.NewIndex)
                        : new DiffOp((byte)' ', firstEdit.OldIndex, nextEqual.NewIndex);
                    var shiftedEdit = kind == (byte)'+'
                        ? new DiffOp((byte)'+', -1, nextEqual.NewIndex)
                        : new DiffOp((byte)'-', nextEqual.OldIndex, -1);

                    // Rotate [firstEdit (curStart), edit_1..edit_m, nextEqual (curEnd+1)] ->
                    //        [shiftedEqual (curStart), edit_1..edit_m, shiftedEdit (curEnd+1)]
                    ops[curStart] = shiftedEqual;
                    ops[curEnd + 1] = shiftedEdit;
                    curStart++;
                    curEnd++;

                    var score = ScoreGroupBoundary(ops, curStart, curEnd, oldText, oldSlices, newText, newSlices);
                    if (score >= bestBlankScore)
                    {
                        bestBlankScore = score;
                        bestStart = curStart;
                        bestEnd = curEnd;
                    }
                }

                // If sliding past bestStart/bestEnd lowered boundary score, slide back to bestStart/bestEnd.
                while (curStart > bestStart)
                {
                    var prevEqual = ops[curStart - 1];
                    var lastEdit = ops[curEnd];
                    var shiftedEqual = kind == (byte)'+'
                        ? new DiffOp((byte)' ', prevEqual.OldIndex, lastEdit.NewIndex)
                        : new DiffOp((byte)' ', lastEdit.OldIndex, prevEqual.NewIndex);
                    var shiftedEdit = kind == (byte)'+'
                        ? new DiffOp((byte)'+', -1, prevEqual.NewIndex)
                        : new DiffOp((byte)'-', prevEqual.OldIndex, -1);

                    ops[curEnd] = shiftedEqual;
                    ops[curStart - 1] = shiftedEdit;
                    curStart--;
                    curEnd--;
                }

                if (bestStart != groupStart)
                {
                    changed = true;
                    i = bestEnd + 1;
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static int ScoreGroupBoundary(
        List<DiffOp> ops,
        int groupStart,
        int groupEnd,
        string oldText,
        LineSlice[] oldSlices,
        string newText,
        LineSlice[] newSlices)
    {
        var score = 0;
        var lastSpan = GetOpSpan(ops[groupEnd], oldText, oldSlices, newText, newSlices);
        if (lastSpan.IsWhiteSpace())
        {
            score += 4;
        }
        else if (lastSpan.Trim().SequenceEqual("}".AsSpan()))
        {
            score += 2;
        }

        if (groupStart > 0)
        {
            var prevSpan = GetOpSpan(ops[groupStart - 1], oldText, oldSlices, newText, newSlices);
            if (prevSpan.IsWhiteSpace())
            {
                score += 3;
            }
            else if (prevSpan.Trim().SequenceEqual("}".AsSpan()))
            {
                score += 1;
            }
        }

        if (groupEnd + 1 < ops.Count)
        {
            var nextSpan = GetOpSpan(ops[groupEnd + 1], oldText, oldSlices, newText, newSlices);
            if (nextSpan.IsWhiteSpace())
            {
                score += 1;
            }
        }

        return score;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static bool OpLinesEqual(
        byte groupKind,
        DiffOp editOp,
        DiffOp equalOp,
        string oldText,
        LineSlice[] oldSlices,
        string newText,
        LineSlice[] newSlices)
    {
        var editSpan = GetOpSpan(editOp, oldText, oldSlices, newText, newSlices);
        var equalSpan = groupKind == (byte)'+'
            ? newText.AsSpan(newSlices[equalOp.NewIndex].Start, newSlices[equalOp.NewIndex].Length)
            : oldText.AsSpan(oldSlices[equalOp.OldIndex].Start, oldSlices[equalOp.OldIndex].Length);
        return editSpan.SequenceEqual(equalSpan);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static ReadOnlySpan<char> GetOpSpan(
        DiffOp op,
        string oldText,
        LineSlice[] oldSlices,
        string newText,
        LineSlice[] newSlices)
    {
        if (op.Kind == (byte)'+')
        {
            var slice = newSlices[op.NewIndex];
            return newText.AsSpan(slice.Start, slice.Length);
        }

        var oldSlice = oldSlices[op.OldIndex];
        return oldText.AsSpan(oldSlice.Start, oldSlice.Length);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static string FormatUnifiedDiff(
        string normPath,
        List<DiffOp> ops,
        string oldText,
        LineSlice[] oldSlices,
        string newText,
        LineSlice[] newSlices)
    {
        var hasChanges = false;
        for (var i = 0; i < ops.Count; i++)
        {
            if (ops[i].Kind != (byte)' ')
            {
                hasChanges = true;
                break;
            }
        }

        if (!hasChanges)
        {
            return string.Empty;
        }

        var hunkRanges = new List<(int Start, int End)>();
        for (var i = 0; i < ops.Count; i++)
        {
            if (ops[i].Kind == (byte)' ')
            {
                continue;
            }

            var start = Math.Max(0, i - ContextLines);
            var end = Math.Min(ops.Count - 1, i + ContextLines);
            if (hunkRanges.Count > 0 && start <= hunkRanges[^1].End + 1)
            {
                hunkRanges[^1] = (hunkRanges[^1].Start, end);
            }
            else
            {
                hunkRanges.Add((start, end));
            }
        }

        // Precompute 1-based line numbers at each op index (matching original UnifiedDiff semantics).
        var oldLinesAtOp = ArrayPool<int>.Shared.Rent(ops.Count);
        var newLinesAtOp = ArrayPool<int>.Shared.Rent(ops.Count);
        try
        {
            var curOld = 1;
            var curNew = 1;
            for (var i = 0; i < ops.Count; i++)
            {
                oldLinesAtOp[i] = curOld;
                newLinesAtOp[i] = curNew;
                switch (ops[i].Kind)
                {
                    case (byte)' ':
                        curOld++;
                        curNew++;
                        break;
                    case (byte)'-':
                        curOld++;
                        break;
                    case (byte)'+':
                        curNew++;
                        break;
                }
            }

            var sb = new StringBuilder();
            sb.Append("--- a/").AppendLine(normPath);
            sb.Append("+++ b/").AppendLine(normPath);

            foreach (var (start, end) in hunkRanges)
            {
                var oldStart = oldLinesAtOp[start];
                var newStart = newLinesAtOp[start];
                var oldCount = 0;
                var newCount = 0;

                for (var i = start; i <= end; i++)
                {
                    var kind = ops[i].Kind;
                    if (kind is (byte)' ' or (byte)'-')
                    {
                        oldCount++;
                    }
                    if (kind is (byte)' ' or (byte)'+')
                    {
                        newCount++;
                    }
                }

                sb.Append("@@ -").Append(oldStart).Append(',').Append(oldCount)
                  .Append(" +").Append(newStart).Append(',').Append(newCount).AppendLine(" @@");

                for (var i = start; i <= end; i++)
                {
                    var op = ops[i];
                    sb.Append((char)op.Kind);
                    sb.Append(GetOpSpan(op, oldText, oldSlices, newText, newSlices));
                    sb.AppendLine();
                }
            }

            return sb.ToString().TrimEnd('\r', '\n');
        }
        finally
        {
            ArrayPool<int>.Shared.Return(oldLinesAtOp);
            ArrayPool<int>.Shared.Return(newLinesAtOp);
        }
    }

    private static string BuildCoarseOrSummaryFallback(string normPath, string oldText, string newText)
    {
        var oldCount = CountLines(oldText.AsSpan());
        var newCount = CountLines(newText.AsSpan());

        if (oldCount + newCount > MaxTimeoutFallbackLines)
        {
            return BuildSummaryFallbackDiff(normPath, oldText, newText, "diff timed out");
        }

        var oldSlices = oldCount > 0 ? ArrayPool<LineSlice>.Shared.Rent(oldCount) : [];
        var newSlices = newCount > 0 ? ArrayPool<LineSlice>.Shared.Rent(newCount) : [];
        try
        {
            if (oldCount > 0)
            {
                FillLineSlices(oldText.AsSpan(), oldSlices);
            }
            if (newCount > 0)
            {
                FillLineSlices(newText.AsSpan(), newSlices);
            }

            var minCount = Math.Min(oldCount, newCount);
            var prefixLen = 0;
            while (prefixLen < minCount &&
                   LineEquals(oldText, oldSlices[prefixLen], newText, newSlices[prefixLen]))
            {
                prefixLen++;
            }

            var suffixLen = 0;
            while (prefixLen + suffixLen < minCount &&
                   LineEquals(
                       oldText,
                       oldSlices[oldCount - 1 - suffixLen],
                       newText,
                       newSlices[newCount - 1 - suffixLen]))
            {
                suffixLen++;
            }

            return BuildTrimmedCoarseFallback(
                normPath,
                oldText,
                oldSlices.AsSpan(0, oldCount),
                newText,
                newSlices.AsSpan(0, newCount),
                prefixLen,
                suffixLen);
        }
        finally
        {
            if (oldSlices.Length > 0)
            {
                ArrayPool<LineSlice>.Shared.Return(oldSlices);
            }
            if (newSlices.Length > 0)
            {
                ArrayPool<LineSlice>.Shared.Return(newSlices);
            }
        }
    }

    private static string BuildTrimmedCoarseFallback(
        string normPath,
        string oldText,
        ReadOnlySpan<LineSlice> oldSlices,
        string newText,
        ReadOnlySpan<LineSlice> newSlices,
        int prefixLen,
        int suffixLen)
    {
        var midOldLen = oldSlices.Length - prefixLen - suffixLen;
        var midNewLen = newSlices.Length - prefixLen - suffixLen;
        if (midOldLen == 0 && midNewLen == 0)
        {
            return string.Empty;
        }

        if (midOldLen + midNewLen > MaxTimeoutFallbackLines)
        {
            return BuildSummaryFallbackDiff(normPath, oldText, newText, "diff timed out");
        }

        var leadCtx = Math.Min(ContextLines, prefixLen);
        var trailCtx = Math.Min(ContextLines, suffixLen);
        var oldStart = prefixLen - leadCtx + 1;
        var newStart = prefixLen - leadCtx + 1;
        var oldHunkCount = leadCtx + midOldLen + trailCtx;
        var newHunkCount = leadCtx + midNewLen + trailCtx;

        var sb = new StringBuilder();
        sb.Append("--- a/").AppendLine(normPath);
        sb.Append("+++ b/").AppendLine(normPath);
        sb.Append("@@ -").Append(oldStart).Append(',').Append(oldHunkCount)
          .Append(" +").Append(newStart).Append(',').Append(newHunkCount).AppendLine(" @@");

        for (var i = prefixLen - leadCtx; i < prefixLen; i++)
        {
            var slice = oldSlices[i];
            sb.Append(' ').Append(oldText.AsSpan(slice.Start, slice.Length)).AppendLine();
        }
        for (var i = 0; i < midOldLen; i++)
        {
            var slice = oldSlices[prefixLen + i];
            sb.Append('-').Append(oldText.AsSpan(slice.Start, slice.Length)).AppendLine();
        }
        for (var j = 0; j < midNewLen; j++)
        {
            var slice = newSlices[prefixLen + j];
            sb.Append('+').Append(newText.AsSpan(slice.Start, slice.Length)).AppendLine();
        }
        var suffixStart = oldSlices.Length - suffixLen;
        for (var i = 0; i < trailCtx; i++)
        {
            var slice = oldSlices[suffixStart + i];
            sb.Append(' ').Append(oldText.AsSpan(slice.Start, slice.Length)).AppendLine();
        }

        return sb.ToString().TrimEnd('\r', '\n');
    }

    private static string BuildSummaryFallbackDiff(string normPath, string oldText, string newText, string reason)
    {
        var oldLineCount = CountLines(oldText.AsSpan());
        var newLineCount = CountLines(newText.AsSpan());
        var sb = new StringBuilder(256);
        sb.Append("--- a/").AppendLine(normPath);
        sb.Append("+++ b/").AppendLine(normPath);
        sb.Append("@@ -1,").Append(Math.Max(1, oldLineCount))
          .Append(" +1,").Append(Math.Max(1, newLineCount)).AppendLine(" @@");
        sb.Append("-... (").Append(oldLineCount).Append(" lines, ").Append(oldText.Length).Append(" chars; ").Append(reason).AppendLine(")");
        sb.Append("+... (").Append(newLineCount).Append(" lines, ").Append(newText.Length).Append(" chars; ").Append(reason).Append(')');
        return sb.ToString();
    }
}
