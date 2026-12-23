using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Primitives;
using Zdd.Bff;
using Zdd.Core;
using Zdd.Core.Hosting;
using Zdd.Core.Security;
using Zdd.Core.Storage;
using Zdd.Core.Tools;

var builder = WebApplication.CreateBuilder(args);
var cfg = builder.AddZddCore("bff");
var beBase = cfg.BeBaseUrl ?? "http://localhost:5100";

builder.Services.AddHttpClient("be", c => c.BaseAddress = new Uri(beBase.TrimEnd('/') + "/"));
builder.Services.AddSingleton<IToolInvoker>(sp =>
    new HttpToolInvoker(sp.GetRequiredService<IHttpClientFactory>().CreateClient("be"), cfg.InternalKey));
builder.Services.AddCors(o => o.AddDefaultPolicy(p =>
{
    if (cfg.FeOrigin is { } origin) p.WithOrigins(origin); else p.AllowAnyOrigin();
    p.AllowAnyHeader().AllowAnyMethod()
     .WithExposedHeaders("X-Conversation-Id", "X-Call-Id", "X-Revision", "X-Replica", "X-Expires-At", "X-Bff-Revision", "Retry-After");
}));

var app = builder.Build();
app.UseCors();
app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(20) });
app.MapZddProbes();
app.MapZddAdmin();

const string ConversationIdChars = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789-_";
string NewConversationId() => (cfg.CosmosEndpoint is null ? "c-" : "cx-") + Guid.NewGuid().ToString("N");
static bool ValidConversationId(string id) => id.Length is > 0 and <= 64 && id.All(c => ConversationIdChars.Contains(c));

// ---- クライアント向け API ----

app.MapPost("/api/tickets", async (HttpContext ctx, TokenService tokens, IConversationStore store) =>
{
    if (!ZddAuth.TryGetUser(ctx.Request, cfg, out var user)) return Results.Unauthorized();
    string? cid = null;
    if (ctx.Request.ContentLength is > 0)
    {
        var body = await JsonSerializer.DeserializeAsync<TicketRequest>(ctx.Request.Body, JsonSerializerOptions.Web, ctx.RequestAborted);
        cid = body?.ConversationId;
    }
    cid = string.IsNullOrWhiteSpace(cid) ? NewConversationId() : cid;
    if (!ValidConversationId(cid)) return Results.BadRequest(new { error = "invalid conversationId" });
    try { await store.EnsureAsync(cid, user, ctx.RequestAborted); }
    catch (ConversationAccessDeniedException) { return Results.StatusCode(403); }
    return Results.Ok(new { ticket = tokens.Issue(TokenKinds.Ticket, user, cid, TimeSpan.FromSeconds(60)), conversationId = cid, expiresIn = 60 });
});

app.MapGet("/api/info", async (HttpContext ctx, RuntimeInfo runtime, IHttpClientFactory http, DrainCoordinator drain) =>
{
    if (!ZddAuth.TryGetUser(ctx.Request, cfg, out _)) return Results.Unauthorized();
    object? be = null;
    try
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, "admin/sessions");
        req.Headers.Add(ZddAuth.AdminKeyHeader, cfg.AdminKey);
        using var res = await http.CreateClient("be").SendAsync(req, ctx.RequestAborted);
        if (res.IsSuccessStatusCode) be = JsonSerializer.Deserialize<JsonElement>(await res.Content.ReadAsStringAsync(ctx.RequestAborted));
    }
    catch (HttpRequestException) { }
    return Results.Ok(new { bff = new { runtime.App, runtime.Revision, runtime.Replica, runtime.Version, ready = drain.IsReady }, be });
});

app.MapGet("/api/conversations", async (HttpContext ctx, IConversationStore store) =>
{
    if (!ZddAuth.TryGetUser(ctx.Request, cfg, out var user)) return Results.Unauthorized();
    ctx.Response.Headers.CacheControl = "no-store";
    return Results.Ok(new { conversations = await store.ListAsync(user, ctx.RequestAborted) });
});

