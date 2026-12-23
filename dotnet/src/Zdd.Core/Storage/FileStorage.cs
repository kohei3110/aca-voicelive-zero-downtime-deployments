using System.Text.Json;

namespace Zdd.Core.Storage;

/// <summary>
/// ローカル実行用のファイルストア。BE と BFF の 2 プロセスが同じディレクトリを共有する。
/// Azure では Storage への公開アクセスが無効なので、Private Endpoint 越しの Table ストアを使う（ローカルからは届かない）。
/// </summary>
internal static class FileStoreHelper
{
    public static string Safe(string s) => new(s.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_').ToArray());

    public static async Task<T> WithLockAsync<T>(string path, Func<Task<T>> action)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (true)
        {
            FileStream? gate = null;
            try { gate = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (DateTime.UtcNow < deadline) { }
            if (gate is not null)
            {
                await using (gate) return await action();
            }
            await Task.Delay(15);
        }
    }

    public static async Task<T?> ReadAsync<T>(string path)
    {
        if (!File.Exists(path)) return default;
        await using var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return await JsonSerializer.DeserializeAsync<T>(s, JsonSerializerOptions.Web);
    }

    public static async Task WriteAsync<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + "." + Guid.NewGuid().ToString("N")[..6] + ".tmp";
        await File.WriteAllTextAsync(tmp, JsonSerializer.Serialize(value, JsonSerializerOptions.Web));
        File.Move(tmp, path, overwrite: true);
    }
}

public sealed class FileConversationStore(string root) : IConversationStore
{
    sealed class Doc
    {
        public string Owner { get; set; } = "";
        public List<ConversationItem> Items { get; set; } = [];
        public Dictionary<string, long> Events { get; set; } = [];
    }

    string PathFor(string id) => Path.Combine(root, "conversations", FileStoreHelper.Safe(id) + ".json");

    public Task EnsureAsync(string conversationId, string ownerId, CancellationToken ct) =>
        FileStoreHelper.WithLockAsync(PathFor(conversationId), async () =>
        {
            var doc = await FileStoreHelper.ReadAsync<Doc>(PathFor(conversationId));
            if (doc is null) { await FileStoreHelper.WriteAsync(PathFor(conversationId), new Doc { Owner = ownerId }); return true; }
            if (doc.Owner != ownerId) throw new ConversationAccessDeniedException(conversationId);
            return true;
        });

    public async Task<IReadOnlyList<ConversationItem>> GetItemsAsync(string conversationId, int maxItems, CancellationToken ct)
    {
        var doc = await FileStoreHelper.ReadAsync<Doc>(PathFor(conversationId));
        return doc?.Items.TakeLast(maxItems).ToList() ?? [];
    }

    public async Task<IReadOnlyList<ConversationItem>> GetPageAsync(string conversationId, long? beforeSeq, int maxItems, CancellationToken ct)
    {
        var doc = await FileStoreHelper.ReadAsync<Doc>(PathFor(conversationId));
        return doc?.Items.Where(i => beforeSeq is null || i.Seq < beforeSeq).TakeLast(maxItems).ToList() ?? [];
    }

    public async Task<bool> ExistsAsync(string conversationId, string ownerId, CancellationToken ct)
    {
        var doc = await FileStoreHelper.ReadAsync<Doc>(PathFor(conversationId));
        if (doc is null) return false;
        if (doc.Owner != ownerId) throw new ConversationAccessDeniedException(conversationId);
        return true;
    }

    public async Task<IReadOnlyList<ConversationSummary>> ListAsync(string ownerId, CancellationToken ct)
    {
        var directory = Path.Combine(root, "conversations");
        if (!Directory.Exists(directory)) return [];
        var result = new List<ConversationSummary>();
        foreach (var path in Directory.EnumerateFiles(directory, "*.json"))
        {
            ct.ThrowIfCancellationRequested();
            var doc = await FileStoreHelper.ReadAsync<Doc>(path);
            if (doc?.Owner == ownerId)
                result.Add(new(Path.GetFileNameWithoutExtension(path), doc.Items.LastOrDefault()?.Timestamp));
        }
        return result.OrderByDescending(c => c.UpdatedAt).ThenBy(c => c.ConversationId).ToList();
    }

