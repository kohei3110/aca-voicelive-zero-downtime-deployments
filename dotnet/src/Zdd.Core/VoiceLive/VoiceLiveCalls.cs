using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Azure.Core;

namespace Zdd.Core.VoiceLive;

public sealed record CallAnswer(string AnswerSdp, string? CallId, string? SessionId, DateTimeOffset? ExpiresAt);

public sealed class VoiceLiveCallException(string message, int? status = null, TimeSpan? retryAfter = null, Exception? inner = null) : Exception(message, inner)
{
    public int? Status { get; } = status;
    public TimeSpan? RetryAfter { get; } = retryAfter;
}

/// <summary>Voice Live の WebRTC 通話（/voice-live/realtime/calls）を作る。SDP の交換は HTTP か WebSocket のどちらかで行う。</summary>
public sealed class VoiceLiveCalls(ZddConfig cfg, TokenCredential credential, HttpClient http)
{
    string Endpoint => (cfg.VoiceLiveCallsEndpoint ?? cfg.VoiceLiveEndpoint).TrimEnd('/');

    /// <summary>
    /// HTTP シグナリング。応答は 201 と SDP answer のみで、制御用 WebSocket は残らない。
    /// 呼び出し ID は Location ヘッダー（/voice-live/realtime/calls/{id}）で返る。
    /// </summary>
    public async Task<CallAnswer> CreateByHttpAsync(string offerSdp, IReadOnlyList<ConversationItem>? history, CancellationToken ct)
    {
        var token = await credential.GetTokenAsync(new TokenRequestContext([VoiceLiveConnection.TokenScope]), ct);
        var url = $"{Endpoint}/voice-live/realtime/calls?api-version={Uri.EscapeDataString(cfg.VoiceLiveApiVersion)}&model={Uri.EscapeDataString(cfg.VoiceLiveModel)}";

        var started = System.Diagnostics.Stopwatch.StartNew();
        for (var attempt = 0; ; attempt++)
        {
            using var form = new MultipartFormDataContent();
            form.Add(new StringContent(offerSdp, Encoding.UTF8, "application/sdp"), "sdp");
            form.Add(new StringContent(JsonSerializer.Serialize(SessionSettings.ForWebRtc(cfg, withTools: false, history)), Encoding.UTF8, "application/json"), "session");
            using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = form };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
            using var res = await http.SendAsync(req, ct);
            var body = await res.Content.ReadAsStringAsync(ct);
            if (res.StatusCode == System.Net.HttpStatusCode.TooManyRequests)
            {
                var retryAfter = VoiceLiveRateLimitRetry.GetDelay(res.Headers.RetryAfter, attempt);
                if (!VoiceLiveRateLimitRetry.CanRetry(attempt, started.Elapsed, retryAfter))
                    throw new VoiceLiveCallException("Voice Live rate limited the WebRTC offer.", 429, retryAfter);
                await Task.Delay(retryAfter, ct);
                continue;
            }
            if ((int)res.StatusCode != 201)
                throw new VoiceLiveCallException($"Voice Live returned HTTP {(int)res.StatusCode}: {Truncate(body)}", (int)res.StatusCode);

            var callId = res.Headers.Location?.ToString().Split('/').LastOrDefault();
            return new CallAnswer(body, callId, null, null);
        }
    }

    /// <summary>
    /// WebSocket シグナリング。SDP 交換後も接続を開いたままにでき、関数呼び出しイベントがこの接続に届く（サイドバンド制御）。
    /// </summary>
    public async Task<ControlCall> CreateByControlSocketAsync(string offerSdp, CancellationToken ct)
    {
        var conn = await VoiceLiveConnection.ConnectAsync(cfg, credential, "voice-live/realtime/calls", ct, endpoint: Endpoint);
        try
        {
            await conn.SendAsync(new { type = "rtc.call.sdp.create", sdp_offer = offerSdp, session = SessionSettings.ForWebRtc(cfg) }, ct);

            string? sessionId = null, callId = null, answer = null;
            DateTimeOffset? expiresAt = null;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            while (answer is null)
            {
                var msg = await conn.ReceiveAsync(timeout.Token) ?? throw new VoiceLiveCallException("Voice Live closed the control socket during SDP exchange.");
                using var doc = JsonDocument.Parse(msg);
                var e = doc.RootElement;
                switch (VoiceLiveJson.Type(e))
                {
                    case "session.created":
                        sessionId = VoiceLiveJson.SessionId(e);
                        expiresAt = VoiceLiveJson.ExpiresAt(e);
                        break;
                    case "rtc.call.sdp.created":
                        callId = VoiceLiveJson.Str(e, "rtc_call_id");
                        answer = VoiceLiveJson.Str(e, "sdp_answer");
                        break;
                    case "rtc.call.error" or "error":
                        var err = e.TryGetProperty("error", out var ee) ? ee : e;
                        throw new VoiceLiveCallException($"{VoiceLiveJson.Str(err, "code")}: {VoiceLiveJson.Str(err, "message")}");
                }
            }
            return new ControlCall(conn, new CallAnswer(answer, callId, sessionId, expiresAt));
        }
        catch
        {
            await conn.DisposeAsync();
            throw;
        }
    }

    static string Truncate(string s) => s.Length > 300 ? s[..300] : s;
}

/// <summary>WebSocket シグナリングで作った通話と、その制御用 WebSocket。</summary>
public sealed class ControlCall(VoiceLiveConnection connection, CallAnswer answer) : IAsyncDisposable
{
    public VoiceLiveConnection Connection { get; } = connection;
    public CallAnswer Answer { get; } = answer;
    public ValueTask DisposeAsync() => Connection.DisposeAsync();
}
