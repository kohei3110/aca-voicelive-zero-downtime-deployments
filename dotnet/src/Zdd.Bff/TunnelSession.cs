using System.Net.WebSockets;
using System.Text;
using Zdd.Core;
using Zdd.Core.Hosting;

namespace Zdd.Bff;

/// <summary>
/// P1 用の WebSocket トンネル。ブラウザーと BE の WebSocket をメッセージ単位で中継する。中身は解釈しない。
/// BFF 自身が drain / SIGTERM になったときは、BE のセッションに移行を促す制御フレームを 1 回だけ送る。
/// </summary>
public sealed class TunnelSession(WebSocket client, ClientWebSocket upstream, string conversationId, string app, ILogger log) : IManagedSession
{
    readonly DateTimeOffset _startedAt = DateTimeOffset.UtcNow;
    public string Id { get; } = "tunnel-" + Guid.NewGuid().ToString("N")[..8];
    readonly SemaphoreSlim _upstreamSend = new(1, 1);
    int _migrateSent;

    public SessionInfo Info() => new(Id, conversationId, "p1-tunnel", SessionStates.Active, _startedAt, null);

    public void RequestMigration(string reason)
    {
        if (Interlocked.Exchange(ref _migrateSent, 1) == 1) return;
        _ = SendUpstreamAsync(Encoding.UTF8.GetBytes($"{{\"type\":\"migrate\",\"reason\":\"bff-{reason}\"}}"), CancellationToken.None);
    }

    async Task SendUpstreamAsync(byte[] payload, CancellationToken ct)
    {
        await _upstreamSend.WaitAsync(ct);
        try
        {
            if (upstream.State == WebSocketState.Open)
                await upstream.SendAsync(payload, WebSocketMessageType.Text, true, ct);
        }
        catch (Exception e) when (e is WebSocketException or ObjectDisposedException) { }
        finally { _upstreamSend.Release(); }
    }

    public async Task RunAsync(CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var up = PumpAsync(client, async (data, type, last, t) =>
        {
            await _upstreamSend.WaitAsync(t);
            try { await upstream.SendAsync(data, type, last, t); } finally { _upstreamSend.Release(); }
        }, cts.Token);
        var down = PumpAsync(upstream, async (data, type, last, t) => await client.SendAsync(data, type, last, t), cts.Token);
        await Task.WhenAny(up, down);
        await cts.CancelAsync();
        try { await Task.WhenAll(up, down); } catch (Exception) { }

        var status = upstream.CloseStatus ?? WebSocketCloseStatus.NormalClosure;
        var reason = upstream.CloseStatusDescription ?? "tunnel-closed";
        await CloseQuietlyAsync(client, status, reason);
        await CloseQuietlyAsync(upstream, WebSocketCloseStatus.NormalClosure, "client-closed");
        log.LogInformation("Tunnel closed: conversation={Conversation} app={App} upstream={Status}", conversationId, app, status);
    }

    static async Task PumpAsync(WebSocket from, Func<ReadOnlyMemory<byte>, WebSocketMessageType, bool, CancellationToken, Task> send, CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        try
        {
            while (from.State == WebSocketState.Open)
            {
                var r = await from.ReceiveAsync(buffer, ct);
                if (r.MessageType == WebSocketMessageType.Close) return;
                await send(buffer.AsMemory(0, r.Count), r.MessageType, r.EndOfMessage, ct);
            }
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException or ObjectDisposedException) { }
    }

    static async Task CloseQuietlyAsync(WebSocket ws, WebSocketCloseStatus status, string reason)
    {
        if (ws.State is not (WebSocketState.Open or WebSocketState.CloseReceived)) return;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await ws.CloseAsync(status == WebSocketCloseStatus.Empty ? WebSocketCloseStatus.NormalClosure : status, reason.Length > 100 ? reason[..100] : reason, cts.Token);
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException or ObjectDisposedException) { }
    }
}
