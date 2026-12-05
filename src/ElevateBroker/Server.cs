using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace ElevateBroker;

sealed class Server
{
    readonly SecurityIdentifier _user;
    readonly int _autoMinutes;
    readonly int _notifyAfter;
    readonly bool _elevated;
    readonly bool _dev;
    readonly bool _testApproveAll;
    readonly Audit _audit;
    readonly Channel<Pending> _queue = Channel.CreateUnbounded<Pending>();
    readonly CancellationTokenSource _quit = new();
    readonly object _consoleLock = new();
    int _nextId;
    int _queued;
    DateTime? _autoUntil;
    Notifier? _notifier;

    Server(SecurityIdentifier user, int autoMinutes, int notifyAfter, bool elevated, bool dev, bool testApproveAll)
    {
        _user = user;
        _autoMinutes = autoMinutes;
        _notifyAfter = notifyAfter;
        _elevated = elevated;
        _dev = dev;
        _testApproveAll = testApproveAll;
        _audit = new Audit(Path.Combine(AppContext.BaseDirectory, "logs"));
    }

    public static async Task<int> MainAsync(string[] argv)
    {
        var a = ArgParser.Parse(argv, flags: ["--dev", "--test-approve-all"], valued: ["--user", "--auto-minutes", "--notify-after"]);
        bool dev = false, testApproveAll = false;
#if DEBUG
        dev = a.Has("--dev");
        testApproveAll = a.Has("--test-approve-all");
        if (testApproveAll && !dev)
            throw new ArgException("--test-approve-all needs --dev");
#else
        if (a.Has("--dev") || a.Has("--test-approve-all"))
            throw new ArgException("--dev and --test-approve-all exist only in Debug builds");
#endif
        if (Console.IsInputRedirected && !testApproveAll)
        {
            Console.Error.WriteLine("elevate-broker: 'serve' needs an interactive console to approve requests.");
            return ExitCodes.Internal;
        }
        bool elevated = Native.IsElevated();
        if (!elevated && !dev)
        {
            Console.Error.WriteLine("elevate-broker: 'serve' must run elevated. Use 'elevate-broker start'.");
            return ExitCodes.Internal;
        }

        SecurityIdentifier user;
        try
        {
            using var me = WindowsIdentity.GetCurrent();
            user = a.Get("--user") is string sid ? new SecurityIdentifier(sid) : me.User!;
        }
        catch (ArgumentException)
        {
            throw new ArgException("--user must be a SID such as S-1-5-21-...");
        }

        var server = new Server(user, a.GetInt("--auto-minutes", 10, 1, 240), a.GetInt("--notify-after", 5, 0, 3600),
            elevated, dev, testApproveAll);
        return await server.RunAsync();
    }

    async Task<int> RunAsync()
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        SetTitle("waiting");

        NamedPipeServerStream first;
        try
        {
            // FirstPipeInstance: if anybody already owns this pipe name, refuse to start
            // instead of sharing the name with them.
            first = CreatePipe(firstInstance: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"elevate-broker: pipe {PipeNames.For(_user)} already exists ({e.Message}).");
            Console.Error.WriteLine("Another broker is running, or some process is squatting on the pipe name.");
            if (!Console.IsInputRedirected)
            {
                Console.Error.WriteLine("Press any key to close.");
                Console.ReadKey(true);
            }
            return ExitCodes.Internal;
        }