    public Task<long> AppendAsync(string conversationId, string role, string text, CancellationToken ct) =>
        FileStoreHelper.WithLockAsync(PathFor(conversationId), async () =>
        {
            var doc = await FileStoreHelper.ReadAsync<Doc>(PathFor(conversationId)) ?? new Doc();
            var seq = doc.Items.Count == 0 ? 1 : doc.Items[^1].Seq + 1;
            doc.Items.Add(new ConversationItem(seq, role, text, DateTimeOffset.UtcNow));
            await FileStoreHelper.WriteAsync(PathFor(conversationId), doc);
            return seq;
        });

    public Task<long> AppendOnceAsync(string conversationId, string eventId, string role, string text, CancellationToken ct)
    {
        ConversationEventId.Validate(eventId);
        return FileStoreHelper.WithLockAsync(PathFor(conversationId), async () =>
        {
            var doc = await FileStoreHelper.ReadAsync<Doc>(PathFor(conversationId))
                ?? throw new InvalidOperationException($"Conversation '{conversationId}' is not initialized.");
            if (doc.Events.TryGetValue(eventId, out var prior))
            {
                var existing = doc.Items.Single(i => i.Seq == prior);
                ConversationEventId.Verify(existing.Role, existing.Text, role, text);
                return prior;
            }
            var seq = doc.Items.Count == 0 ? 1 : doc.Items[^1].Seq + 1;
            doc.Items.Add(new ConversationItem(seq, role, text, DateTimeOffset.UtcNow));
            doc.Events[eventId] = seq;
            await FileStoreHelper.WriteAsync(PathFor(conversationId), doc);
            return seq;
        });
    }
}

public sealed class FileSessionRegistry(string root) : ISessionRegistry
{
    string PathFor(string app, string id) => Path.Combine(root, "sessions", FileStoreHelper.Safe(app), FileStoreHelper.Safe(id) + ".json");

    public Task UpsertAsync(SessionRecord record, CancellationToken ct) =>
        FileStoreHelper.WriteAsync(PathFor(record.App, record.SessionId), record);

    public async Task<SessionRecord?> GetAsync(string app, string sessionId, CancellationToken ct) =>
        await FileStoreHelper.ReadAsync<SessionRecord>(PathFor(app, sessionId));

    public async Task<IReadOnlyList<SessionRecord>> ListAsync(string app, CancellationToken ct)
    {
        var dir = Path.GetDirectoryName(PathFor(app, "x"))!;
        if (!Directory.Exists(dir)) return [];
        var cutoff = DateTimeOffset.UtcNow.AddHours(-1);
        var list = new List<SessionRecord>();
        foreach (var file in Directory.EnumerateFiles(dir, "*.json"))
            if (await FileStoreHelper.ReadAsync<SessionRecord>(file) is { } r && r.LeaseUntil >= cutoff) list.Add(r);
        return list;
    }
}

public sealed class FileSidebandOwnerLeaseStore(string root) : ISidebandOwnerLeaseStore
{
    string PathFor(string app, string id) => Path.Combine(root, "sideband-leases", FileStoreHelper.Safe(app), FileStoreHelper.Safe(id) + ".json");

    public Task CreateAsync(SidebandOwnerLease lease, CancellationToken ct) =>
        FileStoreHelper.WithLockAsync(PathFor(lease.App, lease.SessionId), async () =>
        {
            if (await FileStoreHelper.ReadAsync<SidebandOwnerLease>(PathFor(lease.App, lease.SessionId)) is not null)
                throw new InvalidOperationException("Sideband owner lease already exists.");
            await FileStoreHelper.WriteAsync(PathFor(lease.App, lease.SessionId), lease);
            return true;
        });

    public Task<SidebandOwnerLease?> GetAsync(string app, string sessionId, CancellationToken ct) =>
        FileStoreHelper.ReadAsync<SidebandOwnerLease>(PathFor(app, sessionId));

    public Task<bool> RenewAsync(string app, string sessionId, string ownerId, DateTimeOffset now, DateTimeOffset leaseUntil, CancellationToken ct) =>
        FileStoreHelper.WithLockAsync(PathFor(app, sessionId), async () =>
        {
            var path = PathFor(app, sessionId);
            var current = await FileStoreHelper.ReadAsync<SidebandOwnerLease>(path);
            if (current is null || current.OwnerId != ownerId || current.LeaseUntil <= now) return false;
            await FileStoreHelper.WriteAsync(path, current with { LeaseUntil = leaseUntil });
            return true;
        });
}

public sealed class FileToolOperationCheckpointStore(string root) : IToolOperationCheckpointStore
{
    string PathFor(string conversationId, string callId) =>
        Path.Combine(root, "tool-operations", FileStoreHelper.Safe(conversationId), FileStoreHelper.Safe(callId) + ".json");

