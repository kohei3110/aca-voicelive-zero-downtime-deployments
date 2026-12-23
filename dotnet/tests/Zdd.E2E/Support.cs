using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Zdd.E2E;

/// <summary>E2E が使う環境設定。環境変数で上書きする（ローカル既定値つき）。</summary>
public sealed record E2eSettings(string FeUrl, string BffUrl, string DemoToken, string AdminKey, bool IsLocal)
{
    public static E2eSettings FromEnvironment()
    {
        static string Env(string key, string fallback) => Environment.GetEnvironmentVariable(key) is { Length: > 0 } v ? v : fallback;
        var fe = Env("ZDD_FE_URL", "http://localhost:5102").TrimEnd('/');
        return new E2eSettings(fe, Env("ZDD_BFF_URL", "http://localhost:5101").TrimEnd('/'), Env("ZDD_DEMO_TOKEN", "local-demo"),
            Env("ZDD_ADMIN_KEY", "local-admin"), fe.Contains("localhost"));
    }
}

/// <summary>BFF の管理 API（Table の drain 状態、台帳、BE 管理 API の中継）を呼ぶ。</summary>
public sealed class ZddAdminApi(E2eSettings s)
{
    readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(30) };

    HttpRequestMessage Req(HttpMethod m, string path, object? body = null)
    {
        var r = new HttpRequestMessage(m, s.BffUrl + path);
        r.Headers.Add("X-Admin-Key", s.AdminKey);
        if (body is not null) r.Content = JsonContent.Create(body);
        return r;
    }

    public async Task<JsonNode> GetAsync(string path)
    {
        using var res = await _http.SendAsync(Req(HttpMethod.Get, path));
        res.EnsureSuccessStatusCode();
        return JsonNode.Parse(await res.Content.ReadAsStringAsync())!;
    }

    public async Task<JsonNode?> PostAsync(string path, object? body = null)
    {
        using var res = await _http.SendAsync(Req(HttpMethod.Post, path, body));
        var text = await res.Content.ReadAsStringAsync();
        res.EnsureSuccessStatusCode();
        return string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text);
    }

    public async Task<(string BffRevision, string? BeRevision)> RevisionsAsync()
    {
        var info = await GetAsync("/admin/sessions");
        var be = await GetAsync("/admin/be/sessions");
        return (info["revision"]!.GetValue<string>(), be["revision"]?.GetValue<string>());
    }

    public Task SetRevisionStateAsync(string app, string revision, string state, string mode = "wait") =>
        PostAsync("/admin/revisions", new { app, revision, state, mode });

    public async Task<int> LiveSessionsAsync(string app, string revision)
    {
        var reg = await GetAsync($"/admin/registry?app={app}");
        return reg["live"]?[revision]?.GetValue<int>() ?? 0;
    }
}

/// <summary>実際に Azure 上でリリース（新リビジョン作成 → トラフィック移行 → drain → 停止）を行うテスト用。環境変数が揃わなければスキップする。</summary>
public sealed class ReleaseFactAttribute : FactAttribute
{
    public ReleaseFactAttribute()
    {
        var missing = new[] { "ZDD_RG", "ZDD_IMAGE_NAMESPACE", "ZDD_RELEASE_TAGS" }.Where(k => string.IsNullOrEmpty(Environment.GetEnvironmentVariable(k))).ToList();
        if (missing.Count > 0) Skip = $"set {string.Join(", ", missing)} to run the Azure release scenario";
    }
}
