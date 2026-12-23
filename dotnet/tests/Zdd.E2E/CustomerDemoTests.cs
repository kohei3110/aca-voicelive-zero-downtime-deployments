using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Microsoft.Playwright;
using Xunit;
using Xunit.Abstractions;
using Zdd.Ctl;

namespace Zdd.E2E;

public sealed class CustomerDemoFactAttribute : FactAttribute
{
    public CustomerDemoFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("ZDD_CUSTOMER_DEMO") != "1")
            Skip = "Use scripts/customer-demo.sh run to open the customer demo.";
    }
}

[Collection("browser")]
public sealed class CustomerDemoTests(BrowserFixture fx, ITestOutputHelper output)
{
    sealed class Call(string pattern, bool human, ZddPage page, string id, Dictionary<string, string> routes)
    {
        public string Pattern { get; } = pattern;
        public bool Human { get; } = human;
        public ZddPage Page { get; } = page;
        public string Id { get; } = id;
        public Dictionary<string, string> Routes { get; } = routes;
        public CustomerDemoEvidence Evidence { get; } = new(id);
        public int InitialMigrations { get; set; }
    }

    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    [CustomerDemoFact]
    public async Task Present_all_patterns_during_same_revision_scale_in()
    {
        string Required(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } value
            ? value : throw new InvalidOperationException($"{name} required");
        var subscription = Required("ZDD_SUBSCRIPTION_ID");
        Required("AZURE_CONFIG_DIR");
        Required("ZDD_DEMO_TOKEN");
        Required("ZDD_ADMIN_KEY");
        Required("ZDD_FE_URL");
        Required("ZDD_BFF_URL");
        var az = new Az(Required("ZDD_RG"));
        var directory = Required("ZDD_EVIDENCE_DIR");
        Directory.CreateDirectory(directory);
        var account = await az.RunAsync("account", "show");
        Assert.Equal(subscription, account!["id"]!.GetValue<string>());
        var revisions = new Dictionary<string, string>();
        var original = new Dictionary<string, string[]>();
        var current = new Dictionary<string, string[]>();
        var calls = new List<Call>();
        var timeline = new List<object>();
        var failures = new HashSet<string>();
        var actions = new ConcurrentQueue<string>();
        var phase = "開始待ち";
        var message = "ヘッドセットを装着して「会話を準備」を押してください。Azureの設定は変更しません。";
        var passed = false;
        var selected = "";
        var minutes = int.Parse(Environment.GetEnvironmentVariable("ZDD_DEMO_MINUTES") ?? "35");
        if (minutes is < 1 or > 45) throw new InvalidOperationException("ZDD_DEMO_MINUTES must be 1..45");
        var deadline = DateTimeOffset.UtcNow.AddMinutes(minutes);
        var probe = await File.ReadAllTextAsync(BrowserFixture.AssetPath("customer-demo-audio.js")) + "\n" +
            await File.ReadAllTextAsync(BrowserFixture.AssetPath("scale-in-probe.js")) + "\n" +
            await File.ReadAllTextAsync(BrowserFixture.AssetPath("customer-demo-read.js"));

        Task Save(string name, object value) => File.WriteAllTextAsync(Path.Combine(directory, name + ".json"),
            JsonSerializer.Serialize(value, Json));

        async Task<string[]> Replicas(string app) =>
            (await az.RunAsync("containerapp", "replica", "list", "-g", az.ResourceGroup, "-n", app,
                "--revision", revisions[app], "--subscription", subscription))!.AsArray()
                .Select(r => r!["name"]!.GetValue<string>()).Order().ToArray();

        async Task<string> Serving(string app)
        {
            var all = (await az.RunAsync("containerapp", "revision", "list", "-n", app, "-g", az.ResourceGroup,
                "--subscription", subscription))!.AsArray();
            var row = all.Single(r => r!["properties"]!["trafficWeight"]?.GetValue<int>() == 100)!;
            Assert.True(row["properties"]!["active"]!.GetValue<bool>());
            Assert.Equal("Healthy", row["properties"]!["healthState"]!.GetValue<string>());
            return row["name"]!.GetValue<string>();
        }

        async Task<Dictionary<string, string[]>> Inventory()
        {
            var result = new Dictionary<string, string[]>();
            foreach (var app in new[] { "bff", "be" })
            {
                Assert.Equal(revisions[app], await Serving(app));
                result[app] = await Replicas(app);
                var invalid = CustomerDemoEvidence.CheckReplicas(original[app], result[app]);
                if (invalid is not null) throw new InvalidOperationException($"{app}: {invalid}");
                if (current[app].Length == 1 && result[app].Length != 1)
                    throw new InvalidOperationException($"{app}: 縮退後にレプリカが再び増えました");
            }
            return result;
        }

        // This runner issues only read-only Azure CLI and admin requests.
        foreach (var app in new[] { "bff", "be" })
        {
            revisions[app] = await Serving(app);
            original[app] = await Replicas(app);
            Assert.Equal(2, original[app].Length);
            var registry = await fx.Admin.GetAsync($"/admin/registry?app={app}");
            Assert.DoesNotContain(registry["sessions"]!.AsArray(),
                s => s!["live"]!.GetValue<bool>());
        }
        current = original.ToDictionary(kv => kv.Key, kv => kv.Value.ToArray());
        await Save("before", new { at = DateTimeOffset.UtcNow, subscription, revisions, original });

        using var playwright = await Playwright.CreateAsync();
        await using var presenter = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
        {
            Channel = Environment.GetEnvironmentVariable("ZDD_CHROME_CHANNEL") ?? "chrome",
            Headless = false,
            Args = ["--autoplay-policy=no-user-gesture-required", "--disable-background-timer-throttling",
                "--disable-renderer-backgrounding"],
        });
        var screen = await presenter.NewPageAsync();
        await screen.ExposeFunctionAsync("demoAction", (string action) => actions.Enqueue(action));
        await screen.SetContentAsync(await File.ReadAllTextAsync(BrowserFixture.AssetPath("customer-demo.html")));

