using System.Text.Json;
using Zdd.Core;
using Zdd.Core.Hosting;
using Zdd.Core.Storage;
using Zdd.Core.Tools;
using Zdd.Core.VoiceLive;
using Xunit;

namespace Zdd.Tests;

public class RecoveryTests
{
    sealed class CountingTool(Func<CancellationToken, Task<string>>? action = null) : IToolInvoker
    {
        public int Calls { get; private set; }
        public Task<string> InvokeAsync(string name, string argumentsJson, CancellationToken ct)
        {
            Calls++;
            return action?.Invoke(ct) ?? Task.FromResult("{\"revision\":\"be--recovery\"}");
        }
    }

    [Theory]
    [MemberData(nameof(StoreCases.All), MemberType = typeof(StoreCases))]
    public async Task Persisted_result_survives_lost_delivery_and_is_not_executed_again(string kind)
    {
        var s = StoreCases.Create(kind);
        using var cleanup = s.Cleanup;
        var tool = new CountingTool();
        await s.Conversations.EnsureAsync("owned", "alice", default);
        var first = await CheckpointedToolExecutor.ExecuteAsync(
            "owned", "call-1", "get_server_info", "{}", tool, s.ToolCheckpoints, s.Conversations, default);
        Assert.True(first.OutcomeKnown);
        Assert.Single(await s.ToolCheckpoints.GetPendingDeliveryAsync("owned", default));

        await s.ToolCheckpoints.MarkUnknownAsync("owned", "call-1", default);
        await ToolCheckpointRecovery.RecordUncertainAsync("owned", s.Conversations, s.ToolCheckpoints, default);
        var replay = await CheckpointedToolExecutor.ExecuteAsync(
            "owned", "call-1", "get_server_info", "{}", tool, s.ToolCheckpoints, s.Conversations, default);

        Assert.Equal(first.Output, replay.Output);
        Assert.Equal(1, tool.Calls);
        Assert.Empty(await s.ToolCheckpoints.GetUnresolvedAsync("owned", default));
        Assert.Single(await s.Conversations.GetItemsAsync("owned", 10, default));
        await s.ToolCheckpoints.AcknowledgeOutputAsync("owned", "call-1", default);
        Assert.Empty(await s.ToolCheckpoints.GetPendingDeliveryAsync("owned", default));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            s.ToolCheckpoints.CompleteAsync("owned", "call-1", "different", default));
    }

    [Theory]
    [MemberData(nameof(StoreCases.All), MemberType = typeof(StoreCases))]
    public async Task Crash_during_execution_does_not_replay_an_ambiguous_operation(string kind)
    {
        var s = StoreCases.Create(kind);
        using var cleanup = s.Cleanup;
        var tool = new CountingTool();
        await s.Conversations.EnsureAsync("owned", "alice", default);
        await s.ToolCheckpoints.BeginAsync(new("owned", "call-1", "get_server_info", "{}", "running", null, DateTimeOffset.UtcNow), default);

        var result = await CheckpointedToolExecutor.ExecuteAsync(
            "owned", "call-1", "get_server_info", "{}", tool, s.ToolCheckpoints, s.Conversations, default);

        Assert.False(result.OutcomeKnown);
        Assert.Equal(0, tool.Calls);
        Assert.Contains("tool_outcome_unknown", result.Output);
    }

    [Theory]
    [MemberData(nameof(StoreCases.All), MemberType = typeof(StoreCases))]
    public async Task Cancellation_during_tool_execution_preserves_uncertainty_and_prevents_reexecution(string kind)
    {
        var s = StoreCases.Create(kind);
        using var cleanup = s.Cleanup;
        using var cts = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tool = new CountingTool(async ct =>
        {
            entered.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return "unreachable";
        });
        await s.Conversations.EnsureAsync("owned", "alice", default);
        var executing = CheckpointedToolExecutor.ExecuteAsync(
            "owned", "call-1", "get_server_info", "{}", tool, s.ToolCheckpoints, s.Conversations, cts.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => executing);
        Assert.Equal("unknown", Assert.Single(await s.ToolCheckpoints.GetUnresolvedAsync("owned", default)).State);
        var replay = await CheckpointedToolExecutor.ExecuteAsync(
            "owned", "call-1", "get_server_info", "{}", tool, s.ToolCheckpoints, s.Conversations, default);
        Assert.False(replay.OutcomeKnown);
        Assert.Equal(1, tool.Calls);
    }

    [Fact]
    public async Task Completed_but_unrecorded_result_is_restored_after_a_process_restart()
    {
        var s = StoreCases.Create("memory");
        await s.Conversations.EnsureAsync("owned", "alice", default);
        await s.ToolCheckpoints.BeginAsync(new("owned", "call-1", "get_server_info", "{}", "running", null, DateTimeOffset.UtcNow), default);
        await s.ToolCheckpoints.CompleteAsync("owned", "call-1", "saved-result", default);

        await ToolCheckpointRecovery.RecordUncertainAsync("owned", s.Conversations, s.ToolCheckpoints, default);
        await ToolCheckpointRecovery.RecordUncertainAsync("owned", s.Conversations, s.ToolCheckpoints, default);

        Assert.Contains("saved-result", Assert.Single(await s.Conversations.GetItemsAsync("owned", 10, default)).Text);
        Assert.Single(await s.ToolCheckpoints.GetPendingDeliveryAsync("owned", default));
    }

    [Fact]
    public async Task Routing_preserves_legacy_histories_and_prevents_cross_backend_writes()
    {
        var legacy = new InMemoryConversationStore();
        var cosmos = new InMemoryConversationStore();
        var routed = new RoutedConversationStore(legacy, cosmos);
        foreach (var id in new[] { "c-old", "cx-new" })
        {
            await routed.EnsureAsync(id, "alice", default);
            await routed.AppendOnceAsync(id, "same-event", "user", id, default);
            await routed.AppendOnceAsync(id, "same-event", "user", id, default);
        }
        Assert.Equal("c-old", Assert.Single(await legacy.GetItemsAsync("c-old", 10, default)).Text);
        Assert.Equal("cx-new", Assert.Single(await cosmos.GetItemsAsync("cx-new", 10, default)).Text);
        Assert.False(await legacy.ExistsAsync("cx-new", "alice", default));
        Assert.False(await cosmos.ExistsAsync("c-old", "alice", default));
        Assert.Equal(2, (await routed.ListAsync("alice", default)).Count);
        await Assert.ThrowsAsync<ConversationAccessDeniedException>(() => routed.EnsureAsync("cx-new", "bob", default));
    }

    [Fact]
    public async Task Alternate_tool_completion_events_execute_only_once()
    {
        var argsDone = JsonSerializer.SerializeToElement(new
        {
            type = "response.function_call_arguments.done", call_id = "call-1", name = "get_server_info", arguments = "{}",
        });
        var itemDone = JsonSerializer.SerializeToElement(new
        {
            type = "response.output_item.done", item = new { type = "function_call", call_id = "call-1", name = "get_server_info", arguments = "{}" },
        });
        Assert.Equal(VoiceLiveToolCall.Parse(argsDone), VoiceLiveToolCall.Parse(itemDone));
        var coordinator = new ToolResponseCoordinator((_, _) => Task.CompletedTask);
        Assert.True(await coordinator.RegisterAsync(VoiceLiveToolCall.Parse(argsDone)!.CallId, default));
        Assert.False(await coordinator.RegisterAsync(VoiceLiveToolCall.Parse(itemDone)!.CallId, default));
    }

    [Fact]
    public async Task Data_channel_completion_can_arrive_before_all_control_channel_tool_events()
    {
        var sent = new List<JsonElement>();
        var coordinator = new ToolResponseCoordinator((payload, _) =>
        {
            sent.Add(JsonSerializer.SerializeToElement(payload));
            return Task.CompletedTask;
        });
        await coordinator.ResponseDoneAsync(default, ["call-a", "call-b"]);
        await coordinator.RegisterAsync("call-a", default);
        await coordinator.CompleteAsync("call-a", "result-a", default);
        Assert.Empty(sent);
        await coordinator.RegisterAsync("call-b", default);
        await coordinator.CompleteAsync("call-b", "result-b", default);
        Assert.Equal(3, sent.Count);
        Assert.Equal("response.create", sent[^1].GetProperty("type").GetString());
        await coordinator.ResponseDoneAsync(default, ["call-a", "call-b"]);
        Assert.Equal(3, sent.Count);
    }
}
