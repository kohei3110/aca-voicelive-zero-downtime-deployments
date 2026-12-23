using System.Text;
using System.Text.Json;
using Azure.Core;
using Zdd.Core;
using Zdd.Core.Hosting;
using Zdd.Core.Security;
using Zdd.Core.Storage;
using Zdd.Core.Tools;
using Zdd.Core.VoiceLive;

var builder = WebApplication.CreateBuilder(args);
var cfg = builder.AddZddCore("be");
builder.Services.AddSingleton<IToolInvoker, LocalToolInvoker>();
builder.Services.AddHttpClient<VoiceLiveCalls>();
builder.Services.AddSingleton<IControlAttachStrategy, UnsupportedControlAttachStrategy>();
builder.Services.AddSingleton<CallService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<CallService>());

var app = builder.Build();
app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(20) });
app.MapZddProbes();

// ---- 内部 API（BFF からのみ呼ばれる。X-Internal-Key で保護）----

IResult? Guard(HttpContext ctx) => ZddAuth.IsInternal(ctx.Request, cfg) ? null : Results.Unauthorized();

// P1: BE が Voice Live の WebSocket を保持する。BFF は WebSocket を素通しする。
app.Map("/p1/ws", async (HttpContext ctx, SessionHostDeps deps, SessionManager sessions, RuntimeInfo runtime, IReplicaLifecycle lifecycle) =>
{
    if (!ZddAuth.IsInternal(ctx.Request, cfg)) { ctx.Response.StatusCode = 401; return; }
    if (!ctx.WebSockets.IsWebSocketRequest) { ctx.Response.StatusCode = 400; return; }
    if (!lifecycle.IsReady || !sessions.HasCapacity) { ctx.Response.StatusCode = 503; return; }

    var cid = ctx.Request.Query["cid"].ToString();
    var uid = ctx.Request.Query["uid"].ToString();
    if (cid.Length == 0 || uid.Length == 0) { ctx.Response.StatusCode = 400; return; }

    using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
    var host = new SessionHost(deps, runtime.App, Patterns.P1, cid, uid, int.TryParse(ctx.Request.Query["gen"], out var gen) && gen > 0 ? gen : 1);
    if (!sessions.TryAdd(host))
    {
        await new ServerWebSocketChannel(ws).CloseAsync(System.Net.WebSockets.WebSocketCloseStatus.EndpointUnavailable, "capacity");
        return;
    }
    try { await host.RunAsync(new ServerWebSocketChannel(ws), ctx.RequestAborted); }
    finally { sessions.Remove(host); }
});

// P2 で BFF が呼ぶ。BE は状態を持たないステートレスなツール実行基盤として振る舞う。
app.MapPost("/tools/{name}", async (HttpContext ctx, string name, IToolInvoker tools) =>
{
    if (Guard(ctx) is { } denied) return denied;
    using var reader = new StreamReader(ctx.Request.Body);
    var body = await reader.ReadToEndAsync(ctx.RequestAborted);
    return Results.Text(await tools.InvokeAsync(name, body, ctx.RequestAborted), "application/json");
});

// P3a / P3b / P4: SDP offer を受けて Voice Live に通話を作る。
foreach (var pattern in new[] { Patterns.P3a, Patterns.P3b, Patterns.P4 })
{
    app.MapPost($"/{pattern}/offer", async (HttpContext ctx, CallService calls, IReplicaLifecycle lifecycle) =>
    {
        if (Guard(ctx) is { } denied) return denied;
        if (!lifecycle.IsReady) return Results.Json(new { error = "draining" }, statusCode: 503);
        var cid = ctx.Request.Query["conversationId"].ToString();
        var uid = ctx.Request.Headers["X-User-Id"].ToString();
        if (cid.Length == 0 || uid.Length == 0) return Results.BadRequest(new { error = "conversationId and X-User-Id are required" });
        using var reader = new StreamReader(ctx.Request.Body, Encoding.UTF8);
        var offer = await reader.ReadToEndAsync(ctx.RequestAborted);
        try
        {
            var r = await calls.OfferAsync(pattern, cid, uid, offer, ctx.Request.Query["resume"] == "1", ctx.RequestAborted);
            ctx.Response.Headers["X-Call-Id"] = r.CallId;
            ctx.Response.Headers["X-Conversation-Id"] = r.ConversationId;
            ctx.Response.Headers["X-Revision"] = r.Revision;
            ctx.Response.Headers["X-Replica"] = r.Replica;
            if (r.ExpiresAt is { } exp) ctx.Response.Headers["X-Expires-At"] = exp.ToString("O");
            return Results.Text(r.AnswerSdp, "application/sdp", statusCode: 201);
        }
        catch (ConversationAccessDeniedException) { return Results.StatusCode(403); }
        catch (VoiceLiveCallException e)
        {
            if (e.RetryAfter is { } retryAfter)
                ctx.Response.Headers.RetryAfter = Math.Max(0, (int)Math.Ceiling(retryAfter.TotalSeconds)).ToString(System.Globalization.CultureInfo.InvariantCulture);
            return Results.Json(new { error = e.Message }, statusCode: e.Status ?? 502);
        }
        catch (InvalidOperationException e) { return Results.Json(new { error = e.Message }, statusCode: 503); }
    });
}

