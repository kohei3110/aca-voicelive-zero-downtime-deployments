using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Zdd.E2E;

public sealed class SidebandFaultFactAttribute : FactAttribute
{
    public SidebandFaultFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("ZDD_CONTROL_SIDEBAND_FAULT") != "1")
            Skip = "Set ZDD_CONTROL_SIDEBAND_FAULT=1 to close one live P3b control sideband.";
    }
}

[Collection("browser")]
public sealed class ControlFaultTests(BrowserFixture fx)
{
    [SidebandFaultFact]
    public async Task P3b_call_migrates_after_control_sideband_disconnect()
    {
        await using var page = await ZddPage.OpenAsync(fx);
        Assert.True(await page.StartAsync("p3b", fx.Settings.DemoToken, mic: true), await page.DiagnosticsAsync());
        await page.WaitAssistantTranscriptAsync(1, 60);

        var before = await page.StateAsync();
        var callId = before.GetProperty("callId").GetString()!;
        var conversationId = before.GetProperty("conversationId").GetString();
        var assistantCount = (await page.TranscriptsAsync()).Count(t => t.Role == "assistant");
        var audioBytes = before.GetProperty("audioBytesReceived").GetInt64();

        var result = await CloseControlOnOwnerAsync(callId);
        Assert.True(result?["closed"]?.GetValue<bool>() == true);

        var callIdLiteral = JsonSerializer.Serialize(callId);
        await page.WaitStateAsync(
            $"s.callId !== {callIdLiteral} && s.migrations >= 1 && !s.migrationInProgress && s.status === 'connected'",
            "migration after sideband disconnect", 90);
        await page.WaitAssistantTranscriptAsync(assistantCount + 1, 90);

        var after = await page.StateAsync();
        Assert.Equal(conversationId, after.GetProperty("conversationId").GetString());
        Assert.Equal(0, after.GetProperty("reconnects").GetInt32());
        Assert.Equal("", after.GetProperty("lastError").GetString());
        Assert.True(after.GetProperty("audioBytesReceived").GetInt64() > audioBytes);
    }

    async Task<JsonNode?> CloseControlOnOwnerAsync(string callId)
    {
        var path = $"/admin/be/diag/calls/{Uri.EscapeDataString(callId)}/close-control";
        var retryUntil = DateTimeOffset.UtcNow.AddSeconds(20);
        while (true)
        {
            try { return await fx.Admin.PostAsync(path); }
            catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.NotFound && DateTimeOffset.UtcNow < retryUntil)
            {
                // The BE diagnostic endpoint is replica-local behind a load-balanced service.
                await Task.Delay(250);
            }
        }
    }
}
