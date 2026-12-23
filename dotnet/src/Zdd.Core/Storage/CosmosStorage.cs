using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Azure.Core;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Hosting;

namespace Zdd.Core.Storage;

public sealed class CosmosRecoveryStore(CosmosClient client, ZddConfig cfg) : IConversationStore, IToolOperationCheckpointStore
{
    readonly Container _container = client.GetContainer(cfg.CosmosDatabase, cfg.CosmosContainer);
    const string MetaId = "meta";

    public static CosmosClient CreateClient(string endpoint, TokenCredential credential) => new(endpoint, credential, new CosmosClientOptions
    {
        ConnectionMode = ConnectionMode.Gateway,
        UseSystemTextJsonSerializerWithOptions = JsonSerializerOptions.Web,
        MaxRetryAttemptsOnRateLimitedRequests = 3,
        MaxRetryWaitTimeOnRateLimitedRequests = TimeSpan.FromSeconds(10),
        RequestTimeout = TimeSpan.FromSeconds(10),
    });

    public async Task EnsureAsync(string conversationId, string ownerId, CancellationToken ct)
    {
        var existing = await ReadAsync(MetaId, conversationId, ct);
        if (existing is null)
        {
            try
            {
                await _container.CreateItemAsync(new Document
                {
                    Id = MetaId, ConversationId = conversationId, Kind = "meta", OwnerId = ownerId, NextSeq = 1,
                }, new PartitionKey(conversationId), cancellationToken: ct);
                return;
            }
            catch (CosmosException e) when (e.StatusCode == HttpStatusCode.Conflict)
            {
                existing = await ReadAsync(MetaId, conversationId, ct);
            }
        }
        if (existing?.Resource.OwnerId != ownerId) throw new ConversationAccessDeniedException(conversationId);
    }

    public async Task<bool> ExistsAsync(string conversationId, string ownerId, CancellationToken ct)
    {
        var meta = await ReadAsync(MetaId, conversationId, ct);
        if (meta is null) return false;
        if (meta.Resource.OwnerId != ownerId) throw new ConversationAccessDeniedException(conversationId);
        return true;
    }

    public Task<IReadOnlyList<ConversationItem>> GetItemsAsync(string conversationId, int maxItems, CancellationToken ct) =>
        GetPageAsync(conversationId, null, maxItems, ct);

    public async Task<IReadOnlyList<ConversationItem>> GetPageAsync(string conversationId, long? beforeSeq, int maxItems, CancellationToken ct)
    {
        var query = new QueryDefinition(
            "SELECT TOP @take * FROM c WHERE c.kind = 'message' AND c.seq < @before ORDER BY c.seq DESC")
            .WithParameter("@take", maxItems).WithParameter("@before", beforeSeq ?? long.MaxValue);
        var rows = await QueryAsync(query, conversationId, ct);
        return rows.Select(d => new ConversationItem(d.Seq, d.Role!, d.Text!, d.UpdatedAt)).Reverse().ToList();
    }

    public async Task<IReadOnlyList<ConversationSummary>> ListAsync(string ownerId, CancellationToken ct)
    {
        var rows = await QueryAsync(new QueryDefinition("SELECT * FROM c WHERE c.kind = 'meta' AND c.ownerId = @owner")
            .WithParameter("@owner", ownerId), null, ct);
        return rows.Select(d => new ConversationSummary(d.ConversationId, d.UpdatedAt))
            .OrderByDescending(c => c.UpdatedAt).ThenBy(c => c.ConversationId).ToList();
    }

    public Task<long> AppendAsync(string conversationId, string role, string text, CancellationToken ct) =>
        AppendOnceAsync(conversationId, Guid.NewGuid().ToString("N"), role, text, ct);

