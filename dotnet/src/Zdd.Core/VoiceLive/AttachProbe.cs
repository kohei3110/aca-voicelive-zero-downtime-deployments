using Azure.Core;
using Microsoft.Extensions.Logging;

namespace Zdd.Core.VoiceLive;

public sealed record AttachAttempt(string Url, bool Connected, string? ReceivedSessionId, bool Attached, string? Error);

/// <summary>
/// 実行中の Voice Live セッションに別接続から再接続（attach）できるかを調べる。
/// 接続できても、session.created の session.id が対象と一致しなければ「別セッションが新規作成された」だけなので attached にしない。
/// </summary>
public static class AttachProbe
{
    public static IReadOnlyList<(string Path, Dictionary<string, string> Query)> Candidates(string callId, string sessionId) =>
    [
        ("voice-live/realtime", new() { ["call_id"] = callId }),
        ("voice-live/realtime", new() { ["session_id"] = sessionId }),
        ("voice-live/realtime", new() { ["rtc_call_id"] = callId }),
        ($"voice-live/realtime/calls/{callId}", new()),
        ($"voice-live/realtime/calls/{callId}/attach", new()),
        ($"voice-live/realtime/sessions/{sessionId}/attach", new()),
        ($"voice-live/realtime/sessions/{sessionId}", new()),
    ];

    public static async Task<IReadOnlyList<AttachAttempt>> RunAsync(
        ZddConfig cfg, TokenCredential credential, string callId, string sessionId, CancellationToken ct)
    {
        var results = new List<AttachAttempt>();
        foreach (var (path, query) in Candidates(callId, sessionId))
        {
            var url = VoiceLiveConnection.BuildUri(cfg, path, query, cfg.VoiceLiveCallsEndpoint).ToString();
            try
            {
                await using var conn = await VoiceLiveConnection.ConnectAsync(cfg, credential, path, ct, query, cfg.VoiceLiveCallsEndpoint);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(4));
                string? received = null;
                try
                {
                    var first = await conn.ReceiveAsync(timeout.Token);
                    if (first is not null)
                    {
                        using var doc = System.Text.Json.JsonDocument.Parse(first);
                        received = VoiceLiveJson.SessionId(doc.RootElement);
                    }
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
                results.Add(new AttachAttempt(url, true, received, received is not null && received == sessionId, null));
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                results.Add(new AttachAttempt(url, false, null, false, e.InnerException?.Message ?? e.Message));
            }
        }
        return results;
    }
}

/// <summary>
/// P4 の引き継ぎ戦略。旧レプリカが drain するとき、新しいレプリカが同じ Voice Live セッションに制御用 WebSocket を付け直せるかを試す。
/// 付け直せたら true を返し、呼び出し元は通話を移行させずに続ける。付け直せなければ false を返し、呼び出し元は P3b と同じ通話移行に切り替える。
/// </summary>
public interface IControlAttachStrategy
{
    Task<bool> TryHandOffAsync(string callId, string sessionId, CancellationToken ct);
}

/// <summary>実機検証で Voice Live の attach が非対応と確認したため、通常のリリースでは probe 接続を作らずに通話移行へフォールバックする。</summary>
public sealed class UnsupportedControlAttachStrategy(ILogger<UnsupportedControlAttachStrategy> log) : IControlAttachStrategy
{
    public Task<bool> TryHandOffAsync(string callId, string sessionId, CancellationToken ct)
    {
        log.LogInformation("P4 attach is not available; migrate call instead: call={Call}", callId);
        return Task.FromResult(false);
    }
}
