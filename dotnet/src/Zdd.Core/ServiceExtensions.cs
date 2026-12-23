using Azure.Core;
using Azure.Identity;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Zdd.Core.Hosting;
using Zdd.Core.Security;
using Zdd.Core.Storage;

namespace Zdd.Core;

public static class ZddServiceExtensions
{
    /// <summary>設定、認証情報、ストア、トークン、drain 制御など、BE と BFF が共有するサービスを登録する。</summary>
    public static ZddConfig AddZddCore(this WebApplicationBuilder builder, string defaultApp)
    {
        var cfg = ZddConfig.From(builder.Configuration);
        var runtime = RuntimeInfo.FromEnvironment(defaultApp);
        var services = builder.Services;

        services.AddSingleton(cfg);
        services.AddSingleton(runtime);
        // ACA ではユーザー割り当てマネージド ID を直接使う。ローカルは az login の資格情報を使う（既定チェーンの探索待ちを避ける）。
        services.AddSingleton<TokenCredential>(_ => cfg.ManagedIdentityClientId is { } clientId
            ? new ManagedIdentityCredential(ManagedIdentityId.FromUserAssignedClientId(clientId))
            : new AzureCliCredential());
        services.AddSingleton(new TokenService(cfg.SigningKey));

        if (cfg.TableEndpoint is { } endpoint)
        {
            services.AddSingleton(sp => StorageFactory.CreateTableService(endpoint, sp.GetRequiredService<TokenCredential>()));
            services.AddHostedService<TableStorageInitializer>();
            services.AddSingleton<IConversationStore, TableConversationStore>();
            services.AddSingleton<ISessionRegistry, TableSessionRegistry>();
            services.AddSingleton<ISidebandOwnerLeaseStore, TableSidebandOwnerLeaseStore>();
            services.AddSingleton<IToolOperationCheckpointStore, TableToolOperationCheckpointStore>();
            services.AddSingleton<IRevisionStateStore, TableRevisionStateStore>();
            if (cfg.CosmosEndpoint is { } cosmosEndpoint)
            {
                services.AddSingleton(sp => CosmosRecoveryStore.CreateClient(cosmosEndpoint, sp.GetRequiredService<TokenCredential>()));
                services.AddSingleton<CosmosRecoveryStore>();
                services.AddHostedService<CosmosStorageInitializer>();
                services.AddSingleton<TableConversationStore>();
                services.AddSingleton<TableToolOperationCheckpointStore>();
                services.AddSingleton<IConversationStore>(sp => new RoutedConversationStore(
                    sp.GetRequiredService<TableConversationStore>(), sp.GetRequiredService<CosmosRecoveryStore>()));
                services.AddSingleton<IToolOperationCheckpointStore>(sp => new RoutedToolCheckpointStore(
                    sp.GetRequiredService<TableToolOperationCheckpointStore>(), sp.GetRequiredService<CosmosRecoveryStore>()));
            }
        }
        else if (cfg.LocalStateDir is { } dir)
        {
            services.AddSingleton<IConversationStore>(new FileConversationStore(dir));
            services.AddSingleton<ISessionRegistry>(new FileSessionRegistry(dir));
            services.AddSingleton<ISidebandOwnerLeaseStore>(new FileSidebandOwnerLeaseStore(dir));
            services.AddSingleton<IToolOperationCheckpointStore>(new FileToolOperationCheckpointStore(dir));
            services.AddSingleton<IRevisionStateStore>(new FileRevisionStateStore(dir));
        }
        else
        {
            services.AddSingleton<IConversationStore, InMemoryConversationStore>();
            services.AddSingleton<ISessionRegistry, InMemorySessionRegistry>();
            services.AddSingleton<ISidebandOwnerLeaseStore, InMemorySidebandOwnerLeaseStore>();
            services.AddSingleton<IToolOperationCheckpointStore, InMemoryToolOperationCheckpointStore>();
            services.AddSingleton<IRevisionStateStore, InMemoryRevisionStateStore>();
        }

        if (cfg.CosmosEndpoint is not null && cfg.TableEndpoint is null)
            throw new InvalidOperationException("COSMOS_ENDPOINT requires STORAGE_TABLE_ENDPOINT for the shared release registry.");
        services.AddSingleton<SessionManager>();
        services.AddSingleton<DrainCoordinator>();
        services.AddSingleton<IReplicaLifecycle>(sp => sp.GetRequiredService<DrainCoordinator>());
        services.AddHostedService(sp => sp.GetRequiredService<DrainCoordinator>());
        services.AddSingleton<SessionHostDeps>();

        // SIGTERM 後にセッションの移行を待つので、ホストの停止待ち時間を猶予時間より長くする。
        services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(cfg.ShutdownWaitSeconds + 15));
        return cfg;
    }

    /// <summary>/health（liveness）と /ready（readiness）。drain 中と SIGTERM 後は /ready が 503 になる。</summary>
    public static void MapZddProbes(this IEndpointRouteBuilder app)
    {
        app.MapGet("/health", () => Results.Ok(new { status = "ok" }));
        app.MapGet("/ready", (IReplicaLifecycle lifecycle) =>
            lifecycle.IsReady ? Results.Ok(new { status = "ready" }) : Results.Json(new { status = "draining" }, statusCode: 503));
    }
}