app.MapPost("/calls/{callId}/events", async (HttpContext ctx, string callId, CallService calls) =>
{
    if (Guard(ctx) is { } denied) return denied;
    var events = await JsonSerializer.DeserializeAsync<List<ClientControlEvent>>(ctx.Request.Body, JsonSerializerOptions.Web, ctx.RequestAborted);
    if (events is null) return Results.BadRequest();
    try
    {
        await calls.ApplyControlEventsAsync(callId, ctx.Request.Headers["X-User-Id"].ToString(), events, ctx.RequestAborted);
        return Results.NoContent();
    }
    catch (CallNotFoundException) { return Results.NotFound(); }
    catch (CallNotOwnedException) { return Results.StatusCode(421); }
    catch (ConversationAccessDeniedException) { return Results.StatusCode(403); }
    catch (ArgumentException e) { return Results.BadRequest(new { error = e.Message }); }
});

app.MapPost("/calls/{callId}/heartbeat", async (HttpContext ctx, string callId, CallService calls) =>
{
    if (Guard(ctx) is { } denied) return denied;
    var uid = ctx.Request.Headers["X-User-Id"].ToString();
    List<ClientItem>? items = null;
    if (ctx.Request.ContentLength is > 0)
    {
        var body = await JsonSerializer.DeserializeAsync<HeartbeatBody>(ctx.Request.Body, JsonSerializerOptions.Web, ctx.RequestAborted);
        items = body?.Items;
    }
    try { return Results.Ok(await calls.HeartbeatAsync(callId, uid, items, ctx.RequestAborted)); }
    catch (CallNotFoundException) { return Results.NotFound(); }
    catch (ConversationAccessDeniedException) { return Results.StatusCode(403); }
    catch (ArgumentException e) { return Results.BadRequest(new { error = e.Message }); }
});

app.MapPost("/calls/{callId}/hangup", async (HttpContext ctx, string callId, CallService calls) =>
{
    if (Guard(ctx) is { } denied) return denied;
    try { await calls.HangupAsync(callId, ctx.Request.Headers["X-User-Id"].ToString(), ctx.RequestAborted); return Results.NoContent(); }
    catch (ConversationAccessDeniedException) { return Results.StatusCode(403); }
});

// ---- 運用・検証用（X-Admin-Key で保護）----

app.MapZddAdmin();

// S2 / S4 の検証: 制御用 WebSocket を閉じる、または任意のイベントを送る。
app.MapPost("/diag/calls/{callId}/close-control", async (HttpContext ctx, string callId, CallService calls) =>
{
    if (!ZddAuth.IsAdmin(ctx.Request, cfg)) return Results.Unauthorized();
    if (!calls.TryGetSideband(callId, out var sideband)) return Results.NotFound(new { owned = false });
    await sideband.CloseAsync("diag-close-control");
    return Results.Ok(new { closed = true });
});

app.MapPost("/diag/calls/{callId}/send", async (HttpContext ctx, string callId, CallService calls) =>
{
    if (!ZddAuth.IsAdmin(ctx.Request, cfg)) return Results.Unauthorized();
    if (!calls.TryGetSideband(callId, out var sideband)) return Results.NotFound(new { owned = false });
    using var reader = new StreamReader(ctx.Request.Body);
    await sideband.SendRawAsync(await reader.ReadToEndAsync(ctx.RequestAborted), ctx.RequestAborted);
    return Results.Ok(new { sent = true });
});

app.MapGet("/diag/calls", (HttpContext ctx, CallService calls) =>
    !ZddAuth.IsAdmin(ctx.Request, cfg) ? Results.Unauthorized() : Results.Ok(new
    {
        owned = calls.OwnedCallIds.Select(id => calls.TryGetSideband(id, out var s)
            ? new { callId = id, sessionId = s.VoiceLiveSessionId, open = s.IsOpen, toolCalls = s.ToolCalls, toolFailures = s.ToolFailures, controlErrors = s.ControlErrors, endReason = s.EndReason, events = s.EventCounts }
            : null),
    }));

// S1 の検証: 実行中のセッションへ別接続から再接続できるかを調べる（session.id が一致したときだけ attached とみなす）。
app.MapPost("/diag/attach-probe", async (HttpContext ctx, CallService calls, Microsoft.Extensions.Hosting.IHostApplicationLifetime _, TokenCredential credential) =>
{
    if (!ZddAuth.IsAdmin(ctx.Request, cfg)) return Results.Unauthorized();
    var callId = ctx.Request.Query["callId"].ToString();
    if (!calls.TryGetSideband(callId, out var sideband) || sideband.VoiceLiveSessionId is not { } sessionId)
        return Results.NotFound(new { owned = false });
    var attempts = await AttachProbe.RunAsync(cfg, credential, callId, sessionId, ctx.RequestAborted);
    return Results.Ok(new { callId, sessionId, attached = attempts.Any(a => a.Attached), attempts });
});

app.Run();

public sealed record HeartbeatBody(List<ClientItem>? Items);
