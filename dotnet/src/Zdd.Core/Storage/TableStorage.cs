using Azure;
using Azure.Core;
using Azure.Data.Tables;
using Microsoft.Extensions.Hosting;

namespace Zdd.Core.Storage;

/// <summary>
/// Azure Table Storage 実装。会話は PK=会話ID、RK="_meta" がメタ、RK=連番（10 桁）が発話。
/// 連番の採番と発話の追加は、メタ行の ETag 条件付きトランザクションで一体化する。
/// </summary>
public sealed class TableConversationStore(TableServiceClient service) : IConversationStore
{
    const string Meta = "_meta";
    readonly TableClient _table = service.GetTableClient("conversations");

    public async Task EnsureAsync(string conversationId, string ownerId, CancellationToken ct)
    {
        var existing = await GetMetaAsync(conversationId, ct);
        if (existing is null)
        {
            var entity = new TableEntity(conversationId, Meta) { ["OwnerId"] = ownerId, ["NextSeq"] = 1L };
            try { await _table.AddEntityAsync(entity, ct); return; }
            catch (RequestFailedException e) when (e.Status == 409) { existing = await GetMetaAsync(conversationId, ct); }
        }
        if (existing?.GetString("OwnerId") != ownerId) throw new ConversationAccessDeniedException(conversationId);
    }

    public async Task<IReadOnlyList<ConversationItem>> GetItemsAsync(string conversationId, int maxItems, CancellationToken ct)
    {
        var items = new List<ConversationItem>();
        var filter = $"PartitionKey eq '{Escape(conversationId)}' and RowKey ge '0' and RowKey lt ':'";
        await foreach (var e in _table.QueryAsync<TableEntity>(filter, cancellationToken: ct))
            items.Add(new ConversationItem(long.Parse(e.RowKey), e.GetString("Role") ?? "", e.GetString("Text") ?? "", e.Timestamp ?? DateTimeOffset.UtcNow));
        return items.OrderBy(i => i.Seq).TakeLast(maxItems).ToList();
    }

    public async Task<IReadOnlyList<ConversationItem>> GetPageAsync(string conversationId, long? beforeSeq, int maxItems, CancellationToken ct)
    {
        var end = beforeSeq is null ? ":" : beforeSeq.Value.ToString("D10");
        var filter = $"PartitionKey eq '{Escape(conversationId)}' and RowKey ge '0' and RowKey lt '{end}'";
        var items = new Queue<ConversationItem>();
        await foreach (var e in _table.QueryAsync<TableEntity>(filter, cancellationToken: ct))
        {
            items.Enqueue(new ConversationItem(long.Parse(e.RowKey), e.GetString("Role") ?? "", e.GetString("Text") ?? "", e.Timestamp ?? DateTimeOffset.UtcNow));
            if (items.Count > maxItems) items.Dequeue();
        }
        return items.ToList();
    }

    public async Task<bool> ExistsAsync(string conversationId, string ownerId, CancellationToken ct)
    {
        var meta = await GetMetaAsync(conversationId, ct);
        if (meta is null) return false;
        if (meta.GetString("OwnerId") != ownerId) throw new ConversationAccessDeniedException(conversationId);
        return true;
    }

    public async Task<IReadOnlyList<ConversationSummary>> ListAsync(string ownerId, CancellationToken ct)
    {
        var result = new List<ConversationSummary>();
        var filter = $"RowKey eq '{Meta}' and OwnerId eq '{Escape(ownerId)}'";
        await foreach (var e in _table.QueryAsync<TableEntity>(filter, cancellationToken: ct))
            result.Add(new(e.PartitionKey, e.Timestamp));
        return result.OrderByDescending(c => c.UpdatedAt).ThenBy(c => c.ConversationId).ToList();
    }

    public Task<long> AppendAsync(string conversationId, string role, string text, CancellationToken ct) =>
        AppendCoreAsync(conversationId, null, role, text, ct);

    public Task<long> AppendOnceAsync(string conversationId, string eventId, string role, string text, CancellationToken ct)
    {
        ConversationEventId.Validate(eventId);
        return AppendCoreAsync(conversationId, eventId, role, text, ct);
    }

