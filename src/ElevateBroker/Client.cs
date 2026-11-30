using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace ElevateBroker;

static class Client
{
    static string PipeName()
    {
        using var me = WindowsIdentity.GetCurrent();
        return PipeNames.For(me.User!);
    }

    static async Task<NamedPipeClientStream?> ConnectAsync(int timeoutMs)
    {
        var pipe = new NamedPipeClientStream(".", PipeName(), PipeDirection.InOut, PipeOptions.Asynchronous);
        try
        {
            await pipe.ConnectAsync(timeoutMs);
            return pipe;
        }
        catch (TimeoutException)
        {
            await pipe.DisposeAsync();
            return null;
        }
    }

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

        NamedPipeClientStream? pipe;
        try
        {
            pipe = await ConnectAsync(2000);
        }
        catch (UnauthorizedAccessException)
        {
            Console.Error.WriteLine("[elevate-broker] access to the broker pipe was denied.");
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
        return 0;
    }

    public static async Task<int> StartAsync(string[] argv)
    {
        var a = ArgParser.Parse(argv, flags: [], valued: ["--auto-minutes", "--notify-after"]);
        int autoMinutes = a.GetInt("--auto-minutes", 10, 1, 240);
        int notifyAfter = a.GetInt("--notify-after", 5, 0, 3600);

        if (await PingAsync(500) is BrokerStatus running)
        {
            Console.WriteLine($"already running (pid {running.Pid})");
            return 0;
        }

        using var me = WindowsIdentity.GetCurrent();
        var psi = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = true,
            Verb = "runas",
            Arguments = $"serve --user {me.User!.Value} --auto-minutes {autoMinutes} --notify-after {notifyAfter}",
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
}
