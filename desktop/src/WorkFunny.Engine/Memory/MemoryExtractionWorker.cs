using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using WorkFunny.Contracts.Protocol;

namespace WorkFunny.Engine.Memory;

public enum MemoryOpKind
{
    Add,
    Update,
    Supersede,
    Noop
}

public sealed record MemoryCandidateOp(
    MemoryOpKind Op,
    string Category,
    string SubjectKey,
    string Title,
    string Content,
    double Confidence,
    string Scope = MemoryScopes.Workspace,
    string? TargetMemoryId = null,
    string? EffectiveDate = null,
    string? EvidenceJson = null);

public sealed record MemoryExtractionJob(
    string SessionId,
    string TurnId,
    string? WorkspaceId,
    string UserMessage,
    string AssistantMessage,
    DateTimeOffset Timestamp,
    IReadOnlyList<string>? ToolSummaries = null);

public sealed record DreamingConsolidationResult(
    int RelativeDatesNormalized,
    int StalePathsMarked,
    int DuplicatesMerged,
    int ColdMemoriesArchived);

/// <summary>
/// Asynchronous background worker consuming bounded Channel&lt;MemoryExtractionJob&gt; items,
/// enforcing C# confidence/secret/PII/per-turn-cap gates, executing ADD/UPDATE/SUPERSEDE/NOOP,
/// and performing periodic Dreaming consolidation (relative date normalization, stale path flagging,
/// deduplication, and 90-day cold archival).
/// </summary>
public sealed partial class MemoryExtractionWorker : IAsyncDisposable, IDisposable
{
    public const int DefaultChannelCapacity = 64;
    public const double MinConfidence = 0.6;
    public const int MaxPersistedPerTurn = 5;
    public const int ColdArchiveDays = 90;
    public static readonly TimeSpan DefaultShutdownTimeout = TimeSpan.FromSeconds(3);

    private readonly MemoryService _memory;
    private readonly Func<MemoryExtractionJob, CancellationToken, Task<IReadOnlyList<MemoryCandidateOp>>> _extractor;
    private readonly Channel<MemoryExtractionJob> _channel;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _workerTask;
    private readonly TimeSpan _shutdownTimeout;
    private readonly object _idleGate = new();
    private int _pendingJobs;
    private TaskCompletionSource _idleTcs = CreateCompletedTcs();
    private int _disposed;
    private int _processedJobsCount;
    private int _persistedOpsCount;
    private int _rejectedOpsCount;

    public MemoryExtractionWorker(
        MemoryService memory,
        Func<MemoryExtractionJob, CancellationToken, Task<IReadOnlyList<MemoryCandidateOp>>>? extractor = null,
        int channelCapacity = DefaultChannelCapacity,
        TimeSpan? shutdownTimeout = null)
    {
        _memory = memory ?? throw new ArgumentNullException(nameof(memory));
        _extractor = extractor ?? ((_, _) => Task.FromResult<IReadOnlyList<MemoryCandidateOp>>([]));
        _shutdownTimeout = shutdownTimeout is { TotalMilliseconds: > 0 } st ? st : DefaultShutdownTimeout;

        var capacity = Math.Clamp(channelCapacity, 1, 1024);
        _channel = Channel.CreateBounded<MemoryExtractionJob>(
            new BoundedChannelOptions(capacity)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = false
            },
            itemDropped: _ => MarkJobCompleted());

