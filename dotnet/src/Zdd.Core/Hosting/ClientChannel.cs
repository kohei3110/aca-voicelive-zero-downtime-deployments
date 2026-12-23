using System.Net.WebSockets;
using System.Text;

namespace Zdd.Core.Hosting;

/// <summary>SessionHost から見たクライアント側の入出力（ブラウザー、または BFF からの WebSocket）。</summary>
public interface IClientChannel
{
    Task SendAsync(string json, CancellationToken ct);
    /// <summary>1 メッセージ（テキスト）を受信する。クライアントが閉じたら null。</summary>
    Task<string?> ReceiveAsync(CancellationToken ct);
    Task CloseAsync(WebSocketCloseStatus status, string reason);
}

public sealed class ServerWebSocketChannel(WebSocket ws) : IClientChannel
{
    readonly SemaphoreSlim _sendLock = new(1, 1);
    readonly byte[] _buffer = new byte[64 * 1024];

    public async Task SendAsync(string json, CancellationToken ct)
    {
        await _sendLock.WaitAsync(ct);
        try
        {
            if (ws.State != WebSocketState.Open) return;
            await ws.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, ct);
        }
        finally { _sendLock.Release(); }
    }

    public async Task<string?> ReceiveAsync(CancellationToken ct)
    {
        using var ms = new MemoryStream();
        while (true)
        {
            var r = await ws.ReceiveAsync(_buffer, ct);
            if (r.MessageType == WebSocketMessageType.Close) return null;
            ms.Write(_buffer, 0, r.Count);
            if (r.EndOfMessage) return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
        }
    }

    public async Task CloseAsync(WebSocketCloseStatus status, string reason)
    {
        if (ws.State is not (WebSocketState.Open or WebSocketState.CloseReceived)) return;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await ws.CloseAsync(status, reason, cts.Token);
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException or ObjectDisposedException) { }
    }
}