        bool Affected(Call call) => call.Routes.Any(route => !current[route.Key].Contains(route.Value));
        bool Complete(Call call) => call.Evidence.Continued && (!Affected(call) ||
            call.Evidence.Latest!.Migrations > call.InitialMigrations);
        async Task Render()
        {
            if (screen.IsClosed) throw new InvalidOperationException("一覧画面を閉じたため、デモを中止しました");
            var snapshot = new
            {
                at = DateTimeOffset.UtcNow, phase, message, passed, selected,
                failures, afterScale = calls.Count > 0 && calls.All(c => c.Evidence.AfterScaleAt is not null),
                canFinish = calls.Count >= 10 && calls.All(Complete),
                apps = revisions.Select(r => new { app = r.Key, revision = r.Value,
                    original = original[r.Key], current = current[r.Key] }),
                calls = calls.Select(c => new { id = c.Id, pattern = c.Pattern, human = c.Human,
                    routes = c.Routes, state = c.Evidence.Latest, failures = c.Evidence.Failures,
                    continued = Complete(c), affected = Affected(c),
                    byteDelta = c.Evidence.BeforeScale is { } before
                        ? c.Evidence.Latest!.AudioBytesReceived - before.AudioBytesReceived : 0 }),
            };
            await screen.EvaluateAsync("s => window.renderDemo(s)", JsonSerializer.SerializeToElement(snapshot, Json));
        }
        async Task Refresh()
        {
            foreach (var call in calls)
            {
                var reading = JsonSerializer.Deserialize<CustomerDemoReading>(
                    await call.Page.Page.EvaluateAsync<string>("() => JSON.stringify(window.__readCustomerDemo())"), Json)!;
                call.Evidence.Observe(reading);
            }
        }
        async Task Listen(string id)
        {
            // Mute every output before enabling one, including outputs in the other browser.
            foreach (var call in calls)
                await call.Page.Page.EvaluateAsync("() => window.__demoAudible(false)");
            selected = id;
            if (calls.SingleOrDefault(c => c.Id == id) is { } chosen)
                await chosen.Page.Page.EvaluateAsync("() => window.__demoAudible(true)");
        }
        async Task<bool> Commands()
        {
            while (actions.TryDequeue(out var action))
            {
                if (action == "stop") throw new InvalidOperationException("発表者がデモを終了しました");
                if (action == "human" && calls.FirstOrDefault(c => c.Human) is { } human)
                    await human.Page.Page.BringToFrontAsync();
                if (action.StartsWith("listen:")) await Listen(action["listen:".Length..]);
                if (action == "start" && calls.Count == 0) return true;
                if (action == "finish" && calls.Count >= 10 && calls.All(Complete)) passed = true;
            }
            return false;
        }
        async Task Add(string pattern, bool human)
        {
            if (DateTimeOffset.UtcNow >= deadline) throw new TimeoutException("準備中にデモの制限時間を超えました");
            var page = await ZddPage.OpenAsync(fx, probe, browser: human ? presenter : null);
            try
            {
                Assert.True(await page.StartAsync(pattern, fx.Settings.DemoToken, mic: true));
                await page.WaitStateAsync("s.status === 'connected'", "demo call connected", 90);
                var state = await page.StateAsync();
                var routes = new Dictionary<string, string>();
                if (pattern != "p3a")
                {
                    var app = pattern == "p2" ? "bff" : "be";
                    var replica = state.GetProperty("replica").GetString()!;
                    Assert.Contains(replica, original[app]);
                    routes[app] = replica;
                }
                var id = state.GetProperty("conversationId").GetString()!;
                Assert.StartsWith("cx-", id);
                if (pattern == "p1")
                {
                    var registry = await fx.Admin.GetAsync("/admin/registry?app=bff");
                    static string Field(JsonNode row, string name) =>
                        (row[name] ?? row[char.ToLowerInvariant(name[0]) + name[1..]])!.GetValue<string>();
                    routes["bff"] = registry["sessions"]!.AsArray().Where(s => s!["live"]!.GetValue<bool>() &&
                        Field(s, "ConversationId") == id && Field(s, "Revision") == revisions["bff"])
                        .Select(s => Field(s!, "Replica")).Distinct().Single();
                    Assert.Contains(routes["bff"], original["bff"]);
                }
                var call = new Call(pattern, human, page, id, routes);
                calls.Add(call);
                if (human) await Listen(id);
                await Refresh();
                await Render();
                await screen.BringToFrontAsync();
            }
            catch
            {
                if (!calls.Any(c => c.Page == page)) await page.DisposeAsync();
                throw;
            }
        }
        bool Covered(string pattern)
        {
            var matching = calls.Where(c => c.Pattern == pattern).ToList();
            if (matching.Count < 2) return false;
            var apps = pattern switch { "p1" => new[] { "bff", "be" }, "p2" => ["bff"],
                "p3a" => [], _ => ["be"] };
            return apps.All(app => original[app].All(replica =>
                matching.Any(c => c.Routes.GetValueOrDefault(app) == replica)));
        }

