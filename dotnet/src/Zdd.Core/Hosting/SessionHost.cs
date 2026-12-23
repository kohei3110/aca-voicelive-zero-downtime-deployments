using System.Diagnostics;
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json;
using Azure.Core;
using Microsoft.Extensions.Logging;
using Zdd.Core.Security;
using Zdd.Core.Storage;
using Zdd.Core.Tools;
using Zdd.Core.VoiceLive;

namespace Zdd.Core.Hosting;

public sealed class SessionHostDeps(
    ZddConfig cfg, RuntimeInfo runtime, TokenCredential credential, IConversationStore conversations,
    ISessionRegistry registry, IToolOperationCheckpointStore toolCheckpoints, IToolInvoker tools, TokenService tokens, IReplicaLifecycle lifecycle,
    ILoggerFactory loggers, TimeProvider? clock = null)
{
    public ZddConfig Config { get; } = cfg;
    public RuntimeInfo Runtime { get; } = runtime;
    public TokenCredential Credential { get; } = credential;
    public IConversationStore Conversations { get; } = conversations;
    public ISessionRegistry Registry { get; } = registry;
    public IToolOperationCheckpointStore ToolCheckpoints { get; } = toolCheckpoints;
    public IToolInvoker Tools { get; } = tools;
    public TokenService Tokens { get; } = tokens;
    public IReplicaLifecycle Lifecycle { get; } = lifecycle;
    public ILoggerFactory Loggers { get; } = loggers;
    public TimeProvider Clock { get; } = clock ?? TimeProvider.System;
}

/// <summary>
/// クライアント 1 接続と Voice Live 1 セッションを仲介する。P1（BE が持つ）と P2（BFF が持つ）で共通に使う。
/// 移行（ロールオーバー）は make-before-break: 旧ホストは発話の切れ目で session.migrating を送り、
/// クライアントが新ホストに接続して switch.complete を返したら旧ホストが閉じる。
/// </summary>
public sealed class SessionHost(SessionHostDeps deps, string app, string pattern, string conversationId, string ownerId, int generation) : IManagedSession
{
    readonly ZddConfig _cfg = deps.Config;
    readonly ILogger _log = deps.Loggers.CreateLogger("SessionHost");
    readonly TaskCompletionSource _switchComplete = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly Stopwatch _clock = Stopwatch.StartNew();
    readonly ConcurrentBag<Task> _toolTasks = [];
    readonly HashSet<string> _submittedTextEvents = [];

    string _sessionId = "pending-" + Guid.NewGuid().ToString("N")[..8];
    DateTimeOffset _startedAt = deps.Clock.GetUtcNow();
    DateTimeOffset? _expiresAt;
    string _state = SessionStates.Active;
    long _lastSeq;
    long _restoredSeq;
    bool resumed => generation > 1;

    volatile bool _userSpeaking;
    volatile bool _responding;
    int _toolPending;
    volatile ToolResponseCoordinator? _toolResponses;
    long _playbackEndsMs;
    volatile string? _forcedReason;

    public string ConversationId => conversationId;

    public void RequestMigration(string reason) => _forcedReason ??= reason;

    public SessionInfo Info() => new(_sessionId, conversationId, pattern, _state, _startedAt, _expiresAt);

