using System.Net.WebSockets;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Azure.Core;

namespace Zdd.Core.VoiceLive;

/// <summary>Voice Live への WebSocket 接続（Entra ID のトークンで認証）。送信は直列化する。</summary>
public sealed class VoiceLiveConnection : IAsyncDisposable
{
    public const string TokenScope = "https://ai.azure.com/.default";

    readonly ClientWebSocket _ws;
    readonly SemaphoreSlim _sendLock = new(1, 1);
    readonly byte[] _buffer = new byte[64 * 1024];

    VoiceLiveConnection(ClientWebSocket ws, Uri uri) { _ws = ws; Uri = uri; }

    public Uri Uri { get; }
    public WebSocketState State => _ws.State;
    public WebSocketCloseStatus? CloseStatus => _ws.CloseStatus;
    public string? CloseDescription => _ws.CloseStatusDescription;

    public static Uri BuildUri(ZddConfig cfg, string path, IDictionary<string, string>? extraQuery = null, string? endpoint = null)
    {
        var host = (endpoint ?? cfg.VoiceLiveEndpoint).TrimEnd('/').Replace("https://", "wss://", StringComparison.OrdinalIgnoreCase);
        var query = new List<string>
        {
            $"api-version={Uri.EscapeDataString(cfg.VoiceLiveApiVersion)}",
            $"model={Uri.EscapeDataString(cfg.VoiceLiveModel)}",
        };
        if (extraQuery is not null) query.AddRange(extraQuery.Select(kv => $"{kv.Key}={Uri.EscapeDataString(kv.Value)}"));
        return new Uri($"{host}/{path.TrimStart('/')}?{string.Join('&', query)}");
    }

    public static async Task<VoiceLiveConnection> ConnectAsync(
        ZddConfig cfg, TokenCredential credential, string path, CancellationToken ct,
        IDictionary<string, string>? extraQuery = null, string? endpoint = null)
    {
        var token = await credential.GetTokenAsync(new TokenRequestContext([TokenScope]), ct);
        var uri = BuildUri(cfg, path, extraQuery, endpoint);
        var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("Authorization", $"Bearer {token.Token}");
        ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        try { await ws.ConnectAsync(uri, ct); }
        catch { ws.Dispose(); throw; }
        return new VoiceLiveConnection(ws, uri);
    }

    public Task SendAsync(object payload, CancellationToken ct) =>
        SendRawAsync(JsonSerializer.Serialize(payload), ct);

    public async Task SendRawAsync(string json, CancellationToken ct)
    {
        await _sendLock.WaitAsync(ct);
        try { await _ws.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, ct); }
        finally { _sendLock.Release(); }
    }

    /// <summary>1 メッセージを受信する。接続が閉じられたら null を返す。</summary>
    public async Task<string?> ReceiveAsync(CancellationToken ct)
    {
        using var ms = new MemoryStream();
        while (true)
        {
            var r = await _ws.ReceiveAsync(_buffer, ct);
            if (r.MessageType == WebSocketMessageType.Close) return null;
            ms.Write(_buffer, 0, r.Count);
            if (r.EndOfMessage) return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
        }
    }

    public async Task CloseAsync(string reason = "done")
    {
        if (_ws.State is not (WebSocketState.Open or WebSocketState.CloseReceived)) return;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await _ws.CloseAsync(WebSocketCloseStatus.NormalClosure, reason, cts.Token);
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException) { }
    }

    public async ValueTask DisposeAsync()
    {
        await CloseAsync();
        _ws.Dispose();
        _sendLock.Dispose();
    }
}

internal static class VoiceLiveRateLimitRetry
{
    static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);
    const int MaxAttempts = 3;

    public static TimeSpan GetDelay(RetryConditionHeaderValue? header, int attempt)
    {
        if (header?.Delta is { } delta) return delta < TimeSpan.Zero ? TimeSpan.Zero : delta;
        if (header?.Date is { } date)
        {
            var until = date - DateTimeOffset.UtcNow;
            return until < TimeSpan.Zero ? TimeSpan.Zero : until;
        }
        return TimeSpan.FromSeconds(attempt + 1);
    }

    public static bool CanRetry(int attempt, TimeSpan elapsed, TimeSpan delay) =>
        attempt + 1 < MaxAttempts && elapsed < Budget && delay <= Budget - elapsed;
}

public static class VoiceLiveJson
{
    public static string? Type(JsonElement e) => e.TryGetProperty("type", out var t) ? t.GetString() : null;

    public static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>session.created / session.updated の session.expires_at（Unix 秒）を取り出す。</summary>
    public static DateTimeOffset? ExpiresAt(JsonElement ev) =>
        ev.TryGetProperty("session", out var s) && s.TryGetProperty("expires_at", out var x) && x.ValueKind == JsonValueKind.Number
            ? DateTimeOffset.FromUnixTimeSeconds(x.GetInt64()) : null;

    public static string? SessionId(JsonElement ev) =>
        ev.TryGetProperty("session", out var s) ? Str(s, "id") : null;
}
