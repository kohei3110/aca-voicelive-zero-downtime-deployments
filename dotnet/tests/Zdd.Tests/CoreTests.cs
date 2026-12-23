using Zdd.Core;
using Zdd.Core.Security;
using Zdd.Core.Storage;
using Zdd.Core.VoiceLive;
using Xunit;

namespace Zdd.Tests;

public class TokenServiceTests
{
    static readonly DateTimeOffset T0 = new(2026, 7, 15, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Issued_token_validates_and_carries_claims()
    {
        var svc = new TokenService("key-1", new ManualClock(T0));
        var token = svc.Issue(TokenKinds.Resume, "alice", "conv-1", TimeSpan.FromMinutes(1), seq: 3);

        Assert.True(svc.TryValidate(token, TokenKinds.Resume, out var claims));
        Assert.Equal(("alice", "conv-1", 3L), (claims.Subject, claims.ConversationId, claims.Seq));
    }

    [Fact]
    public void Token_is_rejected_when_expired_tampered_wrong_kind_or_signed_with_another_key()
    {
        var clock = new ManualClock(T0);
        var svc = new TokenService("key-1", clock);
        var token = svc.Issue(TokenKinds.Ticket, "alice", "conv-1", TimeSpan.FromSeconds(30));
        var parts = token.Split('.');

        Assert.False(svc.TryValidate(token, TokenKinds.Resume, out _));
        Assert.False(svc.TryValidate($"{parts[0]}x.{parts[1]}", TokenKinds.Ticket, out _));
        Assert.False(new TokenService("key-2", clock).TryValidate(token, TokenKinds.Ticket, out _));
        Assert.False(svc.TryValidate("not-a-token", TokenKinds.Ticket, out _));

        clock.Advance(TimeSpan.FromSeconds(31));
        Assert.False(svc.TryValidate(token, TokenKinds.Ticket, out _));
    }
}

public class StoreTests
{
    [Theory, MemberData(nameof(StoreCases.All), MemberType = typeof(StoreCases))]
    public async Task Replayed_conversation_event_is_recorded_once_and_rejects_changed_content(string kind)
    {
        var s = StoreCases.Create(kind);
        using var _ = s.Cleanup;
        await s.Conversations.EnsureAsync("owned", "alice", default);
        var first = await s.Conversations.AppendOnceAsync("owned", "event-1", "user", "hello", default);
        var retry = await s.Conversations.AppendOnceAsync("owned", "event-1", "user", "hello", default);

        Assert.Equal(first, retry);
        Assert.Single(await s.Conversations.GetItemsAsync("owned", 10, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            s.Conversations.AppendOnceAsync("owned", "event-1", "user", "different", default));
    }

    [Theory, MemberData(nameof(StoreCases.All), MemberType = typeof(StoreCases))]
    public async Task Tool_checkpoints_never_replay_unresolved_work_and_keep_completed_output(string kind)
    {
        var s = StoreCases.Create(kind);
        using var _ = s.Cleanup;
        var pending = new ToolOperationCheckpoint("owned", "call-1", "read", "{}", "running", null, DateTimeOffset.UtcNow);
        var (started, created) = await s.ToolCheckpoints.BeginAsync(pending, default);
        Assert.True(created);
        await s.ToolCheckpoints.MarkUnknownAsync("owned", "call-1", default);
        Assert.Equal("unknown", Assert.Single(await s.ToolCheckpoints.GetUnresolvedAsync("owned", default)).State);

        var (replay, replayCreated) = await s.ToolCheckpoints.BeginAsync(pending, default);
        Assert.False(replayCreated);
        Assert.Equal("unknown", replay.State);

        await s.ToolCheckpoints.CompleteAsync("owned", "call-1", "result", default);
        var (completed, completedCreated) = await s.ToolCheckpoints.BeginAsync(pending, default);
        Assert.False(completedCreated);
        Assert.Equal("result", completed.Output);
        Assert.Empty(await s.ToolCheckpoints.GetUnresolvedAsync("owned", default));
    }

    [Theory, MemberData(nameof(StoreCases.All), MemberType = typeof(StoreCases))]
    public async Task Sideband_owner_lease_expires_and_cannot_be_renewed_by_an_old_owner(string kind)
    {
        var s = StoreCases.Create(kind);
        using var _ = s.Cleanup;
        var now = DateTimeOffset.UtcNow;
        await s.OwnerLeases.CreateAsync(new SidebandOwnerLease("be", "call", "owner-a", now.AddSeconds(10)), default);
        Assert.False(await s.OwnerLeases.RenewAsync("be", "call", "owner-b", now, now.AddSeconds(20), default));
        Assert.True(await s.OwnerLeases.RenewAsync("be", "call", "owner-a", now, now.AddSeconds(20), default));
        Assert.False(await s.OwnerLeases.RenewAsync("be", "call", "owner-a", now.AddSeconds(21), now.AddSeconds(30), default));
    }

    [Theory, MemberData(nameof(StoreCases.All), MemberType = typeof(StoreCases))]
    public async Task History_lists_only_owner_and_pages_back_without_gaps(string kind)
    {
        var s = StoreCases.Create(kind);
        using var _ = s.Cleanup;
        await s.Conversations.EnsureAsync("owned", "alice", default);
        await s.Conversations.EnsureAsync("other", "bob", default);
        Assert.False(await s.Conversations.ExistsAsync("missing", "alice", default));
        Assert.True(await s.Conversations.ExistsAsync("owned", "alice", default));
        await Assert.ThrowsAsync<ConversationAccessDeniedException>(() => s.Conversations.ExistsAsync("other", "alice", default));
        for (var i = 1; i <= 105; i++)
            await s.Conversations.AppendAsync("owned", "user", $"item-{i}", default);

        Assert.Equal(["owned"], (await s.Conversations.ListAsync("alice", default)).Select(c => c.ConversationId));
        var latest = await s.Conversations.GetPageAsync("owned", null, 100, default);
        var older = await s.Conversations.GetPageAsync("owned", latest[0].Seq, 100, default);
        Assert.Equal(100, latest.Count);
        Assert.Equal(5, older.Count);
        Assert.Equal(Enumerable.Range(1, 105).Select(i => (long)i), older.Concat(latest).Select(i => i.Seq));
        Assert.Empty(await s.Conversations.GetPageAsync("owned", 1, 100, default));
    }

    [Theory, MemberData(nameof(StoreCases.All), MemberType = typeof(StoreCases))]
    public async Task Conversation_keeps_order_and_rejects_other_owners(string kind)
    {
        var s = StoreCases.Create(kind);
        using var _ = s.Cleanup;
        await s.Conversations.EnsureAsync("c1", "alice", default);
        var a = await s.Conversations.AppendAsync("c1", "user", "こんにちは", default);
        var b = await s.Conversations.AppendAsync("c1", "assistant", "はい", default);

        var items = await s.Conversations.GetItemsAsync("c1", 10, default);
        Assert.True(b > a);
        Assert.Equal(["こんにちは", "はい"], items.Select(i => i.Text));
        Assert.Single(await s.Conversations.GetItemsAsync("c1", 1, default));
        await Assert.ThrowsAsync<ConversationAccessDeniedException>(() => s.Conversations.EnsureAsync("c1", "mallory", default));
    }

    [Theory, MemberData(nameof(StoreCases.All), MemberType = typeof(StoreCases))]
    public async Task Registry_lists_only_the_requested_app_and_reports_liveness(string kind)
    {
        var s = StoreCases.Create(kind);
        using var _ = s.Cleanup;
        var now = DateTimeOffset.UtcNow;
        SessionRecord Row(string app, string id, string state, int leaseSeconds) =>
            new(app, id, "c", "p3b", "rev1", "r", 1, state, now, null, now.AddSeconds(leaseSeconds));

        await s.Registry.UpsertAsync(Row("be", "live", SessionStates.Active, 30), default);
        await s.Registry.UpsertAsync(Row("be", "expired", SessionStates.Active, -1), default);
        await s.Registry.UpsertAsync(Row("be", "closed", SessionStates.Closed, 30), default);
        await s.Registry.UpsertAsync(Row("bff", "other-app", SessionStates.Active, 30), default);
        await s.Registry.UpsertAsync(Row("be", "live", SessionStates.Migrating, 30), default);

        var rows = await s.Registry.ListAsync("be", default);
        Assert.Equal(3, rows.Count);
        Assert.Equal(SessionStates.Migrating, (await s.Registry.GetAsync("be", "live", default))!.State);
        Assert.Equal(["live"], rows.Where(r => r.IsLive(now)).Select(r => r.SessionId));
    }

    [Theory, MemberData(nameof(StoreCases.All), MemberType = typeof(StoreCases))]
    public async Task Revision_state_round_trips_per_revision(string kind)
    {
        var s = StoreCases.Create(kind);
        using var _ = s.Cleanup;
        await s.Revisions.SetAsync(new RevisionState("be", "be--v1", RevisionStates.Draining, DrainModes.Migrate, DateTimeOffset.UtcNow), default);

        Assert.True((await s.Revisions.GetAsync("be", "be--v1", default))!.IsDraining);
        Assert.Null(await s.Revisions.GetAsync("be", "be--v2", default));
        Assert.Single(await s.Revisions.ListAsync("be", default));
    }
}

public class SessionRecordTests
{
    [Theory]
    [InlineData("p1", true)]
    [InlineData("p2", true)]
    [InlineData("p3b", true)]
    [InlineData("p4", true)]
    [InlineData("p3a", false)]
    public void Only_sessions_that_depend_on_the_replica_pin_its_revision(string pattern, bool pins)
    {
        var now = DateTimeOffset.UtcNow;
        var row = new SessionRecord("be", "s", "c", pattern, "be--v1", "r", 1, SessionStates.Active, now, null, now.AddSeconds(30));
        Assert.Equal(pins, row.PinsRevision);
    }
}

public class SessionSettingsTests
{
    [Fact]
    public void WithHistory_appends_the_transcript_to_the_instructions_only_when_there_is_history()
    {
        Assert.Equal("base", SessionSettings.WithHistory("base", null));
        Assert.Equal("base", SessionSettings.WithHistory("base", []));

        var text = SessionSettings.WithHistory("base", [
            new ConversationItem(1, "user", "りんごが好きです", DateTimeOffset.UtcNow),
            new ConversationItem(2, "assistant", "覚えました", DateTimeOffset.UtcNow)]);
        Assert.StartsWith("base", text);
        Assert.Contains("ユーザー: りんごが好きです", text);
        Assert.Contains("アシスタント: 覚えました", text);
    }
}