    public async Task RunAsync(IClientChannel client, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = cts.Token;
        VoiceLiveConnection? vl = null;
        var closeStatus = WebSocketCloseStatus.NormalClosure;
        var closeReason = "done";
        try
        {
            await deps.Conversations.EnsureAsync(conversationId, ownerId, token);
            await ToolCheckpointRecovery.RecordUncertainAsync(conversationId, deps.Conversations, deps.ToolCheckpoints, token);
            var history = await deps.Conversations.GetItemsAsync(conversationId, 40, token);
            if (history.Count > 0) _lastSeq = _restoredSeq = history[^1].Seq;

            var setup = Stopwatch.StartNew();
            vl = await VoiceLiveConnection.ConnectAsync(_cfg, deps.Credential, "voice-live/realtime", token);
            var connectMs = setup.ElapsedMilliseconds;
            await HandshakeAsync(vl, history, token);
            _log.LogInformation("Voice Live ready: connect={ConnectMs}ms handshake={HandshakeMs}ms history={History}",
                connectMs, setup.ElapsedMilliseconds - connectMs, history.Count);
            await PublishAsync(SessionStates.Active, token);
            await client.SendAsync(Json(new
            {
                type = "session.ready",
                sessionId = _sessionId,
                conversationId,
                pattern,
                revision = deps.Runtime.Revision,
                replica = deps.Runtime.Replica,
                version = deps.Runtime.Version,
                resumed,
                generation,
                restoredItems = history.Count,
                expiresAt = _expiresAt,
            }), token);
            _log.LogInformation("Session started: pattern={Pattern} conversation={Conversation} session={Session} resumed={Resumed} revision={Revision}",
                pattern, conversationId, _sessionId, resumed, deps.Runtime.Revision);
            if (history.LastOrDefault()?.Role == "user")
                await vl.SendAsync(SessionSettings.ResponseCreate(), token);

            var tasks = new[]
            {
                ClientPumpAsync(client, vl, token),
                VoiceLivePumpAsync(client, vl, token),
                MaintenanceAsync(client, token),
            };
            try
            {
                var finished = await Task.WhenAny(tasks);
                (closeStatus, closeReason) = await finished;
            }
            finally
            {
                await cts.CancelAsync();
                await Task.WhenAll(tasks.Select(SwallowAsync));
            }
        }
        catch (ConversationAccessDeniedException)
        {
            (closeStatus, closeReason) = (WebSocketCloseStatus.PolicyViolation, "conversation-forbidden");
        }
        catch (ConversationPersistenceException e)
        {
            _log.LogError(e, "Could not persist conversation: conversation={Conversation}", conversationId);
            (closeStatus, closeReason) = (WebSocketCloseStatus.InternalServerError, "persistence-uncertain");
            await TrySendAsync(client, new
            {
                type = "error", code = "persistence_uncertain",
                message = "発話を保存できたか確認できません。履歴を確認してから再入力してください。", reconnect = true,
            });
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _log.LogError(e, "Session failed: conversation={Conversation}", conversationId);
            (closeStatus, closeReason) = (WebSocketCloseStatus.InternalServerError, "internal-error");
            await TrySendAsync(client, new { type = "error", code = "internal", message = e.Message, reconnect = true });
        }
        catch (OperationCanceledException e)
        {
            // 呼び出し元のキャンセル（サーバー停止・クライアント切断）と、内部のタイムアウトを区別する。
            var stopping = ct.IsCancellationRequested;
            if (!stopping) _log.LogError(e, "Session setup timed out: conversation={Conversation}", conversationId);
            (closeStatus, closeReason) = (WebSocketCloseStatus.EndpointUnavailable, stopping ? "server-stopping" : "setup-timeout");
            if (!stopping) await TrySendAsync(client, new { type = "error", code = "setup_timeout", message = "Voice Live setup timed out.", reconnect = true });
        }
        finally
        {
            _state = SessionStates.Closed;
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await PublishAsync(SessionStates.Closed, cleanup.Token);
            if (vl is not null) await vl.DisposeAsync();
            await client.CloseAsync(closeStatus, closeReason);
            _log.LogInformation("Session closed: conversation={Conversation} session={Session} reason={Reason}", conversationId, _sessionId, closeReason);
        }
    }

    async Task HandshakeAsync(VoiceLiveConnection vl, IReadOnlyList<ConversationItem> history, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var first = await vl.ReceiveAsync(timeout.Token) ?? throw new InvalidOperationException("Voice Live closed before session.created.");
        using (var doc = JsonDocument.Parse(first))
        {
            if (VoiceLiveJson.Type(doc.RootElement) != "session.created")
                throw new InvalidOperationException($"Expected session.created but received {VoiceLiveJson.Type(doc.RootElement)}.");
            _sessionId = VoiceLiveJson.SessionId(doc.RootElement) ?? _sessionId;
            var serviceExpiry = VoiceLiveJson.ExpiresAt(doc.RootElement);
            var limit = _startedAt.AddSeconds(_cfg.SessionMaxSeconds);
            _expiresAt = serviceExpiry is { } s && s < limit ? s : limit;
        }
        await vl.SendAsync(SessionSettings.ForWebSocket(_cfg), ct);
        foreach (var item in history) await vl.SendAsync(SessionSettings.HistoryItem(item.Role, item.Text), ct);
    }

    async Task<(WebSocketCloseStatus, string)> ClientPumpAsync(IClientChannel client, VoiceLiveConnection vl, CancellationToken ct)
    {
        try { return await ClientLoopAsync(client, vl, ct); }
        catch (WebSocketException) { return (WebSocketCloseStatus.NormalClosure, "client-aborted"); }
    }

