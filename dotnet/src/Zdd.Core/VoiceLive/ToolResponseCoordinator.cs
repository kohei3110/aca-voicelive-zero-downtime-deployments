namespace Zdd.Core.VoiceLive;

/// <summary>Waits for the active response and all its tools before requesting a continuation.</summary>
internal sealed class ToolResponseCoordinator(Func<object, CancellationToken, Task> send)
{
    sealed record Call(string Id)
    {
        public string? Output { get; set; }
    }

    readonly SemaphoreSlim _gate = new(1, 1);
    readonly List<Call> _calls = [];
    readonly HashSet<string> _seen = [];
    readonly HashSet<string> _completedCalls = [];
    bool _responseActive;
    bool _continuationRequested;
    volatile bool _hasPending;

    public bool HasPending => _hasPending;

    public async Task ResponseCreatedAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_continuationRequested && _calls.Count == 0) _hasPending = false;
            _responseActive = true;
            _continuationRequested = false;
        }
        finally { _gate.Release(); }
    }

    public async Task<bool> RegisterAsync(string callId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(callId)) throw new InvalidOperationException("Tool call ID is missing.");
        await _gate.WaitAsync(ct);
        try
        {
            if (!_seen.Add(callId)) return false;
            if (!_completedCalls.Contains(callId)) _responseActive = true;
            _calls.Add(new Call(callId));
            _hasPending = true;
            return true;
        }
        finally { _gate.Release(); }
    }

    public async Task CompleteAsync(string callId, string output, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var call = _calls.Single(c => c.Id == callId);
            if (call.Output is not null) throw new InvalidOperationException($"Tool call already completed: {callId}");
            call.Output = output;
            await ContinueIfReadyAsync(ct);
        }
        finally { _gate.Release(); }
    }

    public async Task ResponseDoneAsync(CancellationToken ct, IReadOnlyList<string>? completedCallIds = null)
    {
        await _gate.WaitAsync(ct);
        try
        {
            foreach (var id in completedCallIds ?? [])
                if (!_seen.Contains(id) || _calls.Any(c => c.Id == id)) _completedCalls.Add(id);
            _responseActive = false;
            _continuationRequested = false;
            await ContinueIfReadyAsync(ct);
        }
        finally { _gate.Release(); }
    }

    async Task ContinueIfReadyAsync(CancellationToken ct)
    {
        if (_responseActive || _continuationRequested || _calls.Count == 0 || _calls.Any(c => c.Output is null) ||
            _completedCalls.Any(id => !_seen.Contains(id))) return;
        foreach (var call in _calls)
            await send(SessionSettings.FunctionCallOutput(call.Id, call.Output!), ct);
        _completedCalls.ExceptWith(_calls.Select(c => c.Id));
        _calls.Clear();
        _continuationRequested = true;
        await send(SessionSettings.ResponseCreate(), ct);
    }
}
