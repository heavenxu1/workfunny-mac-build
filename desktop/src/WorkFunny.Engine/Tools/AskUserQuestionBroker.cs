using WorkFunny.Contracts.Dto;
using WorkFunny.Contracts.Protocol;

namespace WorkFunny.Engine.Tools;

/// <summary>
/// Thread-safe FIFO interactive user clarification broker for ask_user_question.
/// Concurrent requests emit independent events without overwriting or deadlocking,
/// and non-interactive or dont_ask modes fail-closed immediately.
/// </summary>
public sealed class AskUserQuestionBroker : IDisposable
{
    public const int MaxTextLength = 4000;
    public static readonly TimeSpan DefaultQuestionTimeout = TimeSpan.FromMinutes(10);

    private sealed record PendingEntry(
        string RequestId,
        string SessionId,
        IReadOnlyList<UserQuestionItem> Questions,
        TaskCompletionSource<UserQuestionAnswerResult> Tcs,
        LinkedListNode<string> FifoNode);

    private readonly object _sync = new();
    private readonly Dictionary<string, PendingEntry> _pending = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _fifoOrder = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly TimeSpan _defaultTimeout;
    private bool _disposed;

    public AskUserQuestionBroker(TimeSpan? defaultTimeout = null)
    {
        _defaultTimeout = defaultTimeout is { } t && t > TimeSpan.Zero ? t : DefaultQuestionTimeout;
    }

    public event Action<RpcEvent>? EventEmitted;

    public int PendingCount
    {
        get
        {
            lock (_sync)
            {
                return _pending.Count;
            }
        }
    }

    public IReadOnlyList<string> GetPendingRequestIds()
    {
        lock (_sync)
        {
            return _fifoOrder.ToArray();
        }
    }

    public async Task<UserQuestionAnswerResult> AskAsync(
        string sessionId,
        string turnId,
        IReadOnlyList<UserQuestionItem> questions,
        string permissionMode = PermissionModes.Default,
        bool nonInteractive = false,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (questions is null || questions.Count == 0)
        {
            throw new ToolExecutionException(
                ToolErrorCode.SCHEMA_VALIDATION,
                retryable: true,
                summary: "ask_user_question requires at least one question.");
        }

        var normalizedQuestions = new List<UserQuestionItem>(questions.Count);
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < questions.Count; i++)
        {
            var q = questions[i];
            if (q is null || string.IsNullOrWhiteSpace(q.Title))
            {
                throw new ToolExecutionException(
                    ToolErrorCode.SCHEMA_VALIDATION,
                    retryable: true,
                    summary: $"Question at index {i} must have a non-empty title.");
            }

            var id = string.IsNullOrWhiteSpace(q.Id) ? $"q{i + 1}" : q.Id.Trim();
            if (!seenIds.Add(id))
            {
                throw new ToolExecutionException(
                    ToolErrorCode.SCHEMA_VALIDATION,
                    retryable: true,
                    summary: $"Duplicate question id '{id}' in ask_user_question.");
            }

            normalizedQuestions.Add(q with { Id = id, Title = q.Title.Trim() });
        }

        var normalizedMode = PermissionModes.Normalize(permissionMode);
        if (nonInteractive || normalizedMode == PermissionModes.DontAsk)
        {
            throw new ToolExecutionException(
                ToolErrorCode.PERMISSION_DENIED,
                retryable: false,
                summary: "ask_user_question cannot block for user input in non-interactive or dont_ask mode.",
                diagnostics: $"nonInteractive={nonInteractive}, permissionMode={normalizedMode}",
                nextAction: "Proceed using explicit defaults or report the missing decision without blocking.");
        }

        var eventHandler = EventEmitted;
        if (eventHandler is null)
        {
            throw new ToolExecutionException(
                ToolErrorCode.SCHEMA_VALIDATION,
                retryable: false,
                summary: "No UI event listener is attached for ask_user_question.");
        }

        var requestId = Guid.NewGuid().ToString("N");
        var tcs = new TaskCompletionSource<UserQuestionAnswerResult>(TaskCreationOptions.RunContinuationsAsynchronously);

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var node = _fifoOrder.AddLast(requestId);
            _pending[requestId] = new PendingEntry(requestId, sessionId ?? string.Empty, normalizedQuestions, tcs, node);
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
        timeoutCts.CancelAfter(_defaultTimeout);
        using var reg = timeoutCts.Token.Register(() =>
        {
            if (ct.IsCancellationRequested)
            {
                tcs.TrySetCanceled(ct);
            }
            else if (_disposeCts.IsCancellationRequested)
            {
                tcs.TrySetCanceled(_disposeCts.Token);
            }
            else
            {
                tcs.TrySetException(new ToolExecutionException(
                    ToolErrorCode.TRANSIENT_IO,
                    retryable: true,
                    summary: "ask_user_question timed out waiting for user input.",
                    nextAction: "Retry or proceed using safe explicit defaults."));
            }
        });