    async Task<long> AppendCoreAsync(string conversationId, string? eventId, string role, string text, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 8; attempt++)
        {
            if (eventId is not null)
            {
                var existing = await _table.GetEntityIfExistsAsync<TableEntity>(conversationId, $"event_{eventId}", cancellationToken: ct);
                if (existing.HasValue)
                {
                    var marker = existing.Value!;
                    var previousSeq = marker.GetInt64("Seq") ?? throw new InvalidOperationException("Conversation event sequence is missing.");
                    var previous = await _table.GetEntityIfExistsAsync<TableEntity>(conversationId, previousSeq.ToString("D10"), cancellationToken: ct);
                    if (!previous.HasValue) throw new InvalidOperationException("Conversation event refers to a missing item.");
                    ConversationEventId.Verify(previous.Value!.GetString("Role") ?? "", previous.Value.GetString("Text") ?? "", role, text);
                    return previousSeq;
                }
            }
            var meta = await GetMetaAsync(conversationId, ct)
                ?? throw new InvalidOperationException($"Conversation '{conversationId}' is not initialized.");
            var seq = meta.GetInt64("NextSeq") ?? 1;
            meta["NextSeq"] = seq + 1;
            var item = new TableEntity(conversationId, seq.ToString("D10")) { ["Role"] = role, ["Text"] = text };
            var actions = new List<TableTransactionAction>
            {
                new(TableTransactionActionType.UpdateReplace, meta, meta.ETag),
                new(TableTransactionActionType.Add, item),
            };
            if (eventId is not null)
                actions.Add(new(TableTransactionActionType.Add, new TableEntity(conversationId, $"event_{eventId}")
                {
                    ["Seq"] = seq,
                }));
            try
            {
                await _table.SubmitTransactionAsync(actions, ct);
            }
            catch (RequestFailedException e) when (e.Status is 412 or 409) { continue; }
            return seq;
        }
        throw new InvalidOperationException("Could not allocate a conversation sequence number.");
    }

    async Task<TableEntity?> GetMetaAsync(string conversationId, CancellationToken ct)
    {
        var r = await _table.GetEntityIfExistsAsync<TableEntity>(conversationId, Meta, cancellationToken: ct);
        return r.HasValue ? r.Value : null;
    }

    internal static string Escape(string s) => s.Replace("'", "''");
}

public sealed class TableSessionRegistry(TableServiceClient service) : ISessionRegistry
{
    readonly TableClient _table = service.GetTableClient("sessions");

    public Task UpsertAsync(SessionRecord r, CancellationToken ct)
    {
        var e = new TableEntity(r.App, r.SessionId)
        {
            ["ConversationId"] = r.ConversationId,
            ["Pattern"] = r.Pattern,
            ["Revision"] = r.Revision,
            ["Replica"] = r.Replica,
            ["Generation"] = r.Generation,
            ["State"] = r.State,
            ["StartedAt"] = r.StartedAt,
            ["ExpiresAt"] = r.ExpiresAt,
            ["LeaseUntil"] = r.LeaseUntil,
        };
        return _table.UpsertEntityAsync(e, TableUpdateMode.Replace, ct);
    }

    public async Task<SessionRecord?> GetAsync(string app, string sessionId, CancellationToken ct)
    {
        var r = await _table.GetEntityIfExistsAsync<TableEntity>(app, sessionId, cancellationToken: ct);
        return r.HasValue ? From(app, r.Value!) : null;
    }

    static SessionRecord From(string app, TableEntity e) => new(app, e.RowKey, e.GetString("ConversationId") ?? "",
        e.GetString("Pattern") ?? "", e.GetString("Revision") ?? "", e.GetString("Replica") ?? "", e.GetInt32("Generation") ?? 1,
        e.GetString("State") ?? SessionStates.Active, e.GetDateTimeOffset("StartedAt") ?? DateTimeOffset.MinValue,
        e.GetDateTimeOffset("ExpiresAt"), e.GetDateTimeOffset("LeaseUntil") ?? DateTimeOffset.MinValue);

    public async Task<IReadOnlyList<SessionRecord>> ListAsync(string app, CancellationToken ct)
    {
        var list = new List<SessionRecord>();
        // 閉じてから 1 時間以上経過した行は一覧に含めない（台帳の肥大化を避ける）。
        var cutoff = DateTimeOffset.UtcNow.AddHours(-1);
        await foreach (var e in _table.QueryAsync<TableEntity>($"PartitionKey eq '{TableConversationStore.Escape(app)}'", cancellationToken: ct))
        {
            var record = From(app, e);
            if (record.LeaseUntil >= cutoff) list.Add(record);
        }
        return list;
    }
}