    async Task<(WebSocketCloseStatus, string)> ClientLoopAsync(IClientChannel client, VoiceLiveConnection vl, CancellationToken ct)
    {
        while (true)
        {
            var msg = await client.ReceiveAsync(ct);
            if (msg is null) return (WebSocketCloseStatus.NormalClosure, "client-closed");
            using var doc = JsonDocument.Parse(msg);
            var e = doc.RootElement;
            switch (VoiceLiveJson.Type(e))
            {
                case "audio":
                    if (VoiceLiveJson.Str(e, "data") is { } audio)
                        await vl.SendAsync(new { type = "input_audio_buffer.append", audio }, ct);
                    break;
                case "text":
                    if (VoiceLiveJson.Str(e, "text") is { Length: > 0 } text)
                    {
                        var eventId = VoiceLiveJson.Str(e, "eventId");
                        if (eventId is not null)
                        {
                            _lastSeq = await deps.Conversations.AppendOnceAsync(conversationId, eventId, "user", text, ct);
                            await client.SendAsync(Json(new { type = "input.saved", eventId, seq = _lastSeq }), ct);
                            if (!_submittedTextEvents.Add(eventId) || _lastSeq <= _restoredSeq) break;
                        }
                        else await PersistAsync("user", text, ct);
                        await vl.SendAsync(SessionSettings.HistoryItem("user", text), ct);
                        await vl.SendAsync(SessionSettings.ResponseCreate(), ct);
                    }
                    break;
                case "ping":
                    await client.SendAsync(Json(new { type = "pong", t = VoiceLiveJson.Str(e, "t") }), ct);
                    break;
                case "migrate":
                    // BFF が drain に入ったとき、トンネル越しに BE のセッションへ移行を促す。
                    RequestMigration(VoiceLiveJson.Str(e, "reason") ?? "upstream-drain");
                    break;
                case "switch.complete":
                    _switchComplete.TrySetResult();
                    return (WebSocketCloseStatus.NormalClosure, "migrated");
            }
        }

    }

    async Task<(WebSocketCloseStatus, string)> VoiceLivePumpAsync(IClientChannel client, VoiceLiveConnection vl, CancellationToken ct)
    {
        try { return await VoiceLiveLoopAsync(client, vl, ct); }
        catch (WebSocketException e)
        {
            _log.LogWarning(e, "Voice Live connection aborted: conversation={Conversation}", conversationId);
            await TrySendAsync(client, new { type = "error", code = "upstream_closed", message = "Voice Live connection aborted.", reconnect = true });
            return (WebSocketCloseStatus.EndpointUnavailable, "upstream-aborted");
        }
    }

