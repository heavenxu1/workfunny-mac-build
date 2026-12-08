using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using WorkFunny.Contracts.Dto;

namespace WorkFunny.Engine.Terminal;

public enum Osc633EventType
{
    PromptStart,
    CommandStart,
    PreExec,
    CommandFinished,
    CommandLine,
    Property
}

public sealed record Osc633Event(
    Osc633EventType Type,
    string Raw,
    int? ExitCode = null,
    string? CommandLine = null,
    string? Nonce = null,
    string? Key = null,
    string? Value = null);

public sealed record Osc633RejectedEvent(
    string Type,
    string Reason,
    string Raw,
    string? ProvidedNonce = null);

public sealed record Osc633ParseResult(
    bool Accepted,
    Osc633Event? Event = null,
    Osc633RejectedEvent? Rejected = null);

public sealed record Osc633StreamSegment(
    bool IsEvent,
    string? Text = null,
    Osc633Event? Event = null);

public sealed record Osc633FeedResult(
    IReadOnlyList<Osc633Event> Events,
    IReadOnlyList<Osc633RejectedEvent> RejectedEvents,
    string VisibleText,
    IReadOnlyList<Osc633StreamSegment> Segments);

/// <summary>
/// Streaming OSC 633 parser and bounded command history tracker with per-session
/// cryptographic nonce validation on <c>OSC 633;E</c> and <c>OSC 633;D</c>.
/// </summary>
public sealed class ShellCommandTracker
{
    public const int MaxCommandHistoryEntries = 1000;
    public const int MaxCommandHistoryBytes = 16 * 1024 * 1024;
    public const int MaxPendingOscBytes = 64 * 1024;

    private const string Osc633SevenBitPrefix = "\x1b]633;";
    private const string Osc633EightBitPrefix = "\x9d633;";

    private readonly Lock _gate = new();
    private readonly int _maxEntries;
    private readonly int _maxTotalBytes;
    private readonly Func<long> _nowUnixMs;
    private readonly VtStreamStripper _vtStripper = new();

    private string? _expectedNonce;
    private string _pendingPrefix = string.Empty;
    private bool _inOsc633;
    private readonly StringBuilder _oscBuffer = new();
    private bool _pendingEscInOsc;
    private readonly int _maxOscBytes;

    private string _phase = "idle";
    private string _cwd = string.Empty;
    private int? _lastExitCode;
    private List<MutableCommandEntry> _entries = new();
    private int _headIndex;
    private MutableCommandEntry? _activeEntry;
    private long _totalBytes;
    private long _nextId = 1;
    private int _rejectedCount;
    private int _evictedCount;

