namespace Zdd.Core;

public sealed record ConversationItem(long Seq, string Role, string Text, DateTimeOffset Timestamp);

public sealed record ConversationSummary(string ConversationId, DateTimeOffset? UpdatedAt);

public sealed record ConversationMeta(string ConversationId, string OwnerId, long NextSeq, DateTimeOffset UpdatedAt);

public sealed record SidebandOwnerLease(string App, string SessionId, string OwnerId, DateTimeOffset LeaseUntil);

public sealed record ToolOperationCheckpoint(
    string ConversationId, string CallId, string ToolName, string Arguments, string State, string? Output, DateTimeOffset UpdatedAt,
    bool OutputAcknowledged = false);

public static class SessionStates
{
    public const string Active = "active";
    public const string Migrating = "migrating";
    public const string Closed = "closed";
}

/// <summary>セッション台帳の 1 行。レプリカが Heartbeat でリースを更新する。</summary>
public sealed record SessionRecord(
    string App,
    string SessionId,
    string ConversationId,
    string Pattern,
    string Revision,
    string Replica,
    int Generation,
    string State,
    DateTimeOffset StartedAt,
    DateTimeOffset? ExpiresAt,
    DateTimeOffset LeaseUntil)
{
    public bool IsLive(DateTimeOffset now) => State != SessionStates.Closed && LeaseUntil > now;

    /// <summary>
    /// このセッションが、記録されているリビジョンのレプリカに依存しているか。
    /// P3a は WebRTC の通話を Voice Live と直接張り、BE は SDP の仲介だけをするので、BE のリビジョンを止めても切れない。
    /// リリース制御は、依存しているセッションだけが 0 になるのを待てばよい。
    /// </summary>
    public bool PinsRevision => Pattern != "p3a";
}

public static class RevisionStates
{
    public const string Active = "active";
    public const string Draining = "draining";
    public const string Retired = "retired";
}

public static class DrainModes
{
    /// <summary>R1: 新規受付だけ止め、既存会話の自然終了を待つ。</summary>
    public const string Wait = "wait";
    /// <summary>R2: 新規受付を止め、既存会話を発話の切れ目で新リビジョンへ移す。</summary>
    public const string Migrate = "migrate";
}

public sealed record RevisionState(
    string App,
    string Revision,
    string State,
    string Mode,
    DateTimeOffset? DrainStartedAt)
{
    public bool IsDraining => State == RevisionStates.Draining;
}
