using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Zdd.Core.Storage;

namespace Zdd.Core.Hosting;

/// <summary>SessionHost がロールオーバーの要否を判断するための、このレプリカの状態。</summary>
public interface IReplicaLifecycle
{
    /// <summary>リビジョンが drain 中。新規受付を止める。</summary>
    bool IsDraining { get; }
    /// <summary>既存セッションを移行させる理由。移行不要なら null。</summary>
    string? MigrationReason { get; }
    /// <summary>readiness を失敗させるか。</summary>
    bool IsReady { get; }
}

public sealed class StaticLifecycle : IReplicaLifecycle
{
    public bool IsDraining => false;
    public string? MigrationReason => null;
    public bool IsReady => true;
}

/// <summary>
/// 自分のリビジョンの drain 状態を Table から定期的に読み、SIGTERM も検知する。
/// drain 中は /ready を失敗させ、mode=migrate のときは既存セッションの移行を促す。
/// </summary>
public sealed class DrainCoordinator(
    IRevisionStateStore store, ZddConfig cfg, RuntimeInfo runtime, SessionManager sessions,
    IHostApplicationLifetime lifetime, ILogger<DrainCoordinator> log) : BackgroundService, IReplicaLifecycle
{
    volatile RevisionState? _state;
    int _shutdownStarted;

    public bool IsDraining => ShuttingDown || _state?.IsDraining == true;
    public bool IsReady => !IsDraining;

    public string? MigrationReason =>
        ShuttingDown ? "shutdown" : _state is { IsDraining: true, Mode: DrainModes.Migrate } ? "drain" : null;

    public RevisionState? State => _state;
    public bool ShuttingDown => Volatile.Read(ref _shutdownStarted) != 0;

    void BeginShutdown()
    {
        if (Interlocked.Exchange(ref _shutdownStarted, 1) != 0) return;
        log.LogInformation("Shutdown started: revision={Revision} replica={Replica}", runtime.Revision, runtime.Replica);
        sessions.RequestMigrateAll("shutdown");
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var registration = lifetime.ApplicationStopping.Register(BeginShutdown);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var next = await store.GetAsync(runtime.App, runtime.Revision, stoppingToken);
                if (next?.State != _state?.State || next?.Mode != _state?.Mode)
                    log.LogInformation("Revision state changed: {State}/{Mode}", next?.State ?? "none", next?.Mode ?? "-");
                _state = next;
                if (!ShuttingDown && next is { IsDraining: true, Mode: DrainModes.Migrate })
                    sessions.RequestMigrateAll("drain");
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                // 読めない間は直前の状態を保つ。誤って drain 扱いにはしない。
                log.LogWarning(e, "Could not read revision state");
            }
            try { await Task.Delay(TimeSpan.FromSeconds(cfg.DrainPollSeconds), stoppingToken); }
            catch (OperationCanceledException) { }
        }
    }

    /// <summary>
    /// ホスト停止時（SIGTERM 後）に呼ばれる。既存セッションが移行・終了するまで、猶予時間内で待つ。
    /// </summary>
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        BeginShutdown();
        var wait = TimeSpan.FromSeconds(cfg.ShutdownWaitSeconds);
        log.LogInformation("Waiting up to {Wait}s for {Count} session(s) to migrate", wait.TotalSeconds, sessions.Count);
        var drained = await sessions.WaitForEmptyAsync(wait, cancellationToken);
        log.LogInformation("Shutdown wait finished: remaining sessions={Count} drained={Drained}", sessions.Count, drained);
        await base.StopAsync(cancellationToken);
    }
}
