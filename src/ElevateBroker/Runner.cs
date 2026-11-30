using System.Collections;
using System.Diagnostics;
using System.Text;

namespace ElevateBroker;

/// <summary>Runs an approved script in a fresh, profile-free PowerShell with a cleaned environment.</summary>
static class Runner
{
    // The approved script arrives on stdin and runs as one script block, so the text that
    // was shown is exactly the text that runs (no temp file another process could swap).
    // PSModulePath is reset to machine locations: modules in the user's Documents folder
    // must not be able to shadow commands inside an elevated session.
    const string Bootstrap = """
        $ErrorActionPreference = 'Continue'
        [Console]::InputEncoding = [Text.UTF8Encoding]::new($false)
        [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
        $OutputEncoding = [Text.UTF8Encoding]::new($false)
        if ($PSStyle) { $PSStyle.OutputRendering = 'PlainText' }
        $env:PSModulePath = @("$PSHOME\Modules", "$env:ProgramFiles\PowerShell\Modules", "$env:SystemRoot\system32\WindowsPowerShell\v1.0\Modules") -join ';'
        $__elevateBrokerScript = [Console]::In.ReadToEnd()
        $global:LASTEXITCODE = 0
        & ([scriptblock]::Create($__elevateBrokerScript))
        if ($LASTEXITCODE) { exit $LASTEXITCODE }
        if (-not $?) { exit 1 }
        exit 0
        """;

    static readonly string[] PassThroughVariables =
    [
        "SystemRoot", "windir", "SystemDrive", "ComSpec", "PATHEXT", "OS",
        "PROCESSOR_ARCHITECTURE", "PROCESSOR_IDENTIFIER", "PROCESSOR_LEVEL", "PROCESSOR_REVISION", "NUMBER_OF_PROCESSORS",
        "COMPUTERNAME", "USERNAME", "USERDOMAIN", "USERDNSDOMAIN", "LOGONSERVER",
        "USERPROFILE", "HOMEDRIVE", "HOMEPATH", "APPDATA", "LOCALAPPDATA", "TEMP", "TMP",
        "ProgramData", "ALLUSERSPROFILE", "PUBLIC",
        "ProgramFiles", "ProgramFiles(x86)", "ProgramW6432",
        "CommonProgramFiles", "CommonProgramFiles(x86)", "CommonProgramW6432",
    ];

    public static string PowerShellPath
    {
        get
        {
            var pwsh = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PowerShell", "7", "pwsh.exe");
            if (File.Exists(pwsh))
                return pwsh;
            return Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        }
    }

    /// <summary>
    /// Machine-level variables plus a fixed set of per-session ones. User-level variables
    /// (HKCU\Environment, writable without elevation) are dropped, so they cannot inject
    /// PATH entries, PSModulePath or .NET/CLR hooks into the elevated process.
    /// </summary>
    static Dictionary<string, string> CleanEnvironment()
    {
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (DictionaryEntry e in Environment.GetEnvironmentVariables(EnvironmentVariableTarget.Machine))
        {
            if (e.Key is string k && e.Value is string v)
                env[k] = v;
        }
        foreach (var name in PassThroughVariables)
        {
            if (Environment.GetEnvironmentVariable(name) is string v)
                env[name] = v;
        }
        env.Remove("PSModulePath");
        foreach (var key in env.Keys.ToList())
            env[key] = Environment.ExpandEnvironmentVariables(env[key]);
        if (env.TryGetValue("Path", out var path))
            env["Path"] = SafePath(path, out _);
        return env;
    }

    /// <summary>
    /// Installers often put folders from the user's profile into the machine PATH. Those
    /// folders are writable without elevation, so a planted exe there would run elevated.
    /// They are dropped from the PATH of the elevated process.
    /// </summary>
    public static string SafePath(string path, out List<string> dropped)
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile).TrimEnd('\\') + "\\";
        var kept = new List<string>();
        dropped = [];
        foreach (var entry in path.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var full = entry.TrimEnd('\\') + "\\";
            if (full.StartsWith(profile, StringComparison.OrdinalIgnoreCase))
                dropped.Add(entry);
            else
                kept.Add(entry);
        }
        return string.Join(';', kept);
    }

    public static List<string> DroppedPathEntries()
    {
        var machine = Environment.ExpandEnvironmentVariables(Environment.GetEnvironmentVariable("Path", EnvironmentVariableTarget.Machine) ?? "");
        SafePath(machine, out var dropped);
        return dropped;
    }

    public sealed record Result(int ExitCode, bool Killed, TimeSpan Duration);

    public static async Task<Result> RunAsync(string script, string cwd,
        Func<byte[], int, Task> onStdout, Func<byte[], int, Task> onStderr, CancellationToken kill)
    {
        var psi = new ProcessStartInfo(PowerShellPath)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = Directory.Exists(cwd) ? cwd : Environment.SystemDirectory,
        };
        foreach (var a in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", Bootstrap })
            psi.ArgumentList.Add(a);
        psi.Environment.Clear();
        foreach (var (k, v) in CleanEnvironment())
            psi.Environment[k] = v;

        var sw = Stopwatch.StartNew();
        using var job = new Native.Job();
        using var process = Process.Start(psi) ?? throw new InvalidOperationException("PowerShell did not start");
        job.Assign(process);

        var outPump = PumpAsync(process.StandardOutput.BaseStream, onStdout);
        var errPump = PumpAsync(process.StandardError.BaseStream, onStderr);

        var stdin = process.StandardInput.BaseStream;
        await stdin.WriteAsync(new UTF8Encoding(false).GetBytes(script), CancellationToken.None);
        stdin.Close();

        bool killed = false;
        try
        {
            await process.WaitForExitAsync(kill);
        }
        catch (OperationCanceledException)
        {
            killed = true;
            job.Terminate();
            await process.WaitForExitAsync(CancellationToken.None);
        }
        await Task.WhenAll(outPump, errPump);
        return new Result(process.ExitCode, killed, sw.Elapsed);
    }

    static async Task PumpAsync(Stream source, Func<byte[], int, Task> sink)
    {
        var buffer = new byte[64 * 1024];
        int n;
        while ((n = await source.ReadAsync(buffer)) > 0)
            await sink(buffer, n);
    }
}
