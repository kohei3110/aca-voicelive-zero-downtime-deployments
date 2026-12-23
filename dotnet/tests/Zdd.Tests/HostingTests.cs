using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Zdd.Core;
using Zdd.Core.Hosting;
using Zdd.Core.Security;
using Zdd.Core.Storage;
using Zdd.Core.VoiceLive;
using Xunit;

namespace Zdd.Tests;

public class CallHeartbeatTests
{
    static readonly DateTimeOffset T0 = new(2026, 7, 15, 0, 0, 0, TimeSpan.Zero);

    sealed class Rig
    {
        public ManualClock Clock { get; } = new(T0);
        public ZddConfig Cfg { get; } = new() { SessionMaxSeconds = 600, RolloverLeadSeconds = 100, LeaseSeconds = 40, MigrateDeadlineSeconds = 30 };
        public InMemoryConversationStore Conversations { get; } = new();
        public InMemorySessionRegistry Registry { get; } = new();
        public InMemorySidebandOwnerLeaseStore OwnerLeases { get; } = new();
        public InMemoryToolOperationCheckpointStore ToolCheckpoints { get; } = new();
        public InMemoryRevisionStateStore Revisions { get; } = new();
        public TokenService Tokens { get; }
        public CallService Calls { get; }

        public Rig()
        {
            var runtime = new RuntimeInfo("be", "be--v2", "replica-1", "test");
            Tokens = new TokenService(Cfg.SigningKey, Clock);
            var voice = new VoiceLiveCalls(Cfg, new NoCredential(), new HttpClient());
            Calls = new CallService(Cfg, runtime, voice, Conversations, Registry, Revisions, OwnerLeases, ToolCheckpoints, Tokens, new NoTools(),
                new SessionManager(Cfg), new UnsupportedControlAttachStrategy(NullLogger<UnsupportedControlAttachStrategy>.Instance),
                NullLoggerFactory.Instance, Clock);
        }

        public async Task AddCallAsync(string pattern, string revision = "be--v1")
        {
            await Registry.UpsertAsync(new SessionRecord("be", "call-1", "conv-1", pattern, revision, "replica-0", 1, SessionStates.Active,
                T0, T0.AddSeconds(Cfg.SessionMaxSeconds), T0.AddSeconds(Cfg.LeaseSeconds)), default);
            if (pattern is Patterns.P3b or Patterns.P4)
                await OwnerLeases.CreateAsync(new SidebandOwnerLease("be", "call-1", "owner-1", T0.AddSeconds(20)), default);
        }
    }

    [Fact]
    public async Task Heartbeat_retry_preserves_every_item_without_duplicates()
    {
        var rig = new Rig();
        await rig.AddCallAsync(Patterns.P3a);
        var items = Enumerable.Range(0, 25).Select(i => new ClientItem("user", $"turn-{i}", $"event-{i}")).ToArray();

        await rig.Calls.HeartbeatAsync("call-1", "alice", items, default);
        await rig.Calls.HeartbeatAsync("call-1", "alice", items, default);

        Assert.Equal(items.Select(i => i.Text), (await rig.Conversations.GetItemsAsync("conv-1", 50, default)).Select(i => i.Text));
    }

    [Fact]
    public async Task Heartbeat_stores_client_transcripts_and_extends_the_lease()
    {
        var rig = new Rig();
        await rig.AddCallAsync(Patterns.P3b);
        rig.Clock.Advance(TimeSpan.FromSeconds(10));

        var result = await rig.Calls.HeartbeatAsync("call-1", "alice", [new ClientItem("user", "こんにちは"), new ClientItem("assistant", "こんにちは。")], default);

        Assert.False(result.Migrate);
        Assert.Equal(["こんにちは", "こんにちは。"], (await rig.Conversations.GetItemsAsync("conv-1", 10, default)).Select(i => i.Text));
        Assert.Equal(T0.AddSeconds(50), (await rig.Registry.GetAsync("be", "call-1", default))!.LeaseUntil);
    }

    [Fact]
    public async Task Heartbeat_asks_for_migration_shortly_before_the_session_expires()
    {
        var rig = new Rig();
        await rig.AddCallAsync(Patterns.P3a);
        rig.Clock.Advance(TimeSpan.FromSeconds(499));
        Assert.False((await rig.Calls.HeartbeatAsync("call-1", "alice", null, default)).Migrate);

        rig.Clock.Advance(TimeSpan.FromSeconds(2));
        var result = await rig.Calls.HeartbeatAsync("call-1", "alice", null, default);

        Assert.True(result.Migrate);
        Assert.Equal("expiry", result.Reason);
        Assert.True(rig.Tokens.TryValidate(result.ResumeToken, TokenKinds.Resume, out var claims));
        Assert.Equal("conv-1", claims.ConversationId);
    }