        if (_notifyAfter > 0 && !_testApproveAll)
            _notifier = new Notifier();
        PrintBanner();
        _audit.Write(new AuditEntry { Event = "broker-start", Note = $"user {_user.Value}, elevated {_elevated}, dev {_dev}" });
        var accept = AcceptLoopAsync(first);
        await UiLoopAsync();
        _quit.Cancel();
        try { await accept; } catch (OperationCanceledException) { }
        _audit.Write(new AuditEntry { Event = "broker-stop" });
        _notifier?.Dispose();
        return 0;
    }

    NamedPipeServerStream CreatePipe(bool firstInstance)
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
        return NamedPipeServerStreamAcl.Create(PipeNames.For(_user), PipeDirection.InOut,
            NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte, options, 0, 0, security);
    }

    async Task AcceptLoopAsync(NamedPipeServerStream pipe)
    {
        while (true)
        {
            try
            {
                await pipe.WaitForConnectionAsync(_quit.Token);
            }
            catch (OperationCanceledException)
            {
                pipe.Dispose();
                return;
            }
            var connected = pipe;
            _ = Task.Run(() => HandleClientAsync(connected));
            while (true)
            {
                try
                {
                    pipe = CreatePipe(firstInstance: false);
                    break;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    Line(ConsoleColor.Red, $"Cannot create the next pipe instance: {e.Message}. Retrying.");
                    await Task.Delay(2000, _quit.Token);
                }
            }
        }
    }

    async Task HandleClientAsync(NamedPipeServerStream pipe)
    {
        await using var pipeScope = pipe;
        var conn = new Connection(pipe);
        try
        {
            var frame = await Frames.ReadAsync(pipe, _quit.Token);
            if (frame is not Frame f)
                return;

            if (f.Type == FrameType.Ping)
            {
                var status = new BrokerStatus
                {
                    Version = Program.Version,
                    Pid = Environment.ProcessId,
                    Elevated = _elevated,
                    Dev = _dev,
                    User = _user.Value,
                    AutoApproveUntil = AutoActive ? _autoUntil!.Value.ToString("HH:mm:ss") : null,
                    Queued = Volatile.Read(ref _queued),
                };
                await conn.SendAsync(FrameType.Pong, JsonSerializer.SerializeToUtf8Bytes(status, JsonCtx.Default.BrokerStatus));
                return;
            }
            if (f.Type != FrameType.Request)
            {
                await conn.ErrorAsync(ExitCodes.Internal, $"unexpected frame {f.Type}");
                return;
            }

            var req = JsonSerializer.Deserialize(f.Payload, JsonCtx.Default.RunRequest);
            if (req is null || string.IsNullOrWhiteSpace(req.Script) || string.IsNullOrWhiteSpace(req.Reason))
            {
                await conn.ErrorAsync(ExitCodes.Usage, "request needs a script and a reason");
                return;
            }
            req.ApprovalTimeoutSec = Math.Clamp(req.ApprovalTimeoutSec, 10, 3600);

            uint pid = Native.GetClientProcessId(pipe.SafePipeHandle);
            var pending = new Pending(Interlocked.Increment(ref _nextId), req, Native.DescribeProcessChain(pid), conn);

            // The client sends nothing more; a finished read means it went away.
            _ = Task.Run(async () =>
            {
                try
                {
                    var buf = new byte[256];
                    while (await pipe.ReadAsync(buf) > 0) { }
                }
                catch (Exception) { }
                pending.Gone.Cancel();
            });

            await conn.StatusAsync($"request #{pending.Id} is waiting for approval in the elevate-broker window");
            Interlocked.Increment(ref _queued);
            await _queue.Writer.WriteAsync(pending);
            await pending.Done.Task;
        }
        catch (Exception e)
        {
            try { await conn.ErrorAsync(ExitCodes.Internal, e.Message); } catch (Exception) { }
        }
    }

    bool AutoActive => _autoUntil is DateTime until && DateTime.Now < until;

    static bool KeyAvailable => !Console.IsInputRedirected && Console.KeyAvailable;

    async Task UiLoopAsync()
    {
        PrintIdle();
        bool wasAuto = AutoActive;
        while (true)
        {
            Pending? p;
            while (!_queue.Reader.TryRead(out p))
            {
                if (KeyAvailable)
                {
                    var key = KeyOf(Console.ReadKey(true));
                    if (key == ConsoleKey.Q)
                    {
                        Line(ConsoleColor.Yellow, "Quitting.");
                        return;
                    }
                    if (key == ConsoleKey.X && AutoActive)
                        StopAuto();
                }
                if (wasAuto && !AutoActive)
                {
                    _autoUntil = null;
                    Line(ConsoleColor.Yellow, "Auto-approve expired.");
                    PrintIdle();
                }
                wasAuto = AutoActive;
                await Task.Delay(100);
            }

            Interlocked.Decrement(ref _queued);
            bool quit = await ProcessAsync(p);
            if (quit)
            {
                while (_queue.Reader.TryRead(out var rest))
                {
                    await rest.Conn.ErrorAsync(ExitCodes.Denied, "broker was closed");
                    rest.Done.TrySetResult();
                }
                return;
            }
            PrintIdle();
            wasAuto = AutoActive;
        }
    }

    enum Decision { Approve, ApproveAll, Auto, Deny, Expired, Gone, Quit }

    async Task<bool> ProcessAsync(Pending p)
    {
        try
        {
            if (p.Gone.IsCancellationRequested)
            {
                Line(ConsoleColor.DarkGray, $"Request #{p.Id} skipped: the client disconnected while it was queued.");
                Log(p, "skipped-client-gone");
                return false;
            }

            PrintRequest(p);
            Decision d = _testApproveAll || AutoActive ? Decision.Auto : await PromptAsync(p);
            switch (d)
            {
                case Decision.Deny:
                    Line(ConsoleColor.Red, $"#{p.Id} denied.");
                    Log(p, "denied");
                    await p.Conn.ErrorAsync(ExitCodes.Denied, "denied by the user");
                    return false;
                case Decision.Expired:
                    Line(ConsoleColor.Red, $"#{p.Id} not approved within {p.Request.ApprovalTimeoutSec} s.");
                    Log(p, "expired");
                    await p.Conn.ErrorAsync(ExitCodes.Expired, "not approved in time");
                    return false;
                case Decision.Gone:
                    Line(ConsoleColor.DarkGray, $"#{p.Id} withdrawn: the client disconnected.");
                    Log(p, "client-gone");
                    return false;
                case Decision.Quit:
                    Log(p, "denied", "broker quit");
                    await p.Conn.ErrorAsync(ExitCodes.Denied, "denied; broker was closed");
                    return true;
            }

            if (d == Decision.Approve)
                Line(ConsoleColor.Green, $"#{p.Id} approved.");
            else if (d == Decision.ApproveAll)
            {
                _autoUntil = DateTime.Now.AddMinutes(_autoMinutes);
                Line(ConsoleColor.Yellow, $"Auto-approve ON until {_autoUntil:HH:mm:ss}. Press X to turn it off.");
            }
            else if (d == Decision.Auto)
                Line(ConsoleColor.Yellow, _testApproveAll ? "Approved by --test-approve-all (DEBUG)." : $"Auto-approved (until {_autoUntil:HH:mm:ss}).");

            Log(p, d == Decision.Approve ? "approved" : d == Decision.ApproveAll ? "approved-all" : "auto-approved");
            await RunApprovedAsync(p);
            return false;
        }
        finally
        {
            p.Done.TrySetResult();
        }
    }

    async Task<Decision> PromptAsync(Pending p)
    {
        SetTitle($"REQUEST #{p.Id}");
        lock (_consoleLock)
        {
            Console.Write('\a');
            Write(ConsoleColor.Green, "[Y]");
            Console.Write(" run   ");
            Write(ConsoleColor.Red, "[N]");
            Console.Write(" deny   ");
            Write(ConsoleColor.Yellow, "[A]");
            Console.Write($" run + auto-approve for {_autoMinutes} min   ");
            Write(ConsoleColor.DarkGray, "[Q]");
            Console.WriteLine(" deny + quit broker");
        }

        // Ignore anything typed before the request was on screen.
        while (KeyAvailable)
            Console.ReadKey(true);
        var armed = DateTime.UtcNow.AddMilliseconds(700);
        var deadline = DateTime.UtcNow.AddSeconds(p.Request.ApprovalTimeoutSec);
        var notifyAt = DateTime.UtcNow.AddSeconds(_notifyAfter);
        bool notified = false;
        try
        {
            while (true)
            {
                if (!notified && _notifier is not null && DateTime.UtcNow >= notifyAt)
                {
                    _notifier.Show($"elevate-broker: request #{p.Id} needs approval", Visible(p.Request.Reason, keepLineBreaks: false));
                    notified = true;
                }
                if (p.Gone.IsCancellationRequested)
                    return Decision.Gone;
                if (DateTime.UtcNow > deadline)
                    return Decision.Expired;
                if (KeyAvailable)
                {
                    var info = Console.ReadKey(true);
                    if (DateTime.UtcNow < armed)
                    {
                        Line(ConsoleColor.DarkYellow, $"Key {KeyName(info)} ignored: pressed right as the request appeared. Press it again.");
                    }
                    else
                    {
                        switch (KeyOf(info))
                        {
                            case ConsoleKey.Y: return Decision.Approve;
                            case ConsoleKey.N: return Decision.Deny;
                            case ConsoleKey.A: return Decision.ApproveAll;
                            case ConsoleKey.Q: return Decision.Quit;
                            default:
                                Line(ConsoleColor.DarkYellow, $"Key {KeyName(info)} does nothing. Y = run, N = deny, A = run + auto-approve, Q = deny + quit.");
                                break;
                        }
                    }
                }
                await Task.Delay(50);
            }
        }
        finally
        {
            if (notified)
                _notifier?.Clear();
            SetTitle("waiting");
        }
    }

    // Remote Desktop clients (e.g. Windows App on iPad) send typed characters as Unicode
    // packets: Key is ConsoleKey.Packet and only KeyChar holds the letter. Prefer the
    // character so Y/N/A/Q/K/X work there and follow the keyboard layout.
    static ConsoleKey KeyOf(ConsoleKeyInfo info)
    {
        char c = char.ToUpperInvariant(info.KeyChar);
        return c is >= 'A' and <= 'Z' ? ConsoleKey.A + (c - 'A') : info.Key;
    }

    static string KeyName(ConsoleKeyInfo info) =>
        !char.IsControl(info.KeyChar) && info.KeyChar != '\0' ? $"'{info.KeyChar}'" : info.Key.ToString();

    async Task RunApprovedAsync(Pending p)
    {
        SetTitle($"RUNNING #{p.Id}");
        await p.Conn.StatusAsync($"request #{p.Id} approved, running elevated");
        Line(ConsoleColor.DarkGray, "── output ── (K = kill, X = auto-approve off)");

        var stdoutDecoder = new UTF8Encoding(false).GetDecoder();
        var stderrDecoder = new UTF8Encoding(false).GetDecoder();
        using var kill = CancellationTokenSource.CreateLinkedTokenSource(p.Gone.Token);

        var run = Runner.RunAsync(p.Request.Script, p.Request.Cwd,
            async (buf, n) =>
            {
                Echo(stdoutDecoder, buf, n, error: false);
                await p.Conn.TrySendAsync(FrameType.Stdout, buf.AsMemory(0, n));
            },
            async (buf, n) =>
            {
                Echo(stderrDecoder, buf, n, error: true);
                await p.Conn.TrySendAsync(FrameType.Stderr, buf.AsMemory(0, n));
            },
            kill.Token);

        while (!run.IsCompleted)
        {
            if (KeyAvailable)
            {
                var info = Console.ReadKey(true);
                var key = KeyOf(info);
                if (key == ConsoleKey.K && !kill.IsCancellationRequested)
                {
                    Line(ConsoleColor.Red, "Killing the process tree.");
                    kill.Cancel();
                }
                else if (key == ConsoleKey.X && AutoActive)
                    StopAuto();
                else if (key is not (ConsoleKey.K or ConsoleKey.X))
                    Line(ConsoleColor.DarkYellow, $"Key {KeyName(info)} does nothing while a script runs. K = kill{(AutoActive ? ", X = auto-approve off" : "")}.");
            }
            await Task.WhenAny(run, Task.Delay(100));
        }

        Runner.Result r;
        try
        {
            r = await run;
        }
        catch (Exception e)
        {
            Line(ConsoleColor.Red, $"#{p.Id} could not run: {e.Message}");
            Log(p, "run-failed", e.Message);
            await p.Conn.ErrorAsync(ExitCodes.Internal, $"could not run: {e.Message}");
            return;
        }

        lock (_consoleLock)
            Console.WriteLine();
        string how = r.Killed ? (p.Gone.IsCancellationRequested ? "killed (client disconnected)" : "killed") : "finished";
        Line(r.ExitCode == 0 && !r.Killed ? ConsoleColor.Green : ConsoleColor.Red,
            $"#{p.Id} {how}, exit code {r.ExitCode}, {r.Duration.TotalSeconds:0.0} s");
        _audit.Write(new AuditEntry
        {
            Id = p.Id,
            Event = r.Killed ? "killed" : "finished",
            ExitCode = r.ExitCode,
            DurationMs = (long)r.Duration.TotalMilliseconds,
        });
        await p.Conn.TrySendAsync(FrameType.Exit, Frames.ExitPayload(r.ExitCode));
    }

    void StopAuto()
    {
        _autoUntil = null;
        Line(ConsoleColor.Yellow, "Auto-approve OFF.");
    }

    void Log(Pending p, string ev, string? note = null) => _audit.Write(new AuditEntry
    {
        Id = p.Id,
        Event = ev,
        Client = p.ClientChain,
        Cwd = p.Request.Cwd,
        Reason = p.Request.Reason,
        Source = p.Request.Source,
        Script = p.Request.Script,
        Note = note,
    });

    // ───────────── console output ─────────────

    void PrintBanner()
    {
        lock (_consoleLock)
        {
            Write(ConsoleColor.Cyan, $"elevate-broker {Program.Version}");
            Console.WriteLine($"   pid {Environment.ProcessId}   user {_user.Value}");
            if (!_elevated)
                Line(ConsoleColor.Red, "NOT ELEVATED (--dev): commands run with normal rights.");
            if (_testApproveAll)
                Line(ConsoleColor.Red, "DEBUG --test-approve-all: every request is approved without asking.");
            Console.WriteLine($"PowerShell: {Runner.PowerShellPath}");
            var dropped = Runner.DroppedPathEntries();
            if (dropped.Count > 0)
                Line(ConsoleColor.Yellow, $"PATH:       {dropped.Count} machine PATH entries inside the user profile are left out (user-writable).");
            Console.WriteLine($"Audit log:  {_audit.Path}");
            Console.WriteLine(_notifier is { Available: true }
                ? $"Notify:     Windows notification when a request waits {_notifyAfter} s"
                : "Notify:     off");
            Console.WriteLine();
        }
    }

    void PrintIdle()
    {
        SetTitle("waiting");
        var auto = AutoActive ? $"   AUTO-APPROVE until {_autoUntil:HH:mm:ss} (X = off)" : "";
        Line(ConsoleColor.DarkGray, $"Waiting for requests.  Q = quit{auto}");
    }

    void PrintRequest(Pending p)
    {
        var r = p.Request;
        lock (_consoleLock)
        {
            Console.WriteLine();
            Write(ConsoleColor.Cyan, new string('═', 72));
            Console.WriteLine();
            Write(ConsoleColor.Cyan, $" Request #{p.Id}");
            Console.WriteLine($"   {DateTime.Now:HH:mm:ss}   approval timeout {r.ApprovalTimeoutSec} s");
            Field("From", p.ClientChain);
            Field("Dir", r.Cwd);
            Field("Reason", r.Reason);
            Field("Source", r.Source);
            Write(ConsoleColor.DarkGray, new string('─', 72));
            Console.WriteLine();

            var lines = r.Script.Replace("\r\n", "\n").Split('\n');
            int width = lines.Length.ToString().Length;
            for (int i = 0; i < lines.Length; i++)
            {
                Write(ConsoleColor.DarkGray, $" {(i + 1).ToString().PadLeft(width)} │ ");
                WriteVisible(lines[i]);
                Console.WriteLine();
            }
            Write(ConsoleColor.DarkGray, new string('─', 72));
            Console.WriteLine();
        }
    }

    static void Field(string name, string value)
    {
        Write(ConsoleColor.DarkGray, $" {name,-7} ");
        WriteVisible(value);
        Console.WriteLine();
    }

    /// <summary>
    /// Writes text so that nothing in it can hide or rewrite what is on screen: control
    /// characters (ESC sequences, lone CR, backspace) and invisible or direction-changing
    /// Unicode characters are shown as visible markers instead.
    /// </summary>
    static void WriteVisible(string text)
    {
        var sb = new StringBuilder();
        foreach (var c in text)
        {
            string? marker = c switch
            {
                '\t' => null,
                _ when char.IsControl(c) => $"<{(int)c:X2}>",
                _ when IsInvisible(c) => $"<U+{(int)c:X4}>",
                _ => null,
            };
            if (marker is null)
            {
                sb.Append(c);
                continue;
            }
            Console.Write(sb.ToString());
            sb.Clear();
            Write(ConsoleColor.Magenta, marker);
        }
        Console.Write(sb.ToString());
    }

    static bool IsInvisible(char c) => (int)c is
        (>= 0x200B and <= 0x200F)   // zero-width spaces/joiners, LRM, RLM
        or (>= 0x202A and <= 0x202E) // bidi embeddings and overrides
        or (>= 0x2060 and <= 0x2069) // word joiner, invisible operators, bidi isolates
        or 0x00AD or 0x061C or 0x180E or 0xFEFF;

    /// <summary>Plain-text variant of <see cref="WriteVisible"/> for output and notifications.</summary>
    static string Visible(string text, bool keepLineBreaks)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            if (c == (char)9 || (keepLineBreaks && c is (char)10 or (char)13))
                sb.Append(c);
            else if (char.IsControl(c))
                sb.Append($"<{(int)c:X2}>");
            else if (IsInvisible(c))
                sb.Append($"<U+{(int)c:X4}>");
            else
                sb.Append(c);
        }
        return sb.ToString();
    }

    void Echo(Decoder decoder, byte[] buf, int n, bool error)
    {
        var chars = new char[decoder.GetCharCount(buf, 0, n)];
        decoder.GetChars(buf, 0, n, chars, 0);
        var text = Visible(new string(chars), keepLineBreaks: true);
        lock (_consoleLock)
        {
            if (error)
                Write(ConsoleColor.Red, text);
            else
                Console.Write(text);
        }
    }

    void Line(ConsoleColor color, string text)
    {
        lock (_consoleLock)
        {
            Write(color, text);
            Console.WriteLine();
        }
    }

    static void Write(ConsoleColor color, string text)
    {
        var old = Console.ForegroundColor;
        Console.ForegroundColor = color;
        Console.Write(text);
        Console.ForegroundColor = old;
    }

    void SetTitle(string state)
    {
        try { Console.Title = $"elevate-broker - {state}{(_dev ? " (DEV)" : "")}"; } catch (IOException) { }
    }

    sealed class Pending(int id, RunRequest request, string clientChain, Connection conn)
    {
        public int Id { get; } = id;
        public RunRequest Request { get; } = request;
        public string ClientChain { get; } = clientChain;
        public Connection Conn { get; } = conn;
        public CancellationTokenSource Gone { get; } = new();
        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}

