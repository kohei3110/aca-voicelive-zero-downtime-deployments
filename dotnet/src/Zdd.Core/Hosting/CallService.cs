using System.Collections.Concurrent;
using System.Text.Json;
using Azure.Core;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Zdd.Core.Security;
using Zdd.Core.Storage;
using Zdd.Core.Tools;
using Zdd.Core.VoiceLive;

namespace Zdd.Core.Hosting;

public static class Patterns
{
    public const string P1 = "p1";
    public const string P2 = "p2";
    public const string P3a = "p3a";
    public const string P3b = "p3b";
    public const string P4 = "p4";
}

public sealed record ClientItem(string Role, string Text, string? EventId = null);
public sealed record ClientControlEvent(string EventId, string Type, IReadOnlyList<string>? CompletedCallIds = null, string? CallId = null);

public sealed record OfferResult(string AnswerSdp, string CallId, string ConversationId, string Pattern, string Revision, string Replica, DateTimeOffset? ExpiresAt);

public sealed record HeartbeatResult(string State, bool Migrate, string? Reason, string? ResumeToken, string Revision, string Replica, int DeadlineSeconds);

public sealed class CallNotFoundException(string callId) : Exception($"Call '{callId}' was not found.");
public sealed class CallNotOwnedException : Exception;

/// <summary>
/// WebRTC 通話（P3a / P3b / P4）の窓口。通話は台帳（Table）に載せ、クライアントの Heartbeat でリースを更新する。
/// P3b / P4 では、通話を作ったレプリカが制御用 WebSocket を保持し、関数呼び出しを処理する。
/// 移行の指示は Heartbeat の応答で返すため、どのレプリカ（どのリビジョン）が Heartbeat を受けても動く。
/// </summary>
public sealed class CallService(
    ZddConfig cfg, RuntimeInfo runtime, VoiceLiveCalls calls, IConversationStore conversations, ISessionRegistry registry,
    IRevisionStateStore revisions, ISidebandOwnerLeaseStore ownerLeases, IToolOperationCheckpointStore toolCheckpoints,
    TokenService tokens, IToolInvoker tools, SessionManager sessions,
    IControlAttachStrategy attach, ILoggerFactory loggers, TimeProvider? clock = null) : BackgroundService
{
    readonly ILogger _log = loggers.CreateLogger("CallService");
    readonly TimeProvider _clock = clock ?? TimeProvider.System;
    readonly ConcurrentDictionary<string, ControlSideband> _sidebands = new();

    public IReadOnlyCollection<string> OwnedCallIds => _sidebands.Keys.ToList();

    public bool TryGetSideband(string callId, out ControlSideband sideband) => _sidebands.TryGetValue(callId, out sideband!);

    public async Task ApplyControlEventsAsync(string callId, string ownerId, IReadOnlyList<ClientControlEvent> events, CancellationToken ct)
    {
        var record = await registry.GetAsync(runtime.App, callId, ct) ?? throw new CallNotFoundException(callId);
        await conversations.EnsureAsync(record.ConversationId, ownerId, ct);
        if (events.Count is 0 or > 64 || events.Any(e => e is null ||
                string.IsNullOrWhiteSpace(e.EventId) || e.EventId.Length > 256 ||
                e.Type is not ("response.created" or "response.done" or "tool.output.created") ||
                e.CompletedCallIds is { Count: > 64 } ||
                (e.CompletedCallIds?.Any(id => string.IsNullOrWhiteSpace(id) || id.Length > 256) ?? false) ||
                (e.Type == "tool.output.created" && (string.IsNullOrWhiteSpace(e.CallId) || e.CallId.Length > 256))))
            throw new ArgumentException("Invalid control event batch.");
        if (!_sidebands.TryGetValue(callId, out var sideband)) throw new CallNotOwnedException();
        await sideband.ApplyControlEventsAsync(events, ct);
    }

    public async Task<OfferResult> OfferAsync(string pattern, string conversationId, string ownerId, string offerSdp, bool resumed, CancellationToken ct)
    {
        await conversations.EnsureAsync(conversationId, ownerId, ct);
        if (resumed) await ToolCheckpointRecovery.RecordUncertainAsync(conversationId, conversations, toolCheckpoints, ct);
        var holdsControl = pattern is Patterns.P3b or Patterns.P4;
        if (holdsControl && !sessions.HasCapacity) throw new InvalidOperationException("This replica is at its session capacity.");
        var history = resumed ? await conversations.GetItemsAsync(conversationId, 40, ct) : [];

        var startedAt = _clock.GetUtcNow();
        CallAnswer answer;
        ControlCall? control = null;
        if (holdsControl)
        {
            control = await calls.CreateByControlSocketAsync(offerSdp, ct);
            answer = control.Answer;
        }
        else
        {
            answer = await calls.CreateByHttpAsync(offerSdp, resumed ? history : null, ct);
        }

        var callId = answer.CallId ?? answer.SessionId ?? Guid.NewGuid().ToString("N");
        var limit = startedAt.AddSeconds(cfg.SessionMaxSeconds);
        var expiresAt = answer.ExpiresAt is { } s && s < limit ? s : limit;
        var record = new SessionRecord(runtime.App, callId, conversationId, pattern, runtime.Revision, runtime.Replica, 1,
            SessionStates.Active, startedAt, expiresAt, startedAt.AddSeconds(cfg.LeaseSeconds));
        if (control is not null)
        {
            var sidebandOwnerId = Guid.NewGuid().ToString("N");
            try
            {
                await registry.UpsertAsync(record, ct);
                await ownerLeases.CreateAsync(new SidebandOwnerLease(runtime.App, callId, sidebandOwnerId,
                    _clock.GetUtcNow().AddSeconds(20)), ct);
            }
            catch
            {
                await control.DisposeAsync();
                await MarkClosedAsync(record);
                throw;
            }
            var sideband = new ControlSideband(control, record, sidebandOwnerId, tools, conversations, registry, ownerLeases, toolCheckpoints,
                loggers.CreateLogger("ControlSideband"), pattern == Patterns.P4 ? attach : null, _clock);
            if (!sessions.TryAdd(sideband))
            {
                await control.DisposeAsync();
                await MarkClosedAsync(record);
                throw new InvalidOperationException("This replica is at its session capacity.");
            }
            if (!_sidebands.TryAdd(callId, sideband))
            {
                sessions.Remove(sideband);
                await control.DisposeAsync();
                await MarkClosedAsync(record);
                throw new InvalidOperationException("This replica already owns the call.");
            }
            _ = RunSidebandAsync(callId, sideband, history);
        }
        else await registry.UpsertAsync(record, ct);

        _log.LogInformation("Call created: pattern={Pattern} call={Call} conversation={Conversation} resumed={Resumed} revision={Revision}",
            pattern, callId, conversationId, resumed, runtime.Revision);
        return new OfferResult(answer.AnswerSdp, callId, conversationId, pattern, runtime.Revision, runtime.Replica, expiresAt);
    }

    async Task MarkClosedAsync(SessionRecord record)
    {
        try { await registry.UpsertAsync(record with { State = SessionStates.Closed, LeaseUntil = _clock.GetUtcNow() }, CancellationToken.None); }
        catch (Exception e) { _log.LogError(e, "Could not close failed call record: call={Call}", record.SessionId); }
    }

    async Task RunSidebandAsync(string callId, ControlSideband sideband, IReadOnlyList<ConversationItem> history)
    {
        try { await sideband.RunAsync(history, CancellationToken.None); }
        catch (Exception e) { _log.LogWarning(e, "Sideband failed: call={Call}", callId); }
        finally
        {
            _sidebands.TryRemove(callId, out _);
            sessions.Remove(sideband);
            _log.LogInformation("Sideband closed: call={Call} reason={Reason}", callId, sideband.EndReason);
        }
    }

    public async Task<HeartbeatResult> HeartbeatAsync(string callId, string ownerId, IReadOnlyList<ClientItem>? items, CancellationToken ct)
    {
        var record = await registry.GetAsync(runtime.App, callId, ct) ?? throw new CallNotFoundException(callId);
        await conversations.EnsureAsync(record.ConversationId, ownerId, ct);
        if (items is { Count: > 200 }) throw new ArgumentException("A heartbeat cannot contain more than 200 items.", nameof(items));
        if (items is not null)
            foreach (var item in items.Where(i => !string.IsNullOrWhiteSpace(i.Text)))
            {
                var role = item.Role == "assistant" ? "assistant" : "user";
                if (item.EventId is null)
                    await conversations.AppendAsync(record.ConversationId, role, item.Text, ct);
                else
                    await conversations.AppendOnceAsync(record.ConversationId, item.EventId, role, item.Text, ct);
            }

        if (record.State == SessionStates.Closed)
            return new HeartbeatResult(SessionStates.Closed, false, null, null, record.Revision, record.Replica, 0);

        var now = _clock.GetUtcNow();
        var reason = await MigrationReasonAsync(record, now, ct);
        var state = reason is null ? record.State : SessionStates.Migrating;
        await registry.UpsertAsync(record with { State = state, LeaseUntil = now.AddSeconds(cfg.LeaseSeconds) }, ct);

        string? resume = null;
        if (reason is not null)
            resume = tokens.Issue(TokenKinds.Resume, ownerId, record.ConversationId, TimeSpan.FromSeconds(cfg.MigrateDeadlineSeconds + 30));
        return new HeartbeatResult(state, reason is not null, reason, resume, record.Revision, record.Replica, cfg.MigrateDeadlineSeconds);
    }

    async Task<string?> MigrationReasonAsync(SessionRecord record, DateTimeOffset now, CancellationToken ct)
    {
        if (record.State == SessionStates.Migrating) return "migrating";
        if (record.ExpiresAt is { } exp && now >= exp.AddSeconds(-cfg.RolloverLeadSeconds)) return "expiry";
        if (record.Pattern is Patterns.P3b or Patterns.P4)
        {
            var ownerLease = await ownerLeases.GetAsync(record.App, record.SessionId, ct);
            if (ownerLease is null || ownerLease.LeaseUntil <= now) return "sideband-owner-lost";
        }
        // P3a は BE が通話を保持しないため、BE のリリースの影響を受けない。
        if (record.Pattern == Patterns.P3a) return null;
        var rev = await revisions.GetAsync(record.App, record.Revision, ct);
        return rev is { IsDraining: true, Mode: DrainModes.Migrate } ? "drain" : null;
    }

    public async Task HangupAsync(string callId, string ownerId, CancellationToken ct)
    {
        var record = await registry.GetAsync(runtime.App, callId, ct);
        if (record is null) return;
        await conversations.EnsureAsync(record.ConversationId, ownerId, ct);
        await registry.UpsertAsync(record with { State = SessionStates.Closed, LeaseUntil = _clock.GetUtcNow() }, ct);
        if (_sidebands.TryGetValue(callId, out var local)) await local.CloseAsync("hangup");
    }

    /// <summary>通話を保持しているレプリカが、台帳の状態（Hangup、リース切れ）に応じて制御用 WebSocket を閉じる。</summary>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken); } catch (OperationCanceledException) { return; }
            foreach (var (callId, sideband) in _sidebands)
            {
                try
                {
                    var record = await registry.GetAsync(runtime.App, callId, stoppingToken);
                    var now = _clock.GetUtcNow();
                    if (record is null || record.State == SessionStates.Closed)
                        await sideband.CloseAsync("closed-in-registry");
                    else if (record.LeaseUntil.AddSeconds(5) < now)
                        await sideband.CloseAsync("client-lease-expired");
                    else if (record.ExpiresAt is { } exp && now >= exp)
                        await sideband.CloseAsync("expired");
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    _log.LogWarning(e, "Sideband watch failed: call={Call}", callId);
                }
            }
        }
    }
}

