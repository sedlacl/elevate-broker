using System.IO.Pipes;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace ElevateBroker;

/// <summary>
/// A client connection the broker accepted, with the process id of the client. MayRequest is
/// false for a client that may only ask for the status (root on Linux, e.g. "sudo elevate-broker status").
/// </summary>
readonly record struct Accepted(Stream Stream, int Pid, bool MayRequest = true);

/// <summary>The broker end: hands out client connections of the one allowed user.</summary>
interface IListener : IDisposable
{
    string Address { get; }
    Task<Accepted> AcceptAsync(CancellationToken ct);
}

/// <summary>The address is taken: another broker runs, or something squats on the name.</summary>
sealed class AddressInUseException(string message) : Exception(message);

/// <summary>
/// Windows: a named pipe per user SID. Linux: a Unix socket per uid in a folder only root
/// can write to. Both allow only the one user (and root/administrators) to connect.
/// </summary>
static class Transport
{
    /// <summary>The user the client acts for: a SID on Windows, a uid on Linux (the sudo caller under sudo).</summary>
    public static string CurrentUser()
    {
        if (OperatingSystem.IsWindows())
        {
            using var me = WindowsIdentity.GetCurrent();
            return me.User!.Value;
        }
        return UnixNative.CallerUid().ToString();
    }

    public static IListener Listen(string user, bool elevated, Action<string> warn) =>
        OperatingSystem.IsWindows()
            ? new PipeListener(new SecurityIdentifier(user), elevated, warn)
            : new UnixSocketListener(uint.Parse(user), elevated, warn);

    /// <returns>null when no broker is listening.</returns>
    /// <exception cref="UnauthorizedAccessException">a broker listens, but not for this user</exception>
    public static async Task<Stream?> ConnectAsync(int timeoutMs)
    {
        if (OperatingSystem.IsWindows())
        {
            var pipe = new NamedPipeClientStream(".", PipeListener.NameFor(CurrentUser()), PipeDirection.InOut, PipeOptions.Asynchronous);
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
        return await UnixSocketListener.ConnectAsync(UnixNative.CallerUid(), timeoutMs);
    }
}

[SupportedOSPlatform("windows")]
sealed class PipeListener : IListener
{
    readonly SecurityIdentifier _user;
    readonly bool _elevated;
    readonly Action<string> _warn;
    NamedPipeServerStream? _next;

    public static string NameFor(string sid) => "elevate-broker-" + sid;

    public string Address => @"\\.\pipe\" + NameFor(_user.Value);

    public PipeListener(SecurityIdentifier user, bool elevated, Action<string> warn)
    {
        _user = user;
        _elevated = elevated;
        _warn = warn;
        try
        {
            // FirstPipeInstance: if anybody already owns this pipe name, refuse to start
            // instead of sharing the name with them.
            _next = Create(firstInstance: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new AddressInUseException($"pipe {NameFor(user.Value)} already exists ({e.Message}). "
                + "Another broker is running, or some process is squatting on the pipe name.");
        }
    }

    NamedPipeServerStream Create(bool firstInstance)
    {
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));
        // ReadWrite does not include CreateNewInstance, so the (non-elevated) user can talk to
        // the broker but cannot add pipe instances of their own under this name. The elevated
        // broker creates further instances through the Administrators entry below; a --dev
        // broker runs as the user and needs the right explicitly.
        var userRights = PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize;
        if (!_elevated)
            userRights |= PipeAccessRights.CreateNewInstance;
        security.AddAccessRule(new PipeAccessRule(_user, userRights, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));

        var options = PipeOptions.Asynchronous | (firstInstance ? PipeOptions.FirstPipeInstance : PipeOptions.None);
        return NamedPipeServerStreamAcl.Create(NameFor(_user.Value), PipeDirection.InOut,
            NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte, options, 0, 0, security);
    }

    public async Task<Accepted> AcceptAsync(CancellationToken ct)
    {
        while (_next is null)
        {
            try
            {
                _next = Create(firstInstance: false);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                _warn($"Cannot create the next pipe instance: {e.Message}. Retrying.");
                await Task.Delay(2000, ct);
            }
        }
        var pipe = _next;
        try
        {
            await pipe.WaitForConnectionAsync(ct);
        }
        catch (IOException)
        {
            // A client that connected and vanished at once; this instance is spent.
            _next = null;
            await pipe.DisposeAsync();
            throw;
        }
        _next = null;
        return new Accepted(pipe, (int)WinNative.GetClientProcessId(pipe.SafePipeHandle));
    }

