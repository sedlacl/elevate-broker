namespace ElevateBroker;

/// <summary>Runs an approved script with the platform's shell: PowerShell on Windows, bash on Linux.</summary>
static class Runner
{
    public sealed record Result(int ExitCode, bool Killed, TimeSpan Duration);

    public static Task<Result> RunAsync(string script, string cwd,
        Func<byte[], int, Task> onStdout, Func<byte[], int, Task> onStderr, CancellationToken kill) =>
        OperatingSystem.IsWindows()
            ? WindowsRunner.RunAsync(script, cwd, onStdout, onStderr, kill)
            : UnixRunner.RunAsync(script, cwd, onStdout, onStderr, kill);

    /// <summary>Banner lines about the shell and its environment; Warn marks the yellow ones.</summary>
    public static IEnumerable<(string Text, bool Warn)> Describe()
    {
        if (OperatingSystem.IsWindows())
        {
            yield return ($"PowerShell: {WindowsRunner.PowerShellPath}", false);
            var dropped = WindowsRunner.DroppedPathEntries();
            if (dropped.Count > 0)
                yield return ($"PATH:       {dropped.Count} machine PATH entries inside the user profile are left out (user-writable).", true);
        }
        else
        {
            yield return ($"Shell:      {UnixRunner.Shell} --noprofile --norc", false);
            yield return ($"PATH:       {UnixRunner.SafePath}", false);
        }
    }

    internal static async Task PumpAsync(Stream source, Func<byte[], int, Task> sink)
    {
        var buffer = new byte[64 * 1024];
        int n;
        while ((n = await source.ReadAsync(buffer)) > 0)
            await sink(buffer, n);
    }
}
