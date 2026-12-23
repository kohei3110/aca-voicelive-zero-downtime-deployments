using Azure.Data.Tables;
using Zdd.Core;
using Zdd.Core.Storage;
using Xunit;

namespace Zdd.Tests;

public sealed class AzuriteFactAttribute : FactAttribute
{
    public AzuriteFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("ZDD_TEST_AZURITE") != "1")
            Skip = "Set ZDD_TEST_AZURITE=1 with a disposable local Azurite table service.";
    }
}

public class TableConversationTests
{
    static async Task<(TableConversationStore Store, TableClient Table, string Id)> CreateAsync()
    {
        var service = new TableServiceClient("UseDevelopmentStorage=true");
        Assert.True(service.Uri.IsLoopback);
        await service.CreateTableIfNotExistsAsync("conversations");
        var id = "test-" + Guid.NewGuid().ToString("N");
        var store = new TableConversationStore(service);
        await store.EnsureAsync(id, "test-owner", default);
        return (store, service.GetTableClient("conversations"), id);
    }

    [AzuriteFact]
    public async Task Concurrent_replays_record_one_event_and_return_the_same_sequence()
    {
        var (store, _, id) = await CreateAsync();
        var results = await Task.WhenAll(Enumerable.Range(0, 4)
            .Select(_ => store.AppendOnceAsync(id, "event-1", "user", "hello", default)));

        Assert.All(results, seq => Assert.Equal(1, seq));
        Assert.Equal("hello", Assert.Single(await store.GetItemsAsync(id, 10, default)).Text);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.AppendOnceAsync(id, "event-1", "user", "different", default));
        Assert.Equal(2, await store.AppendOnceAsync(id, "event-2", "assistant", "reply", default));
    }

    [AzuriteFact]
    public async Task Table_tool_checkpoint_is_durable_and_duplicate_begin_does_not_authorize_replay()
    {
        var service = new TableServiceClient("UseDevelopmentStorage=true");
        await service.CreateTableIfNotExistsAsync("tooloperations");
        var store = new TableToolOperationCheckpointStore(service);
        var checkpoint = new ToolOperationCheckpoint("conversation-" + Guid.NewGuid().ToString("N"),
            "call-1", "read", "{}", "running", null, DateTimeOffset.UtcNow);

        var starts = await Task.WhenAll(Enumerable.Range(0, 4)
            .Select(_ => store.BeginAsync(checkpoint, default)));

        Assert.Single(starts, s => s.Created);
        Assert.All(starts, s => Assert.Equal("running", s.Checkpoint.State));
        await store.MarkUnknownAsync(checkpoint.ConversationId, checkpoint.CallId, default);
        Assert.Equal("unknown", Assert.Single(await store.GetUnresolvedAsync(checkpoint.ConversationId, default)).State);
        var (retry, created) = await store.BeginAsync(checkpoint, default);
        Assert.False(created);
        Assert.Equal("unknown", retry.State);

        await store.CompleteAsync(checkpoint.ConversationId, checkpoint.CallId, "result", default);
        Assert.Empty(await store.GetUnresolvedAsync(checkpoint.ConversationId, default));
    }

    [AzuriteFact]
    public async Task Table_sideband_lease_rejects_renewal_from_a_stale_owner()
    {
        var service = new TableServiceClient("UseDevelopmentStorage=true");
        await service.CreateTableIfNotExistsAsync("sidebandleases");
        var store = new TableSidebandOwnerLeaseStore(service);
        var now = DateTimeOffset.UtcNow;
        var callId = "call-" + Guid.NewGuid().ToString("N");
        await store.CreateAsync(new SidebandOwnerLease("be", callId, "owner-a", now.AddSeconds(10)), default);

        Assert.False(await store.RenewAsync("be", callId, "owner-b", now, now.AddSeconds(20), default));
        Assert.True(await store.RenewAsync("be", callId, "owner-a", now, now.AddSeconds(20), default));
        Assert.False(await store.RenewAsync("be", callId, "owner-a", now.AddSeconds(21), now.AddSeconds(30), default));
    }

    [AzuriteFact]
    public async Task Failed_item_insert_does_not_advance_the_sequence_or_replace_a_saved_turn()
    {
        var (store, table, id) = await CreateAsync();
        await store.AppendAsync(id, "user", "original", default);
        var meta = (await table.GetEntityAsync<TableEntity>(id, "_meta")).Value;
        meta["NextSeq"] = 1L;
        await table.UpdateEntityAsync(meta, meta.ETag, TableUpdateMode.Replace);

        await Assert.ThrowsAsync<InvalidOperationException>(() => store.AppendAsync(id, "user", "replacement", default));

        Assert.Equal(1L, (await table.GetEntityAsync<TableEntity>(id, "_meta")).Value.GetInt64("NextSeq"));
        Assert.Equal("original", Assert.Single(await store.GetItemsAsync(id, 10, default)).Text);
    }

    [AzuriteFact]
    public async Task Concurrent_appends_save_every_turn_with_unique_contiguous_sequence_numbers()
    {
        var (store, _, id) = await CreateAsync();
        var numbers = await Task.WhenAll(Enumerable.Range(0, 4)
            .Select(i => store.AppendAsync(id, "user", $"turn-{i}", default)));
        var items = await store.GetItemsAsync(id, 10, default);
        Assert.Equal(new long[] { 1, 2, 3, 4 }, numbers.Order());
        Assert.Equal(new long[] { 1, 2, 3, 4 }, items.Select(i => i.Seq));
        Assert.Equal(4, items.Select(i => i.Text).Distinct().Count());
    }
}
