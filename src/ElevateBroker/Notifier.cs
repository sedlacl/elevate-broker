using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace ElevateBroker;

/// <summary>Tells the user that a request waits for approval.</summary>
interface IRequestNotifier : IDisposable
{
    bool Available { get; }
    string Description { get; }
    void Show(string title, string text);
    void Clear();
}

/// <summary>
/// Linux and other terminals: ring the bell again. A terminal emulator turns that into a
/// sound, a flashing taskbar button or a tab marker; screen shows "Bell in window".
/// </summary>
sealed class BellNotifier : IRequestNotifier
{
    public bool Available => true;
    public string Description => "terminal bell";
    public void Show(string title, string text) => Console.Write('\a');
    public void Clear() { }
    public void Dispose() { }
}

/// <summary>
/// A notification-area icon whose balloon messages Windows 10/11 shows as toast
/// notifications. Clicking the toast or the icon brings the broker window to the front.
/// Runs its own message-only window on a background thread.
/// </summary>
[SupportedOSPlatform("windows")]
sealed unsafe partial class Notifier : IRequestNotifier
{
    const uint WM_DESTROY = 0x0002;
    const uint WM_CLOSE = 0x0010;
    const uint WM_LBUTTONUP = 0x0202;
    const uint WM_APP = 0x8000;
    const uint CallbackMessage = WM_APP + 1;
    const uint NIN_SELECT = 0x0400;
    const uint NIN_BALLOONUSERCLICK = 0x0405;
    const uint NIM_ADD = 0, NIM_MODIFY = 1, NIM_DELETE = 2, NIM_SETVERSION = 4;
    const uint NIF_MESSAGE = 0x1, NIF_ICON = 0x2, NIF_TIP = 0x4, NIF_INFO = 0x10;
    const uint NIIF_WARNING = 0x2;
    const uint NOTIFYICON_VERSION_4 = 4;
    const nint HWND_MESSAGE = -3;
    const int IDI_SHIELD = 32518;
    const uint MSGFLT_ALLOW = 1;
    const int SW_RESTORE = 9;
    const uint GA_ROOTOWNER = 3;

    static Notifier? s_instance;
    static uint s_taskbarCreated;

    readonly Thread _thread;
    readonly ManualResetEventSlim _ready = new();
    readonly nint _consoleWindow;
    nint _hwnd;
    nint _icon;

    public bool Available => _hwnd != 0;

    public string Description => "Windows notification";