public static class ZddAdminEndpoints
{
    /// <summary>運用用。GET /admin/sessions で状態を見て、POST /admin/migrate で既存セッションの移行を促す。X-Admin-Key で保護する。</summary>
    public static void MapZddAdmin(this IEndpointRouteBuilder app)
    {
        app.MapGet("/admin/sessions", (HttpContext ctx, ZddConfig cfg, SessionManager sessions, RuntimeInfo runtime, DrainCoordinator drain) =>
            !ZddAuth.IsAdmin(ctx.Request, cfg) ? Results.Unauthorized() : Results.Ok(new
            {
                runtime.App, runtime.Revision, runtime.Replica, runtime.Version,
                ready = drain.IsReady, migrationReason = drain.MigrationReason, revisionState = drain.State,
                sessions = sessions.Snapshot(),
            }));

        // リリース制御（Zdd.Ctl）が使う。Table には Private Endpoint 越しにしか届かないので、API 経由で読み書きする。
        app.MapGet("/admin/registry", async (HttpContext ctx, ZddConfig cfg, ISessionRegistry registry) =>
        {
            if (!ZddAuth.IsAdmin(ctx.Request, cfg)) return Results.Unauthorized();
            var now = TimeProvider.System.GetUtcNow();
            var rows = await registry.ListAsync(ctx.Request.Query["app"].ToString(), ctx.RequestAborted);
            return Results.Ok(new
            {
                now,
                live = rows.Where(r => r.IsLive(now) && r.PinsRevision).GroupBy(r => r.Revision).ToDictionary(g => g.Key, g => g.Count()),
                sessions = rows.Select(r => new { r.SessionId, r.ConversationId, r.Pattern, r.Revision, r.Replica, r.State, r.StartedAt, r.ExpiresAt, r.LeaseUntil, live = r.IsLive(now), pinsRevision = r.PinsRevision }),
            });
        });

        // 台帳上の生きている通話に移行を指示する。通話を保持していないレプリカ（P3a）にも効く。次の heartbeat で client に伝わる。
        app.MapPost("/admin/registry/migrate", async (HttpContext ctx, ZddConfig cfg, ISessionRegistry registry) =>
        {
            if (!ZddAuth.IsAdmin(ctx.Request, cfg)) return Results.Unauthorized();
            var app = ctx.Request.Query["app"].ToString();
            var pattern = ctx.Request.Query["pattern"].ToString();
            var now = TimeProvider.System.GetUtcNow();
            var marked = 0;
            foreach (var row in await registry.ListAsync(app, ctx.RequestAborted))
            {
                if (!row.IsLive(now) || row.State != SessionStates.Active) continue;
                if (pattern.Length > 0 && row.Pattern != pattern) continue;
                await registry.UpsertAsync(row with { State = SessionStates.Migrating }, ctx.RequestAborted);
                marked++;
            }
            return Results.Ok(new { marked });
        });

        app.MapGet("/admin/revisions", async (HttpContext ctx, ZddConfig cfg, IRevisionStateStore store) =>
            !ZddAuth.IsAdmin(ctx.Request, cfg) ? Results.Unauthorized()
                : Results.Ok(await store.ListAsync(ctx.Request.Query["app"].ToString(), ctx.RequestAborted)));

        app.MapPost("/admin/revisions", async (HttpContext ctx, ZddConfig cfg, IRevisionStateStore store) =>
        {
            if (!ZddAuth.IsAdmin(ctx.Request, cfg)) return Results.Unauthorized();
            var body = await System.Text.Json.JsonSerializer.DeserializeAsync<RevisionStateRequest>(ctx.Request.Body, System.Text.Json.JsonSerializerOptions.Web, ctx.RequestAborted);
            if (body is null || string.IsNullOrWhiteSpace(body.App) || string.IsNullOrWhiteSpace(body.Revision)) return Results.BadRequest();
            var state = body.State ?? RevisionStates.Draining;
            var mode = body.Mode ?? DrainModes.Wait;
            var drainStarted = state == RevisionStates.Active ? (DateTimeOffset?)null : TimeProvider.System.GetUtcNow();
            await store.SetAsync(new RevisionState(body.App, body.Revision, state, mode, drainStarted), ctx.RequestAborted);
            return Results.Ok(new { body.App, body.Revision, state, mode });
        });

        app.MapPost("/admin/migrate", (HttpContext ctx, ZddConfig cfg, SessionManager sessions) =>
        {
            if (!ZddAuth.IsAdmin(ctx.Request, cfg)) return Results.Unauthorized();
            sessions.RequestMigrateAll(ctx.Request.Query["reason"].FirstOrDefault() ?? "admin");
            return Results.Accepted();
        });

        app.MapGet("/admin/recovery/{conversationId}", async (
            HttpContext ctx, string conversationId, ZddConfig cfg, IToolOperationCheckpointStore checkpoints) =>
        {
            if (!ZddAuth.IsAdmin(ctx.Request, cfg)) return Results.Unauthorized();
            return Results.Ok(new
            {
                storage = cfg.CosmosEndpoint is not null && RoutedConversationStore.UsesCosmos(conversationId) ? "cosmos" : "legacy",
                unresolved = await checkpoints.GetUnresolvedAsync(conversationId, ctx.RequestAborted),
                pendingDelivery = await checkpoints.GetPendingDeliveryAsync(conversationId, ctx.RequestAborted),
            });
        });

        app.MapPost("/admin/faults/kill", (HttpContext ctx, ZddConfig cfg, RuntimeInfo runtime, SessionManager sessions) =>
        {
            if (!ZddAuth.IsAdmin(ctx.Request, cfg)) return Results.Unauthorized();
            if (!cfg.FaultInjectionEnabled) return Results.NotFound();
            if (ctx.Request.Query["replica"] != runtime.Replica) return Results.NotFound();
            if (OperatingSystem.IsLinux() && Environment.ProcessId == 1)
                return Results.Conflict(new { error = "SIGKILL requires the app to run below an init process; configure the isolated fault revision with an init wrapper." });
            var conversationId = ctx.Request.Query["conversationId"].ToString();
            var local = sessions.Snapshot();
            if (string.IsNullOrEmpty(conversationId) || local.Count == 0 || local.Any(s => s.ConversationId != conversationId))
                return Results.Conflict(new { error = "replica contains unrelated sessions or does not own the synthetic conversation" });
            ctx.Response.OnCompleted(() =>
            {
                System.Diagnostics.Process.GetCurrentProcess().Kill();
                return Task.CompletedTask;
            });
            return Results.Accepted(value: new { runtime.Replica, conversationId, fault = "process-kill" });
        });
    }
}

