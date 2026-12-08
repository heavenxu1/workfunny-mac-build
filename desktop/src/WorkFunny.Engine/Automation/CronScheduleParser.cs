using System.Globalization;

namespace WorkFunny.Engine.Automation;

public static class MisfirePolicies
{
    public const string Skip = "skip";
    public const string FireOnce = "fire_once";
    public const string FireOnceAlways = "fire_once_always";

    public static bool IsValid(string? policy)
    {
        if (string.IsNullOrWhiteSpace(policy))
        {
            return false;
        }

        return policy.Trim().ToLowerInvariant() is Skip or FireOnce or FireOnceAlways;
    }

    public static string Normalize(string? policy)
    {
        if (string.IsNullOrWhiteSpace(policy))
        {
            throw new ArgumentException(
                "Misfire policy is required. Expected 'skip', 'fire_once', or 'fire_once_always'.",
                nameof(policy));
        }

        return policy.Trim().ToLowerInvariant() switch
        {
            Skip => Skip,
            FireOnce => FireOnce,
            FireOnceAlways => FireOnceAlways,
            _ => throw new ArgumentException(
                $"Invalid misfire policy '{policy}'. Expected 'skip', 'fire_once', or 'fire_once_always'.",
                nameof(policy))
        };
    }
}

/// <summary>
/// Pure C# standard 5-field Cron parser (minute hour day-of-month month day-of-week)
/// with TimeZoneInfo support, backward compatibility for manual/every:/daily: expressions,
/// strict validation, and misfire slot calculation.
/// </summary>
public static class CronScheduleParser
{
    private const int MaxSearchYears = 8;

