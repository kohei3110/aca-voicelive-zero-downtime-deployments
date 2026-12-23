using Xunit;
using Xunit.Abstractions;
using Zdd.Ctl;

namespace Zdd.E2E;

/// <summary>
/// Azure 上で実際にリリースを行い、会話中のセッションが切れないことを確認する。
/// 事前に scripts/push-images.sh でタグ付きイメージを push しておく。
///   ZDD_RG, ZDD_IMAGE_NAMESPACE, ZDD_RELEASE_TAGS（例: v2,v3,v4。リビジョン名の後ろとイメージのタグを兼ねる）
/// </summary>
[Collection("browser")]
public sealed class ReleaseTests(BrowserFixture fx, ITestOutputHelper output)
{
    const string AskColor = "好きな色を1つだけ、一言で答えてください。";
    const string AskAgain = "さっき答えた色は何でしたか。色の名前だけ答えてください。";

    static string[] Tags => Environment.GetEnvironmentVariable("ZDD_RELEASE_TAGS")!.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    static string Image(string app, string tag) => $"ghcr.io/{Environment.GetEnvironmentVariable("ZDD_IMAGE_NAMESPACE")}/zdd-{app}:{tag}";

    Controller NewController(AdminClient admin) =>
        new(new Az(Environment.GetEnvironmentVariable("ZDD_RG")!), admin, line => output.WriteLine(line));

    AdminClient NewAdmin() => new(fx.Settings.BffUrl, fx.Settings.AdminKey);

    async Task<ZddPage> StartAsync(string pattern)
    {
        var page = await ZddPage.OpenAsync(fx);
        var mic = IsWebRtc(pattern);
        Assert.True(await page.StartAsync(pattern, fx.Settings.DemoToken, mic), await page.DiagnosticsAsync());
        if (!mic) Assert.True(await page.SendTextAsync(AskColor));
        await page.WaitAssistantTranscriptAsync(1, 60);
        return page;
    }

    static bool IsWebRtc(string pattern) => pattern.StartsWith("p3") || pattern == "p4";

    static async Task<string> RevisionAsync(ZddPage page) => (await page.StateAsync()).GetProperty("revision").GetString() ?? "";

    /// <summary>移行後も会話が続く: テキストの質問に答える（p1 / p2）か、偽マイクの次の質問に答える（p3）。</summary>
    static async Task AssertStillConversingAsync(ZddPage page, string pattern)
    {
        var before = (await page.TranscriptsAsync()).Count(t => t.Role == "assistant");
        if (!IsWebRtc(pattern)) Assert.True(await page.SendTextAsync(AskAgain), await page.DiagnosticsAsync());
        await page.WaitAssistantTranscriptAsync(before + 1, 90);
        var state = await page.StateAsync();
        Assert.Equal("connected", state.GetProperty("status").GetString());
        Assert.Equal(0, state.GetProperty("reconnects").GetInt32());
        Assert.Equal("", state.GetProperty("lastError").GetString());
    }

    [ReleaseFact]
    public async Task Migrate_mode_release_of_be_and_bff_keeps_every_pattern_alive()
    {
        using var admin = NewAdmin();
        var ctl = NewController(admin);
        var patterns = new[] { "p1", "p2", "p3a", "p3b", "p4" };
        var pages = new Dictionary<string, ZddPage>();
        try
        {
            foreach (var p in patterns) pages[p] = await StartAsync(p);
            output.WriteLine("sessions: " + string.Join(", ", await Task.WhenAll(patterns.Select(async p => $"{p}={await RevisionAsync(pages[p])}"))));
            await ctl.StatusAsync(["be", "bff"]);

            // BE を入れ替える。P1（BE が WebSocket を保持）と P3b / P4（BE が制御用 WebSocket を保持）は新リビジョンへ移る。
            var beTag = Tags[0];
            Assert.Equal(0, await ctl.ReleaseAsync(new ReleaseOptions("be", Image("be", beTag), beTag, "migrate", TimeSpan.FromSeconds(60), TimeSpan.FromMinutes(5), Force: false)));
            foreach (var p in patterns) await AssertStillConversingAsync(pages[p], p);
            Assert.Equal($"be--{beTag}", await RevisionAsync(pages["p1"]));
            Assert.Equal($"be--{beTag}", await RevisionAsync(pages["p3b"]));
            Assert.Equal($"be--{beTag}", await RevisionAsync(pages["p4"]));

            // BFF を入れ替える。P2（BFF が WebSocket を保持）と P1 のトンネルは新リビジョンへ移る。
            var bffTag = Tags[1];
            Assert.Equal(0, await ctl.ReleaseAsync(new ReleaseOptions("bff", Image("bff", bffTag), bffTag, "migrate", TimeSpan.FromSeconds(60), TimeSpan.FromMinutes(5), Force: false)));
            foreach (var p in patterns) await AssertStillConversingAsync(pages[p], p);
            Assert.Equal($"bff--{bffTag}", await RevisionAsync(pages["p2"]));

            await ctl.StatusAsync(["be", "bff"]);
            foreach (var p in patterns)
                output.WriteLine($"{p}: {await pages[p].StateAsync()}");
        }
        finally
        {
            foreach (var page in pages.Values) await page.DisposeAsync();
        }
    }

    [ReleaseFact]
    public async Task Wait_mode_release_keeps_the_old_revision_until_the_session_ends()
    {
        using var admin = NewAdmin();
        var ctl = NewController(admin);
        var az = new Az(Environment.GetEnvironmentVariable("ZDD_RG")!);
        var tag = Tags[2];
        var page = await StartAsync("p2");
        try
        {
            var oldRevision = await RevisionAsync(page);
            var release = Task.Run(() => ctl.ReleaseAsync(new ReleaseOptions("bff", Image("bff", tag), tag, "wait", TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(10), Force: false)));

            // 新リビジョンにトラフィックが移るまで待つ。その後も旧リビジョンの会話は続き、旧リビジョンは止まらない。
            var deadline = DateTime.UtcNow.AddMinutes(8);
            while (DateTime.UtcNow < deadline && !(await az.RevisionsAsync("bff")).Any(r => r.Name == $"bff--{tag}" && r.Traffic == 100))
                await Task.Delay(5000);
            await Task.Delay(30_000);

            var state = await page.StateAsync();
            Assert.False(release.IsCompleted, "the old revision still has a live session");
            Assert.Equal(oldRevision, await RevisionAsync(page));
            Assert.Equal(0, state.GetProperty("migrations").GetInt32());
            Assert.True((await az.RevisionsAsync("bff")).Single(r => r.Name == oldRevision).Active);
            await AssertStillConversingAsync(page, "p2");

            // 会話を終えると、旧リビジョンのセッションが 0 になり、リリースが完了して旧リビジョンが止まる。
            await page.StopAsync();
            Assert.Equal(0, await release.WaitAsync(TimeSpan.FromMinutes(5)));
            Assert.DoesNotContain(await az.RevisionsAsync("bff"), r => r.Name == oldRevision && r.Active);
        }
        finally
        {
            await page.DisposeAsync();
        }
    }
}
