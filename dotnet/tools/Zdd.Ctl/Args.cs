namespace Zdd.Ctl;

public sealed class Args
{
    public const string Usage = """
        usage: zdd-ctl <command>
          status [app...]
          release <app> --image <image> --suffix <suffix> [--mode wait|migrate] [--wait-timeout 300] [--timeout 900] [--force]
          drain <app> <revision> [--mode wait|migrate]
          wait <app> <revision> [--timeout 900]
          retire <app> <revision> [--timeout 900]
          rollback <app> <revision>
        env: ZDD_RG, ZDD_BFF_URL, ZDD_ADMIN_KEY
        """;

    public List<string> Positional { get; } = [];
    readonly Dictionary<string, string> _options = [];
    readonly HashSet<string> _flags = [];

    public static Args Parse(string[] args)
    {
        var result = new Args();
        for (var i = 0; i < args.Length; i++)
        {
            if (!args[i].StartsWith("--", StringComparison.Ordinal)) { result.Positional.Add(args[i]); continue; }
            var name = args[i][2..];
            if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal)) result._options[name] = args[++i];
            else result._flags.Add(name);
        }
        return result;
    }

    public string? Option(string name) => _options.GetValueOrDefault(name);
    public string Required(string name) => Option(name) ?? throw new ArgumentException($"--{name} を指定してください");
    public bool Flag(string name) => _flags.Contains(name);
    public int Int(string name, int fallback) => int.TryParse(Option(name), out var v) ? v : fallback;
}