        _workerTask = Task.Run(RunLoopAsync);
    }

    public int ProcessedJobsCount => Volatile.Read(ref _processedJobsCount);
    public int PersistedOpsCount => Volatile.Read(ref _persistedOpsCount);
    public int RejectedOpsCount => Volatile.Read(ref _rejectedOpsCount);

    public bool TryEnqueue(MemoryExtractionJob job)
    {
        ArgumentNullException.ThrowIfNull(job);
        if (Volatile.Read(ref _disposed) != 0)
        {
            return false;
        }

        lock (_idleGate)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return false;
            }

            _pendingJobs++;
            if (_idleTcs.Task.IsCompleted)
            {
                _idleTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            if (!_channel.Writer.TryWrite(job))
            {
                MarkJobCompletedLocked();
                return false;
            }

            return true;
        }
    }

    public ValueTask<bool> EnqueueAsync(MemoryExtractionJob job, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return ValueTask.FromResult(TryEnqueue(job));
    }

    public async Task WaitForIdleAsync(CancellationToken ct = default)
    {
        Task waitTask;
        lock (_idleGate)
        {
            waitTask = _pendingJobs == 0 ? Task.CompletedTask : _idleTcs.Task;
        }

        await waitTask.WaitAsync(ct).ConfigureAwait(false);
    }

    public static bool ContainsSensitiveData(string? text, out string? reason)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            reason = null;
            return false;
        }

        if (OpenAiOrApiKeyRegex().IsMatch(text))
        {
            reason = "secret:sk_token";
            return true;
        }

        if (GitHubTokenRegex().IsMatch(text))
        {
            reason = "secret:github_token";
            return true;
        }

        if (SlackTokenRegex().IsMatch(text))
        {
            reason = "secret:slack_token";
            return true;
        }

        if (AwsAccessKeyRegex().IsMatch(text))
        {
            reason = "secret:aws_access_key";
            return true;
        }

        if (PrivateKeyPemRegex().IsMatch(text))
        {
            reason = "secret:private_key";
            return true;
        }

        if (JwtTokenRegex().IsMatch(text))
        {
            reason = "secret:jwt_token";
            return true;
        }

        if (UriCredentialsRegex().IsMatch(text))
        {
            reason = "secret:uri_credentials";
            return true;
        }

        if (CredentialAssignmentRegex().IsMatch(text) || ChineseCredentialAssignmentRegex().IsMatch(text))
        {
            reason = "secret:credential_assignment";
            return true;
        }

        if (BearerTokenRegex().IsMatch(text))
        {
            reason = "secret:bearer_token";
            return true;
        }

        if (ChineseIdCardRegex().IsMatch(text))
        {
            reason = "pii:chinese_id_card";
            return true;
        }

        if (BankCardNumberRegex().IsMatch(text))
        {
            reason = "pii:bank_card_number";
            return true;
        }

        if (ChineseMobilePhoneRegex().IsMatch(text))
        {
            reason = "pii:chinese_mobile_phone";
            return true;
        }

        reason = null;
        return false;
    }

    public Task<DreamingConsolidationResult> RunDreamingConsolidationAsync(
        string? workspaceId = null,
        CancellationToken ct = default)
        => RunDreamingConsolidationAsync(workspaceId, nowOverride: null, pathExistsOverride: null, ct);

    internal Task<DreamingConsolidationResult> RunDreamingConsolidationAsync(
        string? workspaceId,
        DateTimeOffset? nowOverride,
        Func<string, bool>? pathExistsOverride,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        var now = nowOverride ?? DateTimeOffset.Now;
        var pathExists = pathExistsOverride ?? DefaultPathExists;

        var relativeDatesNormalized = 0;
        var stalePathsMarked = 0;
        var duplicatesMerged = 0;
        var coldArchived = 0;

        var activeRecords = _memory.ListEvolutionRecords(workspaceId, MemoryStatuses.Active);

        // 1. Normalize relative dates (skip evergreen rule/profile memories) + check stale file path pointers
        var updatedPass = new List<MemoryEvolutionRecord>(activeRecords.Count);
        foreach (var record in activeRecords)
        {
            ct.ThrowIfCancellationRequested();
            var current = record;

            var isEvergreenCategory =
                string.Equals(current.Category, CanonicalMemoryCategories.FeedbackRule, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(current.Category, CanonicalMemoryCategories.UserProfile, StringComparison.OrdinalIgnoreCase);

            if (!isEvergreenCategory)
            {
                var (normalizedContent, resolvedDate, dateChanged) = NormalizeRelativeDates(current.Content, current.CreatedAt);
                if (dateChanged)
                {
                    relativeDatesNormalized++;
                    current = current with
                    {
                        Content = normalizedContent,
                        EffectiveDate = string.IsNullOrWhiteSpace(current.EffectiveDate) ? resolvedDate : current.EffectiveDate,
                        SearchTokens = MemoryService.BuildSearchTokens(current.Title, normalizedContent, current.SubjectKey),
                        UpdatedAt = now
                    };
                    _memory.SaveEvolutionRecord(current);
                }
            }

            if (current.Category is CanonicalMemoryCategories.EntityReference or CanonicalMemoryCategories.ProjectContext)
            {
                var missingPaths = FindMissingRootedPaths(current.Content, pathExists);
                if (missingPaths.Count > 0)
                {
                    stalePathsMarked++;
                    var evidence = JsonSerializer.Serialize(new { stalePaths = missingPaths, checkedAt = now }, RpcJsonOptions.Default);
                    var taggedContent = current.Content.Contains("[stale_path]", StringComparison.OrdinalIgnoreCase)
                        ? current.Content
                        : $"{current.Content} [stale_path]";
                    current = current with
                    {
                        Content = taggedContent,
                        Status = MemoryStatuses.Archived,
                        EvidenceJson = evidence,
                        UpdatedAt = now
                    };
                    _memory.SaveEvolutionRecord(current);
                    continue;
                }
            }

            updatedPass.Add(current);
        }

        // 2. Deduplicate / merge active records with matching normalized Content or SubjectKey
        var groupedByContent = updatedPass
            .GroupBy(BuildContentDedupeKey, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var afterContentDedupe = new List<MemoryEvolutionRecord>();
        foreach (var group in groupedByContent)
        {
            ct.ThrowIfCancellationRequested();
            var ordered = group
                .OrderByDescending(r => r.Confidence)
                .ThenByDescending(r => r.HitCount)
                .ThenByDescending(r => r.UpdatedAt)
                .ThenBy(r => r.Id, StringComparer.Ordinal)
                .ToList();

            var winner = MergeDuplicates(ordered, now, ref duplicatesMerged);
            afterContentDedupe.Add(winner);
        }

        var groupedBySubjectKey = afterContentDedupe
            .GroupBy(BuildSubjectDedupeKey, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var survivors = new List<MemoryEvolutionRecord>();
        foreach (var group in groupedBySubjectKey)
        {
            ct.ThrowIfCancellationRequested();
            var ordered = group
                .OrderByDescending(r => r.Confidence)
                .ThenByDescending(r => r.HitCount)
                .ThenByDescending(r => r.UpdatedAt)
                .ThenBy(r => r.Id, StringComparer.Ordinal)
                .ToList();

            var winner = MergeDuplicates(ordered, now, ref duplicatesMerged);
            survivors.Add(winner);
        }

        // 3. Archive cold memories untouched for > 90 days (never expire evergreen feedback_rule or user_profile)
        var coldCutoff = TimeSpan.FromDays(ColdArchiveDays);
        foreach (var record in survivors)
        {
            ct.ThrowIfCancellationRequested();
            if (string.Equals(record.Category, CanonicalMemoryCategories.FeedbackRule, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(record.Category, CanonicalMemoryCategories.UserProfile, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var lastTouch = record.LastHitAt ?? record.UpdatedAt;
            if (now - lastTouch > coldCutoff)
            {
                if (_memory.ArchiveMemory(record.Id, now))
                {
                    coldArchived++;
                }
            }
        }

        return Task.FromResult(new DreamingConsolidationResult(
            relativeDatesNormalized,
            stalePathsMarked,
            duplicatesMerged,
            coldArchived));
    }

    private async Task RunLoopAsync()
    {
        try
        {
            while (await _channel.Reader.WaitToReadAsync(_cts.Token).ConfigureAwait(false))
            {
                while (_channel.Reader.TryRead(out var job))
                {
                    try
                    {
                        await ProcessJobAsync(job, _cts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (_cts.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch
                    {
                        // Background extraction errors must never crash the worker loop.
                    }
                    finally
                    {
                        Interlocked.Increment(ref _processedJobsCount);
                        MarkJobCompleted();
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Clean shutdown.
        }
        catch (ObjectDisposedException) when (Volatile.Read(ref _disposed) != 0)
        {
            // Clean shutdown after CTS disposal.
        }
    }

    private async Task ProcessJobAsync(MemoryExtractionJob job, CancellationToken ct)
    {
        var candidates = await _extractor(job, ct).ConfigureAwait(false);
        if (candidates is null || candidates.Count == 0)
        {
            return;
        }

        var persistedThisTurn = 0;

        foreach (var op in candidates)
        {
            ct.ThrowIfCancellationRequested();

            if (op.Op == MemoryOpKind.Noop)
            {
                continue;
            }

            if (persistedThisTurn >= MaxPersistedPerTurn)
            {
                Interlocked.Increment(ref _rejectedOpsCount);
                continue;
            }

            if (!ValidateCandidate(op))
            {
                Interlocked.Increment(ref _rejectedOpsCount);
                continue;
            }

            var category = MemoryService.NormalizeCategory(op.Category);
            var scope = MemoryService.ResolveScope(op.Scope, job.WorkspaceId);
            var effectiveWs = scope == MemoryScopes.Global ? null : job.WorkspaceId;
            var subjectKey = string.IsNullOrWhiteSpace(op.SubjectKey)
                ? MemoryService.BuildSubjectKey(category, op.Content)
                : op.SubjectKey.Trim();
            var title = string.IsNullOrWhiteSpace(op.Title)
                ? MemoryService.BuildDefaultTitle(op.Content)
                : op.Title.Trim();
            var content = op.Content.Trim();
            var tokens = MemoryService.BuildSearchTokens(title, content, subjectKey);

            switch (op.Op)
            {
                case MemoryOpKind.Add:
                {
                    var record = new MemoryEvolutionRecord(
                        Id: Guid.NewGuid().ToString("N"),
                        Category: category,
                        Scope: scope,
                        Status: MemoryStatuses.Active,
                        SubjectKey: subjectKey,
                        Title: title,
                        Content: content,
                        Confidence: op.Confidence,
                        WorkspaceId: effectiveWs,
                        SupersededBy: null,
                        EffectiveDate: op.EffectiveDate,
                        EvidenceJson: op.EvidenceJson,
                        HitCount: 0,
                        LastHitAt: null,
                        SearchTokens: tokens,
                        CreatedAt: job.Timestamp,
                        UpdatedAt: job.Timestamp);
                    _memory.SaveEvolutionRecord(record);
                    persistedThisTurn++;
                    Interlocked.Increment(ref _persistedOpsCount);
                    break;
                }

                case MemoryOpKind.Update:
                {
                    var existing = FindTargetRecord(op, subjectKey, scope, effectiveWs);
                    if (existing is not null)
                    {
                        var updated = existing with
                        {
                            Category = category,
                            Title = title,
                            Content = content,
                            Confidence = op.Confidence,
                            EffectiveDate = op.EffectiveDate ?? existing.EffectiveDate,
                            EvidenceJson = op.EvidenceJson ?? existing.EvidenceJson,
                            SearchTokens = tokens,
                            UpdatedAt = job.Timestamp
                        };
                        _memory.SaveEvolutionRecord(updated);
                    }
                    else
                    {
                        var inserted = new MemoryEvolutionRecord(
                            Id: Guid.NewGuid().ToString("N"),
                            Category: category,
                            Scope: scope,
                            Status: MemoryStatuses.Active,
                            SubjectKey: subjectKey,
                            Title: title,
                            Content: content,
                            Confidence: op.Confidence,
                            WorkspaceId: effectiveWs,
                            SupersededBy: null,
                            EffectiveDate: op.EffectiveDate,
                            EvidenceJson: op.EvidenceJson,
                            HitCount: 0,
                            LastHitAt: null,
                            SearchTokens: tokens,
                            CreatedAt: job.Timestamp,
                            UpdatedAt: job.Timestamp);
                        _memory.SaveEvolutionRecord(inserted);
                    }
                    persistedThisTurn++;
                    Interlocked.Increment(ref _persistedOpsCount);
                    break;
                }

                case MemoryOpKind.Supersede:
                {
                    var oldRecord = FindTargetRecord(op, subjectKey, scope, effectiveWs);
                    var replacement = new MemoryEvolutionRecord(
                        Id: Guid.NewGuid().ToString("N"),
                        Category: category,
                        Scope: scope,
                        Status: MemoryStatuses.Active,
                        SubjectKey: subjectKey,
                        Title: title,
                        Content: content,
                        Confidence: op.Confidence,
                        WorkspaceId: effectiveWs,
                        SupersededBy: null,
                        EffectiveDate: op.EffectiveDate,
                        EvidenceJson: op.EvidenceJson,
                        HitCount: 0,
                        LastHitAt: null,
                        SearchTokens: tokens,
                        CreatedAt: job.Timestamp,
                        UpdatedAt: job.Timestamp);

                    if (oldRecord is not null)
                    {
                        _memory.SupersedeMemory(oldRecord.Id, replacement);
                    }
                    else
                    {
                        _memory.SaveEvolutionRecord(replacement);
                    }

                    persistedThisTurn++;
                    Interlocked.Increment(ref _persistedOpsCount);
                    break;
                }
            }
        }
    }

    private MemoryEvolutionRecord? FindTargetRecord(
        MemoryCandidateOp op,
        string subjectKey,
        string scope,
        string? effectiveWorkspaceId)
    {
        if (!string.IsNullOrWhiteSpace(op.TargetMemoryId))
        {
            var byId = _memory.GetEvolutionRecord(op.TargetMemoryId.Trim());
            if (byId is not null &&
                string.Equals(byId.Status, MemoryStatuses.Active, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(byId.Scope, scope, StringComparison.OrdinalIgnoreCase) &&
                (string.Equals(scope, MemoryScopes.Global, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(byId.WorkspaceId, effectiveWorkspaceId, StringComparison.OrdinalIgnoreCase)))
            {
                return byId;
            }
        }

        return _memory.EvolutionStore.FindActiveBySubjectKey(subjectKey, scope, effectiveWorkspaceId);
    }

    private static bool ValidateCandidate(MemoryCandidateOp op)
    {
        if (double.IsNaN(op.Confidence) || double.IsInfinity(op.Confidence) || op.Confidence < MinConfidence)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(op.Content))
        {
            return false;
        }

        if (ContainsSensitiveData(op.Content, out _) ||
            ContainsSensitiveData(op.Title, out _) ||
            ContainsSensitiveData(op.SubjectKey, out _) ||
            ContainsSensitiveData(op.EvidenceJson, out _))
        {
            return false;
        }

        return true;
    }

    private void MarkJobCompleted()
    {
        lock (_idleGate)
        {
            MarkJobCompletedLocked();
        }
    }

    private void MarkJobCompletedLocked()
    {
        if (_pendingJobs > 0)
        {
            _pendingJobs--;
        }

        if (_pendingJobs == 0)
        {
            _idleTcs.TrySetResult();
        }
    }

    private static (string Content, string? ResolvedDate, bool Changed) NormalizeRelativeDates(
        string content,
        DateTimeOffset createdAt)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return (content, null, false);
        }

        var localCreated = TimeZoneInfo.ConvertTime(createdAt, TimeZoneInfo.Local);
        var updated = content;
        string? resolvedDate = null;
        var changed = false;

        var mappings = new (Regex Pattern, int DayOffset)[]
        {
            (DayBeforeDayBeforeYesterdayRegex(), -3),
            (DayBeforeYesterdayRegex(), -2),
            (YesterdayTokenRegex(), -1),
            (TodayTokenRegex(), 0),
            (TomorrowTokenRegex(), 1)
        };

        foreach (var (pattern, offset) in mappings)
        {
            if (pattern.IsMatch(updated))
            {
                var dateStr = localCreated.AddDays(offset).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                updated = pattern.Replace(updated, dateStr);
                resolvedDate ??= dateStr;
                changed = true;
            }
        }

        return (updated, resolvedDate, changed);
    }

    private static List<string> FindMissingRootedPaths(string content, Func<string, bool> pathExists)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return [];
        }

        var missing = new List<string>();
        foreach (Match m in WindowsPathRegex().Matches(content))
        {
            var p = m.Value.TrimEnd('.', ',', ';', ')', ']', '"', '\'');
            if (!pathExists(p))
            {
                missing.Add(p);
            }
        }

        foreach (Match m in UnixKnownRootPathRegex().Matches(content))
        {
            if (IsInsideUrlToken(content, m.Index))
            {
                continue;
            }

            var p = m.Value.TrimEnd('.', ',', ';', ')', ']', '"', '\'');
            if (p.Length >= 4 && !pathExists(p))
            {
                missing.Add(p);
            }
        }

        foreach (Match m in UnixExtensionPathRegex().Matches(content))
        {
            if (IsInsideUrlToken(content, m.Index))
            {
                continue;
            }

            var p = m.Value.TrimEnd('.', ',', ';', ')', ']', '"', '\'');
            if (p.Length < 4 || IsLikelyApiRoute(p))
            {
                continue;
            }

            if (!pathExists(p))
            {
                missing.Add(p);
            }
        }

        return missing.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static bool IsInsideUrlToken(string content, int matchIndex)
    {
        for (var i = matchIndex - 1; i >= 0; i--)
        {
            var ch = content[i];
            if (char.IsWhiteSpace(ch) || ch is '"' or '\'' or '(' or '[' or '<')
            {
                break;
            }

            if (i >= 2 && content[i] == '/' && content[i - 1] == '/' && content[i - 2] == ':')
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsLikelyApiRoute(string path)
        => path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith("/graphql/", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith("/oauth/", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith("/auth/", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith("/webhook/", StringComparison.OrdinalIgnoreCase)
        || ApiVersionPrefixRegex().IsMatch(path);

    private static bool DefaultPathExists(string path)
        => File.Exists(path) || Directory.Exists(path);

    private MemoryEvolutionRecord MergeDuplicates(
        List<MemoryEvolutionRecord> ordered,
        DateTimeOffset now,
        ref int duplicatesMerged)
    {
        var winner = ordered[0];
        if (ordered.Count <= 1)
        {
            return winner;
        }

        var mergedHits = ordered.Sum(r => r.HitCount);
        var maxHitAt = ordered.Max(r => r.LastHitAt);
        winner = winner with
        {
            HitCount = mergedHits,
            LastHitAt = maxHitAt ?? winner.LastHitAt,
            UpdatedAt = now
        };
        _memory.SaveEvolutionRecord(winner);

        for (var i = 1; i < ordered.Count; i++)
        {
            var dup = ordered[i];
            _memory.EvolutionStore.MarkSuperseded(dup.Id, winner.Id, now);
            _memory.SaveEvolutionRecord(dup with
            {
                Status = MemoryStatuses.Superseded,
                SupersededBy = winner.Id,
                UpdatedAt = now
            });
            duplicatesMerged++;
        }

        return winner;
    }

    private static string BuildContentDedupeKey(MemoryEvolutionRecord record)
    {
        var normalizedContent = WhitespaceCollapseRegex().Replace(record.Content.Trim(), " ").ToLowerInvariant();
        return $"{record.Category}|{record.Scope}|{record.WorkspaceId ?? ""}|txt:{normalizedContent}";
    }

    private static string BuildSubjectDedupeKey(MemoryEvolutionRecord record)
    {
        if (string.IsNullOrWhiteSpace(record.SubjectKey))
        {
            return $"id:{record.Id}";
        }

        return $"{record.Category}|{record.Scope}|{record.WorkspaceId ?? ""}|key:{record.SubjectKey.Trim().ToLowerInvariant()}";
    }

    private static TaskCompletionSource CreateCompletedTcs()
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        tcs.SetResult();
        return tcs;
    }

    public void Dispose()
    {
        DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _channel.Writer.TryComplete();

        lock (_idleGate)
        {
            _pendingJobs = 0;
            _idleTcs.TrySetResult();
        }

        try
        {
            var graceWait = TimeSpan.FromMilliseconds(Math.Min(500, Math.Max(50, _shutdownTimeout.TotalMilliseconds / 3)));
            var completed = await Task.WhenAny(_workerTask, Task.Delay(graceWait)).ConfigureAwait(false);
            if (completed != _workerTask)
            {
                await _cts.CancelAsync().ConfigureAwait(false);
                var cancelWait = _shutdownTimeout - graceWait;
                if (cancelWait <= TimeSpan.Zero)
                {
                    cancelWait = TimeSpan.FromMilliseconds(100);
                }

                var afterCancel = await Task.WhenAny(_workerTask, Task.Delay(cancelWait)).ConfigureAwait(false);
                if (afterCancel == _workerTask)
                {
                    await _workerTask.ConfigureAwait(false);
                }
            }
            else
            {
                await _workerTask.ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
        }
        finally
        {
            if (_workerTask.IsCompleted)
            {
                _cts.Dispose();
            }
        }
    }

    [GeneratedRegex(@"(?<![A-Za-z0-9_])sk(?:-(?:proj|ant)-|_(?:live|test)_|-)[A-Za-z0-9_-]{12,}(?![A-Za-z0-9_])")]
    private static partial Regex OpenAiOrApiKeyRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9_])(?:gh[pousr]_[A-Za-z0-9_]{16,}|github_pat_[A-Za-z0-9_]{16,})(?![A-Za-z0-9_])")]
    private static partial Regex GitHubTokenRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9_])xox[baprs]-[A-Za-z0-9-]{10,}(?![A-Za-z0-9_])")]
    private static partial Regex SlackTokenRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9_])AKIA[0-9A-Z]{16}(?![A-Za-z0-9_])")]
    private static partial Regex AwsAccessKeyRegex();

    [GeneratedRegex(@"BEGIN\s+[A-Z0-9 ]*PRIVATE\s+KEY", RegexOptions.IgnoreCase)]
    private static partial Regex PrivateKeyPemRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9_-])eyJ[A-Za-z0-9_-]{8,}\.eyJ[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]*(?![A-Za-z0-9_-])")]
    private static partial Regex JwtTokenRegex();

    [GeneratedRegex(@"://[^/\s:@]+:[^/\s@]+@")]
    private static partial Regex UriCredentialsRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9_])(?:password|passwd|pwd|api[_-]?key|secret|access_token|auth_token|private_key)\s*[:=]\s*\S+", RegexOptions.IgnoreCase)]
    private static partial Regex CredentialAssignmentRegex();

    [GeneratedRegex(@"(?:密码|密钥|口令|私钥)\s*[:：=]\s*\S+")]
    private static partial Regex ChineseCredentialAssignmentRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9_])Bearer\s+[A-Za-z0-9\-._~+/]{12,}=*", RegexOptions.IgnoreCase)]
    private static partial Regex BearerTokenRegex();

    [GeneratedRegex(@"(?<!\d)(?:[1-9]\d{5}(?:18|19|20)\d{2}(?:0[1-9]|1[0-2])(?:0[1-9]|[12]\d|3[01])\d{3}[\dXx]|\d{17}[Xx])(?!\d)")]
    private static partial Regex ChineseIdCardRegex();

    [GeneratedRegex(@"(?<!\d)(?:\d{16,19}|\d{4}(?:[ -]\d{4}){3}(?:[ -]\d{1,3})?)(?!\d)")]
    private static partial Regex BankCardNumberRegex();

    [GeneratedRegex(@"(?<!\d)1[3-9]\d{9}(?!\d)")]
    private static partial Regex ChineseMobilePhoneRegex();

    [GeneratedRegex(@"(?:(?<![A-Za-z0-9_])today(?![A-Za-z0-9_])|今天)", RegexOptions.IgnoreCase)]
    private static partial Regex TodayTokenRegex();

    [GeneratedRegex(@"(?:(?<![A-Za-z0-9_])yesterday(?![A-Za-z0-9_])|昨天)", RegexOptions.IgnoreCase)]
    private static partial Regex YesterdayTokenRegex();

    [GeneratedRegex(@"大前天")]
    private static partial Regex DayBeforeDayBeforeYesterdayRegex();

    [GeneratedRegex(@"(?<!大)前天")]
    private static partial Regex DayBeforeYesterdayRegex();

    [GeneratedRegex(@"(?:(?<![A-Za-z0-9_])tomorrow(?![A-Za-z0-9_])|明天)", RegexOptions.IgnoreCase)]
    private static partial Regex TomorrowTokenRegex();

    [GeneratedRegex(@"[A-Za-z]:[\\/][^\s""'<>|]+")]
    private static partial Regex WindowsPathRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9:/])/(?:Users|home|var|tmp|opt|etc|usr|root|srv|mnt|media|Volumes|Library|Applications)/(?:[\w.-]+/)*[\w.-]+")]
    private static partial Regex UnixKnownRootPathRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9:/])/[\w.-]+(?:/[\w.-]+)+\.[A-Za-z][A-Za-z0-9]{0,9}(?![A-Za-z0-9_])")]
    private static partial Regex UnixExtensionPathRegex();

    [GeneratedRegex(@"^/v\d+/", RegexOptions.IgnoreCase)]
    private static partial Regex ApiVersionPrefixRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceCollapseRegex();
}