    public async Task<long> AppendOnceAsync(string conversationId, string eventId, string role, string text, CancellationToken ct)
    {
        ConversationEventId.Validate(eventId);
        var id = "event-" + eventId;
        for (var attempt = 0; attempt < 16; attempt++)
        {
            var prior = await ReadAsync(id, conversationId, ct);
            if (prior is not null)
            {
                ConversationEventId.Verify(prior.Resource.Role!, prior.Resource.Text!, role, text);
                return prior.Resource.Seq;
            }
            var meta = await ReadAsync(MetaId, conversationId, ct)
                ?? throw new InvalidOperationException("Conversation is not initialized.");
            var seq = meta.Resource.NextSeq;
            var now = DateTimeOffset.UtcNow;
            meta.Resource.NextSeq = checked(seq + 1);
            meta.Resource.UpdatedAt = now;
            using var batch = await _container.CreateTransactionalBatch(new PartitionKey(conversationId))
                .ReplaceItem(MetaId, meta.Resource, new TransactionalBatchItemRequestOptions { IfMatchEtag = meta.ETag })
                .CreateItem(new Document
                {
                    Id = id, ConversationId = conversationId, Kind = "message", Seq = seq,
                    Role = role, Text = text, UpdatedAt = now,
                }).ExecuteAsync(ct);
            if (batch.IsSuccessStatusCode) return seq;
            if (batch.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.PreconditionFailed) continue;
            throw new CosmosException("Conversation batch was not confirmed.", batch.StatusCode, 0, batch.ActivityId, batch.RequestCharge);
        }
        throw new InvalidOperationException("Conversation remained contended after bounded retries.");
    }

    public async Task<(ToolOperationCheckpoint Checkpoint, bool Created)> BeginAsync(ToolOperationCheckpoint checkpoint, CancellationToken ct)
    {
        var document = new Document
        {
            Id = ToolId(checkpoint.CallId), ConversationId = checkpoint.ConversationId, Kind = "tool", Operation = checkpoint,
        };
        try
        {
            await _container.CreateItemAsync(document, new PartitionKey(checkpoint.ConversationId), cancellationToken: ct);
            return (checkpoint, true);
        }
        catch (CosmosException e) when (e.StatusCode == HttpStatusCode.Conflict)
        {
            var current = (await ReadAsync(document.Id, document.ConversationId, ct))?.Resource.Operation
                ?? throw new InvalidOperationException("Existing tool checkpoint is missing.");
            FileToolOperationCheckpointStore.VerifySameInput(current, checkpoint);
            return (current, false);
        }
    }

    public Task CompleteAsync(string conversationId, string callId, string output, CancellationToken ct) =>
        UpdateToolAsync(conversationId, callId, c => ToolCheckpointState.Complete(c, output), ct);

    public Task MarkUnknownAsync(string conversationId, string callId, CancellationToken ct) =>
        UpdateToolAsync(conversationId, callId, ToolCheckpointState.Unknown, ct);

    public Task AcknowledgeOutputAsync(string conversationId, string callId, CancellationToken ct) =>
        UpdateToolAsync(conversationId, callId, ToolCheckpointState.Acknowledge, ct);

    async Task UpdateToolAsync(string conversationId, string callId, Func<ToolOperationCheckpoint, ToolOperationCheckpoint> update, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 16; attempt++)
        {
            var current = await ReadAsync(ToolId(callId), conversationId, ct)
                ?? throw new InvalidOperationException("Tool checkpoint was not initialized.");
            current.Resource.Operation = update(current.Resource.Operation!);
            try
            {
                await _container.ReplaceItemAsync(current.Resource, current.Resource.Id, new PartitionKey(conversationId),
                    new ItemRequestOptions { IfMatchEtag = current.ETag }, ct);
                return;
            }
            catch (CosmosException e) when (e.StatusCode == HttpStatusCode.PreconditionFailed) { }
        }
        throw new InvalidOperationException("Tool checkpoint remained contended after bounded retries.");
    }

    public async Task<IReadOnlyList<ToolOperationCheckpoint>> GetUnresolvedAsync(string conversationId, CancellationToken ct) =>
        (await QueryAsync(new QueryDefinition("SELECT * FROM c WHERE c.kind = 'tool' AND c.operation.state IN ('running', 'unknown')"),
            conversationId, ct)).Select(d => d.Operation!).OrderBy(o => o.UpdatedAt).ToList();

    public async Task<IReadOnlyList<ToolOperationCheckpoint>> GetPendingDeliveryAsync(string conversationId, CancellationToken ct) =>
        (await QueryAsync(new QueryDefinition(
            "SELECT * FROM c WHERE c.kind = 'tool' AND c.operation.state = 'completed' AND c.operation.outputAcknowledged = false"),
            conversationId, ct)).Select(d => d.Operation!).OrderBy(o => o.UpdatedAt).ToList();

    async Task<ItemResponse<Document>?> ReadAsync(string id, string conversationId, CancellationToken ct)
    {
        try { return await _container.ReadItemAsync<Document>(id, new PartitionKey(conversationId), cancellationToken: ct); }
        catch (CosmosException e) when (e.StatusCode == HttpStatusCode.NotFound) { return null; }
    }

    async Task<List<Document>> QueryAsync(QueryDefinition query, string? conversationId, CancellationToken ct)
    {
        using var iterator = _container.GetItemQueryIterator<Document>(query, requestOptions: new QueryRequestOptions
        {
            PartitionKey = conversationId is null ? null : new PartitionKey(conversationId),
        });
        var rows = new List<Document>();
        while (iterator.HasMoreResults) rows.AddRange(await iterator.ReadNextAsync(ct));
        return rows;
    }

    static string ToolId(string callId) => "tool-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(callId)));

    public sealed class Document
    {
        public required string Id { get; init; }
        public required string ConversationId { get; init; }
        public required string Kind { get; init; }
        public string? OwnerId { get; init; }
        public long NextSeq { get; set; }
        public long Seq { get; init; }
        public string? Role { get; init; }
        public string? Text { get; init; }
        public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
        public ToolOperationCheckpoint? Operation { get; set; }
    }
}