    public ShellCommandTracker(
        string? expectedNonce = null,
        int maxEntries = MaxCommandHistoryEntries,
        int maxTotalBytes = MaxCommandHistoryBytes,
        int maxOscBytes = MaxPendingOscBytes,
        Func<long>? nowUnixMs = null)
    {
        _expectedNonce = string.IsNullOrEmpty(expectedNonce) ? null : expectedNonce;
        _maxEntries = Math.Max(1, maxEntries);
        _maxTotalBytes = Math.Max(1, maxTotalBytes);
        _maxOscBytes = Math.Max(64, maxOscBytes);
        _nowUnixMs = nowUnixMs ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    public string? ExpectedNonce
    {
        get
        {
            lock (_gate)
            {
                return _expectedNonce;
            }
        }
    }

    public void SetExpectedNonce(string? nonce)
    {
        lock (_gate)
        {
            _expectedNonce = string.IsNullOrEmpty(nonce) ? null : nonce;
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            ResetParserLocked();
            _vtStripper.Reset();
            _phase = "idle";
            _lastExitCode = null;
            _entries.Clear();
            _headIndex = 0;
            _activeEntry = null;
            _totalBytes = 0;
            _rejectedCount = 0;
            _evictedCount = 0;
        }
    }

    public Osc633FeedResult Feed(string? chunk)
    {
        if (string.IsNullOrEmpty(chunk))
        {
            return new Osc633FeedResult(
                Array.Empty<Osc633Event>(),
                Array.Empty<Osc633RejectedEvent>(),
                string.Empty,
                Array.Empty<Osc633StreamSegment>());
        }

        lock (_gate)
        {
            var events = new List<Osc633Event>();
            var rejected = new List<Osc633RejectedEvent>();
            var segments = new List<Osc633StreamSegment>();
            var visible = new StringBuilder();

            void AppendText(string text)
            {
                if (string.IsNullOrEmpty(text))
                {
                    return;
                }

                visible.Append(text);
                if (segments.Count > 0 && !segments[^1].IsEvent)
                {
                    segments[^1] = segments[^1] with { Text = segments[^1].Text + text };
                }
                else
                {
                    segments.Add(new Osc633StreamSegment(IsEvent: false, Text: text));
                }
            }

            var data = string.IsNullOrEmpty(_pendingPrefix) ? chunk : _pendingPrefix + chunk;
            _pendingPrefix = string.Empty;
            var cursor = 0;

            while (cursor < data.Length)
            {
                if (_inOsc633)
                {
                    if (_pendingEscInOsc)
                    {
                        _pendingEscInOsc = false;
                        if (data[cursor] == '\\')
                        {
                            FinalizeOscPayloadLocked(events, rejected, segments);
                            cursor += 1;
                            continue;
                        }

                        _inOsc633 = false;
                        _oscBuffer.Clear();
                        data = "\x1b" + data[cursor..];
                        cursor = 0;
                        continue;
                    }

                    var nextBel = data.IndexOf('\x07', cursor);
                    var nextC1St = data.IndexOf('\x9c', cursor);
                    var nextEsc = data.IndexOf('\x1b', cursor);

                    var stopIdx = -1;
                    var stopType = StopType.None;

                    if (nextBel != -1 && (stopIdx == -1 || nextBel < stopIdx))
                    {
                        stopIdx = nextBel;
                        stopType = StopType.Bel;
                    }

                    if (nextC1St != -1 && (stopIdx == -1 || nextC1St < stopIdx))
                    {
                        stopIdx = nextC1St;
                        stopType = StopType.C1St;
                    }

                    if (nextEsc != -1 && (stopIdx == -1 || nextEsc < stopIdx))
                    {
                        stopIdx = nextEsc;
                        stopType = StopType.Esc;
                    }

                    if (stopIdx == -1)
                    {
                        var segmentLen = data.Length - cursor;
                        if (_oscBuffer.Length + segmentLen > _maxOscBytes)
                        {
                            _inOsc633 = false;
                            _oscBuffer.Clear();
                            _pendingEscInOsc = false;
                        }
                        else
                        {
                            _oscBuffer.Append(data, cursor, segmentLen);
                        }

                        cursor = data.Length;
                        break;
                    }

                    var segLen = stopIdx - cursor;
                    if (_oscBuffer.Length + segLen > _maxOscBytes)
                    {
                        _inOsc633 = false;
                        _oscBuffer.Clear();
                        _pendingEscInOsc = false;
                        cursor = stopIdx + 1;
                        continue;
                    }

                    if (segLen > 0)
                    {
                        _oscBuffer.Append(data, cursor, segLen);
                    }

                    if (stopType is StopType.Bel or StopType.C1St)
                    {
                        FinalizeOscPayloadLocked(events, rejected, segments);
                        cursor = stopIdx + 1;
                        continue;
                    }

                    if (stopIdx + 1 >= data.Length)
                    {
                        _pendingEscInOsc = true;
                        cursor = data.Length;
                        break;
                    }

                    if (data[stopIdx + 1] == '\\')
                    {
                        FinalizeOscPayloadLocked(events, rejected, segments);
                        cursor = stopIdx + 2;
                        continue;
                    }

                    _inOsc633 = false;
                    _oscBuffer.Clear();
                    cursor = stopIdx;
                    continue;
                }

                var nextStartEsc = data.IndexOf('\x1b', cursor);
                var nextC1Osc = data.IndexOf('\x9d', cursor);

                var ctlIdx = -1;
                if (nextStartEsc != -1 && (ctlIdx == -1 || nextStartEsc < ctlIdx))
                {
                    ctlIdx = nextStartEsc;
                }

                if (nextC1Osc != -1 && (ctlIdx == -1 || nextC1Osc < ctlIdx))
                {
                    ctlIdx = nextC1Osc;
                }

                if (ctlIdx == -1)
                {
                    AppendText(data[cursor..]);
                    cursor = data.Length;
                    break;
                }

                if (ctlIdx > cursor)
                {
                    AppendText(data[cursor..ctlIdx]);
                }

                var remaining = data.AsSpan(ctlIdx);
                var status = MatchOscPrefixStatus(remaining);

                if (status == PrefixMatchStatus.Full)
                {
                    var prefixLen = remaining.StartsWith(Osc633SevenBitPrefix, StringComparison.Ordinal)
                        ? Osc633SevenBitPrefix.Length
                        : Osc633EightBitPrefix.Length;
                    _inOsc633 = true;
                    _oscBuffer.Clear();
                    _pendingEscInOsc = false;
                    cursor = ctlIdx + prefixLen;
                    continue;
                }

                if (status == PrefixMatchStatus.Partial)
                {
                    _pendingPrefix = remaining.ToString();
                    cursor = data.Length;
                    break;
                }

                AppendText(data[ctlIdx].ToString());
                cursor = ctlIdx + 1;
            }

            _rejectedCount += rejected.Count;
            foreach (var seg in segments)
            {
                if (seg.IsEvent && seg.Event is not null)
                {
                    ApplyEventLocked(seg.Event);
                }
                else if (!string.IsNullOrEmpty(seg.Text))
                {
                    AppendOutputTextLocked(seg.Text);
                }
            }

            return new Osc633FeedResult(events, rejected, visible.ToString(), segments);
        }
    }

    public TerminalCommandEntryDto PushCommandEntry(
        string commandLine,
        string? cwd = null,
        string status = "completed",
        int? exitCode = null,
        long? startedAtUnixMs = null,
        long? finishedAtUnixMs = null,
        string output = "")
    {
        lock (_gate)
        {
            var entry = PushCommandEntryLocked(
                commandLine,
                cwd,
                status,
                exitCode,
                startedAtUnixMs,
                finishedAtUnixMs,
                output);
            return entry.ToDto();
        }
    }

    public TerminalTrackerSnapshotDto GetSnapshot(string sessionId = "")
    {
        lock (_gate)
        {
            var count = ActiveCountLocked();
            var commands = new List<TerminalCommandEntryDto>(count);
            for (var i = _headIndex; i < _entries.Count; i++)
            {
                commands.Add(_entries[i].ToDto());
            }

            return new TerminalTrackerSnapshotDto(
                SessionId: sessionId,
                Phase: _phase,
                Cwd: _cwd,
                LastExitCode: _lastExitCode,
                Commands: commands,
                ActiveCommand: _activeEntry?.ToDto(),
                TotalBytes: _totalBytes,
                MaxEntries: _maxEntries,
                MaxTotalBytes: _maxTotalBytes,
                RejectedCount: _rejectedCount,
                EvictedCount: _evictedCount);
        }
    }

    public static bool VerifyOsc633Nonce(string? providedNonce, string? expectedNonce)
    {
        if (string.IsNullOrEmpty(expectedNonce))
        {
            return true;
        }

        if (string.IsNullOrEmpty(providedNonce))
        {
            return false;
        }

        var expectedBytes = Encoding.UTF8.GetBytes(expectedNonce);
        var providedBytes = Encoding.UTF8.GetBytes(providedNonce);
        if (expectedBytes.Length != providedBytes.Length)
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(expectedBytes, providedBytes);
    }

    public static string UnescapeOsc633Value(string raw)
    {
        if (string.IsNullOrEmpty(raw) || !raw.Contains('\\'))
        {
            return raw;
        }

        var sb = new StringBuilder(raw.Length);
        for (var i = 0; i < raw.Length; i++)
        {
            var ch = raw[i];
            if (ch == '\\' && i + 1 < raw.Length)
            {
                var next = raw[i + 1];
                if (next == '\\')
                {
                    sb.Append('\\');
                    i += 1;
                    continue;
                }

                if (next == 'x' && i + 3 < raw.Length)
                {
                    if (int.TryParse(raw.AsSpan(i + 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var code))
                    {
                        sb.Append((char)code);
                        i += 3;
                        continue;
                    }
                }
            }

            sb.Append(ch);
        }

        return sb.ToString();
    }

    public static Osc633ParseResult ParseOsc633Payload(string payload, string? expectedNonce = null)
    {
        if (string.IsNullOrEmpty(payload))
        {
            return new Osc633ParseResult(
                Accepted: false,
                Rejected: new Osc633RejectedEvent("UNKNOWN", "malformed", payload));
        }

        var parts = payload.Split(';');
        var code = parts[0];

        switch (code)
        {
            case "A":
                return new Osc633ParseResult(true, new Osc633Event(Osc633EventType.PromptStart, payload));

            case "B":
                return new Osc633ParseResult(true, new Osc633Event(Osc633EventType.CommandStart, payload));

            case "C":
                return new Osc633ParseResult(true, new Osc633Event(Osc633EventType.PreExec, payload));

            case "D":
            {
                var rawExit = parts.Length >= 2 ? parts[1].Trim() : string.Empty;
                var providedNonce = parts.Length >= 3 ? string.Join(';', parts[2..]) : null;

                if (!string.IsNullOrEmpty(expectedNonce))
                {
                    if (string.IsNullOrEmpty(providedNonce))
                    {
                        return new Osc633ParseResult(
                            Accepted: false,
                            Rejected: new Osc633RejectedEvent("D", "missing_nonce", payload));
                    }

                    if (!VerifyOsc633Nonce(providedNonce, expectedNonce))
                    {
                        return new Osc633ParseResult(
                            Accepted: false,
                            Rejected: new Osc633RejectedEvent("D", "nonce_mismatch", payload, providedNonce));
                    }
                }

                int? exitCode = null;
                if (rawExit.Length > 0 && int.TryParse(rawExit, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
                {
                    exitCode = parsed;
                }

                return new Osc633ParseResult(
                    Accepted: true,
                    Event: new Osc633Event(
                        Osc633EventType.CommandFinished,
                        payload,
                        ExitCode: exitCode,
                        Nonce: providedNonce));
            }

            case "E":
            {
                if (parts.Length < 2)
                {
                    return new Osc633ParseResult(
                        Accepted: false,
                        Rejected: new Osc633RejectedEvent("E", "malformed", payload));
                }

                string rawCommand;
                string? providedNonce = null;

                if (!string.IsNullOrEmpty(expectedNonce))
                {
                    if (parts.Length < 3)
                    {
                        return new Osc633ParseResult(
                            Accepted: false,
                            Rejected: new Osc633RejectedEvent("E", "missing_nonce", payload));
                    }

                    providedNonce = parts[^1];
                    if (string.IsNullOrEmpty(providedNonce))
                    {
                        return new Osc633ParseResult(
                            Accepted: false,
                            Rejected: new Osc633RejectedEvent("E", "missing_nonce", payload));
                    }

                    if (!VerifyOsc633Nonce(providedNonce, expectedNonce))
                    {
                        return new Osc633ParseResult(
                            Accepted: false,
                            Rejected: new Osc633RejectedEvent("E", "nonce_mismatch", payload, providedNonce));
                    }

                    rawCommand = string.Join(';', parts[1..^1]);
                }
                else if (parts.Length >= 3)
                {
                    providedNonce = parts[^1];
                    rawCommand = string.Join(';', parts[1..^1]);
                }
                else
                {
                    rawCommand = parts[1];
                }

                return new Osc633ParseResult(
                    Accepted: true,
                    Event: new Osc633Event(
                        Osc633EventType.CommandLine,
                        payload,
                        CommandLine: UnescapeOsc633Value(rawCommand),
                        Nonce: providedNonce));
            }

            case "P":
            {
                var rest = string.Join(';', parts[1..]);
                var eqIdx = rest.IndexOf('=');
                if (eqIdx <= 0)
                {
                    return new Osc633ParseResult(
                        Accepted: false,
                        Rejected: new Osc633RejectedEvent("UNKNOWN", "malformed", payload));
                }

                var key = rest[..eqIdx];
                var value = UnescapeOsc633Value(rest[(eqIdx + 1)..]);
                return new Osc633ParseResult(
                    Accepted: true,
                    Event: new Osc633Event(
                        Osc633EventType.Property,
                        payload,
                        Key: key,
                        Value: value));
            }

            default:
                return new Osc633ParseResult(
                    Accepted: false,
                    Rejected: new Osc633RejectedEvent("UNKNOWN", "malformed", payload));
        }
    }

    private void ResetParserLocked()
    {
        _pendingPrefix = string.Empty;
        _inOsc633 = false;
        _oscBuffer.Clear();
        _pendingEscInOsc = false;
    }

    private void FinalizeOscPayloadLocked(
        List<Osc633Event> events,
        List<Osc633RejectedEvent> rejected,
        List<Osc633StreamSegment> segments)
    {
        var payload = _oscBuffer.ToString();
        _inOsc633 = false;
        _oscBuffer.Clear();
        _pendingEscInOsc = false;

        var parsed = ParseOsc633Payload(payload, _expectedNonce);
        if (parsed.Accepted && parsed.Event is not null)
        {
            events.Add(parsed.Event);
            segments.Add(new Osc633StreamSegment(IsEvent: true, Event: parsed.Event));
        }
        else if (parsed.Rejected is not null)
        {
            rejected.Add(parsed.Rejected);
        }
    }

    private void ApplyEventLocked(Osc633Event evt)
    {
        switch (evt.Type)
        {
            case Osc633EventType.PromptStart:
                _phase = "prompt";
                break;

            case Osc633EventType.CommandStart:
                _phase = "input";
                break;

            case Osc633EventType.PreExec:
                _vtStripper.Reset();
                _phase = "running";
                if (_activeEntry is null || string.Equals(_activeEntry.Status, "completed", StringComparison.Ordinal))
                {
                    _activeEntry = PushCommandEntryLocked(
                        commandLine: string.Empty,
                        cwd: _cwd,
                        status: "running",
                        exitCode: null,
                        startedAtUnixMs: _nowUnixMs(),
                        finishedAtUnixMs: null,
                        output: string.Empty);
                }
                else
                {
                    _activeEntry.Status = "running";
                    _activeEntry.StartedAtUnixMs = _nowUnixMs();
                }
                break;

            case Osc633EventType.CommandFinished:
                _lastExitCode = evt.ExitCode;
                if (_activeEntry is not null)
                {
                    _activeEntry.Status = "completed";
                    _activeEntry.ExitCode = evt.ExitCode;
                    _activeEntry.FinishedAtUnixMs = _nowUnixMs();
                    _activeEntry = null;
                }
                _phase = "idle";
                break;

            case Osc633EventType.CommandLine:
                if (_activeEntry is not null &&
                    string.Equals(_activeEntry.Status, "pending", StringComparison.Ordinal) &&
                    string.IsNullOrEmpty(_activeEntry.CommandLine))
                {
                    ReplaceEntryCommandLineLocked(_activeEntry, evt.CommandLine ?? string.Empty);
                }
                else
                {
                    _activeEntry = PushCommandEntryLocked(
                        commandLine: evt.CommandLine ?? string.Empty,
                        cwd: _cwd,
                        status: "pending",
                        exitCode: null,
                        startedAtUnixMs: _nowUnixMs(),
                        finishedAtUnixMs: null,
                        output: string.Empty);
                }
                break;

            case Osc633EventType.Property:
                if (string.Equals(evt.Key, "cwd", StringComparison.OrdinalIgnoreCase))
                {
                    _cwd = evt.Value ?? string.Empty;
                    if (_activeEntry is not null &&
                        string.Equals(_activeEntry.Status, "pending", StringComparison.Ordinal) &&
                        string.IsNullOrEmpty(_activeEntry.Cwd))
                    {
                        ReplaceEntryCwdLocked(_activeEntry, _cwd);
                    }
                }
                break;
        }
    }

    private MutableCommandEntry PushCommandEntryLocked(
        string commandLine,
        string? cwd,
        string status,
        int? exitCode,
        long? startedAtUnixMs,
        long? finishedAtUnixMs,
        string output)
    {
        var effectiveCwd = cwd ?? _cwd;
        var baseCwdBytes = Encoding.UTF8.GetByteCount(effectiveCwd);
        var cmd = commandLine ?? string.Empty;
        var truncated = false;

        if (baseCwdBytes + Encoding.UTF8.GetByteCount(cmd) > _maxTotalBytes)
        {
            var cmdBudget = Math.Max(0, _maxTotalBytes - baseCwdBytes);
            cmd = SliceHeadToMaxBytes(cmd, cmdBudget);
            truncated = true;
        }

        var baseBytes = baseCwdBytes + Encoding.UTF8.GetByteCount(cmd);
        var remainingBudget = Math.Max(0, _maxTotalBytes - baseBytes);
        var effectiveOutput = output ?? string.Empty;
        if (Encoding.UTF8.GetByteCount(effectiveOutput) > remainingBudget)
        {
            effectiveOutput = SliceTailToMaxBytes(effectiveOutput, remainingBudget);
            truncated = true;
        }

        var byteLength = baseBytes + Encoding.UTF8.GetByteCount(effectiveOutput);
        var now = _nowUnixMs();
        var entry = new MutableCommandEntry
        {
            Id = _nextId++,
            CommandLine = cmd,
            Cwd = effectiveCwd,
            Status = status,
            ExitCode = exitCode,
            StartedAtUnixMs = startedAtUnixMs ?? now,
            FinishedAtUnixMs = finishedAtUnixMs ?? (string.Equals(status, "running", StringComparison.Ordinal) ? null : now),
            Output = effectiveOutput,
            ByteLength = byteLength,
            Truncated = truncated
        };

        _entries.Add(entry);
        _totalBytes += entry.ByteLength;
        EvictToBoundsLocked();
        return entry;
    }

    private void ReplaceEntryCommandLineLocked(MutableCommandEntry entry, string nextCommandLine)
    {
        var fixedBytes = Encoding.UTF8.GetByteCount(entry.Cwd) + Encoding.UTF8.GetByteCount(entry.Output);
        var budget = Math.Max(0, _maxTotalBytes - fixedBytes);
        var cmd = nextCommandLine;
        if (Encoding.UTF8.GetByteCount(cmd) > budget)
        {
            cmd = SliceHeadToMaxBytes(cmd, budget);
            entry.Truncated = true;
        }

        var oldBytes = entry.ByteLength;
        entry.CommandLine = cmd;
        entry.ByteLength = fixedBytes + Encoding.UTF8.GetByteCount(cmd);
        _totalBytes = Math.Max(0, _totalBytes - oldBytes + entry.ByteLength);
        EvictToBoundsLocked();
    }

    private void ReplaceEntryCwdLocked(MutableCommandEntry entry, string nextCwd)
    {
        var fixedBytes = Encoding.UTF8.GetByteCount(entry.CommandLine) + Encoding.UTF8.GetByteCount(entry.Output);
        var budget = Math.Max(0, _maxTotalBytes - fixedBytes);
        var cwd = nextCwd;
        if (Encoding.UTF8.GetByteCount(cwd) > budget)
        {
            cwd = SliceHeadToMaxBytes(cwd, budget);
            entry.Truncated = true;
        }

        var oldBytes = entry.ByteLength;
        entry.Cwd = cwd;
        entry.ByteLength = fixedBytes + Encoding.UTF8.GetByteCount(cwd);
        _totalBytes = Math.Max(0, _totalBytes - oldBytes + entry.ByteLength);
        EvictToBoundsLocked();
    }

    private void AppendOutputTextLocked(string rawVisibleText)
    {
        if (_activeEntry is null || !string.Equals(_activeEntry.Status, "running", StringComparison.Ordinal))
        {
            return;
        }

        var cleanText = _vtStripper.Feed(rawVisibleText);
        if (string.IsNullOrEmpty(cleanText))
        {
            return;
        }

        var entry = _activeEntry;
        var addedBytes = Encoding.UTF8.GetByteCount(cleanText);
        if (addedBytes == 0)
        {
            return;
        }

        while (ActiveCountLocked() > 1 && _totalBytes + addedBytes > _maxTotalBytes)
        {
            var oldest = _entries[_headIndex];
            if (oldest.Id == entry.Id)
            {
                break;
            }

            _headIndex += 1;
            _totalBytes = Math.Max(0, _totalBytes - oldest.ByteLength);
            _evictedCount += 1;
        }

        var headerBytes = Encoding.UTF8.GetByteCount(entry.CommandLine) + Encoding.UTF8.GetByteCount(entry.Cwd);
        var maxOutputBytes = Math.Max(0, _maxTotalBytes - headerBytes);
        var currentOutputBytes = entry.ByteLength - headerBytes;

        if (currentOutputBytes + addedBytes <= maxOutputBytes)
        {
            entry.Output += cleanText;
            entry.ByteLength += addedBytes;
            _totalBytes += addedBytes;
        }
        else
        {
            var combined = entry.Output + cleanText;
            var trimmed = SliceTailToMaxBytes(combined, maxOutputBytes);
            var nextBytes = headerBytes + Encoding.UTF8.GetByteCount(trimmed);
            _totalBytes = Math.Max(0, _totalBytes - entry.ByteLength + nextBytes);
            entry.Output = trimmed;
            entry.ByteLength = nextBytes;
            entry.Truncated = true;
        }

        CompactEntriesIfNeededLocked();
    }

    private int ActiveCountLocked() => _entries.Count - _headIndex;

    private void EvictToBoundsLocked()
    {
        while (ActiveCountLocked() > 0 &&
               (ActiveCountLocked() > _maxEntries || _totalBytes > _maxTotalBytes))
        {
            var oldest = _entries[_headIndex];
            _headIndex += 1;
            _totalBytes = Math.Max(0, _totalBytes - oldest.ByteLength);
            _evictedCount += 1;
            if (_activeEntry is not null && _activeEntry.Id == oldest.Id)
            {
                _activeEntry = null;
            }
        }

        CompactEntriesIfNeededLocked();
    }

    private void CompactEntriesIfNeededLocked()
    {
        if (_headIndex > 256 && _headIndex * 2 >= _entries.Count)
        {
            _entries = _entries.GetRange(_headIndex, _entries.Count - _headIndex);
            _headIndex = 0;
        }
    }

    private static PrefixMatchStatus MatchOscPrefixStatus(ReadOnlySpan<char> slice)
    {
        if (slice.StartsWith(Osc633SevenBitPrefix, StringComparison.Ordinal) ||
            slice.StartsWith(Osc633EightBitPrefix, StringComparison.Ordinal))
        {
            return PrefixMatchStatus.Full;
        }

        if (slice.Length < Osc633SevenBitPrefix.Length &&
            Osc633SevenBitPrefix.AsSpan().StartsWith(slice, StringComparison.Ordinal))
        {
            return PrefixMatchStatus.Partial;
        }

        if (slice.Length < Osc633EightBitPrefix.Length &&
            Osc633EightBitPrefix.AsSpan().StartsWith(slice, StringComparison.Ordinal))
        {
            return PrefixMatchStatus.Partial;
        }

        return PrefixMatchStatus.None;
    }

    private static string SliceTailToMaxBytes(string text, int maxBytes)
    {
        if (maxBytes <= 0 || string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        if (Encoding.UTF8.GetByteCount(text) <= maxBytes)
        {
            return text;
        }

        var low = 0;
        var high = text.Length;
        while (low < high)
        {
            var mid = (low + high) >> 1;
            if (Encoding.UTF8.GetByteCount(text.AsSpan(mid)) <= maxBytes)
            {
                high = mid;
            }
            else
            {
                low = mid + 1;
            }
        }

        var start = low;
        if (start < text.Length && char.IsLowSurrogate(text[start]))
        {
            start += 1;
        }

        return text[start..];
    }

    private static string SliceHeadToMaxBytes(string text, int maxBytes)
    {
        if (maxBytes <= 0 || string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        if (Encoding.UTF8.GetByteCount(text) <= maxBytes)
        {
            return text;
        }

        var low = 0;
        var high = text.Length;
        while (low < high)
        {
            var mid = (low + high + 1) >> 1;
            if (Encoding.UTF8.GetByteCount(text.AsSpan(0, mid)) <= maxBytes)
            {
                low = mid;
            }
            else
            {
                high = mid - 1;
            }
        }

        var end = low;
        if (end > 0 && char.IsHighSurrogate(text[end - 1]))
        {
            end -= 1;
        }

        return text[..end];
    }

    private enum StopType
    {
        None,
        Bel,
        C1St,
        Esc
    }

    private enum PrefixMatchStatus
    {
        None,
        Partial,
        Full
    }

    private sealed class MutableCommandEntry
    {
        public long Id { get; init; }
        public string CommandLine { get; set; } = string.Empty;
        public string Cwd { get; set; } = string.Empty;
        public string Status { get; set; } = "completed";
        public int? ExitCode { get; set; }
        public long StartedAtUnixMs { get; set; }
        public long? FinishedAtUnixMs { get; set; }
        public string Output { get; set; } = string.Empty;
        public int ByteLength { get; set; }
        public bool Truncated { get; set; }

        public TerminalCommandEntryDto ToDto()
            => new(
                Id,
                CommandLine,
                Cwd,
                Status,
                ExitCode,
                StartedAtUnixMs,
                FinishedAtUnixMs,
                Output,
                ByteLength,
                Truncated);
    }

    private sealed class VtStreamStripper
    {
        private enum State
        {
            Normal,
            Esc,
            Csi,
            Osc,
            OscEsc
        }

        private State _state = State.Normal;
        private int _controlLen;

        public void Reset()
        {
            _state = State.Normal;
            _controlLen = 0;
        }

        public string Feed(string chunk)
        {
            if (string.IsNullOrEmpty(chunk))
            {
                return string.Empty;
            }

            var sb = new StringBuilder(chunk.Length);
            for (var i = 0; i < chunk.Length; i++)
            {
                var ch = chunk[i];
                switch (_state)
                {
                    case State.Normal:
                        if (ch == '\x1b')
                        {
                            _state = State.Esc;
                            _controlLen = 1;
                        }
                        else if (ch == '\x9b')
                        {
                            _state = State.Csi;
                            _controlLen = 1;
                        }
                        else if (ch == '\x9d')
                        {
                            _state = State.Osc;
                            _controlLen = 1;
                        }
                        else
                        {
                            sb.Append(ch);
                        }
                        break;

                    case State.Esc:
                        _controlLen += 1;
                        if (ch == '[')
                        {
                            _state = State.Csi;
                        }
                        else if (ch == ']')
                        {
                            _state = State.Osc;
                        }
                        else if (ch >= 0x20 && ch <= 0x2f && _controlLen < 16)
                        {
                            // nF escape sequence continues
                        }
                        else
                        {
                            _state = State.Normal;
                            _controlLen = 0;
                        }
                        break;

                    case State.Csi:
                        _controlLen += 1;
                        if (ch == '\x1b')
                        {
                            _state = State.Esc;
                            _controlLen = 1;
                        }
                        else if ((ch >= 0x40 && ch <= 0x7e) || _controlLen > 256)
                        {
                            _state = State.Normal;
                            _controlLen = 0;
                        }
                        break;

                    case State.Osc:
                        _controlLen += 1;
                        if (ch is '\x07' or '\x9c')
                        {
                            _state = State.Normal;
                            _controlLen = 0;
                        }
                        else if (ch == '\x1b')
                        {
                            _state = State.OscEsc;
                        }
                        else if (_controlLen > MaxPendingOscBytes)
                        {
                            _state = State.Normal;
                            _controlLen = 0;
                        }
                        break;

                    case State.OscEsc:
                        if (ch == '\\')
                        {
                            _state = State.Normal;
                            _controlLen = 0;
                        }
                        else
                        {
                            _state = State.Esc;
                            _controlLen = 1;
                            i -= 1;
                        }
                        break;
                }
            }

            return sb.ToString();
        }
    }
}
