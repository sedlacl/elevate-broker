using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace ElevateBroker;

[UnsupportedOSPlatform("windows")]
static partial class UnixNative
{
    // Release builds bind these at link time (DirectPInvoke in the csproj).
    [LibraryImport("libc", SetLastError = true)]
    private static partial int kill(int pid, int signal);

    [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int chown(string path, uint owner, uint group);

    const int SIGKILL = 9;
    const int SOL_SOCKET = 1;
    const int SO_PEERCRED = 17;

    /// <summary>Real user id of this process (from /proc, no P/Invoke needed).</summary>
    public static uint RealUid()
    {
        foreach (var line in File.ReadLines("/proc/self/status"))
        {
            if (line.StartsWith("Uid:", StringComparison.Ordinal))
                return uint.Parse(line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)[1]);
        }
        throw new InvalidOperationException("no Uid line in /proc/self/status");
    }

    /// <summary>
    /// The user this command acts for: under sudo (root with SUDO_UID) the user who ran sudo,
    /// otherwise the real uid. So "sudo elevate-broker start" starts the broker for that user.
    /// </summary>
    public static uint CallerUid()
    {
        if (Environment.IsPrivilegedProcess
            && uint.TryParse(Environment.GetEnvironmentVariable("SUDO_UID"), out var sudoUid) && sudoUid != 0)
            return sudoUid;
        return RealUid();
    }

    /// <summary>Login name and home directory of a uid from /etc/passwd, or null.</summary>
    public static (string Name, string Home)? LookupUser(uint uid)
    {
        try
        {
            foreach (var line in File.ReadLines("/etc/passwd"))
            {
                var f = line.Split(':');
                if (f.Length >= 7 && uint.TryParse(f[2], out var u) && u == uid)
                    return (f[0], f[5]);
            }
        }
        catch (IOException) { }
        return null;
    }

    /// <summary>SIGKILL to every process of a process group.</summary>
    public static void KillGroup(int pgid)
    {
        if (pgid > 1)
            kill(-pgid, SIGKILL);
    }

    /// <summary>Gives a file to the user, keeping its group.</summary>
    public static void Chown(string path, uint uid)
    {
        if (chown(path, uid, uint.MaxValue) != 0)
            throw new IOException($"chown {path} failed: errno {Marshal.GetLastPInvokeError()}");
    }

    /// <summary>Process id and user id of the other end of a connected Unix socket.</summary>
    public static (int Pid, uint Uid) PeerCredentials(Socket socket)
    {
        // struct ucred { pid_t pid; uid_t uid; gid_t gid; }
        Span<byte> cred = stackalloc byte[12];
        int n = socket.GetRawSocketOption(SOL_SOCKET, SO_PEERCRED, cred);
        if (n < 12)
            throw new IOException("SO_PEERCRED returned too little data");
        return (BitConverter.ToInt32(cred[..4]), BitConverter.ToUInt32(cred[4..8]));
    }

    /// <summary>"claude(123) → bash(456) → elevate-broker(789)", oldest ancestor first, from /proc.</summary>
    public static string DescribeProcessChain(int pid)
    {
        var parts = new List<string>();
        int current = pid;
        long childStart = long.MaxValue;
        for (int depth = 0; depth < 6 && current > 1; depth++)
        {
            if (!TryReadStat(current, out var name, out var parent, out var start) || start > childStart)
            {
                // Unreadable, or a parent that started after its child (reused PID).
                if (depth == 0)
                    parts.Add($"?({current})");
                break;
            }
            parts.Add($"{name}({current})");
            childStart = start;
            current = parent;
        }
        parts.Reverse();
        return string.Join(" → ", parts);
    }

    static bool TryReadStat(int pid, out string name, out int parent, out long start)
    {
        name = "";
        parent = 0;
        start = 0;
        string stat;
        try { stat = File.ReadAllText($"/proc/{pid}/stat"); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }

        // "pid (comm) state ppid pgrp session tty tpgid flags minflt cminflt majflt cmajflt
        //  utime stime cutime cstime priority nice threads itrealvalue starttime ..."
        // comm may contain spaces and parentheses, so split after the last ')'.
        int open = stat.IndexOf('('), close = stat.LastIndexOf(')');
        if (open < 0 || close < open)
            return false;
        name = stat[(open + 1)..close];
        var f = stat[(close + 2)..].Split(' ');
        return f.Length > 19 && int.TryParse(f[1], out parent) && long.TryParse(f[19], out start);
    }

    /// <summary>
    /// Why running this executable as root would be unsafe, or null: it must not sit in the
    /// user's home and neither it nor its folder may be writable by group or others, or a
    /// non-root process could swap the code that later runs as root.
    /// </summary>
    public static string? UnsafeExecutableReason(string exe, uint user)
    {
        const UnixFileMode groupOrOtherWrite = UnixFileMode.GroupWrite | UnixFileMode.OtherWrite;
        if (LookupUser(user) is { Home: var home } && home.Length > 1
            && (exe + "/").StartsWith(home.TrimEnd('/') + "/", StringComparison.Ordinal))
            return $"{exe} is inside the home folder of uid {user}";
        if ((File.GetUnixFileMode(exe) & groupOrOtherWrite) != 0)
            return $"{exe} is writable by group or others";
        var dir = Path.GetDirectoryName(exe)!;
        if ((File.GetUnixFileMode(dir) & groupOrOtherWrite) != 0)
            return $"{dir} is writable by group or others";
        return null;
    }
}
