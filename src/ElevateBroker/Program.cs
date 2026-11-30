using System.Security.Principal;

namespace ElevateBroker;

static class Program
{
    public const string Version = "0.1.0";

    static async Task<int> Main(string[] args)
    {
        try
        {
            if (args.Length == 0)
                return Usage(ExitCodes.Usage);

            var rest = args[1..];
            return args[0].ToLowerInvariant() switch
            {
                "serve" => await Server.MainAsync(rest),
                "run" => await Client.RunAsync(rest),
                "start" => await Client.StartAsync(rest),
                "status" => await Client.StatusAsync(rest),
                "version" or "--version" => PrintVersion(),
                "help" or "--help" or "-h" or "/?" => Usage(0),
                _ => Usage(ExitCodes.Usage, $"unknown command: {args[0]}"),
            };
        }
        catch (ArgException e)
        {
            Console.Error.WriteLine($"elevate-broker: {e.Message}");
            return ExitCodes.Usage;
        }
    }

    static int PrintVersion()
    {
        Console.WriteLine($"elevate-broker {Version}");
        return 0;
    }

    static int Usage(int code, string? error = null)
    {
        var w = code == 0 ? Console.Out : Console.Error;
        if (error is not null)
            w.WriteLine($"elevate-broker: {error}");
        w.WriteLine($"""
            elevate-broker {Version} - run elevated PowerShell only after a human approves it

            Usage:
              elevate-broker start [--auto-minutes N] [--notify-after S]
                  Start the broker window elevated (one UAC prompt). A Windows notification
                  appears when a request waits S seconds for approval (default 5, 0 = never).
              elevate-broker status
                  Show whether the broker is running.
              elevate-broker run --reason <text> (--command <script> | --file <path> | --stdin)
                                 [--cwd <dir>] [--timeout <seconds>]
                  Ask the broker to run a PowerShell script elevated. Output and exit code
                  are passed through. The script runs only after it is approved in the window.
              elevate-broker serve [--user <SID>] [--auto-minutes N] [--notify-after S]
                  The broker itself (must run elevated; 'start' launches it).

            Exit codes of 'run': the script's own exit code, or
              {ExitCodes.Denied} denied, {ExitCodes.Expired} not approved in time, {ExitCodes.NotRunning} broker not running,
              {ExitCodes.Internal} broker/protocol error, {ExitCodes.Usage} bad arguments.
            """);
        return code;
    }
}

static class ExitCodes
{
    public const int Usage = 64;
    public const int Internal = 70;
    public const int Denied = 77;
    public const int Expired = 78;
    public const int NotRunning = 79;
}

static class PipeNames
{
    public static string For(SecurityIdentifier user) => "elevate-broker-" + user.Value;
}

sealed class ArgException(string message) : Exception(message);

/// <summary>Minimal "--name value" / "--flag" parser.</summary>
sealed class ArgParser
{
    readonly Dictionary<string, string?> _values = new(StringComparer.OrdinalIgnoreCase);

    public static ArgParser Parse(string[] args, string[] flags, string[] valued)
    {
        var p = new ArgParser();
        for (int i = 0; i < args.Length; i++)
        {
            var a = args[i];
            if (flags.Contains(a, StringComparer.OrdinalIgnoreCase))
                p._values[a] = null;
            else if (valued.Contains(a, StringComparer.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length)
                    throw new ArgException($"{a} needs a value");
                p._values[a] = args[++i];
            }
            else
                throw new ArgException($"unknown argument: {a}");
        }
        return p;
    }

    public bool Has(string name) => _values.ContainsKey(name);

    public string? Get(string name) => _values.TryGetValue(name, out var v) ? v : null;

    public int GetInt(string name, int fallback, int min, int max)
    {
        var s = Get(name);
        if (s is null)
            return fallback;
        if (!int.TryParse(s, out var v) || v < min || v > max)
            throw new ArgException($"{name} must be a number between {min} and {max}");
        return v;
    }
}
