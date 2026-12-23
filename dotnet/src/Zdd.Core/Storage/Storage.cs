using System.Collections.Concurrent;

namespace Zdd.Core.Storage;

public sealed class ConversationAccessDeniedException(string conversationId)
    : Exception($"Conversation '{conversationId}' belongs to another user.");

/// <summary>会話履歴。確定済みの発話を順序番号付きで保存する。</summary>
public interface IConversationStore
{
    /// <summary>会話を作成する。既存なら所有者を検証し、他人の会話なら例外にする。</summary>
    Task EnsureAsync(string conversationId, string ownerId, CancellationToken ct);
    Task<IReadOnlyList<ConversationItem>> GetItemsAsync(string conversationId, int maxItems, CancellationToken ct);
    Task<IReadOnlyList<ConversationItem>> GetPageAsync(string conversationId, long? beforeSeq, int maxItems, CancellationToken ct);
    Task<IReadOnlyList<ConversationSummary>> ListAsync(string ownerId, CancellationToken ct);
    Task<bool> ExistsAsync(string conversationId, string ownerId, CancellationToken ct);
    Task<long> AppendAsync(string conversationId, string role, string text, CancellationToken ct);
    Task<long> AppendOnceAsync(string conversationId, string eventId, string role, string text, CancellationToken ct);
}

internal static class ConversationEventId
{
    public static void Validate(string eventId)
    {
        if (eventId.Length is < 1 or > 128 ||
            eventId.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_'))
            throw new ArgumentException("Invalid conversation event ID.", nameof(eventId));
    }

    public static void Verify(string storedRole, string storedText, string role, string text)
    {
        if (storedRole != role || storedText != text)
            throw new InvalidOperationException("Conversation event ID was reused with different content.");
    }
}

/// <summary>セッション台帳。リリース制御が旧リビジョンのアクティブ数を数える。</summary>
public interface ISessionRegistry
{
    Task UpsertAsync(SessionRecord record, CancellationToken ct);
    Task<SessionRecord?> GetAsync(string app, string sessionId, CancellationToken ct);
    Task<IReadOnlyList<SessionRecord>> ListAsync(string app, CancellationToken ct);
}

public interface ISidebandOwnerLeaseStore
{
    Task CreateAsync(SidebandOwnerLease lease, CancellationToken ct);
    Task<SidebandOwnerLease?> GetAsync(string app, string sessionId, CancellationToken ct);
    Task<bool> RenewAsync(string app, string sessionId, string ownerId, DateTimeOffset now, DateTimeOffset leaseUntil, CancellationToken ct);
}

public interface IToolOperationCheckpointStore
{
    Task<(ToolOperationCheckpoint Checkpoint, bool Created)> BeginAsync(ToolOperationCheckpoint checkpoint, CancellationToken ct);
    Task CompleteAsync(string conversationId, string callId, string output, CancellationToken ct);
    Task MarkUnknownAsync(string conversationId, string callId, CancellationToken ct);
    Task AcknowledgeOutputAsync(string conversationId, string callId, CancellationToken ct);
    Task<IReadOnlyList<ToolOperationCheckpoint>> GetUnresolvedAsync(string conversationId, CancellationToken ct);
    Task<IReadOnlyList<ToolOperationCheckpoint>> GetPendingDeliveryAsync(string conversationId, CancellationToken ct);
}

internal static class ToolCheckpointState
{
    public static ToolOperationCheckpoint Complete(ToolOperationCheckpoint current, string output)
    {
        if (current.State == "completed")
        {
            if (current.Output != output) throw new InvalidOperationException("Completed tool result cannot be replaced.");
            return current;
        }
        return current with { State = "completed", Output = output, UpdatedAt = DateTimeOffset.UtcNow };
    }

    public static ToolOperationCheckpoint Unknown(ToolOperationCheckpoint current) =>
        current.State == "completed" ? current : current with { State = "unknown", UpdatedAt = DateTimeOffset.UtcNow };

