using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text;

namespace ElevateBroker;

/// <summary>Runs an approved script in a fresh bash without profile or rc files and with a fixed environment.</summary>
[UnsupportedOSPlatform("windows")]
static class UnixRunner
{
    public const string Shell = "/bin/bash";

    /// <summary>The same folders sudo's secure_path uses; nothing the user can write to.</summary>
    public const string SafePath = "/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin";

    /// <summary>Starts the shell as leader of a new session and process group, so the
    /// whole group can be killed - the Linux stand-in for the Windows job object.</summary>
    const string Setsid = "/usr/bin/setsid";

    // The approved script arrives on stdin and is read completely before any of it runs,
    // so the text that was shown is exactly the text that runs (no temp file another
    // process could swap) and a command in the script cannot read the rest of the script
    // as its input: stdin is /dev/null by then.
    const string Bootstrap = """IFS= read -r -d '' __elevate_broker_script; exec </dev/null; eval "$__elevate_broker_script" """;

    static readonly string[] PassThroughVariables = ["SUDO_USER", "SUDO_UID", "SUDO_GID"];

    static int s_runningGroup;

    static Dictionary<string, string> CleanEnvironment()
    {
        bool root = Environment.IsPrivilegedProcess;
        var user = root ? "root" : Environment.UserName;
        var env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["PATH"] = SafePath,
            ["HOME"] = root ? "/root" : Environment.GetEnvironmentVariable("HOME") ?? "/",
            ["USER"] = user,
            ["LOGNAME"] = user,
            ["SHELL"] = Shell,
            ["LANG"] = "C.UTF-8",
            ["TERM"] = "dumb",
        };
        // Set by sudo, not by the user: who asked for the broker.
        foreach (var name in PassThroughVariables)
        {
            if (Environment.GetEnvironmentVariable(name) is string v)
                env[name] = v;
        }
        return env;
    }

    /// <summary>Kills the script that is running now, if any (the broker is being terminated).</summary>
    public static void KillRunning() => UnixNative.KillGroup(Volatile.Read(ref s_runningGroup));

    public static async Task<Runner.Result> RunAsync(string script, string cwd,
        Func<byte[], int, Task> onStdout, Func<byte[], int, Task> onStderr, CancellationToken kill)
    {
        var psi = new ProcessStartInfo(Setsid)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Directory.Exists(cwd) ? cwd : "/",
        };
        foreach (var a in new[] { Shell, "--noprofile", "--norc", "-c", Bootstrap, "elevate-broker" })
            psi.ArgumentList.Add(a);
        psi.Environment.Clear();
        foreach (var (k, v) in CleanEnvironment())
            psi.Environment[k] = v;

        var sw = Stopwatch.StartNew();
        using var process = Process.Start(psi) ?? throw new InvalidOperationException("bash did not start");
        // setsid execs the shell in place (its parent is not a group leader), so the shell's
        // pid is the id of the new process group.
        int group = process.Id;
        Volatile.Write(ref s_runningGroup, group);
        try
        {
            var pumps = Task.WhenAll(
                Runner.PumpAsync(process.StandardOutput.BaseStream, onStdout),
                Runner.PumpAsync(process.StandardError.BaseStream, onStderr));

            var stdin = process.StandardInput.BaseStream;
            try
            {
                await stdin.WriteAsync(new UTF8Encoding(false).GetBytes(script), CancellationToken.None);
                stdin.Close();
            }
            catch (IOException) { } // the shell is gone already; its exit code tells why

            bool killed = false;
            try
            {
                await process.WaitForExitAsync(kill);
            }
            catch (OperationCanceledException)
            {
                killed = true;
                UnixNative.KillGroup(group);
                await process.WaitForExitAsync(CancellationToken.None);
            }
            int exitCode = process.ExitCode;

            // Like the job object on Windows: what the script left running in its process
            // group goes with it. (It also releases the output pipes those processes hold.)
            UnixNative.KillGroup(group);

            // A process that left the group with setsid can still hold the output pipes open;
            // do not wait for it forever.
            if (await Task.WhenAny(pumps, Task.Delay(TimeSpan.FromSeconds(2))) != pumps)
                process.Dispose();
            try { await pumps; } catch (Exception e) when (e is IOException or ObjectDisposedException) { }

            return new Runner.Result(exitCode, killed, sw.Elapsed);
        }
        finally
        {
            Volatile.Write(ref s_runningGroup, 0);
        }
    }
}
