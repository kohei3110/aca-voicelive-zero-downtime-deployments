using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Playwright;
using Xunit;

namespace Zdd.E2E;

/// <summary>システムの Chrome を、偽マイク（WAV を繰り返し入力）で起動する。</summary>
public sealed class BrowserFixture : IAsyncLifetime
{
    public E2eSettings Settings { get; } = E2eSettings.FromEnvironment();
    public ZddAdminApi Admin { get; private set; } = default!;
    IPlaywright? _playwright;
    public IBrowser Browser { get; private set; } = default!;

    public static string AssetPath(string name) => Path.Combine(AppContext.BaseDirectory, "assets", name);

    public async Task InitializeAsync()
    {
        Admin = new ZddAdminApi(Settings);
        _playwright = await Playwright.CreateAsync();
        Browser = await _playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
        {
            Channel = Environment.GetEnvironmentVariable("ZDD_CHROME_CHANNEL") ?? "chrome",
            Headless = Environment.GetEnvironmentVariable("ZDD_HEADED") != "1",
            IgnoreDefaultArgs = Environment.GetEnvironmentVariable("ZDD_CUSTOMER_DEMO") == "1" ? ["--mute-audio"] : null,
            Args =
            [
                "--use-fake-device-for-media-stream",
                "--use-fake-ui-for-media-stream",
                $"--use-file-for-fake-audio-capture={Environment.GetEnvironmentVariable("ZDD_E2E_WAV") ?? AssetPath("ask-server-ja.wav")}",
                "--autoplay-policy=no-user-gesture-required",
                "--disable-background-timer-throttling",
                "--disable-renderer-backgrounding",
            ],
        });
    }

    public async Task DisposeAsync()
    {
        await Browser.CloseAsync();
        _playwright?.Dispose();
    }
}

[CollectionDefinition("browser")]
public sealed class BrowserCollection : ICollectionFixture<BrowserFixture>;

/// <summary>FE が公開する window.__zdd を操作する。</summary>
public sealed class ZddPage : IAsyncDisposable
{
    readonly IBrowserContext _context;
    public IPage Page { get; }
    public List<string> Console { get; } = [];

    ZddPage(IBrowserContext context, IPage page) { _context = context; Page = page; }

    public static async Task<ZddPage> OpenAsync(BrowserFixture fx, string? initScript = null, string? bffBaseUrl = null,
        IBrowser? browser = null)
    {
        var context = await (browser ?? fx.Browser).NewContextAsync(new BrowserNewContextOptions { Permissions = ["microphone"] });
        if (initScript is not null) await context.AddInitScriptAsync(script: initScript);
        if (bffBaseUrl is not null)
            await context.RouteAsync("**/config.json", async route =>
            {
                var response = await route.FetchAsync();
                var config = JsonNode.Parse(await response.TextAsync())!;
                config["bffBaseUrl"] = bffBaseUrl;
                await route.FulfillAsync(new RouteFulfillOptions { Response = response, Body = config.ToJsonString() });
            });
        var page = await context.NewPageAsync();
        var zp = new ZddPage(context, page);
        page.Console += (_, m) => zp.Console.Add($"[{m.Type}] {m.Text}");
        page.PageError += (_, e) => zp.Console.Add($"[pageerror] {e}");
        await page.GotoAsync(fx.Settings.FeUrl + "/");
        await page.WaitForFunctionAsync("() => !!window.__zdd");
        return zp;
    }

    public Task<bool> StartAsync(string pattern, string token, bool mic, string? conversationId = null) =>
        Page.EvaluateAsync<bool>("o => window.__zdd.start(o)", new { pattern, token, mic, conversationId });

    public Task StopAsync() => Page.EvaluateAsync("() => window.__zdd.stop()");

    public Task<bool> SendTextAsync(string text) => Page.EvaluateAsync<bool>("t => window.__zdd.sendText(t)", text);

    public async Task<JsonElement> StateAsync() =>
        await Page.EvaluateAsync<JsonElement>("() => JSON.parse(JSON.stringify(window.__zdd.state))");

    public async Task<IReadOnlyList<(string Role, string Text)>> TranscriptsAsync()
    {
        var items = await Page.EvaluateAsync<JsonElement>("() => JSON.parse(JSON.stringify(window.__zdd.transcripts))");
        return items.EnumerateArray().Select(i => (i.GetProperty("role").GetString() ?? "", i.GetProperty("text").GetString() ?? "")).ToList();
    }

    public async Task<IReadOnlyList<string>> EventTypesAsync()
    {
        var ev = await Page.EvaluateAsync<JsonElement>("() => JSON.parse(JSON.stringify(window.__zdd.events))");
        return ev.EnumerateArray().Select(e => e.GetProperty("type").GetString() ?? "").ToList();
    }

    public async Task WaitStateAsync(string jsPredicate, string what, int timeoutSeconds = 45)
    {
        try
        {
            await Page.WaitForFunctionAsync($"() => {{ const s = window.__zdd.state; return {jsPredicate}; }}",
                null, new PageWaitForFunctionOptions { Timeout = timeoutSeconds * 1000, PollingInterval = 250 });
        }
        catch (TimeoutException)
        {
            throw new Xunit.Sdk.XunitException($"Timed out waiting for: {what}\n{await DiagnosticsAsync()}");
        }
    }

    public async Task<string> WaitAssistantTranscriptAsync(int minCount, int timeoutSeconds = 45)
    {
        await WaitStateAsync("window.__zdd.transcripts.filter(t => t.role === 'assistant').length >= " + minCount,
            $"assistant transcript #{minCount}", timeoutSeconds);
        return (await TranscriptsAsync()).Where(t => t.Role == "assistant").ElementAt(minCount - 1).Text;
    }

    public async Task<string> DiagnosticsAsync()
    {
        var state = await Page.EvaluateAsync<JsonElement>("() => JSON.parse(JSON.stringify(window.__zdd.state))");
        var events = await Page.EvaluateAsync<JsonElement>("() => window.__zdd.events.slice(-25).map(e => e.type + ' ' + e.summary)");
        var transcripts = await TranscriptsAsync();
        return $"state={state}\nevents:\n  {string.Join("\n  ", events.EnumerateArray().Select(e => e.GetString()))}\n" +
               $"transcripts:\n  {string.Join("\n  ", transcripts.Select(t => $"{t.Role}: {t.Text}"))}\nconsole:\n  {string.Join("\n  ", Console.TakeLast(15))}";
    }

    public async ValueTask DisposeAsync()
    {
        try { await StopAsync(); } catch (PlaywrightException) { }
        await _context.CloseAsync();
    }
}