    public static ToolOperationCheckpoint Acknowledge(ToolOperationCheckpoint current) =>
        current.State != "completed" ? throw new InvalidOperationException("Cannot acknowledge an incomplete tool result.")
            : current with { OutputAcknowledged = true, UpdatedAt = DateTimeOffset.UtcNow };
}

/// <summary>リビジョンごとの drain 状態。</summary>
public interface IRevisionStateStore
{
    Task<RevisionState?> GetAsync(string app, string revision, CancellationToken ct);
    Task SetAsync(RevisionState state, CancellationToken ct);
    Task<IReadOnlyList<RevisionState>> ListAsync(string app, CancellationToken ct);
}

public sealed class InMemoryConversationStore : IConversationStore
{
    readonly ConcurrentDictionary<string, (string Owner, List<ConversationItem> Items)> _data = new();
    readonly ConcurrentDictionary<(string Conversation, string Event), long> _events = new();

    public Task EnsureAsync(string conversationId, string ownerId, CancellationToken ct)
    {
        var entry = _data.GetOrAdd(conversationId, _ => (ownerId, []));
        if (entry.Owner != ownerId) throw new ConversationAccessDeniedException(conversationId);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<ConversationItem>> GetItemsAsync(string conversationId, int maxItems, CancellationToken ct)
    {
        if (!_data.TryGetValue(conversationId, out var entry)) return Task.FromResult<IReadOnlyList<ConversationItem>>([]);
        lock (entry.Items) return Task.FromResult<IReadOnlyList<ConversationItem>>(entry.Items.TakeLast(maxItems).ToList());
    }

    public Task<IReadOnlyList<ConversationItem>> GetPageAsync(string conversationId, long? beforeSeq, int maxItems, CancellationToken ct)
    {
        if (!_data.TryGetValue(conversationId, out var entry)) return Task.FromResult<IReadOnlyList<ConversationItem>>([]);
        lock (entry.Items)
            return Task.FromResult<IReadOnlyList<ConversationItem>>(entry.Items.Where(i => beforeSeq is null || i.Seq < beforeSeq).TakeLast(maxItems).ToList());
    }

    public Task<bool> ExistsAsync(string conversationId, string ownerId, CancellationToken ct)
    {
        if (!_data.TryGetValue(conversationId, out var entry)) return Task.FromResult(false);
        if (entry.Owner != ownerId) throw new ConversationAccessDeniedException(conversationId);
        return Task.FromResult(true);
    }

    public Task<IReadOnlyList<ConversationSummary>> ListAsync(string ownerId, CancellationToken ct)
    {
        var result = new List<ConversationSummary>();
        foreach (var (id, entry) in _data)
        {
            if (entry.Owner != ownerId) continue;
            lock (entry.Items) result.Add(new(id, entry.Items.LastOrDefault()?.Timestamp));
        }
        return Task.FromResult<IReadOnlyList<ConversationSummary>>(result.OrderByDescending(c => c.UpdatedAt).ThenBy(c => c.ConversationId).ToList());
    }

    public Task<long> AppendAsync(string conversationId, string role, string text, CancellationToken ct)
    {
        var entry = _data.GetOrAdd(conversationId, _ => ("", []));
        lock (entry.Items)
        {
            var seq = entry.Items.Count + 1;
            entry.Items.Add(new ConversationItem(seq, role, text, DateTimeOffset.UtcNow));
            return Task.FromResult((long)seq);
        }
    }

    public Task<long> AppendOnceAsync(string conversationId, string eventId, string role, string text, CancellationToken ct)
    {
        ConversationEventId.Validate(eventId);
        var entry = _data.GetOrAdd(conversationId, _ => ("", []));
        lock (entry.Items)
        {
            if (_events.TryGetValue((conversationId, eventId), out var prior))
            {
                var existing = entry.Items.Single(i => i.Seq == prior);
                ConversationEventId.Verify(existing.Role, existing.Text, role, text);
                return Task.FromResult(prior);
            }
            var seq = entry.Items.Count + 1;
            entry.Items.Add(new ConversationItem(seq, role, text, DateTimeOffset.UtcNow));
            _events[(conversationId, eventId)] = seq;
            return Task.FromResult((long)seq);
        }
    }
}

public sealed class InMemorySessionRegistry : ISessionRegistry
{
    readonly ConcurrentDictionary<(string App, string Id), SessionRecord> _data = new();

    public Task UpsertAsync(SessionRecord record, CancellationToken ct)
    {
        _data[(record.App, record.SessionId)] = record;
        return Task.CompletedTask;
    }

    public Task<SessionRecord?> GetAsync(string app, string sessionId, CancellationToken ct) =>
        Task.FromResult(_data.TryGetValue((app, sessionId), out var r) ? r : null);

