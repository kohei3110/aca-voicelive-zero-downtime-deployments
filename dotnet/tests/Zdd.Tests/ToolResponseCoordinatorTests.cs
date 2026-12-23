using System.Text.Json;
using Zdd.Core.VoiceLive;
using Xunit;

namespace Zdd.Tests;

public class ToolResponseCoordinatorTests
{
    static (ToolResponseCoordinator Coordinator, List<JsonElement> Sent) Create()
    {
        var sent = new List<JsonElement>();
        var coordinator = new ToolResponseCoordinator((payload, _) =>
        {
            sent.Add(JsonSerializer.SerializeToElement(payload));
            return Task.CompletedTask;
        });
        return (coordinator, sent);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Tool_continuation_waits_for_both_response_and_tool(bool toolFinishesFirst)
    {
        var (coordinator, sent) = Create();
        await coordinator.ResponseCreatedAsync(default);
        await coordinator.RegisterAsync("call-1", default);
        Assert.True(coordinator.HasPending);
        if (toolFinishesFirst) await coordinator.CompleteAsync("call-1", "result", default);
        else await coordinator.ResponseDoneAsync(default);
        Assert.Empty(sent);

        if (toolFinishesFirst) await coordinator.ResponseDoneAsync(default);
        else await coordinator.CompleteAsync("call-1", "result", default);

        Assert.Equal(["conversation.item.create", "response.create"], sent.Select(e => e.GetProperty("type").GetString()));
        Assert.Equal("call-1", sent[0].GetProperty("item").GetProperty("call_id").GetString());
        Assert.True(coordinator.HasPending);
        await coordinator.ResponseCreatedAsync(default);
        Assert.False(coordinator.HasPending);
    }

    [Fact]
    public async Task Multiple_calls_send_all_outputs_before_one_continuation()
    {
        var (coordinator, sent) = Create();
        await coordinator.ResponseCreatedAsync(default);
        await coordinator.RegisterAsync("a", default);
        await coordinator.RegisterAsync("b", default);
        await coordinator.ResponseDoneAsync(default);
        await coordinator.CompleteAsync("b", "second", default);
        Assert.Empty(sent);

        await coordinator.CompleteAsync("a", "first", default);

        Assert.Equal(["conversation.item.create", "conversation.item.create", "response.create"], sent.Select(e => e.GetProperty("type").GetString()));
        Assert.Equal(["a", "b"], sent.Take(2).Select(e => e.GetProperty("item").GetProperty("call_id").GetString()));
        await coordinator.ResponseDoneAsync(default);
        Assert.Equal(3, sent.Count);
    }

    [Fact]
    public async Task A_new_active_response_delays_a_completed_tool()
    {
        var (coordinator, sent) = Create();
        await coordinator.ResponseCreatedAsync(default);
        await coordinator.RegisterAsync("a", default);
        await coordinator.ResponseDoneAsync(default);
        await coordinator.ResponseCreatedAsync(default);
        await coordinator.CompleteAsync("a", "result", default);
        Assert.Empty(sent);

        await coordinator.ResponseDoneAsync(default);
        Assert.Equal(2, sent.Count);
    }

    [Fact]
    public async Task Cancellation_before_completion_does_not_send_a_continuation()
    {
        var (coordinator, sent) = Create();
        await coordinator.ResponseCreatedAsync(default);
        await coordinator.RegisterAsync("a", default);
        await coordinator.ResponseDoneAsync(default);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => coordinator.CompleteAsync("a", "result", cts.Token));
        Assert.Empty(sent);
    }
}
