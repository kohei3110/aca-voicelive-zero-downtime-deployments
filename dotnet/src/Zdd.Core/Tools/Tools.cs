using System.Text.Json;

namespace Zdd.Core.Tools;

public sealed record ToolDefinition(string Name, string Description, object Parameters);

public static class ToolCatalog
{
    static readonly object EmptyParameters = new { type = "object", properties = new { }, required = Array.Empty<string>() };

    public static IReadOnlyList<ToolDefinition> All { get; } =
    [
        new("get_server_info", "この会話を処理しているサーバーのアプリ名・リビジョン・レプリカ名を返す。", EmptyParameters),
        new("get_current_time", "現在の UTC 時刻を返す。", EmptyParameters),
    ];

    /// <summary>session.update の tools に渡す形式。</summary>
    public static object[] ForSession() =>
        All.Select(t => (object)new { type = "function", name = t.Name, description = t.Description, parameters = t.Parameters }).ToArray();
}

public interface IToolInvoker
{
    Task<string> InvokeAsync(string name, string argumentsJson, CancellationToken ct);
}

/// <summary>プロセス内でツールを実行する（P1 では BE、P3b でも BE が使う）。</summary>
public sealed class LocalToolInvoker(RuntimeInfo runtime, TimeProvider? clock = null) : IToolInvoker
{
    readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public Task<string> InvokeAsync(string name, string argumentsJson, CancellationToken ct) => Task.FromResult(name switch
    {
        "get_server_info" => JsonSerializer.Serialize(new { app = runtime.App, revision = runtime.Revision, replica = runtime.Replica, version = runtime.Version }),
        "get_current_time" => JsonSerializer.Serialize(new { utc = _clock.GetUtcNow().ToString("O") }),
        _ => JsonSerializer.Serialize(new { error = $"unknown tool '{name}'" }),
    });
}

/// <summary>BE の HTTP API 経由でツールを実行する（P2 では BFF がセッションを持ち、ツールは BE に委譲する）。</summary>
public sealed class HttpToolInvoker(HttpClient http, string internalKey) : IToolInvoker
{
    public async Task<string> InvokeAsync(string name, string argumentsJson, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, $"tools/{Uri.EscapeDataString(name)}")
        {
            Content = new StringContent(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson, System.Text.Encoding.UTF8, "application/json"),
        };
        req.Headers.Add("X-Internal-Key", internalKey);
        using var res = await http.SendAsync(req, ct);
        var body = await res.Content.ReadAsStringAsync(ct);
        return res.IsSuccessStatusCode ? body : JsonSerializer.Serialize(new { error = $"tool failed: HTTP {(int)res.StatusCode}" });
    }
}