public sealed record RevisionStateRequest(string App, string Revision, string? State, string? Mode);

public static class ZddAuth
{
    public const string InternalKeyHeader = "X-Internal-Key";
    public const string AdminKeyHeader = "X-Admin-Key";
    public const string UserHeader = "X-Demo-User";

    /// <summary>デモ用の認証。Bearer が DEMO_TOKEN と一致すれば、X-Demo-User（なければ demo-user）をユーザー ID とする。</summary>
    public static bool TryGetUser(HttpRequest req, ZddConfig cfg, out string userId)
    {
        userId = "";
        var header = req.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return false;
        if (!SecretCompare.Equal(header["Bearer ".Length..].Trim(), cfg.DemoToken)) return false;
        var user = req.Headers[UserHeader].ToString();
        userId = string.IsNullOrWhiteSpace(user) ? "demo-user" : Sanitize(user);
        return true;
    }

    public static bool IsInternal(HttpRequest req, ZddConfig cfg) =>
        SecretCompare.Equal(req.Headers[InternalKeyHeader].ToString(), cfg.InternalKey);

    public static bool IsAdmin(HttpRequest req, ZddConfig cfg) =>
        SecretCompare.Equal(req.Headers[AdminKeyHeader].ToString(), cfg.AdminKey);

    public static string Sanitize(string s) =>
        new(s.Where(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' or '@').Take(64).ToArray());
}
