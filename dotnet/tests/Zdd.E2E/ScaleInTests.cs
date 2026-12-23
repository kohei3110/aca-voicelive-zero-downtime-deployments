using System.Text.Json.Nodes;
using Xunit;
using Xunit.Abstractions;
using Zdd.Ctl;

namespace Zdd.E2E;

public sealed class ScaleInFactAttribute : FactAttribute
{
    public ScaleInFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("ZDD_SCALE_IN") != "1")
            Skip = "Set ZDD_SCALE_IN=1 with prepared cron-scaled BFF/BE revisions.";
    }
}

[Collection("browser")]
public sealed class ScaleInTests(BrowserFixture fx, ITestOutputHelper output)
{
    sealed record Call(string Pattern, ZddPage Page, string ConversationId, string Replica, int Generation);

    [ScaleInFact]
    public async Task Actual_replica_scale_in_preserves_active_conversations()
    {
        var az = new Az(Environment.GetEnvironmentVariable("ZDD_RG") ?? throw new InvalidOperationException("ZDD_RG required"));
        var evidence = Environment.GetEnvironmentVariable("ZDD_EVIDENCE_DIR") ?? throw new InvalidOperationException("ZDD_EVIDENCE_DIR required");
        Directory.CreateDirectory(evidence);
        var revisions = new Dictionary<string, string>();
        var original = new Dictionary<string, HashSet<string>>();
        var removed = new Dictionary<string, HashSet<string>>();
        var calls = new List<Call>();
        var timeline = new List<object>();
        var microphone = Environment.GetEnvironmentVariable("ZDD_SCALE_IN_MIC") == "1";
        var patterns = microphone ? new[] { "p1", "p2" } : new[] { "p1", "p2", "p3a", "p3b", "p4" };
        var probe = await File.ReadAllTextAsync(BrowserFixture.AssetPath("scale-in-probe.js"));

        async Task<HashSet<string>> Replicas(string app) =>
            (await az.RunAsync("containerapp", "replica", "list", "-g", az.ResourceGroup, "-n", app,
                "--revision", revisions[app]))!.AsArray().Select(r => r!["name"]!.GetValue<string>()).ToHashSet();

        async Task Save(string name, object value) =>
            await File.WriteAllTextAsync(Path.Combine(evidence, name + ".json"),
                JsonSerializer.Serialize(value, new JsonSerializerOptions { WriteIndented = true }));

        try
        {
            foreach (var app in new[] { "be", "bff" })
            {
                var revision = (await az.RevisionsAsync(app)).Single(r => r.Traffic == 100);
                revisions[app] = revision.Name;
                original[app] = await Replicas(app);
                Assert.Equal(2, original[app].Count);
            }
            await Save("before", new { at = DateTimeOffset.UtcNow, revisions, replicas = original });

            foreach (var pattern in patterns)
            {
                var app = pattern == "p2" ? "bff" : "be";
                var seen = new HashSet<string>();
                for (var attempt = 0; attempt < (pattern == "p3a" ? 1 : 8) && seen.Count < 2; attempt++)
                {
                    var page = await ZddPage.OpenAsync(fx, probe);
                    try
                    {
                        var rtc = pattern is "p3a" or "p3b" or "p4";
                        Assert.True(await page.StartAsync(pattern, fx.Settings.DemoToken, rtc || microphone), await page.DiagnosticsAsync());
                        if (!rtc && !microphone)
                            Assert.True(await page.SendTextAsync("私の好きな色は青です。覚えました、とだけ返してください。"));
                        await page.WaitAssistantTranscriptAsync(1, 90);
                        var state = await page.StateAsync();
                        var replica = state.GetProperty("replica").GetString()!;
                        Assert.Contains(replica, original[app]);
                        seen.Add(replica);
                        calls.Add(new Call(pattern, page, state.GetProperty("conversationId").GetString()!, replica,
                            state.GetProperty("generation").GetInt32()));
                        output.WriteLine($"START {pattern} {calls[^1].ConversationId} {replica}");
                    }
                    catch
                    {
                        await page.DisposeAsync();
                        throw;
                    }
                }
                if (pattern != "p3a") Assert.Equal(2, seen.Count);
            }
            await Save("calls-before", calls.Select(c => new { c.Pattern, c.ConversationId, c.Replica, c.Generation }));

            var deadline = DateTimeOffset.UtcNow.AddMinutes(30);
            while (DateTimeOffset.UtcNow < deadline && removed.Count < 2)
            {
                var counts = new Dictionary<string, object>();
                foreach (var app in new[] { "bff", "be" })
                {
                    var serving = (await az.RevisionsAsync(app)).Single(r => r.Traffic == 100);
                    Assert.Equal(revisions[app], serving.Name);
                    var current = await Replicas(app);
                    counts[app] = current;
                    if (current.Count == 1 && !removed.ContainsKey(app))
                    {
                        var gone = original[app].Except(current).ToHashSet();
                        Assert.Single(gone);
                        removed[app] = gone;
                        output.WriteLine($"SCALE_IN {DateTimeOffset.UtcNow:O} {app} {revisions[app]} 2->1 removed={string.Join(",", gone)}");
                    }
                }
                var states = await Task.WhenAll(calls.Select(async c => new { c.Pattern, c.ConversationId, state = await c.Page.StateAsync() }));
                timeline.Add(new { at = DateTimeOffset.UtcNow, replicas = counts, calls = states });
                await Save("timeline", timeline);
                foreach (var entry in states)
                {
                    Assert.Equal("connected", entry.state.GetProperty("status").GetString());
                    Assert.Equal(0, entry.state.GetProperty("reconnects").GetInt32());
                    Assert.Equal("", entry.state.GetProperty("lastError").GetString());
                }
                foreach (var call in calls.Where(c => !microphone && c.Pattern is "p1" or "p2"))
                {
                    var state = await call.Page.StateAsync();
                    if (!state.GetProperty("migrationInProgress").GetBoolean() &&
                        string.IsNullOrEmpty(state.GetProperty("partialAssistant").GetString()))
                        Assert.True(await call.Page.SendTextAsync("私の好きな色を一度だけ答えてください。"));
                }
                await Task.Delay(TimeSpan.FromSeconds(10));
            }
            Assert.Equal(2, removed.Count);
            foreach (var call in calls)
            {
                var app = call.Pattern == "p2" ? "bff" : "be";
                var affected = call.Pattern != "p3a" && removed[app].Contains(call.Replica);
                if (affected)
                    await call.Page.WaitStateAsync("s.migrations >= 1 && !s.migrationInProgress", "scale-in migration completed", 120);
                var answers = (await call.Page.TranscriptsAsync()).Count(t => t.Role == "assistant");
                if (!microphone && call.Pattern is "p1" or "p2")
                    Assert.True(await call.Page.SendTextAsync("最初に伝えた私の好きな色だけ答えてください。"));
                var answer = await call.Page.WaitAssistantTranscriptAsync(answers + 1, 90);
                if (!microphone && call.Pattern is "p1" or "p2") Assert.Contains("青", answer);
                if (microphone)
                {
                    Assert.Contains("青", answer);
                    Assert.Contains(await call.Page.TranscriptsAsync(), t => t.Role == "user" && t.Text.Contains("青"));
                }
                var after = await call.Page.StateAsync();
                Assert.Equal(call.ConversationId, after.GetProperty("conversationId").GetString());
                Assert.Equal(0, after.GetProperty("reconnects").GetInt32());
                Assert.True(after.GetProperty("audioBytesReceived").GetInt64() > 0);
                var samples = await call.Page.Page.EvaluateAsync<JsonElement>("() => window.__scaleInProbe");
                var connectedSamples = samples.GetProperty("samples").EnumerateArray()
                    .SkipWhile(s => s.GetProperty("status").GetString() != "connected").ToList();
                Assert.NotEmpty(connectedSamples);
                Assert.All(connectedSamples, s => Assert.Equal("connected", s.GetProperty("status").GetString()));
                Assert.Contains(connectedSamples, s => s.GetProperty("rms").GetDouble() > 0.001);
                Assert.Empty(samples.GetProperty("errors").EnumerateArray());
                await Save(call.ConversationId + "-after", new
                {
                    call.Pattern, affected, originalReplica = call.Replica, state = after,
                    transcripts = (await call.Page.TranscriptsAsync()).Select(t => new { role = t.Role, text = t.Text }),
                    probe = samples,
                    events = await call.Page.Page.EvaluateAsync<JsonElement>("() => window.__zdd.events"),
                });
                output.WriteLine($"AFTER {call.Pattern} {call.ConversationId} affected={affected} {after}");
            }
            await Save("result", new { passed = true, microphone, at = DateTimeOffset.UtcNow, revisions, original, removed });
        }
        finally
        {
            await Save("timeline", timeline);
            foreach (var call in calls)
            {
                try
                {
                    await Save(call.ConversationId + "-diagnostics", new
                    {
                        call.Pattern, state = await call.Page.StateAsync(), diagnostics = await call.Page.DiagnosticsAsync(),
                        probe = await call.Page.Page.EvaluateAsync<JsonElement>("() => window.__scaleInProbe"),
                    });
                }
                finally { await call.Page.DisposeAsync(); }
            }
        }
    }
}