    public Task<IReadOnlyList<SessionRecord>> ListAsync(string app, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<SessionRecord>>(_data.Values.Where(r => r.App == app).ToList());
}

public sealed class InMemorySidebandOwnerLeaseStore : ISidebandOwnerLeaseStore
{
    readonly ConcurrentDictionary<(string App, string Id), SidebandOwnerLease> _data = new();

    public Task CreateAsync(SidebandOwnerLease lease, CancellationToken ct)
    {
        if (!_data.TryAdd((lease.App, lease.SessionId), lease))
            throw new InvalidOperationException("Sideband owner lease already exists.");
        return Task.CompletedTask;
    }

    public Task<SidebandOwnerLease?> GetAsync(string app, string sessionId, CancellationToken ct) =>
        Task.FromResult(_data.TryGetValue((app, sessionId), out var lease) ? lease : null);

    public Task<bool> RenewAsync(string app, string sessionId, string ownerId, DateTimeOffset now, DateTimeOffset leaseUntil, CancellationToken ct)
    {
        var key = (app, sessionId);
        while (_data.TryGetValue(key, out var current))
        {
            if (current.OwnerId != ownerId || current.LeaseUntil <= now) return Task.FromResult(false);
            if (_data.TryUpdate(key, current with { LeaseUntil = leaseUntil }, current)) return Task.FromResult(true);
        }
        return Task.FromResult(false);
    }
}

public sealed class InMemoryToolOperationCheckpointStore : IToolOperationCheckpointStore
{
    readonly ConcurrentDictionary<(string Conversation, string Call), ToolOperationCheckpoint> _data = new();

    public Task<(ToolOperationCheckpoint Checkpoint, bool Created)> BeginAsync(ToolOperationCheckpoint checkpoint, CancellationToken ct)
    {
        var key = (checkpoint.ConversationId, checkpoint.CallId);
        var created = _data.TryAdd(key, checkpoint);
        var stored = _data[key];
        if (stored.ToolName != checkpoint.ToolName || stored.Arguments != checkpoint.Arguments)
            throw new InvalidOperationException("Tool call ID was reused with different input.");
        return Task.FromResult((stored, created));
    }

    public Task CompleteAsync(string conversationId, string callId, string output, CancellationToken ct) =>
        UpdateAsync(conversationId, callId, c => ToolCheckpointState.Complete(c, output));

    public Task MarkUnknownAsync(string conversationId, string callId, CancellationToken ct) =>
        UpdateAsync(conversationId, callId, ToolCheckpointState.Unknown);

    public Task AcknowledgeOutputAsync(string conversationId, string callId, CancellationToken ct) =>
        UpdateAsync(conversationId, callId, ToolCheckpointState.Acknowledge);

    Task UpdateAsync(string conversationId, string callId, Func<ToolOperationCheckpoint, ToolOperationCheckpoint> update)
    {
        var key = (conversationId, callId);
        while (_data.TryGetValue(key, out var current))
            if (_data.TryUpdate(key, update(current), current)) return Task.CompletedTask;
        throw new InvalidOperationException("Tool operation checkpoint was not initialized.");
    }

    public Task<IReadOnlyList<ToolOperationCheckpoint>> GetUnresolvedAsync(string conversationId, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<ToolOperationCheckpoint>>(_data.Values
            .Where(c => c.ConversationId == conversationId && c.State is "running" or "unknown")
            .OrderBy(c => c.UpdatedAt).ToList());

    public Task<IReadOnlyList<ToolOperationCheckpoint>> GetPendingDeliveryAsync(string conversationId, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<ToolOperationCheckpoint>>(_data.Values
            .Where(c => c.ConversationId == conversationId && c.State == "completed" && !c.OutputAcknowledged)
            .OrderBy(c => c.UpdatedAt).ToList());
}

public sealed class InMemoryRevisionStateStore : IRevisionStateStore
{
    readonly ConcurrentDictionary<(string App, string Revision), RevisionState> _data = new();

    public Task<RevisionState?> GetAsync(string app, string revision, CancellationToken ct) =>
        Task.FromResult(_data.TryGetValue((app, revision), out var s) ? s : null);

    public Task SetAsync(RevisionState state, CancellationToken ct)
    {
        _data[(state.App, state.Revision)] = state;
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<RevisionState>> ListAsync(string app, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<RevisionState>>(_data.Values.Where(s => s.App == app).ToList());
}
