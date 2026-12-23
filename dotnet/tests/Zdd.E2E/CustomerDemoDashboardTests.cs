using Microsoft.Playwright;
using Xunit;

namespace Zdd.E2E;

[Collection("browser")]
public sealed class CustomerDemoDashboardTests(BrowserFixture fx)
{
    [Fact]
    public async Task Dashboard_shows_observations_and_routes_only_explicit_controls()
    {
        await using var context = await fx.Browser.NewContextAsync();
        var page = await context.NewPageAsync();
        var commands = new List<string>();
        await page.ExposeFunctionAsync("demoAction", (string value) => commands.Add(value));
        await page.SetContentAsync(await File.ReadAllTextAsync(BrowserFixture.AssetPath("customer-demo.html")));
        await page.Locator("#start").ClickAsync();
        Assert.Equal(["start"], commands);
        await page.EvaluateAsync("""
            () => window.renderDemo({
              phase: 'ローカルUI確認（合成データ）', message: 'Azure・Voice Liveには接続していません',
              selected: 'cx-ui', canFinish: false, afterScale: true,
              apps: [{app:'be', revision:'be--offline', original:['replica-a','replica-b'], current:['replica-a']}],
              calls: [{id:'cx-ui', pattern:'p3b', human:true, routes:{be:'replica-b'},
                continued:false, byteDelta:1200, failures:['再接続が発生しました'],
                state:{status:'connected', migrations:1, reconnects:1,
                  lastUser:'<img src=x onerror=alert(1)>', lastAssistant:'青です'}}]
            })
            """);
        Assert.Equal("replica-b", await page.Locator(".removed").InnerTextAsync());
        Assert.Contains("要確認", await page.Locator("#calls").InnerTextAsync());
        Assert.Equal(0, await page.Locator("#calls img").CountAsync());
        Assert.False(await page.Locator("#finish").IsEnabledAsync());
        await page.GetByRole(AriaRole.Button, new() { Name = "再生中", Exact = true }).ClickAsync();
        Assert.Equal("listen:cx-ui", commands[^1]);
        await page.EvaluateAsync("() => document.documentElement.setAttribute('data-theme', 'dark')");
        Assert.Equal("dark", await page.Locator("html").GetAttributeAsync("data-theme"));
        if (Environment.GetEnvironmentVariable("ZDD_DEMO_PREVIEW_DIR") is { Length: > 0 } directory)
        {
            Directory.CreateDirectory(directory);
            await page.ScreenshotAsync(new() { Path = Path.Combine(directory, "customer-demo-offline.png"), FullPage = true });
        }
        await page.WaitForTimeoutAsync(6200);
        Assert.Equal("更新停止 / 状態は未確認", await page.Locator("#freshness").InnerTextAsync());
    }

    [Fact]
    public async Task Output_mute_preserves_the_pre_mute_audio_probe()
    {
        await using var context = await fx.Browser.NewContextAsync();
        await context.AddInitScriptAsync(script: """
            (() => {
              const connect = AudioNode.prototype.connect;
              window.testGateMeters = [];
              AudioNode.prototype.connect = function (destination, ...args) {
                if (destination instanceof AudioDestinationNode) {
                  const analyser = this.context.createAnalyser();
                  analyser.fftSize = 1024;
                  const sink = this.context.createGain();
                  sink.gain.value = 0;
                  connect.call(this, analyser);
                  connect.call(analyser, sink);
                  connect.call(sink, destination);
                  window.testGateMeters.push({analyser, values: new Float32Array(analyser.fftSize)});
                }
                return connect.call(this, destination, ...args);
              };
            })();
            """);
        await context.AddInitScriptAsync(script:
            await File.ReadAllTextAsync(BrowserFixture.AssetPath("customer-demo-audio.js")) + "\n" +
            await File.ReadAllTextAsync(BrowserFixture.AssetPath("scale-in-probe.js")));
        var page = await context.NewPageAsync();
        await page.GotoAsync("about:blank");
        await page.SetContentAsync("<audio id='remote-audio'></audio>");
        await page.EvaluateAsync("""
            async () => {
              window.__zdd = { state: {status:'connected', audioBytesReceived:10} };
              window.testContext = new AudioContext();
              const oscillator = window.testContext.createOscillator();
              oscillator.connect(window.testContext.destination);
              oscillator.start();
              await window.testContext.resume();
              window.__demoAudible(false);
            }
            """);
        await page.WaitForFunctionAsync("() => window.__scaleInProbe.samples.some(s => s.rms > 0.001)");
        Assert.True(await page.Locator("audio").EvaluateAsync<bool>("e => e.muted"));
        Assert.True(await page.EvaluateAsync<bool>("""
            () => window.testGateMeters.length > 0 && window.testGateMeters.every(({analyser, values}) => {
              analyser.getFloatTimeDomainData(values);
              return Math.sqrt(values.reduce((sum, value) => sum + value * value, 0) / values.length) < 0.001;
            })
            """));
        await page.EvaluateAsync("() => window.__demoAudible(true)");
        Assert.False(await page.Locator("audio").EvaluateAsync<bool>("e => e.muted"));
        await page.WaitForFunctionAsync("""
            () => window.testGateMeters.some(({analyser, values}) => {
              analyser.getFloatTimeDomainData(values);
              return Math.sqrt(values.reduce((sum, value) => sum + value * value, 0) / values.length) > 0.001;
            })
            """);
        await page.EvaluateAsync("() => window.testContext.close()");
    }

    [Fact]
    public async Task Response_counter_survives_transcript_eviction_and_sample_cursor_keeps_failures_visible()
    {
        await using var context = await fx.Browser.NewContextAsync();
        var page = await context.NewPageAsync();
        await page.EvaluateAsync(await File.ReadAllTextAsync(BrowserFixture.AssetPath("customer-demo-read.js")));
        await page.EvaluateAsync("""
            () => {
              window.__zdd = { state:{status:'connected'},
                transcripts:Array.from({length:500}, () => ({role:'assistant', text:'同じ回答'})) };
              window.__scaleInProbe = {samples:[{rms:0.1, at:1000, status:'connected'}], errors:[]};
            }
            """);
        var first = await page.EvaluateAsync<JsonElement>("() => window.__readCustomerDemo()");
        Assert.Equal(500, first.GetProperty("answers").GetInt32());
        await page.EvaluateAsync("""
            () => {
              window.__zdd.transcripts.shift();
              window.__zdd.transcripts.push({role:'assistant', text:'同じ回答'});
              window.__scaleInProbe.samples.push({rms:0, at:2000, status:'reconnecting'});
            }
            """);
        var second = await page.EvaluateAsync<JsonElement>("() => window.__readCustomerDemo()");
        Assert.Equal(501, second.GetProperty("answers").GetInt32());
        Assert.True(second.GetProperty("nonConnectedSample").GetBoolean());
        var third = await page.EvaluateAsync<JsonElement>("() => window.__readCustomerDemo()");
        Assert.Equal(501, third.GetProperty("answers").GetInt32());
        Assert.Equal(1000, third.GetProperty("lastNonSilentAt").GetInt64());
        Assert.False(third.GetProperty("nonConnectedSample").GetBoolean());
    }
}
