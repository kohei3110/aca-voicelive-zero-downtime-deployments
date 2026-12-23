using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Zdd.Ctl;

/// <summary>BFF の管理 API。Table には Private Endpoint 越しにしか届かないため、台帳と drain 状態はこの API 経由で読み書きする。</summary>
public sealed class AdminClient(string baseUrl, string adminKey) : IDisposable
{
    readonly HttpClient _http = new() { BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/"), Timeout = TimeSpan.FromSeconds(30) };

    HttpRequestMessage Request(HttpMethod method, string path)
    {
        var req = new HttpRequestMessage(method, path);
        req.Headers.Add("X-Admin-Key", adminKey);
        return req;
    }

    public async Task<JsonNode> GetAsync(string path)
    {
        using var res = await _http.SendAsync(Request(HttpMethod.Get, path));
        res.EnsureSuccessStatusCode();
        return JsonNode.Parse(await res.Content.ReadAsStringAsync())!;
    }

    public async Task SetRevisionAsync(string app, string revision, string state, string? mode)
    {
        using var req = Request(HttpMethod.Post, "admin/revisions");
        req.Content = JsonContent.Create(new { app, revision, state, mode });
        using var res = await _http.SendAsync(req);
        res.EnsureSuccessStatusCode();
    }

    public async Task<RegistrySnapshot> RegistryAsync(string app)
    {
        var json = await GetAsync($"admin/registry?app={Uri.EscapeDataString(app)}");
        var live = json["live"]!.AsObject().ToDictionary(kv => kv.Key, kv => kv.Value!.GetValue<int>());
        var sessions = json["sessions"]!.AsArray()
            .Where(s => s!["live"]!.GetValue<bool>() && (s["pinsRevision"]?.GetValue<bool>() ?? true))
            .Select(s => new LiveSession(s!["Revision"]?.GetValue<string>() ?? s["revision"]!.GetValue<string>(),
                s["Pattern"]?.GetValue<string>() ?? s["pattern"]!.GetValue<string>()))
            .ToList();
        return new RegistrySnapshot(live, sessions);
    }

    public void Dispose() => _http.Dispose();
}

public sealed record LiveSession(string Revision, string Pattern);

public sealed record RegistrySnapshot(IReadOnlyDictionary<string, int> LiveByRevision, IReadOnlyList<LiveSession> Sessions)
{
    public int Live(string revision) => LiveByRevision.GetValueOrDefault(revision);

    public string Describe(string revision) =>
        string.Join(", ", Sessions.Where(s => s.Revision == revision).GroupBy(s => s.Pattern).Select(g => $"{g.Key}x{g.Count()}"));
}

/// <summary>az CLI の薄いラッパー。</summary>
public sealed class Az(string resourceGroup)
{
    public string ResourceGroup { get; } = resourceGroup;

    public async Task<JsonNode?> RunAsync(params string[] args)
    {
        var psi = new ProcessStartInfo("az") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.ArgumentList.Add("-o");
        psi.ArgumentList.Add("json");
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("az を起動できません");
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync();
        if (p.ExitCode != 0) throw new InvalidOperationException($"az {string.Join(' ', args)} が失敗しました (exit {p.ExitCode}): {await stderr}");
        var text = (await stdout).Trim();
        return text.Length == 0 ? null : JsonNode.Parse(text);
    }

    public async Task<IReadOnlyList<RevisionInfo>> RevisionsAsync(string app)
    {
        var json = (await RunAsync("containerapp", "revision", "list", "-n", app, "-g", ResourceGroup))!.AsArray();
        return json.Select(r => new RevisionInfo(
            r!["name"]!.GetValue<string>(),
            r["properties"]!["active"]?.GetValue<bool>() ?? false,
            r["properties"]!["trafficWeight"]?.GetValue<int>() ?? 0,
            r["properties"]!["healthState"]?.GetValue<string>() ?? "",
            r["properties"]!["runningState"]?.GetValue<string>() ?? "",
            r["properties"]!["replicas"]?.GetValue<int>() ?? 0)).OrderBy(r => r.Name).ToList();
    }

    public Task SetTrafficAsync(string app, string revision, int weight) =>
        RunAsync("containerapp", "ingress", "traffic", "set", "-n", app, "-g", ResourceGroup, "--revision-weight", $"{revision}={weight}");
}

public sealed record RevisionInfo(string Name, bool Active, int Traffic, string Health, string Running, int Replicas)
{
    public bool IsReady => Active && Health == "Healthy" && Running.StartsWith("Running", StringComparison.Ordinal) && Replicas > 0;
}