    private static readonly Dictionary<string, int> MonthAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["JAN"] = 1, ["FEB"] = 2, ["MAR"] = 3, ["APR"] = 4,
        ["MAY"] = 5, ["JUN"] = 6, ["JUL"] = 7, ["AUG"] = 8,
        ["SEP"] = 9, ["OCT"] = 10, ["NOV"] = 11, ["DEC"] = 12
    };

    private static readonly Dictionary<string, int> DayOfWeekAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["SUN"] = 0, ["MON"] = 1, ["TUE"] = 2, ["WED"] = 3,
        ["THU"] = 4, ["FRI"] = 5, ["SAT"] = 6
    };

    public static bool TryResolveTimeZone(string? timeZoneId, out TimeZoneInfo timeZone, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(timeZoneId)
            || string.Equals(timeZoneId.Trim(), "Local", StringComparison.OrdinalIgnoreCase))
        {
            timeZone = TimeZoneInfo.Local;
            return true;
        }

        var trimmed = timeZoneId.Trim();
        if (string.Equals(trimmed, "UTC", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "Etc/UTC", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "Z", StringComparison.OrdinalIgnoreCase))
        {
            timeZone = TimeZoneInfo.Utc;
            return true;
        }

        if (TimeZoneInfo.TryFindSystemTimeZoneById(trimmed, out var found))
        {
            timeZone = found;
            return true;
        }

        if (TimeZoneInfo.TryConvertIanaIdToWindowsId(trimmed, out var winId)
            && TimeZoneInfo.TryFindSystemTimeZoneById(winId, out found))
        {
            timeZone = found;
            return true;
        }

        if (TimeZoneInfo.TryConvertWindowsIdToIanaId(trimmed, out var ianaId)
            && TimeZoneInfo.TryFindSystemTimeZoneById(ianaId, out found))
        {
            timeZone = found;
            return true;
        }

        timeZone = TimeZoneInfo.Utc;
        error = $"Unknown time zone '{timeZoneId}'.";
        return false;
    }

    public static TimeZoneInfo ResolveTimeZoneOrThrow(string? timeZoneId)
    {
        if (!TryResolveTimeZone(timeZoneId, out var tz, out var error))
        {
            throw new ArgumentException(error, nameof(timeZoneId));
        }

        return tz;
    }

    public static bool TryValidate(string? schedule, string? timeZoneId, out string? error)
    {
        if (!TryResolveTimeZone(timeZoneId, out _, out error))
        {
            return false;
        }

        return TryParseSchedule(schedule, out _, out error);
    }

    public static void ValidateOrThrow(string schedule, string? timeZoneId = "Local")
    {
        if (!TryValidate(schedule, timeZoneId, out var error))
        {
            throw new ArgumentException(error ?? "Invalid schedule expression.", nameof(schedule));
        }
    }

    public static DateTimeOffset? ComputeNextRun(
        string schedule,
        string timeZoneId,
        DateTimeOffset fromUtc)
    {
        var tz = ResolveTimeZoneOrThrow(timeZoneId);
        if (!TryParseSchedule(schedule, out var parsed, out var error))
        {
            throw new ArgumentException(error ?? "Invalid schedule expression.", nameof(schedule));
        }

        var utc = fromUtc.ToUniversalTime();

        switch (parsed.Kind)
        {
            case ScheduleKind.Manual:
                return null;

            case ScheduleKind.Every:
                return utc.Add(parsed.Interval);

            case ScheduleKind.Cron:
                return ComputeNextCronRun(parsed.Cron!, tz, utc);

            default:
                throw new InvalidOperationException($"Unsupported schedule kind '{parsed.Kind}'.");
        }
    }

    public static DateTimeOffset? ComputeLatestMissedSlotFromDueAt(
        string schedule,
        string timeZoneId,
        DateTimeOffset dueAtUtc,
        DateTimeOffset nowUtc,
        string misfirePolicy,
        int misfireWindowMinutes = 120)
    {
        if (!TryParseSchedule(schedule, out var parsed, out var error))
        {
            throw new ArgumentException(error ?? "Invalid schedule expression.", nameof(schedule));
        }

        var due = dueAtUtc.ToUniversalTime();
        var anchor = parsed.Kind == ScheduleKind.Every
            ? due.Subtract(parsed.Interval)
            : due.AddSeconds(-1);
        return ComputeLatestMissedSlot(schedule, timeZoneId, anchor, nowUtc, misfirePolicy, misfireWindowMinutes);
    }

    public static DateTimeOffset? ComputeLatestMissedSlot(
        string schedule,
        string timeZoneId,
        DateTimeOffset lastAnchorUtc,
        DateTimeOffset nowUtc,
        string misfirePolicy,
        int misfireWindowMinutes = 120)
    {
        if (misfireWindowMinutes < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(misfireWindowMinutes),
                "Misfire window minutes cannot be negative.");
        }

        var normalizedPolicy = MisfirePolicies.Normalize(misfirePolicy);
        var tz = ResolveTimeZoneOrThrow(timeZoneId);
        if (!TryParseSchedule(schedule, out var parsed, out var error))
        {
            throw new ArgumentException(error ?? "Invalid schedule expression.", nameof(schedule));
        }

        if (parsed.Kind == ScheduleKind.Manual || normalizedPolicy == MisfirePolicies.Skip)
        {
            return null;
        }

        var anchor = lastAnchorUtc.ToUniversalTime();
        var now = nowUtc.ToUniversalTime();
        if (now <= anchor)
        {
            return null;
        }

        DateTimeOffset? latestSlot;
        switch (parsed.Kind)
        {
            case ScheduleKind.Every:
            {
                var steps = (now.Ticks - anchor.Ticks) / parsed.Interval.Ticks;
                if (steps <= 0)
                {
                    return null;
                }

                latestSlot = anchor.AddTicks(steps * parsed.Interval.Ticks);
                break;
            }

            case ScheduleKind.Cron:
            {
                var lowerBound = normalizedPolicy == MisfirePolicies.FireOnce
                    ? Max(anchor, now - TimeSpan.FromMinutes(misfireWindowMinutes))
                    : anchor;
                latestSlot = FindLatestCronSlot(parsed.Cron!, tz, anchor, lowerBound, now);
                break;
            }

            default:
                return null;
        }

        if (latestSlot is null)
        {
            return null;
        }

        if (normalizedPolicy == MisfirePolicies.FireOnce)
        {
            var lag = now - latestSlot.Value;
            if (lag > TimeSpan.FromMinutes(misfireWindowMinutes))
            {
                return null;
            }
        }

        return latestSlot;
    }

    private static DateTimeOffset? ComputeNextCronRun(CronSpec cron, TimeZoneInfo tz, DateTimeOffset fromUtc)
    {
        var remainder = fromUtc.Ticks % TimeSpan.TicksPerMinute;
        var nextWholeMinuteUtc = remainder == 0
            ? fromUtc.AddMinutes(1)
            : new DateTimeOffset(fromUtc.Ticks - remainder + TimeSpan.TicksPerMinute, TimeSpan.Zero);

        var startLocal = TimeZoneInfo.ConvertTime(nextWholeMinuteUtc, tz);
        var minSearchDate = startLocal.Date.AddDays(-1);
        var minYear = minSearchDate.Year;
        var maxYear = startLocal.Year + MaxSearchYears;

        for (var year = minYear; year <= maxYear; year++)
        {
            foreach (var month in cron.Months)
            {
                if (year == minYear && month < minSearchDate.Month)
                {
                    continue;
                }

                var daysInMonth = DateTime.DaysInMonth(year, month);
                var startDay = (year == minYear && month == minSearchDate.Month) ? minSearchDate.Day : 1;

                for (var day = startDay; day <= daysInMonth; day++)
                {
                    if (!cron.DayMatches(year, month, day))
                    {
                        continue;
                    }

                    foreach (var candidateUtc in GetDayInstantsSortedUtc(cron, tz, year, month, day))
                    {
                        if (candidateUtc > fromUtc)
                        {
                            return candidateUtc;
                        }
                    }
                }
            }
        }

        return null;
    }

    private static DateTimeOffset? FindLatestCronSlot(
        CronSpec cron,
        TimeZoneInfo tz,
        DateTimeOffset anchorUtc,
        DateTimeOffset lowerBoundUtc,
        DateTimeOffset nowUtc)
    {
        var nowLocal = TimeZoneInfo.ConvertTime(nowUtc, tz);
        var lowerLocal = TimeZoneInfo.ConvertTime(lowerBoundUtc, tz);

        var maxSearchDate = nowLocal.Date.AddDays(1);
        var minSearchDate = lowerLocal.Date.AddDays(-1);
        var earliestAllowedDate = nowLocal.Date.AddYears(-MaxSearchYears);
        if (minSearchDate < earliestAllowedDate)
        {
            minSearchDate = earliestAllowedDate;
        }

        var maxYear = maxSearchDate.Year;
        var minYear = minSearchDate.Year;

        for (var year = maxYear; year >= minYear; year--)
        {
            for (var mi = cron.Months.Length - 1; mi >= 0; mi--)
            {
                var month = cron.Months[mi];
                if (year == maxYear && month > maxSearchDate.Month)
                {
                    continue;
                }

                if (year == minYear && month < minSearchDate.Month)
                {
                    break;
                }

                var daysInMonth = DateTime.DaysInMonth(year, month);
                var topDay = (year == maxYear && month == maxSearchDate.Month)
                    ? Math.Min(daysInMonth, maxSearchDate.Day)
                    : daysInMonth;
                var bottomDay = (year == minYear && month == minSearchDate.Month)
                    ? Math.Max(1, minSearchDate.Day)
                    : 1;

                for (var day = topDay; day >= bottomDay; day--)
                {
                    if (!cron.DayMatches(year, month, day))
                    {
                        continue;
                    }

                    var dayInstants = GetDayInstantsSortedUtc(cron, tz, year, month, day);
                    for (var i = dayInstants.Count - 1; i >= 0; i--)
                    {
                        var candidateUtc = dayInstants[i];
                        if (candidateUtc > nowUtc)
                        {
                            continue;
                        }

                        if (candidateUtc <= anchorUtc || candidateUtc < lowerBoundUtc)
                        {
                            return null;
                        }

                        return candidateUtc;
                    }
                }
            }
        }

        return null;
    }

    private static List<DateTimeOffset> GetDayInstantsSortedUtc(
        CronSpec cron,
        TimeZoneInfo tz,
        int year,
        int month,
        int day)
    {
        var instants = new List<DateTimeOffset>(cron.Hours.Length * cron.Minutes.Length);
        foreach (var hour in cron.Hours)
        {
            foreach (var minute in cron.Minutes)
            {
                var localWall = new DateTime(year, month, day, hour, minute, 0, DateTimeKind.Unspecified);
                foreach (var candidateUtc in GetUtcInstantsAscending(tz, localWall))
                {
                    instants.Add(candidateUtc);
                }
            }
        }

        if (instants.Count > 1)
        {
            instants.Sort();
        }

        return instants;
    }

    private static IEnumerable<DateTimeOffset> GetUtcInstantsAscending(TimeZoneInfo tz, DateTime localWall)
    {
        if (tz.IsInvalidTime(localWall))
        {
            yield break;
        }

        if (tz.IsAmbiguousTime(localWall))
        {
            var offsets = tz.GetAmbiguousTimeOffsets(localWall);
            Array.Sort(offsets, (a, b) => b.CompareTo(a)); // Largest offset = earliest UTC instant
            foreach (var offset in offsets)
            {
                yield return new DateTimeOffset(localWall, offset).ToUniversalTime();
            }

            yield break;
        }

        yield return new DateTimeOffset(localWall, tz.GetUtcOffset(localWall)).ToUniversalTime();
    }

    private static DateTimeOffset Max(DateTimeOffset a, DateTimeOffset b) => a >= b ? a : b;

    private static bool TryParseSchedule(string? schedule, out ParsedSchedule parsed, out string? error)
    {
        parsed = default;
        error = null;

        if (string.IsNullOrWhiteSpace(schedule))
        {
            error = "Schedule expression cannot be empty.";
            return false;
        }

        var trimmed = schedule.Trim();
        if (string.Equals(trimmed, "manual", StringComparison.OrdinalIgnoreCase))
        {
            parsed = new ParsedSchedule(ScheduleKind.Manual, TimeSpan.Zero, null);
            return true;
        }

        if (trimmed.StartsWith("every:", StringComparison.OrdinalIgnoreCase))
        {
            var val = trimmed[6..].Trim();
            if (val.Length < 2)
            {
                error = $"Invalid interval schedule '{schedule}'. Expected 'every:<N>(s|m|h)'.";
                return false;
            }

            var unit = char.ToLowerInvariant(val[^1]);
            var numPart = val[..^1];
            if (!int.TryParse(numPart, NumberStyles.None, CultureInfo.InvariantCulture, out var amount) || amount <= 0)
            {
                error = $"Invalid interval value in '{schedule}'. Expected a positive integer before '{unit}'.";
                return false;
            }

            TimeSpan interval;
            try
            {
                interval = unit switch
                {
                    's' => TimeSpan.FromSeconds(amount),
                    'm' => TimeSpan.FromMinutes(amount),
                    'h' => TimeSpan.FromHours(amount),
                    _ => TimeSpan.Zero
                };
            }
            catch (OverflowException)
            {
                error = $"Interval '{schedule}' is too large.";
                return false;
            }

            if (interval <= TimeSpan.Zero)
            {
                error = $"Unsupported interval unit '{unit}' in '{schedule}'. Expected 's', 'm', or 'h'.";
                return false;
            }

            parsed = new ParsedSchedule(ScheduleKind.Every, interval, null);
            return true;
        }

        if (trimmed.StartsWith("daily:", StringComparison.OrdinalIgnoreCase))
        {
            var timeText = trimmed[6..].Trim();
            if (!TimeOnly.TryParseExact(
                    timeText,
                    ["HH:mm", "H:mm"],
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.None,
                    out var time))
            {
                error = $"Invalid daily schedule '{schedule}'. Expected 'daily:HH:mm' (00:00 to 23:59).";
                return false;
            }

            var dailyCron = new CronSpec(
                minutes: [time.Minute],
                hours: [time.Hour],
                daysOfMonth: BuildRange(1, 31),
                months: BuildRange(1, 12),
                daysOfWeek: BuildRange(0, 6),
                domWildcard: true,
                dowWildcard: true);

            parsed = new ParsedSchedule(ScheduleKind.Cron, TimeSpan.Zero, dailyCron);
            return true;
        }

        if (trimmed.StartsWith('@'))
        {
            trimmed = trimmed.ToLowerInvariant() switch
            {
                "@hourly" => "0 * * * *",
                "@daily" or "@midnight" => "0 0 * * *",
                "@weekly" => "0 0 * * 0",
                "@monthly" => "0 0 1 * *",
                "@yearly" or "@annually" => "0 0 1 1 *",
                _ => string.Empty
            };

            if (string.IsNullOrEmpty(trimmed))
            {
                error = $"Unsupported cron macro '{schedule}'.";
                return false;
            }
        }

        var fields = trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length != 5)
        {
            error = $"Invalid 5-field cron expression '{schedule}'. Expected 5 whitespace-separated fields (minute hour day-of-month month day-of-week).";
            return false;
        }

        if (!TryParseField(fields[0], 0, 59, null, isDow: false, out var minutes, out var minWild, out error)
            || !TryParseField(fields[1], 0, 23, null, isDow: false, out var hours, out var hrWild, out error)
            || !TryParseField(fields[2], 1, 31, null, isDow: false, out var doms, out var domWild, out error)
            || !TryParseField(fields[3], 1, 12, MonthAliases, isDow: false, out var months, out var monWild, out error)
            || !TryParseField(fields[4], 0, 7, DayOfWeekAliases, isDow: true, out var dows, out var dowWild, out error))
        {
            return false;
        }

        _ = minWild;
        _ = hrWild;
        _ = monWild;

        // Verify at least one reachable calendar date exists (e.g. reject Feb 30/31 or Apr 31).
        if (!HasReachableDate(months, doms, domWild, dowWild))
        {
            error = $"Cron expression '{schedule}' specifies an impossible calendar date (e.g. Feb 30/31 or Apr 31).";
            return false;
        }

        var cronSpec = new CronSpec(minutes, hours, doms, months, dows, domWild, dowWild);
        parsed = new ParsedSchedule(ScheduleKind.Cron, TimeSpan.Zero, cronSpec);
        return true;
    }

    private static bool HasReachableDate(int[] months, int[] doms, bool domWild, bool dowWild)
    {
        if (domWild || !dowWild)
        {
            // When DOM is wildcard OR DOW is also active (Vixie union), every matching month has valid days.
            return true;
        }

        // Check against a leap year (2024) so Feb 29 is allowed.
        foreach (var month in months)
        {
            var maxDays = DateTime.DaysInMonth(2024, month);
            foreach (var dom in doms)
            {
                if (dom <= maxDays)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool TryParseField(
        string token,
        int min,
        int max,
        IReadOnlyDictionary<string, int>? aliases,
        bool isDow,
        out int[] values,
        out bool isWildcard,
        out string? error)
    {
        values = [];
        isWildcard = string.Equals(token, "*", StringComparison.Ordinal);
        error = null;

        if (string.IsNullOrWhiteSpace(token))
        {
            error = "Cron field cannot be empty.";
            return false;
        }

        var set = new SortedSet<int>();
        var segments = token.Split(',');
        foreach (var segment in segments)
        {
            if (string.IsNullOrWhiteSpace(segment))
            {
                error = $"Empty list item in cron field '{token}'.";
                return false;
            }

            var slashParts = segment.Split('/');
            if (slashParts.Length > 2)
            {
                error = $"Invalid step syntax '{segment}' in cron field '{token}'.";
                return false;
            }

            var step = 1;
            if (slashParts.Length == 2)
            {
                if (!int.TryParse(slashParts[1], NumberStyles.None, CultureInfo.InvariantCulture, out step) || step <= 0 || step > max)
                {
                    error = $"Invalid step '{slashParts[1]}' in cron field '{token}'. Step must be within [1..{max}].";
                    return false;
                }
            }

            var rangePart = slashParts[0];
            int rangeStart;
            int rangeEnd;

            if (string.Equals(rangePart, "*", StringComparison.Ordinal))
            {
                rangeStart = min;
                rangeEnd = isDow ? 6 : max;
            }
            else if (rangePart.Contains('-', StringComparison.Ordinal))
            {
                var bounds = rangePart.Split('-');
                if (bounds.Length != 2 || string.IsNullOrWhiteSpace(bounds[0]) || string.IsNullOrWhiteSpace(bounds[1]))
                {
                    error = $"Invalid range '{rangePart}' in cron field '{token}'.";
                    return false;
                }

                if (!TryParseValue(bounds[0], min, max, aliases, isDow, isRangeEnd: false, rangeStartHint: 0, out rangeStart, out error)
                    || !TryParseValue(bounds[1], min, max, aliases, isDow, isRangeEnd: true, rangeStartHint: rangeStart, out rangeEnd, out error))
                {
                    return false;
                }

                if (rangeStart > rangeEnd)
                {
                    error = $"Range start exceeds end in '{rangePart}' of cron field '{token}'.";
                    return false;
                }
            }
            else
            {
                if (!TryParseValue(rangePart, min, max, aliases, isDow, isRangeEnd: false, rangeStartHint: 0, out rangeStart, out error))
                {
                    return false;
                }

                if (isDow && rangeStart == 7)
                {
                    rangeStart = 0;
                }

                rangeEnd = slashParts.Length == 2
                    ? (isDow ? 6 : max)
                    : rangeStart;
            }

            for (long v = rangeStart; v <= rangeEnd; v += step)
            {
                var normalized = isDow && v == 7 ? 0 : (int)v;
                set.Add(normalized);
            }
        }

        if (set.Count == 0)
        {
            error = $"Cron field '{token}' produced no valid values.";
            return false;
        }

        values = [.. set];
        return true;
    }

    private static bool TryParseValue(
        string raw,
        int min,
        int max,
        IReadOnlyDictionary<string, int>? aliases,
        bool isDow,
        bool isRangeEnd,
        int rangeStartHint,
        out int value,
        out string? error)
    {
        value = 0;
        error = null;

        if (aliases is not null && aliases.TryGetValue(raw, out var mapped))
        {
            if (isDow && isRangeEnd && mapped == 0 && rangeStartHint > 0)
            {
                mapped = 7;
            }

            value = mapped;
            return true;
        }

        if (!int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed))
        {
            error = $"Invalid cron value '{raw}'.";
            return false;
        }

        if (parsed < min || parsed > max)
        {
            error = $"Cron value '{raw}' is out of range [{min}..{max}].";
            return false;
        }

        value = parsed;
        return true;
    }

    private static int[] BuildRange(int min, int max)
    {
        var arr = new int[max - min + 1];
        for (var i = 0; i < arr.Length; i++)
        {
            arr[i] = min + i;
        }

        return arr;
    }

    private enum ScheduleKind
    {
        Manual,
        Every,
        Cron
    }

    private readonly record struct ParsedSchedule(
        ScheduleKind Kind,
        TimeSpan Interval,
        CronSpec? Cron);

    private sealed class CronSpec
    {
        private readonly bool[] _minuteSet = new bool[60];
        private readonly bool[] _hourSet = new bool[24];
        private readonly bool[] _domSet = new bool[32];
        private readonly bool[] _monthSet = new bool[13];
        private readonly bool[] _dowSet = new bool[7];
        private readonly bool _domWildcard;
        private readonly bool _dowWildcard;

        public CronSpec(
            int[] minutes,
            int[] hours,
            int[] daysOfMonth,
            int[] months,
            int[] daysOfWeek,
            bool domWildcard,
            bool dowWildcard)
        {
            Minutes = minutes;
            Hours = hours;
            DaysOfMonth = daysOfMonth;
            Months = months;
            DaysOfWeek = daysOfWeek;
            _domWildcard = domWildcard;
            _dowWildcard = dowWildcard;

            foreach (var m in minutes) _minuteSet[m] = true;
            foreach (var h in hours) _hourSet[h] = true;
            foreach (var d in daysOfMonth) _domSet[d] = true;
            foreach (var mo in months) _monthSet[mo] = true;
            foreach (var dw in daysOfWeek) _dowSet[dw] = true;
        }

        public int[] Minutes { get; }
        public int[] Hours { get; }
        public int[] DaysOfMonth { get; }
        public int[] Months { get; }
        public int[] DaysOfWeek { get; }

        public bool DayMatches(int year, int month, int day)
        {
            var domMatch = _domSet[day];
            var dow = (int)new DateTime(year, month, day).DayOfWeek;
            var dowMatch = _dowSet[dow];

            if (_domWildcard && _dowWildcard)
            {
                return true;
            }

            if (_domWildcard)
            {
                return dowMatch;
            }

            if (_dowWildcard)
            {
                return domMatch;
            }

            // Standard Vixie cron semantics: when both DOM and DOW are restricted, either matching suffices.
            return domMatch || dowMatch;
        }
    }
}
