using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Xunit;
using Xunit.Abstractions;

namespace Zdd.E2E;

public sealed class RecoveryFactAttribute : FactAttribute
{
    public RecoveryFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("ZDD_RECOVERY_FAULTS") != "1")
            Skip = "Set ZDD_RECOVERY_FAULTS=1 only for the isolated Cosmos recovery demo.";
    }
}

[Collection("browser")]
public sealed class RecoveryTests(BrowserFixture fx, ITestOutputHelper output)
{
    [RecoveryFact]
    public async Task Fresh_conversation_uses_the_configured_storage_prefix()
    {
        await using var page = await ZddPage.OpenAsync(fx);
        await page.Page.WaitForFunctionAsync("() => window.__zdd.state.conversationId.length > 0");
        var prefix = await page.Page.EvaluateAsync<string>("() => window.__zdd.config.conversationIdPrefix || 'c-'");
        var first = (await page.StateAsync()).GetProperty("conversationId").GetString()!;
        Assert.StartsWith(prefix, first);
        var next = await page.Page.EvaluateAsync<string>("() => window.__zdd.newConversation()");
        Assert.StartsWith(prefix, next);
        Assert.NotEqual(first, next);
    }

    [RecoveryFact]
    public Task Real_tool_result_is_persisted_in_Cosmos_and_can_be_read_after_resume() =>
        AssertStoredToolAndResumeAsync("p2");

    [RecoveryFact]
    public Task P1_real_tool_result_is_persisted_in_Cosmos_and_can_be_read_after_resume() =>
        AssertStoredToolAndResumeAsync("p1");

    async Task AssertStoredToolAndResumeAsync(string pattern)
    {
        await using var page = await ZddPage.OpenAsync(fx);
        Assert.True(await page.StartAsync(pattern, fx.Settings.DemoToken, mic: false), await page.DiagnosticsAsync());
        var state = await page.StateAsync();
        var cid = state.GetProperty("conversationId").GetString()!;
        Assert.StartsWith("cx-", cid);
        Assert.True(await page.SendTextAsync("必ず get_server_info ツールを実行し、その結果の revision をそのまま答えてください。"));
        var saved = await WaitForSavedToolAsync(cid);
        Assert.Contains("\"app\":\"be\"", saved);
        Assert.Contains("\"revision\":\"be--", saved);
        await WaitForOutputAcknowledgedAsync(cid);
        await page.WaitAssistantTranscriptAsync(1, 60);
        await page.StopAsync();

        Assert.True(await page.StartAsync(pattern, fx.Settings.DemoToken, mic: false, conversationId: cid), await page.DiagnosticsAsync());
        Assert.Equal(cid, (await page.StateAsync()).GetProperty("conversationId").GetString());
        Assert.True((await page.StateAsync()).GetProperty("restoredItems").GetInt32() >= 2);
        output.WriteLine($"pattern={pattern} conversation={cid} durableToolResult={saved}");
    }

    [RecoveryFact]
    public async Task P3b_real_tool_result_is_persisted_from_a_spoken_request()
    {
        await using var page = await ZddPage.OpenAsync(fx);
        Assert.True(await page.StartAsync("p3b", fx.Settings.DemoToken, mic: true), await page.DiagnosticsAsync());
        var cid = (await page.StateAsync()).GetProperty("conversationId").GetString()!;
        try
        {
            var saved = await WaitForSavedToolAsync(cid);
            Assert.Contains("\"revision\":\"be--", saved);
            await WaitForOutputAcknowledgedAsync(cid);
            await page.WaitAssistantTranscriptAsync(1, 60);
            output.WriteLine($"conversation={cid} durableToolResult={saved}");
        }
        finally { output.WriteLine((await fx.Admin.GetAsync("/admin/be/diag/calls")).ToJsonString()); }
    }

    [RecoveryFact]
    public async Task P2_conversation_recovers_after_its_BFF_process_is_killed()
    {
        await using var page = await ZddPage.OpenAsync(fx, bffBaseUrl: fx.Settings.BffUrl);
        Assert.True(await page.StartAsync("p2", fx.Settings.DemoToken, mic: false), await page.DiagnosticsAsync());
        Assert.True(await page.SendTextAsync("私の好きな色は青です。覚えて、青とだけ答えてください。"));
        Assert.Contains("青", await page.WaitAssistantTranscriptAsync(1, 60));
        var before = await page.StateAsync();
        var cid = before.GetProperty("conversationId").GetString()!;
        var replica = before.GetProperty("replica").GetString()!;
        var registry = await fx.Admin.GetAsync("/admin/registry?app=bff");
        Assert.All(registry["sessions"]!.AsArray().Where(s => s!["live"]!.GetValue<bool>()),
            s => Assert.Equal(cid, s!["conversationId"]!.GetValue<string>()));

        var clock = Stopwatch.StartNew();
        await PostToOwnerAsync($"/admin/faults/kill?replica={Uri.EscapeDataString(replica)}&conversationId={Uri.EscapeDataString(cid)}");
        await page.WaitStateAsync("s.reconnects >= 1 && s.status === 'connected' && s.ready", "recovery after SIGKILL", 60);
        var recovered = await page.StateAsync();
        Assert.Equal(cid, recovered.GetProperty("conversationId").GetString());
        Assert.True(recovered.GetProperty("restoredItems").GetInt32() >= 2);
        output.WriteLine($"fault=process-kill conversation={cid} replica={replica} recoveryMs={clock.ElapsedMilliseconds} before={before} recovered={recovered}");
        Assert.True(await page.SendTextAsync("私の好きな色をもう一度答えてください。"));
        var answer = await page.WaitAssistantTranscriptAsync(2, 60);
        Assert.Contains("青", answer);
        await page.WaitStateAsync($"s.audioBytesReceived > {recovered.GetProperty("audioBytesReceived").GetInt64()}",
            "new audio after process recovery", 30);
        output.WriteLine($"followUp={answer} after={await page.StateAsync()}");
    }

