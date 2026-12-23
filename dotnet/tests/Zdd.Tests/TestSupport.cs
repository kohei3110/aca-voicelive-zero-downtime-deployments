using Azure.Core;
using Zdd.Core;
using Zdd.Core.Hosting;
using Zdd.Core.Storage;

namespace Zdd.Tests;

public sealed class ManualClock(DateTimeOffset start) : TimeProvider
{
    DateTimeOffset _now = start;
    public override DateTimeOffset GetUtcNow() => _now;
    public void Advance(TimeSpan by) => _now += by;
}

public sealed class FakeSession(SessionManager owner, string id = "s") : IManagedSession
{
    public List<string> Reasons { get; } = [];
    public bool RemoveOnMigrate { get; init; }

    public SessionInfo Info() => new(id, "c", "p3b", SessionStates.Active, DateTimeOffset.UtcNow, null);

    public void RequestMigration(string reason)
    {
        Reasons.Add(reason);
        if (RemoveOnMigrate) owner.Remove(this);
    }
}

sealed class NoCredential : TokenCredential
{
    public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) => throw new NotSupportedException();
    public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) => throw new NotSupportedException();
}

sealed class NoTools : Zdd.Core.Tools.IToolInvoker
{
    public Task<string> InvokeAsync(string name, string argumentsJson, CancellationToken ct) => Task.FromResult("{}");
}

sealed class TempDir : IDisposable
{
    public string Path { get; } = Directory.CreateTempSubdirectory("zdd-tests-").FullName;
    public void Dispose() => Directory.Delete(Path, recursive: true);
}

public sealed record Stores(
    IConversationStore Conversations, ISessionRegistry Registry, IRevisionStateStore Revisions,
    IToolOperationCheckpointStore ToolCheckpoints, ISidebandOwnerLeaseStore OwnerLeases, IDisposable? Cleanup = null);

public static class StoreCases
{
    public static IEnumerable<object[]> All() => [["memory"], ["file"]];

    public static Stores Create(string kind)
    {
        if (kind == "memory")
            return new Stores(new InMemoryConversationStore(), new InMemorySessionRegistry(), new InMemoryRevisionStateStore(),
                new InMemoryToolOperationCheckpointStore(), new InMemorySidebandOwnerLeaseStore());
        var dir = new TempDir();
        return new Stores(new FileConversationStore(dir.Path), new FileSessionRegistry(dir.Path), new FileRevisionStateStore(dir.Path),
            new FileToolOperationCheckpointStore(dir.Path), new FileSidebandOwnerLeaseStore(dir.Path), dir);
    }
}
