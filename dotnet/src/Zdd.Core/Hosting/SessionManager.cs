using System.Collections.Concurrent;

namespace Zdd.Core.Hosting;

public sealed record SessionInfo(
    string SessionId, string ConversationId, string Pattern, string State,
    DateTimeOffset StartedAt, DateTimeOffset? ExpiresAt);

/// <summary>このレプリカが保持しているセッション（WebSocket 中継、またはサイドバンド制御）。</summary>
public interface IManagedSession
{
    SessionInfo Info();
    void RequestMigration(string reason);
}

/// <summary>このレプリカで動いているセッションの一覧。同時セッション数の上限と、停止時の待機に使う。</summary>
public sealed class SessionManager(ZddConfig cfg)
{
    readonly ConcurrentDictionary<IManagedSession, byte> _hosts = new();
    readonly SemaphoreSlim _changed = new(0);

    public int Count => _hosts.Count;
    public bool HasCapacity => _hosts.Count < cfg.MaxSessionsPerReplica;

    public bool TryAdd(IManagedSession host)
    {
        if (_hosts.Count >= cfg.MaxSessionsPerReplica) return false;
        _hosts[host] = 0;
        return true;
    }

    public void Remove(IManagedSession host)
    {
        _hosts.TryRemove(host, out _);
        _changed.Release();
    }

    public IReadOnlyList<SessionInfo> Snapshot() => _hosts.Keys.Select(h => h.Info()).ToList();

    public void RequestMigrateAll(string reason)
    {
        foreach (var h in _hosts.Keys) h.RequestMigration(reason);
    }

    /// <summary>セッションがなくなるまで待つ。猶予内に空にならなければ false。</summary>
    public async Task<bool> WaitForEmptyAsync(TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            while (!_hosts.IsEmpty) await _changed.WaitAsync(TimeSpan.FromSeconds(1), cts.Token);
            return true;
        }
        catch (OperationCanceledException) { return _hosts.IsEmpty; }
    }
}