        try
        {
            eventHandler.Invoke(RpcEvent.Create(
                "chat.userQuestionRequest",
                new UserQuestionRequestEvent(
                    requestId,
                    sessionId ?? string.Empty,
                    turnId,
                    normalizedQuestions)));

            return await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            RemovePending(requestId);
        }
    }

    public bool SubmitAnswer(UserQuestionAnswerRequest request, string? expectedSessionId = null)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.RequestId))
        {
            return false;
        }

        if (request.Note is not null && request.Note.Length > MaxTextLength)
        {
            return false;
        }

        PendingEntry? entry;
        lock (_sync)
        {
            if (_disposed || !_pending.TryGetValue(request.RequestId, out entry))
            {
                return false;
            }

            if (!string.IsNullOrWhiteSpace(expectedSessionId) &&
                !string.Equals(entry.SessionId, expectedSessionId.Trim(), StringComparison.Ordinal))
            {
                return false;
            }

            if (!ValidateSubmission(entry.Questions, request))
            {
                return false;
            }

            _pending.Remove(request.RequestId);
            _fifoOrder.Remove(entry.FifoNode);
        }

        var result = new UserQuestionAnswerResult(
            request.RequestId,
            request.Cancelled,
            request.Answers ?? new Dictionary<string, IReadOnlyList<string>>(),
            request.CustomInputs ?? new Dictionary<string, string>(),
            request.Note);
        return entry.Tcs.TrySetResult(result);
    }

    private static bool ValidateSubmission(IReadOnlyList<UserQuestionItem> questions, UserQuestionAnswerRequest request)
    {
        if (request.Cancelled)
        {
            return true;
        }

        var byId = new Dictionary<string, UserQuestionItem>(questions.Count, StringComparer.Ordinal);
        foreach (var q in questions)
        {
            byId[q.Id] = q;
        }

        if (request.Answers is not null)
        {
            foreach (var (qId, selected) in request.Answers)
            {
                if (!byId.TryGetValue(qId, out var q) || selected is null)
                {
                    return false;
                }

                if (!q.AllowMultiple && selected.Count > 1)
                {
                    return false;
                }

                foreach (var val in selected)
                {
                    if (val is null || val.Length > MaxTextLength)
                    {
                        return false;
                    }

                    if (!q.AllowCustomInput && q.Options is { Count: > 0 } && !MatchesOption(q.Options, val))
                    {
                        return false;
                    }
                }
            }
        }

        if (request.CustomInputs is not null)
        {
            foreach (var (qId, customText) in request.CustomInputs)
            {
                if (!byId.TryGetValue(qId, out var q))
                {
                    return false;
                }

                if (!q.AllowCustomInput && !string.IsNullOrWhiteSpace(customText))
                {
                    return false;
                }

                if (customText is not null && customText.Length > MaxTextLength)
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static bool MatchesOption(IReadOnlyList<UserQuestionOption> options, string candidate)
    {
        foreach (var opt in options)
        {
            if (string.Equals(opt.Label, candidate, StringComparison.Ordinal) ||
                (!string.IsNullOrWhiteSpace(opt.Value) && string.Equals(opt.Value, candidate, StringComparison.Ordinal)))
            {
                return true;
            }
        }

        return false;
    }

    private void RemovePending(string requestId)
    {
        lock (_sync)
        {
            if (_pending.Remove(requestId, out var removed))
            {
                _fifoOrder.Remove(removed.FifoNode);
            }
        }
    }

    public void Dispose()
    {
        List<PendingEntry> remaining;
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            remaining = _pending.Values.ToList();
            _pending.Clear();
            _fifoOrder.Clear();
        }

        try
        {
            _disposeCts.Cancel();
        }
        catch
        {
            // Ignore cancellation errors on dispose.
        }

        foreach (var entry in remaining)
        {
            entry.Tcs.TrySetCanceled();
        }

        _disposeCts.Dispose();
    }
}