    [RecoveryFact]
    public async Task P3b_audio_resumes_after_browser_scoped_packet_loss()
    {
        await using var page = await ZddPage.OpenAsync(fx);
        Assert.True(await page.StartAsync("p3b", fx.Settings.DemoToken, mic: true), await page.DiagnosticsAsync());
        await page.WaitStateAsync("s.audioBytesReceived > 0", "initial RTP audio");
        var before = await page.StateAsync();
        var cid = before.GetProperty("conversationId").GetString()!;
        var cdp = await page.Page.Context.NewCDPSessionAsync(page.Page);
        long duringStart = 0, duringEnd = 0;
        output.WriteLine((await cdp.SendAsync("Browser.getVersion"))?.ToString());
        try
        {
            await cdp.SendAsync("Network.emulateNetworkConditionsByRule", new Dictionary<string, object>
            {
                ["offline"] = false,
                ["blockP2P"] = true,
                ["matchedNetworkConditions"] = new[]
                {
                    new { urlPattern = "", latency = 0, downloadThroughput = -1, uploadThroughput = -1, packetLoss = 100 },
                },
            });
            await Task.Delay(TimeSpan.FromSeconds(3));
            duringStart = (await page.StateAsync()).GetProperty("audioBytesReceived").GetInt64();
            await Task.Delay(TimeSpan.FromSeconds(4));
            duringEnd = (await page.StateAsync()).GetProperty("audioBytesReceived").GetInt64();
            Assert.Equal(duringStart, duringEnd);
        }
        finally
        {
            await cdp.SendAsync("Network.emulateNetworkConditionsByRule",
                new Dictionary<string, object> { ["offline"] = false, ["blockP2P"] = false, ["matchedNetworkConditions"] = Array.Empty<object>() });
            await cdp.DetachAsync();
        }
        await page.WaitStateAsync($"s.audioBytesReceived > {duringEnd} && s.ready && s.status === 'connected'",
            "RTP audio after restoring the browser network", 60);
        var after = await page.StateAsync();
        Assert.Equal(cid, after.GetProperty("conversationId").GetString());
        output.WriteLine($"fault=browser-webrtc-packet-loss conversation={cid} before={before} duringStart={duringStart} duringEnd={duringEnd} after={after}");
    }

    async Task<string> WaitForSavedToolAsync(string cid)
    {
        using var http = new HttpClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fx.Settings.DemoToken);
        var deadline = DateTimeOffset.UtcNow.AddSeconds(90);
        while (DateTimeOffset.UtcNow < deadline)
        {
            using var response = await http.GetAsync($"{fx.Settings.BffUrl}/api/conversations/{cid}");
            response.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            foreach (var item in doc.RootElement.GetProperty("items").EnumerateArray())
                if (item.GetProperty("text").GetString() is { } text && text.StartsWith("[保存済みツール結果: get_server_info]"))
                    return text;
            await Task.Delay(1000);
        }
        throw new TimeoutException($"No persisted real get_server_info result for {cid}.");
    }

    async Task WaitForOutputAcknowledgedAsync(string cid)
    {
        var until = DateTimeOffset.UtcNow.AddSeconds(60);
        while (DateTimeOffset.UtcNow < until)
        {
            var recovery = await fx.Admin.GetAsync($"/admin/recovery/{Uri.EscapeDataString(cid)}");
            Assert.Equal("cosmos", recovery["storage"]!.GetValue<string>());
            if (recovery["pendingDelivery"]!.AsArray().Count == 0 && recovery["unresolved"]!.AsArray().Count == 0) return;
            await Task.Delay(500);
        }
        throw new TimeoutException($"No upstream function-output acknowledgement for {cid}.");
    }

    async Task PostToOwnerAsync(string path)
    {
        var until = DateTimeOffset.UtcNow.AddSeconds(20);
        while (true)
        {
            try { await fx.Admin.PostAsync(path); return; }
            catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.NotFound && DateTimeOffset.UtcNow < until)
            {
                await Task.Delay(250);
            }
        }
    }
}