/// <summary>Serialises writes of one client connection.</summary>
sealed class Connection(Stream stream)
{
    readonly SemaphoreSlim _lock = new(1, 1);

    public async Task SendAsync(FrameType type, ReadOnlyMemory<byte> payload)
    {
        await _lock.WaitAsync();
        try { await Frames.WriteAsync(stream, type, payload); }
        finally { _lock.Release(); }
    }

    /// <summary>Like SendAsync, but a client that already went away is not an error.</summary>
    public async Task TrySendAsync(FrameType type, ReadOnlyMemory<byte> payload)
    {
        try { await SendAsync(type, payload); }
        catch (Exception e) when (e is IOException or ObjectDisposedException) { }
    }

    public Task StatusAsync(string text) => TrySendAsync(FrameType.Status, Encoding.UTF8.GetBytes(text));

    public Task ErrorAsync(int code, string message) => TrySendAsync(FrameType.Error, Frames.ErrorPayload(code, message));
}

sealed class Audit
{
    readonly object _lock = new();
    public string Path { get; }

    public Audit(string dir)
    {
        Path = System.IO.Path.Combine(dir, "audit.jsonl");
        try { Directory.CreateDirectory(dir); } catch (Exception) { }
    }

    public void Write(AuditEntry e)
    {
        e.Time = DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:ss.fffzzz");
        var line = JsonSerializer.Serialize(e, JsonCtx.Readable.AuditEntry) + "\n";
        lock (_lock)
        {
            try { File.AppendAllText(Path, line, new UTF8Encoding(false)); }
            catch (Exception ex) { Console.Error.WriteLine($"audit log write failed: {ex.Message}"); }
        }
    }
}