    [Fact]
    public async Task Client_heartbeat_detects_expired_sideband_owner_without_refreshing_its_lease()
    {
        var rig = new Rig();
        await rig.AddCallAsync(Patterns.P3b);
        rig.Clock.Advance(TimeSpan.FromSeconds(21));

        var result = await rig.Calls.HeartbeatAsync("call-1", "alice", null, default);
        var ownerLease = await rig.OwnerLeases.GetAsync("be", "call-1", default);

        Assert.True(result.Migrate);
        Assert.Equal("sideband-owner-lost", result.Reason);
        Assert.Equal(T0.AddSeconds(20), ownerLease!.LeaseUntil);
    }

    [Fact]
    public async Task Sideband_owner_lease_can_be_renewed_only_by_its_live_owner()
    {
        var rig = new Rig();
        await rig.AddCallAsync(Patterns.P4);

        Assert.False(await rig.OwnerLeases.RenewAsync("be", "call-1", "wrong-owner", T0, T0.AddSeconds(30), default));
        Assert.True(await rig.OwnerLeases.RenewAsync("be", "call-1", "owner-1", T0, T0.AddSeconds(30), default));
        Assert.False(await rig.OwnerLeases.RenewAsync("be", "call-1", "owner-1", T0.AddSeconds(31), T0.AddSeconds(50), default));
    }

    [Fact]
    public async Task Resume_records_uncertainty_without_overwriting_a_potentially_live_executor()
    {
        var rig = new Rig();
        await rig.AddCallAsync(Patterns.P3a);
        await rig.ToolCheckpoints.BeginAsync(
            new ToolOperationCheckpoint("conv-1", "call-interrupted", "get_server_info", "{}", "running", null, T0), default);

        await ToolCheckpointRecovery.RecordUncertainAsync("conv-1", rig.Conversations, rig.ToolCheckpoints, default);
        await ToolCheckpointRecovery.RecordUncertainAsync("conv-1", rig.Conversations, rig.ToolCheckpoints, default);

        Assert.Equal("running", Assert.Single(await rig.ToolCheckpoints.GetUnresolvedAsync("conv-1", default)).State);
        Assert.Contains((await rig.Conversations.GetItemsAsync("conv-1", 10, default)), i =>
            i.Role == "assistant" && i.Text.Contains("完了したか確認できません"));
    }

    [Theory]
    [InlineData(Patterns.P3b, true)]
    [InlineData(Patterns.P4, true)]
    [InlineData(Patterns.P3a, false)]
    public async Task Draining_revision_in_migrate_mode_moves_only_calls_that_the_backend_holds(string pattern, bool migrates)
    {
        var rig = new Rig();
        await rig.AddCallAsync(pattern);
        await rig.Revisions.SetAsync(new RevisionState("be", "be--v1", RevisionStates.Draining, DrainModes.Migrate, T0), default);

        var result = await rig.Calls.HeartbeatAsync("call-1", "alice", null, default);

        Assert.Equal(migrates, result.Migrate);
        Assert.Equal(migrates ? "drain" : null, result.Reason);
    }

    [Fact]
    public async Task Draining_revision_in_wait_mode_leaves_calls_alone()
    {
        var rig = new Rig();
        await rig.AddCallAsync(Patterns.P3b);
        await rig.Revisions.SetAsync(new RevisionState("be", "be--v1", RevisionStates.Draining, DrainModes.Wait, T0), default);

        Assert.False((await rig.Calls.HeartbeatAsync("call-1", "alice", null, default)).Migrate);
    }

    [Fact]
    public async Task Heartbeat_reports_closed_for_hung_up_calls_and_rejects_unknown_calls()
    {
        var rig = new Rig();
        await rig.AddCallAsync(Patterns.P3a);
        await rig.Calls.HangupAsync("call-1", "alice", default);

        Assert.Equal(SessionStates.Closed, (await rig.Calls.HeartbeatAsync("call-1", "alice", null, default)).State);
        await Assert.ThrowsAsync<CallNotFoundException>(() => rig.Calls.HeartbeatAsync("nope", "alice", null, default));
    }

    [Fact]
    public async Task Heartbeat_from_another_user_cannot_touch_the_conversation()
    {
        var rig = new Rig();
        await rig.AddCallAsync(Patterns.P3a);
        await rig.Conversations.EnsureAsync("conv-1", "alice", default);

        await Assert.ThrowsAsync<ConversationAccessDeniedException>(() => rig.Calls.HeartbeatAsync("call-1", "mallory", null, default));
    }
}

