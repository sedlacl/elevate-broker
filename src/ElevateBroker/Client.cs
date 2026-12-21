using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ElevateBroker;

static partial class Client
{
    static Task<Stream?> ConnectAsync(int timeoutMs) => Transport.ConnectAsync(timeoutMs);

    public static async Task<int> RunAsync(string[] argv)
    {
        var a = ArgParser.Parse(argv, flags: ["--stdin"], valued: ["--reason", "--cwd", "--timeout", "--command", "--file"]);

        var reason = a.Get("--reason");
        if (string.IsNullOrWhiteSpace(reason))
            throw new ArgException("--reason is required: say what the script does and why it needs elevation");

        int sources = (a.Has("--command") ? 1 : 0) + (a.Has("--file") ? 1 : 0) + (a.Has("--stdin") ? 1 : 0);
        if (sources != 1)
            throw new ArgException("give exactly one of --command, --file, --stdin");

        string script, source;
        if (a.Get("--command") is string cmd)
        {
            script = cmd;
            source = "--command";
        }
        else if (a.Get("--file") is string file)
        {
            var full = Path.GetFullPath(file);
            if (!File.Exists(full))
                throw new ArgException($"file not found: {full}");
            script = await File.ReadAllTextAsync(full);
            source = $"--file {full}";
        }
        else
        {
            using var reader = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
            script = await reader.ReadToEndAsync();
            source = "--stdin";
        }
        if (string.IsNullOrWhiteSpace(script))
            throw new ArgException("the script is empty");

        var cwd = Path.GetFullPath(a.Get("--cwd") ?? Environment.CurrentDirectory);
        var request = new RunRequest
        {
            Reason = reason,
            Script = script,
            Source = source,
            Cwd = cwd,
            ApprovalTimeoutSec = a.GetInt("--timeout", 300, 10, 3600),
        };

        Stream? pipe;
        try
        {
            pipe = await ConnectAsync(2000);
        }
        catch (UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"[elevate-broker] access to the broker {(OperatingSystem.IsWindows() ? "pipe" : "socket")} was denied.");
            return ExitCodes.Internal;
        }
        if (pipe is null)
        {
            Console.Error.WriteLine("[elevate-broker] the broker is not running. Start it with: elevate-broker start");
            return ExitCodes.NotRunning;
        }

