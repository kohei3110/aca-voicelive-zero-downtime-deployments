using Xunit;

namespace Zdd.E2E;

public sealed class RepeatedToolTheoryAttribute : TheoryAttribute
{
    public RepeatedToolTheoryAttribute()
    {
        if (Environment.GetEnvironmentVariable("ZDD_REPEATED_TOOL_TEST") != "1")
            Skip = "Set ZDD_REPEATED_TOOL_TEST=1 to run the real Voice Live microphone test.";
    }
}

[Collection("browser")]
public sealed class RepeatedToolTests(BrowserFixture fx)
{
    [RepeatedToolTheory]
    [InlineData("p1")]
    [InlineData("p2")]
    [InlineData("p3b")]
    [InlineData("p4")]
    public async Task Repeated_spoken_tool_requests_do_not_collide_with_active_responses(string pattern)
    {
        await using var page = await ZddPage.OpenAsync(fx);
        Assert.True(await page.StartAsync(pattern, fx.Settings.DemoToken, mic: true), await page.DiagnosticsAsync());
        string? callId = null;
        if (pattern is "p1" or "p2")
            await page.WaitStateAsync(
                "window.__zdd.events.filter(e => e.type === 'tool.result').length >= 2",
                "at least two tool results", 90);
        else
        {
            if (!fx.Settings.IsLocal)
                throw new Xunit.Sdk.XunitException("Sideband diagnostics require a local single-replica backend; an arbitrary replica cannot establish the call's tool count.");
            callId = (await page.StateAsync()).GetProperty("callId").GetString();
            var until = DateTimeOffset.UtcNow.AddSeconds(90);
            while (DateTimeOffset.UtcNow < until)
            {
                var call = await FindSidebandAsync(callId);
                if (call?["toolCalls"]?.GetValue<int>() >= 2) break;
                await Task.Delay(500);
            }
            var observed = await FindSidebandAsync(callId);
            Assert.True(observed?["toolCalls"]?.GetValue<int>() >= 2, await page.DiagnosticsAsync());
        }
        await Task.Delay(TimeSpan.FromSeconds(60));

        var state = await page.StateAsync();
        Assert.Equal("connected", state.GetProperty("status").GetString());
        Assert.Equal("", state.GetProperty("lastError").GetString());
        Assert.True((await page.TranscriptsAsync()).Count(t => t.Role == "assistant") >= 2, await page.DiagnosticsAsync());
        var events = await page.Page.EvaluateAsync<JsonElement>("() => window.__zdd.events");
        Assert.DoesNotContain(events.EnumerateArray(), e =>
            e.GetProperty("summary").GetString()?.Contains("conversation_already_has_active_response") == true);
        if (callId is not null)
        {
            var observed = await FindSidebandAsync(callId);
            Assert.NotNull(observed);
            Assert.Equal(0, observed["toolFailures"]!.GetValue<int>());
            Assert.Equal(0, observed["controlErrors"]!.GetValue<int>());
        }
    }

    async Task<System.Text.Json.Nodes.JsonNode?> FindSidebandAsync(string? callId)
    {
        var result = await fx.Admin.GetAsync("/admin/be/diag/calls");
        return result["owned"]!.AsArray().FirstOrDefault(c => c?["callId"]?.GetValue<string>() == callId);
    }
}