    async Task<(WebSocketCloseStatus, string)> VoiceLiveLoopAsync(IClientChannel client, VoiceLiveConnection vl, CancellationToken ct)
    {
        var toolResponses = new ToolResponseCoordinator(vl.SendAsync);
        _toolResponses = toolResponses;
        try
        {
            while (true)
            {
                var msg = await vl.ReceiveAsync(ct);
                if (msg is null)
                {
                    await TrySendAsync(client, new { type = "error", code = "upstream_closed", message = "Voice Live closed the session.", reconnect = true });
                    return (WebSocketCloseStatus.EndpointUnavailable, "upstream-closed");
                }
                using var doc = JsonDocument.Parse(msg);
                var e = doc.RootElement;
                switch (VoiceLiveJson.Type(e))
                {
                case "input_audio_buffer.speech_started":
                    _userSpeaking = true;
                    Interlocked.Exchange(ref _playbackEndsMs, 0);
                    await client.SendAsync(Json(new { type = "speech.started" }), ct);
                    break;
                case "input_audio_buffer.speech_stopped":
                    _userSpeaking = false;
                    await client.SendAsync(Json(new { type = "speech.stopped" }), ct);
                    break;
                case "conversation.item.input_audio_transcription.completed":
                    if (VoiceLiveJson.Str(e, "transcript")?.Trim() is { Length: > 0 } heard)
                    {
                        await PersistAsync("user", heard, ct);
                        await client.SendAsync(Json(new { type = "transcript.user", text = heard }), ct);
                    }
                    break;
                case "response.created":
                    _responding = true;
                    await toolResponses.ResponseCreatedAsync(ct);
                    break;
                case "response.audio.delta":
                    if (VoiceLiveJson.Str(e, "delta") is { } delta)
                    {
                        ExtendPlayback(delta);
                        await client.SendAsync(Json(new { type = "audio", data = delta }), ct);
                    }
                    break;
                case "response.audio_transcript.delta":
                    await client.SendAsync(Json(new { type = "transcript.assistant.delta", text = VoiceLiveJson.Str(e, "delta") }), ct);
                    break;
                case "response.audio_transcript.done":
                    if (VoiceLiveJson.Str(e, "transcript")?.Trim() is { Length: > 0 } said)
                    {
                        await PersistAsync("assistant", said, ct);
                        await client.SendAsync(Json(new { type = "transcript.assistant", text = said }), ct);
                    }
                    break;
                case "response.function_call_arguments.done" or "response.output_item.done" when VoiceLiveToolCall.Parse(e) is { } tool:
                    if (!await toolResponses.RegisterAsync(tool.CallId, ct)) break;
                    Interlocked.Increment(ref _toolPending);
                    _toolTasks.Add(RunToolAsync(client, toolResponses, tool.CallId, tool.Name, tool.Arguments, ct));
                    break;
                case "conversation.item.created":
                    if (e.TryGetProperty("item", out var item) &&
                        VoiceLiveJson.Str(item, "type") == "function_call_output" &&
                        VoiceLiveJson.Str(item, "call_id") is { Length: > 0 } acknowledgedCallId)
                        await deps.ToolCheckpoints.AcknowledgeOutputAsync(conversationId, acknowledgedCallId, ct);
                    break;
                case "response.done":
                    _responding = false;
                    await toolResponses.ResponseDoneAsync(ct);
                    await client.SendAsync(Json(new { type = "response.done" }), ct);
                    break;
                case "error":
                    var err = e.TryGetProperty("error", out var ee) ? ee : e;
                    await client.SendAsync(Json(new { type = "error", code = VoiceLiveJson.Str(err, "code"), message = VoiceLiveJson.Str(err, "message") }), ct);
                    break;
                }
            }
        }
        finally
        {
            await Task.WhenAll(_toolTasks.Select(SwallowToolAsync));
        }
    }