public sealed class CosmosStorageInitializer(CosmosClient client, ZddConfig cfg) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var container = await client.GetContainer(cfg.CosmosDatabase, cfg.CosmosContainer)
            .ReadContainerAsync(cancellationToken: cancellationToken);
        if (container.Resource.PartitionKeyPath != "/conversationId")
            throw new InvalidOperationException("Cosmos recovery container has an incompatible partition key.");
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

public sealed class RoutedConversationStore(IConversationStore legacy, IConversationStore cosmos) : IConversationStore
{
    public static bool UsesCosmos(string id) => id.StartsWith("cx-", StringComparison.Ordinal);
    IConversationStore For(string id) => UsesCosmos(id) ? cosmos : legacy;
    public Task EnsureAsync(string id, string owner, CancellationToken ct) => For(id).EnsureAsync(id, owner, ct);
    public Task<bool> ExistsAsync(string id, string owner, CancellationToken ct) => For(id).ExistsAsync(id, owner, ct);
    public Task<IReadOnlyList<ConversationItem>> GetItemsAsync(string id, int max, CancellationToken ct) => For(id).GetItemsAsync(id, max, ct);
    public Task<IReadOnlyList<ConversationItem>> GetPageAsync(string id, long? before, int max, CancellationToken ct) => For(id).GetPageAsync(id, before, max, ct);
    public Task<long> AppendAsync(string id, string role, string text, CancellationToken ct) => For(id).AppendAsync(id, role, text, ct);
    public Task<long> AppendOnceAsync(string id, string eventId, string role, string text, CancellationToken ct) => For(id).AppendOnceAsync(id, eventId, role, text, ct);
    public async Task<IReadOnlyList<ConversationSummary>> ListAsync(string owner, CancellationToken ct) =>
        (await legacy.ListAsync(owner, ct)).Concat(await cosmos.ListAsync(owner, ct))
            .OrderByDescending(c => c.UpdatedAt).ThenBy(c => c.ConversationId).ToList();
}

public sealed class RoutedToolCheckpointStore(IToolOperationCheckpointStore legacy, IToolOperationCheckpointStore cosmos) : IToolOperationCheckpointStore
{
    IToolOperationCheckpointStore For(string id) => RoutedConversationStore.UsesCosmos(id) ? cosmos : legacy;
    public Task<(ToolOperationCheckpoint Checkpoint, bool Created)> BeginAsync(ToolOperationCheckpoint c, CancellationToken ct) => For(c.ConversationId).BeginAsync(c, ct);
    public Task CompleteAsync(string id, string call, string output, CancellationToken ct) => For(id).CompleteAsync(id, call, output, ct);
    public Task MarkUnknownAsync(string id, string call, CancellationToken ct) => For(id).MarkUnknownAsync(id, call, ct);
    public Task AcknowledgeOutputAsync(string id, string call, CancellationToken ct) => For(id).AcknowledgeOutputAsync(id, call, ct);
    public Task<IReadOnlyList<ToolOperationCheckpoint>> GetUnresolvedAsync(string id, CancellationToken ct) => For(id).GetUnresolvedAsync(id, ct);
    public Task<IReadOnlyList<ToolOperationCheckpoint>> GetPendingDeliveryAsync(string id, CancellationToken ct) => For(id).GetPendingDeliveryAsync(id, ct);
}