    public Notifier()
    {
        s_instance = this;
        _consoleWindow = GetConsoleWindow();
        _thread = new Thread(MessageLoop) { IsBackground = true, Name = "notifier" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        _ready.Wait(TimeSpan.FromSeconds(5));
    }

    void MessageLoop()
    {
        try
        {
            var className = "elevate-broker-notifier";
            nint hInstance = GetModuleHandleW(null);
            fixed (char* cls = className)
            {
                var wc = new WNDCLASSEXW
                {
                    cbSize = (uint)sizeof(WNDCLASSEXW),
                    lpfnWndProc = &WndProc,
                    hInstance = hInstance,
                    lpszClassName = cls,
                };
                if (RegisterClassExW(&wc) == 0)
                    return;
                _hwnd = CreateWindowExW(0, cls, cls, 0, 0, 0, 0, 0, HWND_MESSAGE, 0, hInstance, 0);
            }
            if (_hwnd == 0)
                return;

            // Explorer runs non-elevated; let its callbacks through to this elevated window.
            s_taskbarCreated = RegisterWindowMessageW("TaskbarCreated");
            ChangeWindowMessageFilterEx(_hwnd, CallbackMessage, MSGFLT_ALLOW, 0);
            ChangeWindowMessageFilterEx(_hwnd, s_taskbarCreated, MSGFLT_ALLOW, 0);

            _icon = LoadIconW(0, IDI_SHIELD);
            AddIcon();
        }
        finally
        {
            _ready.Set();
        }

        MSG msg;
        while (GetMessageW(&msg, 0, 0, 0) > 0)
        {
            TranslateMessage(&msg);
            DispatchMessageW(&msg);
        }
    }

    void AddIcon()
    {
        var data = NewData(NIF_MESSAGE | NIF_ICON | NIF_TIP);
        data.uCallbackMessage = CallbackMessage;
        data.hIcon = _icon;
        Copy("elevate-broker", data.szTip, 128);
        Shell_NotifyIconW(NIM_ADD, &data);
        data.uVersion = NOTIFYICON_VERSION_4;
        Shell_NotifyIconW(NIM_SETVERSION, &data);
    }

    NOTIFYICONDATAW NewData(uint flags) => new()
    {
        cbSize = (uint)sizeof(NOTIFYICONDATAW),
        hWnd = _hwnd,
        uID = 1,
        uFlags = flags,
    };

    /// <summary>Shows a toast. Safe to call from any thread.</summary>
    public void Show(string title, string text)
    {
        if (_hwnd == 0)
            return;
        var data = NewData(NIF_INFO);
        Copy(title, data.szInfoTitle, 64);
        Copy(text, data.szInfo, 256);
        data.dwInfoFlags = NIIF_WARNING;
        Shell_NotifyIconW(NIM_MODIFY, &data);
    }

    /// <summary>Removes a balloon that is still showing.</summary>
    public void Clear()
    {
        if (_hwnd == 0)
            return;
        var data = NewData(NIF_INFO);
        Shell_NotifyIconW(NIM_MODIFY, &data);
    }

    void BringConsoleToFront()
    {
        if (_consoleWindow == 0)
            return;
        // In Windows Terminal the console window is a hidden pseudo window owned by the
        // terminal window; the root owner is the window the user sees.
        var target = GetAncestor(_consoleWindow, GA_ROOTOWNER);
        if (target == 0)
            target = _consoleWindow;
        if (IsIconic(target))
            ShowWindow(target, SW_RESTORE);
        SetForegroundWindow(target);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static nint WndProc(nint hwnd, uint msg, nint wParam, nint lParam)
    {
        var self = s_instance;
        if (self is not null)
        {
            if (msg == CallbackMessage)
            {
                uint ev = (uint)(lParam & 0xFFFF);
                if (ev is NIN_BALLOONUSERCLICK or NIN_SELECT or WM_LBUTTONUP)
                    self.BringConsoleToFront();
                return 0;
            }
            if (msg == s_taskbarCreated && s_taskbarCreated != 0)
            {
                self.AddIcon();
                return 0;
            }
            if (msg == WM_CLOSE)
            {
                DestroyWindow(hwnd);
                return 0;
            }
            if (msg == WM_DESTROY)
            {
                PostQuitMessage(0);
                return 0;
            }
        }
        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    public void Dispose()
    {
        if (_hwnd == 0)
            return;
        var data = NewData(0);
        Shell_NotifyIconW(NIM_DELETE, &data);
        PostMessageW(_hwnd, WM_CLOSE, 0, 0);
        _thread.Join(TimeSpan.FromSeconds(2));
        _hwnd = 0;
    }

    static void Copy(string text, char* dest, int capacity)
    {
        int n = Math.Min(text.Length, capacity - 1);
        for (int i = 0; i < n; i++)
            dest[i] = text[i];
        dest[n] = '\0';
    }

    [StructLayout(LayoutKind.Sequential)]
    struct NOTIFYICONDATAW
    {
        public uint cbSize;
        public nint hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public nint hIcon;
        public fixed char szTip[128];
        public uint dwState;
        public uint dwStateMask;
        public fixed char szInfo[256];
        public uint uVersion;
        public fixed char szInfoTitle[64];
        public uint dwInfoFlags;
        public Guid guidItem;
        public nint hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct WNDCLASSEXW
    {
        public uint cbSize;
        public uint style;
        public delegate* unmanaged[Stdcall]<nint, uint, nint, nint, nint> lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public nint hInstance;
        public nint hIcon;
        public nint hCursor;
        public nint hbrBackground;
        public char* lpszMenuName;
        public char* lpszClassName;
        public nint hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct MSG
    {
        public nint hwnd;
        public uint message;
        public nint wParam;
        public nint lParam;
        public uint time;
        public int ptX;
        public int ptY;
        public uint lPrivate;
    }

    [LibraryImport("shell32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool Shell_NotifyIconW(uint message, NOTIFYICONDATAW* data);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint GetModuleHandleW(string? name);

    [LibraryImport("kernel32.dll")]
    private static partial nint GetConsoleWindow();

    [LibraryImport("user32.dll")]
    private static partial ushort RegisterClassExW(WNDCLASSEXW* wc);

    [LibraryImport("user32.dll")]
    private static partial nint CreateWindowExW(uint exStyle, char* className, char* windowName, uint style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint RegisterWindowMessageW(string name);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ChangeWindowMessageFilterEx(nint hwnd, uint message, uint action, nint changeFilterStruct);

    [LibraryImport("user32.dll")]
    private static partial nint LoadIconW(nint instance, nint iconName);

    [LibraryImport("user32.dll")]
    private static partial int GetMessageW(MSG* msg, nint hwnd, uint min, uint max);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool TranslateMessage(MSG* msg);

    [LibraryImport("user32.dll")]
    private static partial nint DispatchMessageW(MSG* msg);

    [LibraryImport("user32.dll")]
    private static partial nint DefWindowProcW(nint hwnd, uint msg, nint wParam, nint lParam);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyWindow(nint hwnd);

    [LibraryImport("user32.dll")]
    private static partial void PostQuitMessage(int exitCode);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PostMessageW(nint hwnd, uint msg, nint wParam, nint lParam);

    [LibraryImport("user32.dll")]
    private static partial nint GetAncestor(nint hwnd, uint flags);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ShowWindow(nint hwnd, int cmd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsIconic(nint hwnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(nint hwnd);
}
