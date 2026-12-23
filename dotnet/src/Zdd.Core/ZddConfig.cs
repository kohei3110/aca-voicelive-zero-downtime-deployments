using Microsoft.Extensions.Configuration;

namespace Zdd.Core;

/// <summary>環境変数（IConfiguration 経由）から読む設定。未設定時はローカル実行向けの既定値を使う。</summary>
public sealed class ZddConfig
{
    public string VoiceLiveEndpoint { get; init; } = "";
    /// <summary>WebRTC の /calls に使うエンドポイント。未設定なら VoiceLiveEndpoint を使う。</summary>
    public string? VoiceLiveCallsEndpoint { get; init; }
    public string VoiceLiveModel { get; init; } = "gpt-realtime-2.1-mini";
    public string VoiceLiveApiVersion { get; init; } = "2026-07-15";
    public string VoiceName { get; init; } = "ja-JP-NanamiNeural";
    public string VoiceLanguage { get; init; } = "ja-JP";
    public string Instructions { get; init; } =
        "あなたは親切な音声アシスタントです。日本語で、1〜2文で簡潔に答えてください。" +
        "サーバーやリビジョンについて聞かれたら get_server_info を呼び出して答えてください。";

    /// <summary>未設定ならインメモリのストアを使う（テスト・ローカル用）。</summary>
    public string? TableEndpoint { get; init; }
    public string? CosmosEndpoint { get; init; }
    public string CosmosDatabase { get; init; } = "zdd";
    public string CosmosContainer { get; init; } = "recovery";
    public bool FaultInjectionEnabled { get; init; }
    /// <summary>TableEndpoint が未設定でこちらが設定されていれば、ローカル共有ディレクトリのファイルストアを使う。</summary>
    public string? LocalStateDir { get; init; }
    public string? ManagedIdentityClientId { get; init; }

    public string SigningKey { get; init; } = "dev-signing-key-change-me-0123456789";
    public string DemoToken { get; init; } = "dev-demo-token";
    public string InternalKey { get; init; } = "dev-internal-key";
    public string AdminKey { get; init; } = "dev-admin-key";

    public string? BeBaseUrl { get; init; }
    public string? FeOrigin { get; init; }

    /// <summary>Voice Live の 1 セッションの最大時間。デモでは短くして 60 分上限のロールオーバーを再現できる。</summary>
    public int SessionMaxSeconds { get; init; } = 3600;
    public int RolloverLeadSeconds { get; init; } = 300;
    public int MaxSessionsPerReplica { get; init; } = 20;
    public int HeartbeatSeconds { get; init; } = 10;
    public int LeaseSeconds { get; init; } = 40;
    public int DrainPollSeconds { get; init; } = 3;
    public int MigrateIdleWaitSeconds { get; init; } = 8;
    public int MigrateDeadlineSeconds { get; init; } = 30;
    public int ShutdownWaitSeconds { get; init; } = 100;

    public static ZddConfig From(IConfiguration c) => new()
    {
        VoiceLiveEndpoint = c["VOICELIVE_ENDPOINT"] ?? "",
        VoiceLiveCallsEndpoint = Blank(c["VOICELIVE_CALLS_ENDPOINT"]),
        VoiceLiveModel = c["VOICELIVE_MODEL"] ?? "gpt-realtime-2.1-mini",
        VoiceLiveApiVersion = c["VOICELIVE_API_VERSION"] ?? "2026-07-15",
        VoiceName = c["VOICE_NAME"] ?? "ja-JP-NanamiNeural",
        VoiceLanguage = c["VOICE_LANGUAGE"] ?? "ja-JP",
        Instructions = c["VOICE_INSTRUCTIONS"] ?? new ZddConfig().Instructions,
        TableEndpoint = Blank(c["STORAGE_TABLE_ENDPOINT"]),
        CosmosEndpoint = Blank(c["COSMOS_ENDPOINT"]),
        CosmosDatabase = c["COSMOS_DATABASE"] ?? "zdd",
        CosmosContainer = c["COSMOS_CONTAINER"] ?? "recovery",
        FaultInjectionEnabled = c["ENABLE_FAULT_INJECTION"] == "1",
        LocalStateDir = Blank(c["LOCAL_STATE_DIR"]),
        ManagedIdentityClientId = Blank(c["AZURE_CLIENT_ID"]),
        SigningKey = c["TOKEN_SIGNING_KEY"] ?? new ZddConfig().SigningKey,
        DemoToken = c["DEMO_TOKEN"] ?? new ZddConfig().DemoToken,
        InternalKey = c["INTERNAL_KEY"] ?? new ZddConfig().InternalKey,
        AdminKey = c["ADMIN_KEY"] ?? new ZddConfig().AdminKey,
        BeBaseUrl = Blank(c["BE_BASE_URL"]),
        FeOrigin = Blank(c["FE_ORIGIN"]),
        SessionMaxSeconds = Int(c, "SESSION_MAX_SECONDS", 3600),
        RolloverLeadSeconds = Int(c, "ROLLOVER_LEAD_SECONDS", 300),
        MaxSessionsPerReplica = Int(c, "MAX_SESSIONS_PER_REPLICA", 20),
        HeartbeatSeconds = Int(c, "HEARTBEAT_SECONDS", 10),
        LeaseSeconds = Int(c, "LEASE_SECONDS", 40),
        DrainPollSeconds = Int(c, "DRAIN_POLL_SECONDS", 3),
        MigrateIdleWaitSeconds = Int(c, "MIGRATE_IDLE_WAIT_SECONDS", 8),
        MigrateDeadlineSeconds = Int(c, "MIGRATE_DEADLINE_SECONDS", 30),
        ShutdownWaitSeconds = Int(c, "SHUTDOWN_WAIT_SECONDS", 100),
    };

    static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;
    static int Int(IConfiguration c, string key, int fallback) => int.TryParse(c[key], out var v) ? v : fallback;
}

/// <summary>ACA が設定する CONTAINER_APP_* からリビジョン・レプリカ名を取得する。</summary>
public sealed record RuntimeInfo(string App, string Revision, string Replica, string Version)
{
    public static RuntimeInfo FromEnvironment(string defaultApp) => new(
        Environment.GetEnvironmentVariable("CONTAINER_APP_NAME") ?? defaultApp,
        Environment.GetEnvironmentVariable("CONTAINER_APP_REVISION") ?? "local",
        Environment.GetEnvironmentVariable("CONTAINER_APP_REPLICA_NAME") ?? Environment.MachineName,
        Environment.GetEnvironmentVariable("APP_VERSION") ?? "dev");
}