    public Task<(ToolOperationCheckpoint Checkpoint, bool Created)> BeginAsync(ToolOperationCheckpoint checkpoint, CancellationToken ct) =>
        FileStoreHelper.WithLockAsync(PathFor(checkpoint.ConversationId, checkpoint.CallId), async () =>
        {
            var path = PathFor(checkpoint.ConversationId, checkpoint.CallId);
            var current = await FileStoreHelper.ReadAsync<ToolOperationCheckpoint>(path);
            if (current is not null)
            {
                VerifySameInput(current, checkpoint);
                return (current, false);
            }
            await FileStoreHelper.WriteAsync(path, checkpoint);
            return (checkpoint, true);
        });

    public Task CompleteAsync(string conversationId, string callId, string output, CancellationToken ct) =>
        UpdateAsync(conversationId, callId, c => ToolCheckpointState.Complete(c, output));

    public Task MarkUnknownAsync(string conversationId, string callId, CancellationToken ct) =>
        UpdateAsync(conversationId, callId, ToolCheckpointState.Unknown);

    public Task AcknowledgeOutputAsync(string conversationId, string callId, CancellationToken ct) =>
        UpdateAsync(conversationId, callId, ToolCheckpointState.Acknowledge);

    Task UpdateAsync(string conversationId, string callId, Func<ToolOperationCheckpoint, ToolOperationCheckpoint> update) =>
        FileStoreHelper.WithLockAsync(PathFor(conversationId, callId), async () =>
        {
            var path = PathFor(conversationId, callId);
            var current = await FileStoreHelper.ReadAsync<ToolOperationCheckpoint>(path)
                ?? throw new InvalidOperationException("Tool operation checkpoint was not initialized.");
            await FileStoreHelper.WriteAsync(path, update(current));
            return true;
        });

    public Task<IReadOnlyList<ToolOperationCheckpoint>> GetUnresolvedAsync(string conversationId, CancellationToken ct) =>
        QueryAsync(conversationId, c => c.State is "running" or "unknown", ct);

    public Task<IReadOnlyList<ToolOperationCheckpoint>> GetPendingDeliveryAsync(string conversationId, CancellationToken ct) =>
        QueryAsync(conversationId, c => c.State == "completed" && !c.OutputAcknowledged, ct);

    async Task<IReadOnlyList<ToolOperationCheckpoint>> QueryAsync(string conversationId, Func<ToolOperationCheckpoint, bool> predicate, CancellationToken ct)
    {
        var directory = Path.GetDirectoryName(PathFor(conversationId, "x"))!;
        if (!Directory.Exists(directory)) return [];
        var result = new List<ToolOperationCheckpoint>();
        foreach (var path in Directory.EnumerateFiles(directory, "*.json"))
        {
            ct.ThrowIfCancellationRequested();
            if (await FileStoreHelper.ReadAsync<ToolOperationCheckpoint>(path) is { } checkpoint && predicate(checkpoint))
                result.Add(checkpoint);
        }
        return result.OrderBy(c => c.UpdatedAt).ToList();
    }

    internal static void VerifySameInput(ToolOperationCheckpoint current, ToolOperationCheckpoint requested)
    {
        if (current.ToolName != requested.ToolName || current.Arguments != requested.Arguments)
            throw new InvalidOperationException("Tool call ID was reused with different input.");
    }
}

public sealed class FileRevisionStateStore(string root) : IRevisionStateStore
{
    string PathFor(string app, string revision) => Path.Combine(root, "revisions", FileStoreHelper.Safe(app), FileStoreHelper.Safe(revision) + ".json");

    public async Task<RevisionState?> GetAsync(string app, string revision, CancellationToken ct) =>
        await FileStoreHelper.ReadAsync<RevisionState>(PathFor(app, revision));

    public Task SetAsync(RevisionState state, CancellationToken ct) =>
        FileStoreHelper.WriteAsync(PathFor(state.App, state.Revision), state);

    public async Task<IReadOnlyList<RevisionState>> ListAsync(string app, CancellationToken ct)
    {
        var dir = Path.GetDirectoryName(PathFor(app, "x"))!;
        if (!Directory.Exists(dir)) return [];
        var list = new List<RevisionState>();
        foreach (var file in Directory.EnumerateFiles(dir, "*.json"))
            if (await FileStoreHelper.ReadAsync<RevisionState>(file) is { } s) list.Add(s);
        return list;
    }
}