        Task<Dictionary<string, string[]>>? pendingInventory = null;
        try
        {
            while (!await Commands())
            {
                if (DateTimeOffset.UtcNow >= deadline) throw new TimeoutException("開始待ちで制限時間を超えました");
                await Render();
                await Task.Delay(500);
            }
            phase = "会話の準備";
            message = "P3bは実マイクです。「好きな色は青です。覚えてください」と話してください。他の会話は合成音声で進みます。";
            await Add("p3b", human: true);
            foreach (var pattern in new[] { "p1", "p2", "p3a", "p3b", "p4" })
            {
                while (!Covered(pattern) && calls.Count(c => c.Pattern == pattern) < 6)
                {
                    await Commands();
                    await Add(pattern, human: false);
                }
                Assert.True(Covered(pattern), $"{pattern}: 両レプリカへの配置を確認できませんでした。上限6会話で停止します");
            }
            var warmupDeadline = DateTimeOffset.UtcNow.AddMinutes(2);
            while (calls.Any(c => c.Evidence.Latest is not { Answers: > 0, AudioBytesReceived: > 0, LastUser.Length: > 0 }))
            {
                if (DateTimeOffset.UtcNow >= deadline || DateTimeOffset.UtcNow >= warmupDeadline)
                    throw new TimeoutException("初回の応答・音声を確認できませんでした");
                await Commands();
                await Refresh();
                await Render();
                Assert.All(calls, c => Assert.Equal("", c.Evidence.Latest!.LastError));
                await Task.Delay(1000);
            }
            current = await Inventory();
            Assert.All(current, row => Assert.Equal(2, row.Value.Length));
            await Refresh();
            foreach (var call in calls)
            {
                call.InitialMigrations = call.Evidence.Latest!.Migrations;
                Assert.Equal(0, call.InitialMigrations);
                call.Evidence.Monitoring = true;
                call.Evidence.Observe(call.Evidence.Latest);
            }
            phase = "縮退を監視";
            message = "BFF・BEの同一リビジョンが2→1になるのを待ちます。P3bの会話を続けてください。";
            var nextInventory = DateTimeOffset.MinValue;
            while (!passed && DateTimeOffset.UtcNow < deadline)
            {
                await Commands();
                await Refresh();
                if (pendingInventory is { IsCompleted: true })
                {
                    current = await pendingInventory;
                    pendingInventory = null;
                    timeline.Add(new { at = DateTimeOffset.UtcNow, current,
                        calls = calls.Select(c => new { c.Id, state = c.Evidence.Latest }).ToArray() });
                    await Save("timeline", timeline);
                    if (current.Values.All(r => r.Length == 1) && calls.All(c => c.Evidence.AfterScaleAt is null))
                    {
                        await Refresh();
                        var at = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                        foreach (var call in calls) call.Evidence.MarkAfterScale(at);
                        phase = "縮退後の応答を確認";
                        message = "両アプリが同一リビジョンで1台になりました。「好きな色は何でしたか」と話してください。新しい応答・音声を全会話で確認します。";
                    }
                }
                if (pendingInventory is null && DateTimeOffset.UtcNow >= nextInventory)
                {
                    pendingInventory = Inventory();
                    nextInventory = DateTimeOffset.UtcNow.AddSeconds(15);
                }
                if (calls.Any(c => c.Evidence.Failures.Count > 0))
                {
                    phase = "継続条件を満たしません";
                    message = "赤い会話の状態を確認してください。回復しても失敗記録は消しません。音声の無欠落は判定しません。";
                }
                await Render();
                await Task.Delay(1000);
            }
            if (!passed) throw new TimeoutException("制限時間内に全会話の確認と発表者の聞き取り確認を完了できませんでした");
            Assert.All(calls, c => Assert.True(Complete(c), $"{c.Pattern}: 最後の読み取りで継続条件を満たしませんでした"));
            phase = "確認完了";
            message = "全会話で縮退後の応答・新たな非無音の音声を確認し、発表者が聞き取りを確認しました。音声の無欠落を保証する結果ではありません。";
        }
        catch (Exception ex)
        {
            passed = false;
            failures.Add(ex.Message);
            phase = "中止・未合格";
            message = "本番画面に秘密値や例外詳細を出さず終了します。保護されたresult.jsonを確認してください。";
            throw;
        }
        finally
        {
            if (pendingInventory is not null)
            {
                try { await pendingInventory; }
                catch (Exception ex)
                {
                    failures.Add(ex.Message);
                    passed = false;
                    phase = "中止・未合格";
                    message = "最後のAzure照会が失敗しました。確認完了として扱いません。";
                }
            }
            foreach (var call in calls)
            {
                try
                {
                    await Save(call.Id, new { call.Pattern, call.Human, call.Routes,
                        state = await call.Page.StateAsync(), failures = call.Evidence.Failures,
                        continued = Complete(call), beforeScale = call.Evidence.BeforeScale, call.Evidence.AfterScaleAt,
                        transcripts = (await call.Page.TranscriptsAsync()).Select(t => new { t.Role, t.Text }),
                        probe = await call.Page.Page.EvaluateAsync<JsonElement>("() => window.__scaleInProbe") });
                }
                catch (Exception ex) { failures.Add($"{call.Id}: 証跡保存失敗: {ex.Message}"); }
                finally
                {
                    try { await call.Page.DisposeAsync(); }
                    catch (Exception ex) { failures.Add($"{call.Id}: 会話停止失敗: {ex.Message}"); }
                }
            }
            if (failures.Count > 0)
            {
                passed = false;
                phase = "中止・未合格";
                message = "デモまたは終了処理でエラーが発生しました。保護されたresult.jsonを確認してください。";
            }
            else message += " 全会話を停止しました。画面は停止前の観測結果です。";
            await Save("result", new { passed, at = DateTimeOffset.UtcNow,
                phase, failures, revisions, original, current });
            if (!screen.IsClosed)
            {
                // Raw exceptions can contain endpoints and diagnostic response text.
                await screen.EvaluateAsync("s => window.renderDemo(s)",
                    JsonSerializer.SerializeToElement(new { phase, message, passed, failures = Array.Empty<string>() }, Json));
                await screen.ScreenshotAsync(new() { Path = Path.Combine(directory, "screen.png"), FullPage = true });
            }
            output.WriteLine($"Demo evidence: {directory}");
        }
        Assert.True(passed && failures.Count == 0, "Demo did not complete successfully; see protected result.json");
    }
}
