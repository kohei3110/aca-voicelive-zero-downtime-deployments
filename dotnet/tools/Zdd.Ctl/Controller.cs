namespace Zdd.Ctl;

public sealed record ReleaseOptions(string App, string Image, string Suffix, string Mode, TimeSpan WaitTimeout, TimeSpan Timeout, bool Force);

/// <summary>
/// 無停止リリースの手順。
///   1. 新リビジョンをトラフィック 0% で作り、正常になるまで待つ
///   2. 新規接続のトラフィックを新リビジョンへ移す（既存の WebSocket / 通話は旧リビジョンに残る）
///   3. 旧リビジョンを draining にする（wait: 自然終了を待つ / migrate: 発話の切れ目で新リビジョンへ移す）
///   4. 台帳上の旧リビジョンの生きているセッションが 0 になるまで待つ
///   5. 旧リビジョンを停止する
/// </summary>
public sealed class Controller(Az az, AdminClient admin, Action<string> log)
{
    static string Stamp => DateTime.Now.ToString("HH:mm:ss");
    void Say(string message) => log($"[{Stamp}] {message}");

    public async Task StatusAsync(IEnumerable<string> apps)
    {
        foreach (var app in apps)
        {
            var revisions = await az.RevisionsAsync(app);
            var registry = await admin.RegistryAsync(app);
            var states = (await admin.GetAsync($"admin/revisions?app={app}")).AsArray()
                .ToDictionary(r => r!["revision"]!.GetValue<string>(), r => $"{r!["state"]}/{r["mode"]}");
            Say($"{app}:");
            foreach (var r in revisions.Where(r => r.Active || registry.Live(r.Name) > 0))
                log($"    {r.Name,-14} traffic={r.Traffic,3}% replicas={r.Replicas} health={r.Health,-8} live-sessions={registry.Live(r.Name),3} " +
                    $"drain={states.GetValueOrDefault(r.Name, "-")} [{registry.Describe(r.Name)}]");
        }
    }

    public async Task DrainAsync(string app, string revision, string mode)
    {
        await admin.SetRevisionAsync(app, revision, "draining", mode);
        Say($"{revision} を draining（mode={mode}）にしました");
    }

    public async Task<int> RetireAsync(string app, string revision, TimeSpan timeout)
    {
        if (!await WaitEmptyAsync(app, revision, timeout, null, default))
        {
            Say($"{revision}: セッションが残っているため、旧リビジョンは停止しません");
            return 2;
        }

        await az.RunAsync("containerapp", "revision", "deactivate", "-n", app, "-g", az.ResourceGroup, "--revision", revision);
        await admin.SetRevisionAsync(app, revision, "retired", "wait");
        Say($"{revision} を停止しました");
        return 0;
    }

    public Task RollbackAsync(string app, string revision) => RollbackCoreAsync(app, revision);

    async Task RollbackCoreAsync(string app, string revision)
    {
        await az.RunAsync("containerapp", "revision", "activate", "-n", app, "-g", az.ResourceGroup, "--revision", revision);
        await admin.SetRevisionAsync(app, revision, "active", "wait");
        await az.SetTrafficAsync(app, revision, 100);
        Say($"{revision} にトラフィックを 100% 戻しました");
    }

    public async Task<int> ReleaseAsync(ReleaseOptions o)
    {
        var app = o.App;
        var newRevision = $"{app}--{o.Suffix}";
        var before = await az.RevisionsAsync(app);
        var old = before.Where(r => r.Traffic > 0 && r.Name != newRevision).Select(r => r.Name).ToList();
        if (old.Count == 0) throw new InvalidOperationException($"{app} にトラフィックを受けている旧リビジョンがありません");
        Say($"release {app}: {string.Join(", ", old)} → {newRevision} (mode={o.Mode})");

        Say("1/5 新リビジョンを作成します（トラフィック 0%）");
        await az.RunAsync("containerapp", "update", "-n", app, "-g", az.ResourceGroup, "--image", o.Image, "--revision-suffix", o.Suffix,
            "--set-env-vars", $"APP_VERSION={o.Suffix}");
        await WaitHealthyAsync(app, newRevision, TimeSpan.FromMinutes(6));
        await admin.SetRevisionAsync(app, newRevision, "active", "wait");

        Say("2/5 新規接続のトラフィックを新リビジョンへ移します");
        await az.SetTrafficAsync(app, newRevision, 100);

        Say("3/5 旧リビジョンを draining にします");
        foreach (var rev in old) await admin.SetRevisionAsync(app, rev, "draining", o.Mode);

        Say("4/5 旧リビジョンのセッションが 0 になるまで待ちます");
        var drained = true;
        foreach (var rev in old)
            drained &= await WaitEmptyAsync(app, rev, o.Timeout, o.Mode == "wait" ? o.WaitTimeout : null, default);

        if (!drained && !o.Force)
        {
            Say("セッションが残っているため、旧リビジョンは停止しません（--force で強制停止、rollback で戻せます）");
            return 2;
        }

        Say("5/5 旧リビジョンを停止します（SIGTERM → 猶予時間内に残りの接続を移行）");
        foreach (var rev in old)
        {
            await az.RunAsync("containerapp", "revision", "deactivate", "-n", app, "-g", az.ResourceGroup, "--revision", rev);
            await admin.SetRevisionAsync(app, rev, "retired", "wait");
        }
        Say("完了");
        return 0;
    }

    async Task WaitHealthyAsync(string app, string revision, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var r = (await az.RevisionsAsync(app)).FirstOrDefault(r => r.Name == revision);
            if (r is { IsReady: true }) { Say($"{revision} は Healthy です（replicas={r.Replicas}）"); return; }
            Say($"{revision} の起動を待っています: health={r?.Health ?? "-"} running={r?.Running ?? "-"} replicas={r?.Replicas ?? 0}");
            await Task.Delay(TimeSpan.FromSeconds(10));
        }
        throw new InvalidOperationException($"{revision} が {timeout.TotalMinutes} 分以内に Healthy になりませんでした");
    }

    /// <summary>
    /// 台帳上で revision の生きているセッションが 0 になるまで待つ。
    /// escalateAfter を指定すると、その時間を過ぎても残っている場合に drain の mode を migrate に切り替える（R1 → R2）。
    /// </summary>
    public async Task<bool> WaitEmptyAsync(string app, string revision, TimeSpan timeout, TimeSpan? escalateAfter, CancellationToken ct)
    {
        var started = DateTime.UtcNow;
        var escalated = false;
        while (!ct.IsCancellationRequested)
        {
            var snapshot = await admin.RegistryAsync(app);
            var live = snapshot.Live(revision);
            if (live == 0) { Say($"{revision}: 生きているセッションは 0 です"); return true; }

            var elapsed = DateTime.UtcNow - started;
            Say($"{revision}: 生きているセッション {live}（{snapshot.Describe(revision)}）経過 {elapsed:mm\\:ss}");
            if (elapsed > timeout) { Say($"{revision}: {timeout.TotalSeconds:0} 秒以内に空になりませんでした"); return false; }
            if (escalateAfter is { } after && !escalated && elapsed > after)
            {
                Say($"{revision}: 待機が {after.TotalSeconds:0} 秒を超えたので、残りのセッションを移行させます（mode=migrate）");
                await admin.SetRevisionAsync(app, revision, "draining", "migrate");
                escalated = true;
            }
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
        }
        return false;
    }
}