        await using (pipe)
        {
            await Frames.WriteAsync(pipe, FrameType.Request, JsonSerializer.SerializeToUtf8Bytes(request, JsonCtx.Default.RunRequest));

            using var stdout = Console.OpenStandardOutput();
            using var stderr = Console.OpenStandardError();
            while (true)
            {
                Frame? frame;
                try
                {
                    frame = await Frames.ReadAsync(pipe);
                }
                catch (IOException e)
                {
                    Console.Error.WriteLine($"[elevate-broker] connection lost: {e.Message}");
                    return ExitCodes.Internal;
                }
                if (frame is not Frame f)
                {
                    Console.Error.WriteLine("[elevate-broker] the broker closed the connection without a result.");
                    return ExitCodes.Internal;
                }

                switch (f.Type)
                {
                    case FrameType.Status:
                        await stderr.FlushAsync();
                        Console.Error.WriteLine($"[elevate-broker] {Encoding.UTF8.GetString(f.Payload)}");
                        break;
                    case FrameType.Stdout:
                        await stdout.WriteAsync(f.Payload);
                        await stdout.FlushAsync();
                        break;
                    case FrameType.Stderr:
                        await stderr.WriteAsync(f.Payload);
                        await stderr.FlushAsync();
                        break;
                    case FrameType.Exit:
                        return Frames.ReadExit(f.Payload);
                    case FrameType.Error:
                        var (code, message) = Frames.ReadError(f.Payload);
                        Console.Error.WriteLine($"[elevate-broker] {message}");
                        return code;
                    default:
                        Console.Error.WriteLine($"[elevate-broker] unexpected frame {f.Type}");
                        return ExitCodes.Internal;
                }
            }
        }
    }

    static async Task<BrokerStatus?> PingAsync(int timeoutMs)
    {
        try
        {
            await using var pipe = await ConnectAsync(timeoutMs);
            if (pipe is null)
                return null;
            await Frames.WriteAsync(pipe, FrameType.Ping, ReadOnlyMemory<byte>.Empty);
            var frame = await Frames.ReadAsync(pipe);
            return frame is Frame { Type: FrameType.Pong } f
                ? JsonSerializer.Deserialize(f.Payload, JsonCtx.Default.BrokerStatus)
                : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static async Task<int> StatusAsync(string[] argv)
    {
        ArgParser.Parse(argv, flags: [], valued: []);
        var s = await PingAsync(1000);
        if (s is null)
        {
            Console.WriteLine("not running");
            return ExitCodes.NotRunning;
        }
        Console.WriteLine($"running: pid {s.Pid}, version {s.Version}, elevated {(s.Elevated ? "yes" : "NO")}{(s.Dev ? ", DEV build" : "")}");
        Console.WriteLine($"queued: {s.Queued}, auto-approve: {(s.AutoApproveUntil is null ? "off" : "until " + s.AutoApproveUntil)}");
        if (s.Screen is not null)
            Console.WriteLine($"screen: {s.Screen} (as root; attach with: elevate-broker attach)");
        return 0;
    }

    public static async Task<int> StartAsync(string[] argv)
    {
        var a = ArgParser.Parse(argv, flags: ["--screen", "--detached"], valued: ["--auto-minutes", "--notify-after"]);
        int autoMinutes = a.GetInt("--auto-minutes", 10, 1, 240);
        int notifyAfter = a.GetInt("--notify-after", 5, 0, 3600);

        if (!OperatingSystem.IsWindows())
            return await StartUnixAsync(a.Has("--screen"), a.Has("--detached"), autoMinutes, notifyAfter);
        if (a.Has("--screen") || a.Has("--detached"))
            throw new ArgException("--screen and --detached exist on Linux only");

        if (await PingAsync(500) is BrokerStatus running)
        {
            Console.WriteLine($"already running (pid {running.Pid})");
            return 0;
        }

        var psi = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = true,
            Verb = "runas",
            Arguments = $"serve --user {Transport.CurrentUser()} --auto-minutes {autoMinutes} --notify-after {notifyAfter}",
        };
        try
        {
            Process.Start(psi);
        }
        catch (Win32Exception e) when (e.NativeErrorCode == 1223)
        {
            Console.Error.WriteLine("UAC prompt was cancelled; the broker is not running.");
            return ExitCodes.Denied;
        }

        Console.WriteLine("Waiting for the broker (confirm the UAC prompt)...");
        var deadline = DateTime.UtcNow.AddSeconds(90);
        while (DateTime.UtcNow < deadline)
        {
            if (await PingAsync(500) is BrokerStatus s)
            {
                Console.WriteLine($"running (pid {s.Pid}, elevated {(s.Elevated ? "yes" : "NO")})");
                return 0;
            }
            await Task.Delay(500);
        }
        Console.Error.WriteLine("The broker did not come up within 90 s.");
        return ExitCodes.NotRunning;
    }

    // ───────────── Linux: sudo in this terminal, or in a root-owned screen session ─────────────

    // Absolute paths: the user's PATH (and so a planted "sudo" in ~/.local/bin) is not consulted.
    const string Sudo = "/usr/bin/sudo";
    const string Screen = "/usr/bin/screen";
    const string ScreenName = "elevate-broker";

    [UnsupportedOSPlatform("windows")]
    static async Task<int> StartUnixAsync(bool screen, bool detached, int autoMinutes, int notifyAfter)
    {
        if (detached && !screen)
            throw new ArgException("--detached needs --screen");

        if (await PingAsync(500) is BrokerStatus running)
        {
            if (screen && !detached && running.Screen is not null)
                return AttachScreen(running.Screen);
            Console.WriteLine($"already running (pid {running.Pid}"
                + (running.Screen is string sty ? $", screen {sty}; attach with: elevate-broker attach)" : ", in a terminal of its own)"));
            return 0;
        }

        var exe = Environment.ProcessPath!;
        var uid = UnixNative.CallerUid();   // "sudo elevate-broker start" starts it for the sudo caller
        if (UnixNative.UnsafeExecutableReason(exe, uid) is string why)
        {
            Console.Error.WriteLine($"elevate-broker: will not run this copy as root: {why}.");
            Console.Error.WriteLine("Install the .deb package (to /usr/bin) or run install.sh (to /usr/local/bin): both make it owned by root.");
            return ExitCodes.Internal;
        }
        if (!detached && Console.IsInputRedirected)
        {
            Console.Error.WriteLine("elevate-broker: 'start' needs a terminal to show requests in. Over ssh use: ssh -t <host> elevate-broker start");
            return ExitCodes.Usage;
        }

        List<string> serve = [exe, "serve", "--user", uid.ToString(),
            "--auto-minutes", autoMinutes.ToString(), "--notify-after", notifyAfter.ToString()];
        if (!screen)
            return RunAsRoot(serve);

        // screen runs as root, so its socket is in root's socket folder and only root can
        // attach to it or send it keys (screen -X stuff). A screen of the user's own would
        // let any process of the user type "y" into the broker. "-c /dev/null": no .screenrc;
        // -U: UTF-8, or the frame lines and arrows come out garbled.
        List<string> args = [Screen, "-U", "-c", "/dev/null", "-S", ScreenName];
        if (detached)
            args.AddRange(["-d", "-m"]);
        args.AddRange(serve);
        int rc = RunAsRoot(args);
        if (rc != 0 || !detached)
            return rc;

        for (int i = 0; i < 20; i++)
        {
            if (await PingAsync(500) is BrokerStatus s)
            {
                Console.WriteLine($"running in screen {s.Screen} (pid {s.Pid}); attach with: elevate-broker attach");
                return 0;
            }
            await Task.Delay(500);
        }
        Console.Error.WriteLine("The broker did not come up within 10 s.");
        return ExitCodes.NotRunning;
    }

    public static async Task<int> AttachAsync(string[] argv)
    {
        ArgParser.Parse(argv, flags: [], valued: []);
        if (OperatingSystem.IsWindows())
            throw new ArgException("'attach' exists on Linux only; on Windows the broker has a window of its own");
        var s = await PingAsync(1000);
        if (s is null)
        {
            Console.Error.WriteLine("elevate-broker: the broker is not running.");
            return ExitCodes.NotRunning;
        }
        if (s.Screen is null)
        {
            Console.Error.WriteLine($"elevate-broker: the broker (pid {s.Pid}) runs in a terminal of its own, not in screen.");
            return ExitCodes.Internal;
        }
        return AttachScreen(s.Screen);
    }

    [GeneratedRegex(@"^[0-9]+\.[A-Za-z0-9._-]+$")]
    private static partial Regex ScreenSessionName();

    [UnsupportedOSPlatform("windows")]
    static int AttachScreen(string session)
    {
        if (!ScreenSessionName().IsMatch(session))
        {
            Console.Error.WriteLine($"elevate-broker: unexpected screen session name {session}");
            return ExitCodes.Internal;
        }
        // -d -r: take the session over from wherever it is attached now.
        return RunAsRoot([Screen, "-U", "-c", "/dev/null", "-d", "-r", session]);
    }

    /// <summary>Through sudo, or directly when this already runs as root (e.g. under sudo).</summary>
    [UnsupportedOSPlatform("windows")]
    static int RunAsRoot(List<string> command) =>
        Environment.IsPrivilegedProcess ? RunForeground(command[0], command.Skip(1)) : RunForeground(Sudo, command);

    /// <summary>Runs a program in this terminal and waits for it; Ctrl+C goes to it, not to us.</summary>
    [UnsupportedOSPlatform("windows")]
    static int RunForeground(string file, IEnumerable<string> args)
    {
        var psi = new ProcessStartInfo(file) { UseShellExecute = false };
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);
        using var ignoreInt = PosixSignalRegistration.Create(PosixSignal.SIGINT, c => c.Cancel = true);
        using var ignoreQuit = PosixSignalRegistration.Create(PosixSignal.SIGQUIT, c => c.Cancel = true);
        try
        {
            using var p = Process.Start(psi)!;
            p.WaitForExit();
            return p.ExitCode;
        }
        catch (Win32Exception e)
        {
            Console.Error.WriteLine($"elevate-broker: cannot run {file}: {e.Message}");
            return ExitCodes.Internal;
        }
    }
}