    public void Dispose() => _next?.Dispose();
}

[UnsupportedOSPlatform("windows")]
sealed class UnixSocketListener : IListener
{
    /// <summary>Only root can create entries in /run, so nobody else can pre-create this folder.</summary>
    const string Folder = "/run/elevate-broker";

    readonly Socket _socket;
    readonly uint _uid;
    readonly Action<string> _warn;

    public string Address { get; }

    static string PathFor(uint uid) => $"{Folder}/{uid}.sock";

#if DEBUG
    /// <summary>A --dev broker runs as the user and cannot write to /run.</summary>
    static string DevPathFor(uint uid) =>
        Path.Combine(Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") is { Length: > 0 } d ? d : Path.GetTempPath(),
            $"elevate-broker-dev-{uid}.sock");
#endif

    public UnixSocketListener(uint uid, bool elevated, Action<string> warn)
    {
        _uid = uid;
        _warn = warn;
#if DEBUG
        Address = elevated ? PathFor(uid) : DevPathFor(uid);
#else
        Address = PathFor(uid);
#endif
        if (elevated)
        {
            var dir = new DirectoryInfo(Folder);
            if (dir.Exists && dir.LinkTarget is not null)
                throw new AddressInUseException($"{Folder} is a symbolic link; refusing to use it.");
            Directory.CreateDirectory(Folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }

        if (File.Exists(Address) || new FileInfo(Address).LinkTarget is not null)
        {
            if (Probe(Address))
                throw new AddressInUseException($"{Address} is in use: another broker is running.");
            File.Delete(Address); // left over from a broker that did not shut down cleanly
        }

        _socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        _socket.Bind(new UnixDomainSocketEndPoint(Address));
        // bind() created the socket owned by us with the umask's mode, so nobody else could
        // connect yet. Now open it to exactly one user: connecting needs write permission.
        File.SetUnixFileMode(Address, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        if (elevated)
            UnixNative.Chown(Address, uid);
        _socket.Listen(16);
    }

    static bool Probe(string path)
    {
        try
        {
            using var s = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            s.Connect(new UnixDomainSocketEndPoint(path));
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    public async Task<Accepted> AcceptAsync(CancellationToken ct)
    {
        while (true)
        {
            var s = await _socket.AcceptAsync(ct);
            (int pid, uint uid) cred;
            try
            {
                cred = UnixNative.PeerCredentials(s);
            }
            catch (Exception e) when (e is IOException or SocketException)
            {
                s.Dispose();
                _warn($"Connection refused: cannot read its credentials ({e.Message}).");
                continue;
            }
            // The file mode already keeps others out; this is the second lock. Root gets past
            // file modes anyway and may ask for the status ("sudo elevate-broker start/status"),
            // but its requests are refused: requests come from the user.
            if (cred.uid != _uid && cred.uid != 0)
            {
                s.Dispose();
                _warn($"Connection from uid {cred.uid}, pid {cred.pid} refused: only uid {_uid} may send requests.");
                continue;
            }
            return new Accepted(new NetworkStream(s, ownsSocket: true), cred.pid, MayRequest: cred.uid == _uid);
        }
    }

    public static async Task<Stream?> ConnectAsync(uint uid, int timeoutMs)
    {
        var path = PathFor(uid);
#if DEBUG
        if (!File.Exists(path))
            path = DevPathFor(uid);
#endif
        if (!File.Exists(path))
            return null;
        var s = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            using var cts = new CancellationTokenSource(timeoutMs);
            await s.ConnectAsync(new UnixDomainSocketEndPoint(path), cts.Token);
            return new NetworkStream(s, ownsSocket: true);
        }
        catch (SocketException e) when (e.SocketErrorCode == SocketError.AccessDenied)
        {
            s.Dispose();
            throw new UnauthorizedAccessException($"{path}: {e.Message}");
        }
        catch (Exception e) when (e is SocketException or OperationCanceledException)
        {
            s.Dispose();
            return null;
        }
    }

    public void Dispose()
    {
        _socket.Dispose();
        try { File.Delete(Address); } catch (Exception) { }
    }
}
