using Zdd.Ctl;

// zdd-ctl: Container Apps のリビジョンを、既存セッションを切らずに入れ替える。
//   環境変数: ZDD_RG（リソースグループ）, ZDD_BFF_URL（管理 API の入口）, ZDD_ADMIN_KEY
//   status [app...]
//   release <app> --image <image> --suffix <suffix> [--mode wait|migrate] [--wait-timeout 300] [--timeout 900] [--force]
//   drain <app> <revision> [--mode wait|migrate]
//   wait <app> <revision> [--timeout 900]
//   rollback <app> <revision>
var parsed = Args.Parse(args);
if (parsed.Positional.Count == 0) { Console.Error.WriteLine(Args.Usage); return 64; }

string Env(string name) => Environment.GetEnvironmentVariable(name) ?? throw new InvalidOperationException($"環境変数 {name} を設定してください");

try
{
    var az = new Az(Env("ZDD_RG"));
    using var admin = new AdminClient(Env("ZDD_BFF_URL"), Env("ZDD_ADMIN_KEY"));
    var ctl = new Controller(az, admin, Console.WriteLine);
    var cmd = parsed.Positional[0];
    var rest = parsed.Positional.Skip(1).ToList();
    string RequiredArg(int index, string name) =>
        rest.ElementAtOrDefault(index) ?? throw new ArgumentException($"{name} を指定してください");

    switch (cmd)
    {
        case "status":
            await ctl.StatusAsync(rest.Count > 0 ? rest : ["be", "bff"]);
            return 0;
        case "release":
            return await ctl.ReleaseAsync(new ReleaseOptions(
                App: rest.ElementAtOrDefault(0) ?? throw new ArgumentException("app を指定してください"),
                Image: parsed.Required("image"),
                Suffix: parsed.Required("suffix"),
                Mode: parsed.Option("mode") ?? "wait",
                WaitTimeout: TimeSpan.FromSeconds(parsed.Int("wait-timeout", 300)),
                Timeout: TimeSpan.FromSeconds(parsed.Int("timeout", 900)),
                Force: parsed.Flag("force")));
        case "drain":
            await ctl.DrainAsync(RequiredArg(0, "app"), RequiredArg(1, "revision"), parsed.Option("mode") ?? "wait");
            return 0;
        case "wait":
            return await ctl.WaitEmptyAsync(RequiredArg(0, "app"), RequiredArg(1, "revision"), TimeSpan.FromSeconds(parsed.Int("timeout", 900)), null, default) ? 0 : 2;
        case "retire":
            return await ctl.RetireAsync(RequiredArg(0, "app"), RequiredArg(1, "revision"), TimeSpan.FromSeconds(parsed.Int("timeout", 900)));
        case "rollback":
            await ctl.RollbackAsync(RequiredArg(0, "app"), RequiredArg(1, "revision"));
            return 0;
        default:
            Console.Error.WriteLine(Args.Usage);
            return 64;
    }
}
catch (Exception e) when (e is ArgumentException or InvalidOperationException or HttpRequestException)
{
    Console.Error.WriteLine($"error: {e.Message}");
    return 1;
}