public class SessionManagerAndDrainTests
{
    [Fact]
    public void Session_manager_enforces_capacity_and_forwards_migration_requests()
    {
        var sessions = new SessionManager(new ZddConfig { MaxSessionsPerReplica = 2 });
        var a = new FakeSession(sessions, "a");
        var b = new FakeSession(sessions, "b");

        Assert.True(sessions.TryAdd(a));
        Assert.True(sessions.TryAdd(b));
        Assert.False(sessions.TryAdd(new FakeSession(sessions, "c")));
        Assert.False(sessions.HasCapacity);

        sessions.RequestMigrateAll("drain");
        Assert.Equal(["drain"], a.Reasons);
        Assert.Equal(["drain"], b.Reasons);
    }

    [Fact]
    public async Task WaitForEmpty_returns_when_the_last_session_leaves_and_times_out_otherwise()
    {
        var sessions = new SessionManager(new ZddConfig());
        var s = new FakeSession(sessions);
        sessions.TryAdd(s);

        Assert.False(await sessions.WaitForEmptyAsync(TimeSpan.FromMilliseconds(200), default));
        _ = Task.Run(async () => { await Task.Delay(100); sessions.Remove(s); });
        Assert.True(await sessions.WaitForEmptyAsync(TimeSpan.FromSeconds(5), default));
    }

    sealed class Lifetime : IHostApplicationLifetime
    {
        readonly CancellationTokenSource _stopping = new();
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => _stopping.Token;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() => _stopping.Cancel();
    }

    static (DrainCoordinator Drain, SessionManager Sessions, InMemoryRevisionStateStore Store, Lifetime Life) CreateDrain()
    {
        var cfg = new ZddConfig { DrainPollSeconds = 1, ShutdownWaitSeconds = 5 };
        var sessions = new SessionManager(cfg);
        var store = new InMemoryRevisionStateStore();
        var life = new Lifetime();
        var drain = new DrainCoordinator(store, cfg, new RuntimeInfo("be", "be--v1", "r1", "test"), sessions, life, NullLogger<DrainCoordinator>.Instance);
        return (drain, sessions, store, life);
    }

    [Fact]
    public async Task Draining_revision_fails_readiness_and_asks_sessions_to_migrate_in_migrate_mode()
    {
        var (drain, sessions, store, _) = CreateDrain();
        var s = new FakeSession(sessions);
        sessions.TryAdd(s);
        Assert.True(drain.IsReady);

        await drain.StartAsync(default);
        await store.SetAsync(new RevisionState("be", "be--v1", RevisionStates.Draining, DrainModes.Migrate, DateTimeOffset.UtcNow), default);
        await WaitUntilAsync(() => !drain.IsReady);
        await WaitUntilAsync(() => s.Reasons.Count > 0);
        await drain.StopAsync(default);

        Assert.Equal("drain", s.Reasons[0]);
    }

    [Fact]
    public async Task Wait_mode_fails_readiness_without_moving_sessions()
    {
        var (drain, sessions, store, _) = CreateDrain();
        var s = new FakeSession(sessions) { RemoveOnMigrate = true };
        sessions.TryAdd(s);

        await drain.StartAsync(default);
        await store.SetAsync(new RevisionState("be", "be--v1", RevisionStates.Draining, DrainModes.Wait, DateTimeOffset.UtcNow), default);
        await WaitUntilAsync(() => !drain.IsReady);
        await Task.Delay(1500);

        Assert.Empty(s.Reasons);
        Assert.Null(drain.MigrationReason);
        sessions.Remove(s);
        await drain.StopAsync(default);
    }

    [Fact]
    public async Task Stop_asks_sessions_to_migrate_and_waits_for_them_to_leave()
    {
        var (drain, sessions, _, _) = CreateDrain();
        var s = new FakeSession(sessions) { RemoveOnMigrate = true };
        sessions.TryAdd(s);
        await drain.StartAsync(default);

        await drain.StopAsync(default);

        Assert.Equal(["shutdown"], s.Reasons);
        Assert.Equal(0, sessions.Count);
        Assert.False(drain.IsReady);
    }

    [Fact]
    public async Task Application_stopping_notifies_sessions_before_StopAsync_and_only_once()
    {
        var (drain, sessions, _, life) = CreateDrain();
        var s = new FakeSession(sessions) { RemoveOnMigrate = true };
        sessions.TryAdd(s);
        await drain.StartAsync(default);

        life.StopApplication();
        await WaitUntilAsync(() => s.Reasons.Count > 0);
        Assert.False(drain.IsReady);
        Assert.Equal(["shutdown"], s.Reasons);
        await drain.StopAsync(default);
        Assert.Equal(["shutdown"], s.Reasons);
    }

    static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 100 && !condition(); i++) await Task.Delay(100);
        Assert.True(condition());
    }
}