public sealed class TableSidebandOwnerLeaseStore(TableServiceClient service) : ISidebandOwnerLeaseStore
{
    readonly TableClient _table = service.GetTableClient("sidebandleases");

    public async Task CreateAsync(SidebandOwnerLease lease, CancellationToken ct)
    {
        try
        {
            await _table.AddEntityAsync(new TableEntity(lease.App, lease.SessionId)
            {
                ["OwnerId"] = lease.OwnerId, ["LeaseUntil"] = lease.LeaseUntil,
            }, ct);
        }
        catch (RequestFailedException e) when (e.Status == 409)
        {
            throw new InvalidOperationException("Sideband owner lease already exists.", e);
        }
    }

    public async Task<SidebandOwnerLease?> GetAsync(string app, string sessionId, CancellationToken ct)
    {
        var result = await _table.GetEntityIfExistsAsync<TableEntity>(app, sessionId, cancellationToken: ct);
        if (!result.HasValue) return null;
        var entity = result.Value!;
        return new SidebandOwnerLease(app, sessionId, entity.GetString("OwnerId") ?? "",
            entity.GetDateTimeOffset("LeaseUntil") ?? DateTimeOffset.MinValue);
    }

    public async Task<bool> RenewAsync(string app, string sessionId, string ownerId, DateTimeOffset now, DateTimeOffset leaseUntil, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 8; attempt++)
        {
            var result = await _table.GetEntityIfExistsAsync<TableEntity>(app, sessionId, cancellationToken: ct);
            if (!result.HasValue) return false;
            var entity = result.Value!;
            if (entity.GetString("OwnerId") != ownerId || (entity.GetDateTimeOffset("LeaseUntil") ?? DateTimeOffset.MinValue) <= now)
                return false;
            entity["LeaseUntil"] = leaseUntil;
            try
            {
                await _table.UpdateEntityAsync(entity, entity.ETag, TableUpdateMode.Replace, ct);
                return true;
            }
            catch (RequestFailedException e) when (e.Status == 412) { }
        }
        throw new InvalidOperationException("Could not renew sideband owner lease after concurrent updates.");
    }
}

public sealed class TableToolOperationCheckpointStore(TableServiceClient service) : IToolOperationCheckpointStore
{
    readonly TableClient _table = service.GetTableClient("tooloperations");

    public async Task<(ToolOperationCheckpoint Checkpoint, bool Created)> BeginAsync(ToolOperationCheckpoint checkpoint, CancellationToken ct)
    {
        var entity = ToEntity(checkpoint);
        try
        {
            await _table.AddEntityAsync(entity, ct);
            return (checkpoint, true);
        }
        catch (RequestFailedException e) when (e.Status == 409)
        {
            var current = await _table.GetEntityAsync<TableEntity>(checkpoint.ConversationId, checkpoint.CallId, cancellationToken: ct);
            var stored = From(current.Value);
            FileToolOperationCheckpointStore.VerifySameInput(stored, checkpoint);
            return (stored, false);
        }
    }

    public Task CompleteAsync(string conversationId, string callId, string output, CancellationToken ct) =>
        UpdateAsync(conversationId, callId, c => ToolCheckpointState.Complete(c, output), ct);

    public Task MarkUnknownAsync(string conversationId, string callId, CancellationToken ct) =>
        UpdateAsync(conversationId, callId, ToolCheckpointState.Unknown, ct);

    public Task AcknowledgeOutputAsync(string conversationId, string callId, CancellationToken ct) =>
        UpdateAsync(conversationId, callId, ToolCheckpointState.Acknowledge, ct);

