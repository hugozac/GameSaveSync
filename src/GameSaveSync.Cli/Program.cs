using System.Text;

namespace GameSaveSync.Cli;

/// <summary>Leitura muito simples de argumentos: comando, posicionais, --opções e --flags.</summary>
internal sealed class Args
{
    private static readonly HashSet<string> Flags = new(StringComparer.OrdinalIgnoreCase)
        { "all", "deep", "force", "no-safety", "yes", "help", "keep-local", "keep-cloud", "device-code" };

    public string Command { get; }
    public List<string> Positional { get; } = new();
    private readonly Dictionary<string, List<string>> _options = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _flags = new(StringComparer.OrdinalIgnoreCase);

    public Args(string[] argv)
    {
        var rest = new List<string>();
        for (var i = 0; i < argv.Length; i++)
        {
            var a = argv[i];
            if (a.StartsWith("--", StringComparison.Ordinal))
            {
                var key = a[2..];
                if (Flags.Contains(key)) _flags.Add(key);
                else if (i + 1 < argv.Length)
                {
                    if (!_options.TryGetValue(key, out var list)) _options[key] = list = new List<string>();
                    list.Add(argv[++i]);
                }
            }
            else if (a is "-h" or "-?") _flags.Add("help");
            else rest.Add(a);
        }

        Command = rest.Count > 0 ? rest[0].ToLowerInvariant() : "help";
        Positional.AddRange(rest.Skip(1));
    }

    public bool Has(string flag) => _flags.Contains(flag);
    public string? Get(string option) => _options.TryGetValue(option, out var l) ? l.LastOrDefault() : null;
    public IReadOnlyList<string> GetAll(string option) =>
        _options.TryGetValue(option, out var l) ? l : new List<string>();
}

internal static class Program
{
    private static async Task<int> Main(string[] argv)
    {
        Console.OutputEncoding = Encoding.UTF8;
        var args = new Args(argv);

        if (args.Has("help") || args.Command is "help")
        {
            Ui.PrintHelp();
            return 0;
        }

        var app = new CliApp();
        try
        {
            return args.Command switch
            {
                "setup" => await app.SetupAsync(args),
                "manifest" => await app.ManifestAsync(args),
                "scan" => await app.ScanAsync(args),
                "detect" => app.Detect(args),
                "search" => await app.SearchAsync(args),
                "map" => await app.MapAsync(args),
                "track" => await app.TrackAsync(args),
                "untrack" => app.Untrack(args),
                "backup" => await app.BackupAsync(args),
                "list" => app.List(args),
                "restore" => await app.RestoreAsync(args),
                "config" => app.Config(args),
                "cloud" => await app.CloudAsync(args),
                "sync" => await app.SyncAsync(args),
                "watch" => await app.WatchAsync(),
                "ui" => await app.UiAsync(),
                "agent" => app.Agent(args),
                _ => Ui.UnknownCommand(args.Command),
            };
        }
        catch (OperationCanceledException)
        {
            Ui.Warn("Cancelado.");
            return 130;
        }
        catch (HttpRequestException ex)
        {
            Ui.Error($"Erro de rede: {ex.Message}");
            return 2;
        }
    }
}