/// <summary>
/// Voice Live の制御用 WebSocket を保持し、関数呼び出しを処理する。
/// 音声は WebRTC 経路を通るため、この接続は音声を持たない。
/// </summary>
public sealed class ControlSideband(
    ControlCall call, SessionRecord record, string ownerId, IToolInvoker tools, IConversationStore conversations, ISessionRegistry registry,
    ISidebandOwnerLeaseStore ownerLeases, IToolOperationCheckpointStore toolCheckpoints, ILogger log,
    IControlAttachStrategy? handoff = null, TimeProvider? clock = null) : IManagedSession
{
    readonly TimeProvider _clock = clock ?? TimeProvider.System;
    readonly ConcurrentBag<Task> _toolTasks = [];
    readonly ConcurrentDictionary<string, int> _eventCounts = new();
    readonly ToolResponseCoordinator _toolResponses = new(call.Connection.SendAsync);
    readonly SemaphoreSlim _clientEventGate = new(1, 1);
    readonly HashSet<string> _clientEvents = [];
    volatile string _state = SessionStates.Active;
    int _toolCalls;
    int _toolFailures;
    int _controlErrors;
    public string? EndReason { get; private set; }
    public int ToolCalls => Volatile.Read(ref _toolCalls);
    public int ToolFailures => Volatile.Read(ref _toolFailures);
    public int ControlErrors => Volatile.Read(ref _controlErrors);
    public IReadOnlyDictionary<string, int> EventCounts => _eventCounts;
    public string? VoiceLiveSessionId => call.Answer.SessionId;
    public bool IsOpen => call.Connection.State == System.Net.WebSockets.WebSocketState.Open;

    public SessionInfo Info() => new(record.SessionId, record.ConversationId, record.Pattern, _state, record.StartedAt, record.ExpiresAt);

    public void RequestMigration(string reason)
    {
        if (handoff is null)
        {
            _state = SessionStates.Migrating;
            _ = MarkMigratingAsync(reason);
        }
        else _ = HandOffOrMigrateAsync(reason);
    }

    // P4: まず制御用 WebSocket の引き継ぎを試す。引き継げなければ P3b と同じ通話移行（make-before-break）に切り替える。
    async Task HandOffOrMigrateAsync(string reason)
    {
        var handedOff = false;
        try
        {
            if (VoiceLiveSessionId is { } sessionId)
                handedOff = await handoff!.TryHandOffAsync(record.SessionId, sessionId, CancellationToken.None);
        }
        catch (Exception e) when (e is not OperationCanceledException) { log.LogWarning(e, "P4 hand-off failed"); }

        if (handedOff) { log.LogInformation("P4 hand-off succeeded: call={Call}", record.SessionId); return; }
        log.LogInformation("P4 hand-off unavailable, falling back to call migration: call={Call}", record.SessionId);
        _state = SessionStates.Migrating;
        await MarkMigratingAsync(reason);
    }

    async Task MarkMigratingAsync(string reason)
    {
        try
        {
            var current = await registry.GetAsync(record.App, record.SessionId, CancellationToken.None);
            if (current is { State: SessionStates.Active })
                await registry.UpsertAsync(current with { State = SessionStates.Migrating }, CancellationToken.None);
            log.LogInformation("Marked call as migrating: call={Call} reason={Reason}", record.SessionId, reason);
        }
        catch (Exception e) { log.LogWarning(e, "Could not mark call as migrating"); }
    }

    public async Task SendRawAsync(string json, CancellationToken ct) => await call.Connection.SendRawAsync(json, ct);

    public async Task ApplyControlEventsAsync(IReadOnlyList<ClientControlEvent> events, CancellationToken ct)
    {
        await _clientEventGate.WaitAsync(ct);
        try
        {
            foreach (var e in events)
            {
                if (_clientEvents.Contains(e.EventId)) continue;
                _eventCounts.AddOrUpdate("client." + e.Type, 1, (_, count) => count + 1);
                switch (e.Type)
                {
                    case "response.created":
                        await _toolResponses.ResponseCreatedAsync(ct);
                        break;
                    case "response.done":
                        await _toolResponses.ResponseDoneAsync(ct, e.CompletedCallIds);
                        break;
                    case "tool.output.created":
                        await toolCheckpoints.AcknowledgeOutputAsync(record.ConversationId, e.CallId!, ct);
                        break;
                }
                _clientEvents.Add(e.EventId);
            }
        }
        finally { _clientEventGate.Release(); }
    }

    public async Task RunAsync(IReadOnlyList<ConversationItem> history, CancellationToken ct)
    {
        using var ownerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var monitor = MonitorOwnerLeaseAsync(ownerCts.Token);
        var toolResponses = _toolResponses;
        try
        {
            foreach (var item in history)
                await call.Connection.SendAsync(SessionSettings.HistoryItem(item.Role, item.Text), ct);

            while (!ownerCts.IsCancellationRequested)
            {
                var msg = await call.Connection.ReceiveAsync(ownerCts.Token);
                if (msg is null) { EndReason ??= "control-closed"; return; }
                using var doc = JsonDocument.Parse(msg);
                var e = doc.RootElement;
                _eventCounts.AddOrUpdate(VoiceLiveJson.Type(e) ?? "unknown", 1, (_, count) => count + 1);
                switch (VoiceLiveJson.Type(e))
                {
                    case "response.created":
                        await toolResponses.ResponseCreatedAsync(ownerCts.Token);
                        break;
                    case "response.function_call_arguments.done" or "response.output_item.done" when VoiceLiveToolCall.Parse(e) is { } tool:
                        if (await toolResponses.RegisterAsync(tool.CallId, ownerCts.Token))
                            _toolTasks.Add(RunToolAsync(toolResponses, tool.CallId, tool.Name, tool.Arguments, ownerCts.Token));
                        break;
                    case "conversation.item.created":
                        if (e.TryGetProperty("item", out var item) &&
                            VoiceLiveJson.Str(item, "type") == "function_call_output" &&
                            VoiceLiveJson.Str(item, "call_id") is { Length: > 0 } acknowledgedCallId)
                            await toolCheckpoints.AcknowledgeOutputAsync(record.ConversationId, acknowledgedCallId, ownerCts.Token);
                        break;
                    case "response.done":
                        await toolResponses.ResponseDoneAsync(ownerCts.Token);
                        break;
                    case "error" or "rtc.call.error":
                        Interlocked.Increment(ref _controlErrors);
                        log.LogWarning("Control channel error: {Message}", msg.Length > 300 ? msg[..300] : msg);
                        break;
                }
            }
        }
        catch (OperationCanceledException) when (ownerCts.IsCancellationRequested) { }
        catch (System.Net.WebSockets.WebSocketException) { EndReason ??= "control-aborted"; }
        finally
        {
            await ownerCts.CancelAsync();
            await Task.WhenAll(_toolTasks.Select(SwallowAsync));
            await monitor;
            _state = SessionStates.Closed;
            await call.DisposeAsync();
        }
    }

    async Task MonitorOwnerLeaseAsync(CancellationToken ct)
    {
        try
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
                var now = _clock.GetUtcNow();
                if (!await ownerLeases.RenewAsync(record.App, record.SessionId, ownerId, now, now.AddSeconds(20), ct))
                {
                    EndReason ??= "owner-lease-lost";
                    await call.Connection.CloseAsync(EndReason);
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception e)
        {
            log.LogError(e, "Sideband owner lease renewal failed: call={Call}", record.SessionId);
            EndReason ??= "owner-lease-unavailable";
            try { await call.Connection.CloseAsync(EndReason); }
            catch (Exception closeError) { log.LogWarning(closeError, "Could not close sideband after lease failure"); }
        }
    }

    async Task RunToolAsync(ToolResponseCoordinator responses, string callId, string name, string args, CancellationToken ct)
    {
        try
        {
            Interlocked.Increment(ref _toolCalls);
            var result = await CheckpointedToolExecutor.ExecuteAsync(
                record.ConversationId, callId, name, args, tools, toolCheckpoints, conversations, ct);
            if (!result.OutcomeKnown)
            {
                await ToolCheckpointRecovery.RecordOneAsync(record.ConversationId, callId, conversations, ct);
                Interlocked.Increment(ref _toolFailures);
            }
            await responses.CompleteAsync(callId, result.Output, ct);
            log.LogInformation("Tool checkpoint resolved: tool={Tool} call={Call} operation={Operation} known={Known}",
                name, record.SessionId, callId, result.OutcomeKnown);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Interlocked.Increment(ref _toolFailures);
            log.LogWarning(e, "Tool call failed: {Tool}", name);
            try { await responses.CompleteAsync(callId, JsonSerializer.Serialize(new { error = "tool_outcome_unknown" }), ct); }
            catch (Exception sendError) when (sendError is not OperationCanceledException) { log.LogError(sendError, "Could not resolve tool call: call={Call}", callId); }
        }
    }

    static async Task SwallowAsync(Task task)
    {
        try { await task; }
        catch (Exception) { }
    }

    public async Task CloseAsync(string reason)
    {
        EndReason ??= reason;
        await call.Connection.CloseAsync(reason);
    }
}
