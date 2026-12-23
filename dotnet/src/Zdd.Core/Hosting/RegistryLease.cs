using Microsoft.Extensions.Logging;
using Zdd.Core.Storage;

namespace Zdd.Core.Hosting;

/// <summary>
/// 中身を解釈しないセッション（P1 の BFF トンネル）を台帳に載せる。
/// リリース制御が旧リビジョンの接続数を台帳で数えられるので、トンネルが残っている間は旧リビジョンを止めない。
/// </summary>
public sealed class RegistryLease(
    ISessionRegistry registry, ZddConfig cfg, RuntimeInfo runtime, string sessionId, string conversationId, string pattern,
    ILogger log, TimeProvider? clock = null)
{
    readonly TimeProvider _clock = clock ?? TimeProvider.System;
    readonly DateTimeOffset _startedAt = (clock ?? TimeProvider.System).GetUtcNow();

    public async Task RunAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await PublishAsync(SessionStates.Active, ct);
                await Task.Delay(TimeSpan.FromSeconds(cfg.HeartbeatSeconds), ct);
            }
        }
        catch (OperationCanceledException) { }
    }

    public Task CloseAsync() => PublishAsync(SessionStates.Closed, CancellationToken.None);

    async Task PublishAsync(string state, CancellationToken ct)
    {
        try
        {
            var now = _clock.GetUtcNow();
            await registry.UpsertAsync(new SessionRecord(runtime.App, sessionId, conversationId, pattern, runtime.Revision, runtime.Replica,
                1, state, _startedAt, null, now.AddSeconds(cfg.LeaseSeconds)), ct);
        }
        catch (Exception e) when (e is not OperationCanceledException) { log.LogWarning(e, "Could not update session registry"); }
    }
}