    async Task RunToolAsync(IClientChannel client, ToolResponseCoordinator responses, string callId, string name, string args, CancellationToken ct)
    {
        try
        {
            await TrySendAsync(client, new { type = "tool.call", name, arguments = args });
            var result = await CheckpointedToolExecutor.ExecuteAsync(
                conversationId, callId, name, args, deps.Tools, deps.ToolCheckpoints, deps.Conversations, ct);
            if (!result.OutcomeKnown)
            {
                await ToolCheckpointRecovery.RecordOneAsync(conversationId, callId, deps.Conversations, ct);
                await TrySendAsync(client, new { type = "error", code = "tool_outcome_unknown", message = "前回のツール操作は完了したか確認できません。結果を確認してから再実行してください。" });
            }
            else await TrySendAsync(client, new { type = "tool.result", name, output = result.Output });
            await responses.CompleteAsync(callId, result.Output, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _log.LogWarning(e, "Tool call failed: {Tool}", name);
            await TrySendAsync(client, new { type = "error", code = "tool_outcome_unknown", message = "ツールの結果を確認できません。操作を再実行する前に結果を確認してください。" });
            try
            {
                await responses.CompleteAsync(callId, JsonSerializer.Serialize(new { error = "tool_outcome_unknown" }), ct);
            }
            catch (Exception sendError) when (sendError is not OperationCanceledException)
            {
                _log.LogError(sendError, "Could not resolve failed tool call: call={Call}", callId);
            }
        }
        finally { Interlocked.Decrement(ref _toolPending); }
    }

    /// <summary>最後に送った音声が再生し終わる時刻の見積り（PCM16 24 kHz mono = 48,000 B/s）。</summary>
    void ExtendPlayback(string base64Delta)
    {
        var ms = (long)(base64Delta.Length * 3L / 4 * 1000 / 48000);
        var now = _clock.ElapsedMilliseconds;
        long prev, next;
        do
        {
            prev = Interlocked.Read(ref _playbackEndsMs);
            next = Math.Max(prev, now) + ms;
        } while (Interlocked.CompareExchange(ref _playbackEndsMs, next, prev) != prev);
    }

    bool IsIdle() =>
        !_userSpeaking && !_responding && Volatile.Read(ref _toolPending) == 0 && _toolResponses?.HasPending != true
        && _clock.ElapsedMilliseconds >= Interlocked.Read(ref _playbackEndsMs) + 300;

    async Task<(WebSocketCloseStatus, string)> MaintenanceAsync(IClientChannel client, CancellationToken ct)
    {
        var lastHeartbeat = _clock.Elapsed;
        string? reason = null;
        while (reason is null)
        {
            await Task.Delay(500, ct);
            if (_clock.Elapsed - lastHeartbeat >= TimeSpan.FromSeconds(_cfg.HeartbeatSeconds))
            {
                lastHeartbeat = _clock.Elapsed;
                // 台帳の行が外から migrating にされていたら（POST /admin/registry/migrate）、どのレプリカのセッションでも移行する。
                if (await IsMarkedForMigrationAsync(ct)) RequestMigration("admin");
                else await PublishAsync(_state, ct);
            }
            reason = _forcedReason ?? deps.Lifecycle.MigrationReason;
            if (reason is null && _expiresAt is { } exp && deps.Clock.GetUtcNow() >= exp.AddSeconds(-_cfg.RolloverLeadSeconds))
                reason = "expiry";
        }

        // 発話の切れ目まで待つ。待ちきれなければそのまま移行する（履歴は Table にあるので会話は失われない）。
        var idleDeadline = _clock.Elapsed + TimeSpan.FromSeconds(_cfg.MigrateIdleWaitSeconds);
        while (!IsIdle() && _clock.Elapsed < idleDeadline) await Task.Delay(100, ct);

        _state = SessionStates.Migrating;
        await PublishAsync(SessionStates.Migrating, ct);
        var resume = deps.Tokens.Issue(TokenKinds.Resume, ownerId, conversationId, TimeSpan.FromSeconds(_cfg.MigrateDeadlineSeconds + 30), generation);
        await client.SendAsync(Json(new { type = "session.migrating", reason, resumeToken = resume, deadlineMs = _cfg.MigrateDeadlineSeconds * 1000 }), ct);
        _log.LogInformation("Migration requested: conversation={Conversation} reason={Reason} idle={Idle}", conversationId, reason, IsIdle());

        var done = await Task.WhenAny(_switchComplete.Task, Task.Delay(TimeSpan.FromSeconds(_cfg.MigrateDeadlineSeconds), ct));
        return done == _switchComplete.Task
            ? (WebSocketCloseStatus.NormalClosure, "migrated")
            : (WebSocketCloseStatus.EndpointUnavailable, "migration-deadline");
    }

    async Task PersistAsync(string role, string text, CancellationToken ct)
    {
        try { _lastSeq = await deps.Conversations.AppendAsync(conversationId, role, text, ct); }
        catch (Exception e) when (e is not OperationCanceledException) { throw new ConversationPersistenceException(e); }
    }

    async Task<bool> IsMarkedForMigrationAsync(CancellationToken ct)
    {
        try { return (await deps.Registry.GetAsync(app, _sessionId, ct))?.State == SessionStates.Migrating && _state == SessionStates.Active; }
        catch (Exception e) when (e is not OperationCanceledException) { return false; }
    }

    async Task PublishAsync(string state, CancellationToken ct)
    {
        try
        {
            var now = deps.Clock.GetUtcNow();
            await deps.Registry.UpsertAsync(new SessionRecord(app, _sessionId, conversationId, pattern, deps.Runtime.Revision,
                deps.Runtime.Replica, generation, state, _startedAt, _expiresAt, now.AddSeconds(_cfg.LeaseSeconds)), ct);
        }
        catch (Exception e) when (e is not OperationCanceledException) { _log.LogWarning(e, "Could not update session registry"); }
    }

    async Task TrySendAsync(IClientChannel client, object payload)
    {
        try { using var c = new CancellationTokenSource(TimeSpan.FromSeconds(3)); await client.SendAsync(Json(payload), c.Token); }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException or ObjectDisposedException) { }
    }

    static async Task SwallowAsync(Task<(WebSocketCloseStatus, string)> t)
    {
        try { await t; } catch (Exception) { }
    }

    static async Task SwallowToolAsync(Task task)
    {
        try { await task; } catch (Exception) { }
    }

    static string Json(object o) => JsonSerializer.Serialize(o);
}

public sealed class ConversationPersistenceException(Exception inner)
    : Exception("Conversation persistence outcome is uncertain.", inner);