app.MapGet("/api/conversations/{id}/history", async (HttpContext ctx, string id, long? before, IConversationStore store) =>
{
    if (!ZddAuth.TryGetUser(ctx.Request, cfg, out var user)) return Results.Unauthorized();
    if (!ValidConversationId(id) || before is <= 0) return Results.BadRequest(new { error = "invalid conversation ID or cursor" });
    try
    {
        if (!await store.ExistsAsync(id, user, ctx.RequestAborted)) return Results.NotFound();
        var items = await store.GetPageAsync(id, before, 101, ctx.RequestAborted);
        var hasMore = items.Count > 100;
        var page = items.TakeLast(100).ToList();
        ctx.Response.Headers.CacheControl = "no-store";
        return Results.Ok(new { conversationId = id, items = page, nextBefore = hasMore ? page[0].Seq : (long?)null });
    }
    catch (ConversationAccessDeniedException) { return Results.StatusCode(403); }
});

app.MapGet("/api/conversations/{id}", async (HttpContext ctx, string id, IConversationStore store) =>
{
    if (!ZddAuth.TryGetUser(ctx.Request, cfg, out var user)) return Results.Unauthorized();
    try
    {
        await store.EnsureAsync(id, user, ctx.RequestAborted);
        return Results.Ok(new { conversationId = id, items = await store.GetItemsAsync(id, 200, ctx.RequestAborted) });
    }
    catch (ConversationAccessDeniedException) { return Results.StatusCode(403); }
});

// ---- WebSocket（P1 / P2）----

// resume トークンには発行元の世代（generation）が入っている。新しいセッションはその次の世代になる。
bool TryResolveSocketClaims(HttpContext ctx, TokenService tokens, out TokenClaims claims, out int generation)
{
    var q = ctx.Request.Query;
    var resumed = q["resume"].Count > 0;
    var ok = resumed
        ? tokens.TryValidate(q["resume"], TokenKinds.Resume, out claims)
        : tokens.TryValidate(q["ticket"], TokenKinds.Ticket, out claims);
    generation = ok && resumed ? (int)Math.Max(1, claims.Seq) + 1 : 1;
    return ok;
}

// P1: BE がセッションを持つ。BFF は WebSocket を BE へ中継するだけ。
app.Map("/p1/ws", async (HttpContext ctx, TokenService tokens, SessionManager sessions, IReplicaLifecycle lifecycle, RuntimeInfo runtime, ISessionRegistry registry, ILoggerFactory loggers) =>
{
    if (!ctx.WebSockets.IsWebSocketRequest) { ctx.Response.StatusCode = 400; return; }
    if (!TryResolveSocketClaims(ctx, tokens, out var claims, out var generation)) { ctx.Response.StatusCode = 401; return; }
    if (!lifecycle.IsReady || !sessions.HasCapacity) { ctx.Response.StatusCode = 503; return; }

    using var upstream = new ClientWebSocket();
    upstream.Options.SetRequestHeader(ZddAuth.InternalKeyHeader, cfg.InternalKey);
    var wsBase = beBase.TrimEnd('/').Replace("https://", "wss://").Replace("http://", "ws://");
    var uri = new Uri($"{wsBase}/p1/ws?cid={Uri.EscapeDataString(claims.ConversationId)}&uid={Uri.EscapeDataString(claims.Subject)}&gen={generation}");
    try { await upstream.ConnectAsync(uri, ctx.RequestAborted); }
    catch (Exception e) when (e is WebSocketException or HttpRequestException)
    {
        ctx.Response.StatusCode = 502;
        loggers.CreateLogger("p1").LogWarning(e, "BE connect failed");
        return;
    }

    using var client = await ctx.WebSockets.AcceptWebSocketAsync();
    var tunnel = new TunnelSession(client, upstream, claims.ConversationId, runtime.App, loggers.CreateLogger("p1-tunnel"));
    if (!sessions.TryAdd(tunnel)) return;
    var lease = new RegistryLease(registry, cfg, runtime, tunnel.Id, claims.ConversationId, "p1-tunnel", loggers.CreateLogger("p1-lease"));
    using var leaseStop = new CancellationTokenSource();
    var leaseTask = lease.RunAsync(leaseStop.Token);
    try { await tunnel.RunAsync(ctx.RequestAborted); }
    finally
    {
        sessions.Remove(tunnel);
        await leaseStop.CancelAsync();
        await leaseTask;
        await lease.CloseAsync();
    }
});