    async Task UpdateAsync(string conversationId, string callId, Func<ToolOperationCheckpoint, ToolOperationCheckpoint> update, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 8; attempt++)
        {
            var response = await _table.GetEntityIfExistsAsync<TableEntity>(conversationId, callId, cancellationToken: ct);
            if (!response.HasValue) throw new InvalidOperationException("Tool operation checkpoint was not initialized.");
            var entity = ToEntity(update(From(response.Value!)));
            entity.ETag = response.Value!.ETag;
            try
            {
                await _table.UpdateEntityAsync(entity, entity.ETag, TableUpdateMode.Replace, ct);
                return;
            }
            catch (RequestFailedException e) when (e.Status == 412) { }
        }
        throw new InvalidOperationException("Could not update tool operation checkpoint after concurrent updates.");
    }

    public async Task<IReadOnlyList<ToolOperationCheckpoint>> GetUnresolvedAsync(string conversationId, CancellationToken ct)
    {
        var filter = $"PartitionKey eq '{TableConversationStore.Escape(conversationId)}' and (State eq 'running' or State eq 'unknown')";
        var result = new List<ToolOperationCheckpoint>();
        await foreach (var entity in _table.QueryAsync<TableEntity>(filter, cancellationToken: ct))
            result.Add(From(entity));
        return result.OrderBy(c => c.UpdatedAt).ToList();
    }

    public async Task<IReadOnlyList<ToolOperationCheckpoint>> GetPendingDeliveryAsync(string conversationId, CancellationToken ct)
    {
        var result = new List<ToolOperationCheckpoint>();
        await foreach (var e in _table.QueryAsync<TableEntity>(
            $"PartitionKey eq '{TableConversationStore.Escape(conversationId)}' and State eq 'completed'", cancellationToken: ct))
        {
            var checkpoint = From(e);
            if (!checkpoint.OutputAcknowledged) result.Add(checkpoint);
        }
        return result.OrderBy(c => c.UpdatedAt).ToList();
    }

    static TableEntity ToEntity(ToolOperationCheckpoint c) => new(c.ConversationId, c.CallId)
    {
        ["ToolName"] = c.ToolName, ["Arguments"] = c.Arguments, ["State"] = c.State,
        ["Output"] = c.Output, ["UpdatedAt"] = c.UpdatedAt, ["OutputAcknowledged"] = c.OutputAcknowledged,
    };

    static ToolOperationCheckpoint From(TableEntity e) => new(e.PartitionKey, e.RowKey,
        e.GetString("ToolName") ?? "", e.GetString("Arguments") ?? "", e.GetString("State") ?? "unknown",
        e.GetString("Output"), e.GetDateTimeOffset("UpdatedAt") ?? DateTimeOffset.MinValue, e.GetBoolean("OutputAcknowledged") ?? false);
}

public sealed class TableRevisionStateStore(TableServiceClient service) : IRevisionStateStore
{
    readonly TableClient _table = service.GetTableClient("revisions");

    public async Task<RevisionState?> GetAsync(string app, string revision, CancellationToken ct)
    {
        var r = await _table.GetEntityIfExistsAsync<TableEntity>(app, revision, cancellationToken: ct);
        return r.HasValue ? From(r.Value!) : null;
    }

    public Task SetAsync(RevisionState s, CancellationToken ct)
    {
        var e = new TableEntity(s.App, s.Revision) { ["State"] = s.State, ["Mode"] = s.Mode, ["DrainStartedAt"] = s.DrainStartedAt };
        return _table.UpsertEntityAsync(e, TableUpdateMode.Replace, ct);
    }

    public async Task<IReadOnlyList<RevisionState>> ListAsync(string app, CancellationToken ct)
    {
        var list = new List<RevisionState>();
        await foreach (var e in _table.QueryAsync<TableEntity>($"PartitionKey eq '{TableConversationStore.Escape(app)}'", cancellationToken: ct))
            list.Add(From(e));
        return list;
    }

    static RevisionState From(TableEntity e) => new(e.PartitionKey, e.RowKey,
        e.GetString("State") ?? RevisionStates.Active, e.GetString("Mode") ?? DrainModes.Wait, e.GetDateTimeOffset("DrainStartedAt"));
}

public static class StorageFactory
{
    public static TableServiceClient CreateTableService(string endpoint, TokenCredential credential) =>
        new(new Uri(endpoint), credential);
}

public sealed class TableStorageInitializer(TableServiceClient service) : IHostedService
{
    static readonly string[] RequiredTables = ["conversations", "sessions", "revisions", "sidebandleases", "tooloperations"];

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        foreach (var table in RequiredTables)
            await service.CreateTableIfNotExistsAsync(table, cancellationToken);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