// P2: BFF が Voice Live の WebSocket を持つ。BE はツール実行（HTTP）だけを担当する。
app.Map("/p2/ws", async (HttpContext ctx, TokenService tokens, SessionManager sessions, IReplicaLifecycle lifecycle, SessionHostDeps deps, RuntimeInfo runtime) =>
{
    if (!ctx.WebSockets.IsWebSocketRequest) { ctx.Response.StatusCode = 400; return; }
    if (!TryResolveSocketClaims(ctx, tokens, out var claims, out var generation)) { ctx.Response.StatusCode = 401; return; }
    if (!lifecycle.IsReady || !sessions.HasCapacity) { ctx.Response.StatusCode = 503; return; }

    using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
    var host = new SessionHost(deps, runtime.App, Patterns.P2, claims.ConversationId, claims.Subject, generation);
    if (!sessions.TryAdd(host))
    {
        await new ServerWebSocketChannel(ws).CloseAsync(WebSocketCloseStatus.EndpointUnavailable, "capacity");
        return;
    }
    try { await host.RunAsync(new ServerWebSocketChannel(ws), ctx.RequestAborted); }
    finally { sessions.Remove(host); }
});

// ---- WebRTC（P3a / P3b / P4）: 通話は BE が作る。BFF は認証して中継するだけ ----

async Task<IResult> ProxyAsync(HttpContext ctx, HttpMethod method, string path, IHttpClientFactory http, RuntimeInfo runtime, string contentType, bool routeToOwner = false)
{
    if (!ZddAuth.TryGetUser(ctx.Request, cfg, out var user)) return Results.Unauthorized();
    string? requestBody = null;
    if (method == HttpMethod.Post && ctx.Request.ContentLength is > 0)
    {
        using var reader = new StreamReader(ctx.Request.Body, Encoding.UTF8);
        requestBody = await reader.ReadToEndAsync(ctx.RequestAborted);
    }
    try
    {
        for (var attempt = 0; ; attempt++)
        {
            using var req = new HttpRequestMessage(method, path);
            req.Headers.Add(ZddAuth.InternalKeyHeader, cfg.InternalKey);
            req.Headers.Add("X-User-Id", user);
            if (requestBody is not null) req.Content = new StringContent(requestBody, Encoding.UTF8, contentType);
            using var res = await http.CreateClient("be").SendAsync(req, ctx.RequestAborted);
            if (routeToOwner && (int)res.StatusCode == 421)
            {
                if (attempt >= 15) return Results.Json(new { error = "control_owner_unavailable" }, statusCode: 503);
                await Task.Delay(100, ctx.RequestAborted);
                continue;
            }
            foreach (var h in new[] { "X-Call-Id", "X-Conversation-Id", "X-Revision", "X-Replica", "X-Expires-At" })
                if (res.Headers.TryGetValues(h, out var v)) ctx.Response.Headers[h] = new StringValues(v.ToArray());
            if (res.Headers.TryGetValues("Retry-After", out var retryAfter)) ctx.Response.Headers.RetryAfter = new StringValues(retryAfter.ToArray());
            ctx.Response.Headers["X-Bff-Revision"] = runtime.Revision;
            var body = await res.Content.ReadAsStringAsync(ctx.RequestAborted);
            return Results.Text(body, res.Content.Headers.ContentType?.MediaType ?? "text/plain", statusCode: (int)res.StatusCode);
        }
    }
    catch (HttpRequestException e)
    {
        return Results.Json(new { error = "BE is unreachable: " + e.Message }, statusCode: 502);
    }
}

foreach (var pattern in new[] { Patterns.P3a, Patterns.P3b, Patterns.P4 })
{
    app.MapPost($"/{pattern}/offer", (HttpContext ctx, IHttpClientFactory http, RuntimeInfo runtime) =>
    {
        var cid = ctx.Request.Query["conversationId"].ToString();
        if (!ValidConversationId(cid)) return Task.FromResult<IResult>(Results.BadRequest(new { error = "invalid conversationId" }));
        var resume = ctx.Request.Query["resume"] == "1" ? "&resume=1" : "";
        return ProxyAsync(ctx, HttpMethod.Post, $"{pattern}/offer?conversationId={Uri.EscapeDataString(cid)}{resume}", http, runtime, "application/sdp");
    });
}

app.MapPost("/api/calls/{callId}/heartbeat", (HttpContext ctx, string callId, IHttpClientFactory http, RuntimeInfo runtime) =>
    ProxyAsync(ctx, HttpMethod.Post, $"calls/{Uri.EscapeDataString(callId)}/heartbeat", http, runtime, "application/json"));

app.MapPost("/api/calls/{callId}/events", (HttpContext ctx, string callId, IHttpClientFactory http, RuntimeInfo runtime) =>
    ProxyAsync(ctx, HttpMethod.Post, $"calls/{Uri.EscapeDataString(callId)}/events", http, runtime, "application/json", routeToOwner: true));

app.MapPost("/api/calls/{callId}/hangup", (HttpContext ctx, string callId, IHttpClientFactory http, RuntimeInfo runtime) =>
    ProxyAsync(ctx, HttpMethod.Post, $"calls/{Uri.EscapeDataString(callId)}/hangup", http, runtime, "application/json"));

// ---- 運用: BE の管理 API を BFF 経由で呼ぶ（BE の Ingress は内部向けのため、外から直接は届かない）----

async Task<IResult> AdminProxyAsync(HttpContext ctx, HttpMethod method, string path, IHttpClientFactory http)
{
    if (!ZddAuth.IsAdmin(ctx.Request, cfg)) return Results.Unauthorized();
    using var req = new HttpRequestMessage(method, path);
    req.Headers.Add(ZddAuth.AdminKeyHeader, cfg.AdminKey);
    if (ctx.Request.ContentLength is > 0)
    {
        using var reader = new StreamReader(ctx.Request.Body);
        req.Content = new StringContent(await reader.ReadToEndAsync(ctx.RequestAborted), System.Text.Encoding.UTF8, "application/json");
    }
    try
    {
        using var res = await http.CreateClient("be").SendAsync(req, ctx.RequestAborted);
        return Results.Text(await res.Content.ReadAsStringAsync(ctx.RequestAborted), "application/json", statusCode: (int)res.StatusCode);
    }
    catch (HttpRequestException e) { return Results.Json(new { error = e.Message }, statusCode: 502); }
}

app.MapGet("/admin/be/sessions", (HttpContext ctx, IHttpClientFactory http) => AdminProxyAsync(ctx, HttpMethod.Get, "admin/sessions", http));
app.MapPost("/admin/be/migrate", (HttpContext ctx, IHttpClientFactory http) =>
    AdminProxyAsync(ctx, HttpMethod.Post, $"admin/migrate?reason={Uri.EscapeDataString(ctx.Request.Query["reason"].FirstOrDefault() ?? "admin")}", http));
app.MapGet("/admin/be/diag/calls", (HttpContext ctx, IHttpClientFactory http) => AdminProxyAsync(ctx, HttpMethod.Get, "diag/calls", http));
app.MapPost("/admin/be/diag/calls/{callId}/close-control", (HttpContext ctx, string callId, IHttpClientFactory http) =>
    AdminProxyAsync(ctx, HttpMethod.Post, $"diag/calls/{Uri.EscapeDataString(callId)}/close-control", http));
app.MapPost("/admin/be/diag/calls/{callId}/send", (HttpContext ctx, string callId, IHttpClientFactory http) =>
    AdminProxyAsync(ctx, HttpMethod.Post, $"diag/calls/{Uri.EscapeDataString(callId)}/send", http));
app.MapPost("/admin/be/faults/kill", (HttpContext ctx, IHttpClientFactory http) =>
    AdminProxyAsync(ctx, HttpMethod.Post,
        $"admin/faults/kill?replica={Uri.EscapeDataString(ctx.Request.Query["replica"].ToString())}&conversationId={Uri.EscapeDataString(ctx.Request.Query["conversationId"].ToString())}", http));
app.MapPost("/admin/be/diag/attach-probe", (HttpContext ctx, IHttpClientFactory http) =>
    AdminProxyAsync(ctx, HttpMethod.Post, $"diag/attach-probe?callId={Uri.EscapeDataString(ctx.Request.Query["callId"].ToString())}", http));

app.Run();

public sealed record TicketRequest(string? Pattern, string? ConversationId);
