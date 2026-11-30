using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace Tf2MvmTracker.Services;

internal sealed class TrayIconHost : IDisposable
{
    private const int WmNull = 0x0000;
    private const int WmContextMenu = 0x007b;
    private const int WmLeftButtonDoubleClick = 0x0203;
    private const int WmRightButtonUp = 0x0205;
    private const int NinKeySelect = 0x0401;
    private const int TrayCallbackMessage = 0x8001;
    private const uint IconId = 1;
    private const uint OpenCommand = 1;
    private const uint ExitCommand = 2;
    private const uint NotifyAdd = 0;
    private const uint NotifyDelete = 2;
    private const uint NotifyModify = 1;
    private const uint NotifySetFocus = 3;
    private const uint NotifySetVersion = 4;
    private const uint NotifyVersion4 = 4;
    private const uint NotifyFlags = 0x0001 | 0x0002 | 0x0004 | 0x0080; // MESSAGE, ICON, TIP, SHOWTIP
    private const uint MenuFlags = 0x0002 | 0x0080 | 0x0100; // RIGHTBUTTON, NONOTIFY, RETURNCMD
    private static readonly uint NotifyDataSize = (uint)Marshal.SizeOf<NotifyIconData>();

    private readonly Action _open;
    private readonly Action _exit;
    private readonly HwndSource _window;
    private readonly nint _handle;
    private readonly nint _icon;
    private readonly bool _ownsIcon;
    private readonly string _tooltip;
    private readonly uint _taskbarCreated;
    private bool _version4;
    private bool _menuOpen;
    private bool _disposed;

    internal TrayIconHost(string tooltip, Action open, Action exit)
    {
        _open = open;
        _exit = exit;
        _tooltip = tooltip.Length > 127 ? tooltip[..127] : tooltip;
        _taskbarCreated = RegisterWindowMessage("TaskbarCreated");
        _window = new HwndSource(new HwndSourceParameters("Tf2MvmTracker.TrayIcon")
        {
            WindowStyle = unchecked((int)0x80000000), // WS_POPUP without WS_VISIBLE
            ExtendedWindowStyle = 0x00000080, // WS_EX_TOOLWINDOW
            Width = 0,
            Height = 0
        });
        _handle = _window.Handle;
        (_icon, _ownsIcon) = LoadTrayIcon();
        _window.AddHook(WindowProc);
        _window.Dispatcher.ShutdownStarted += OnShutdown;
        RegisterIcon();
    }

    internal bool IsRegistered { get; private set; }

    internal bool ShowNotification(string title, string message, bool isError)
    {
        if (_disposed || !IsRegistered)
            return false;
        var data = IconData();
        data.Flags = 0x10; // NIF_INFO
        data.InfoTitle = TruncateNotification(title, 63);
        data.Info = TruncateNotification(message, 255);
        data.InfoFlags = (isError ? 3u : 2u) | 0x10; // NIIF_ERROR or NIIF_WARNING, plus NIIF_NOSOUND
        return ShellNotifyIcon(NotifyModify, ref data);
    }

    internal static string TruncateNotification(string value, int limit)
    {
        if (limit <= 0)
            return "";
        value = value.Replace("\0", "");
        if (value.Length <= limit)
            return value;
        var end = limit - 1;
        if (end > 0 && char.IsHighSurrogate(value[end - 1]))
            end--;
        return value[..end] + "…";
    }

    private void RegisterIcon()
    {
        var data = IconData();
        IsRegistered = _icon != 0 && ShellNotifyIcon(NotifyAdd, ref data);
        _version4 = IsRegistered && ShellNotifyIcon(NotifySetVersion, ref data);
    }

    private NotifyIconData IconData() => new()
    {
        Size = NotifyDataSize,
        Window = _handle,
        Id = IconId,
        Flags = NotifyFlags,
        CallbackMessage = TrayCallbackMessage,
        Icon = _icon,
        Tip = _tooltip,
        Info = "",
        InfoTitle = "",
        Version = NotifyVersion4
    };

    private nint WindowProc(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (_disposed)
            return 0;

        if (_taskbarCreated != 0 && (uint)message == _taskbarCreated)
        {
            RegisterIcon();
            return 0;
        }

        if (message != TrayCallbackMessage || !IsRegistered)
            return 0;

        var packed = (ulong)(nuint)lParam;
        var id = _version4 ? (packed >> 16) & 0xffff : (ulong)(nuint)wParam;
        var notification = (int)(packed & 0xffff);
        if (id != IconId)
            return 0;

        if (notification is WmLeftButtonDoubleClick or NinKeySelect)
        {
            handled = true;
            _window.Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!_disposed)
                    _open();
            }));
        }
        else if (notification == (_version4 ? WmContextMenu : WmRightButtonUp))
        {
            handled = true;
            _window.Dispatcher.BeginInvoke(new Action(ShowMenu));
        }

        return 0;
    }

    private void ShowMenu()
    {
        if (_disposed || _menuOpen || !GetCursorPos(out var cursor))
            return;

        var menu = CreatePopupMenu();
        if (menu == 0)
            return;

        uint command;
        _menuOpen = true;
        try
        {
            if (!AppendMenu(menu, 0, OpenCommand, "打开记录器") ||
                !AppendMenu(menu, 0, ExitCommand, "退出"))
                return;

            SetForegroundWindow(_handle);
            command = TrackPopupMenuEx(menu, MenuFlags, cursor.X, cursor.Y, _handle, 0);
            // The Shell expects a posted message after tracking so subsequent menus dismiss normally.
            PostMessage(_handle, WmNull, 0, 0);
        }
        finally
        {
            DestroyMenu(menu);
            _menuOpen = false;
        }

        if (_disposed)
            return;
        if (command == OpenCommand)
            _open();
        else if (command == ExitCommand)
            _exit();
        else if (IsRegistered)
        {
            var data = IconData();
            ShellNotifyIcon(NotifySetFocus, ref data);
        }
    }

    private static (nint Handle, bool Owned) LoadTrayIcon()
    {
        var executable = Environment.ProcessPath;
        if (executable is not null && !Path.GetFileName(executable).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase) &&
            ExtractIconEx(executable, 0, 0, out var embeddedIcon, 1) != 0 && embeddedIcon != 0)
            return (embeddedIcon, true);

        var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico");
        if (File.Exists(iconPath))
        {
            const uint imageIcon = 1;
            const uint loadFromFile = 0x0010;
            var fileIcon = LoadImage(0, iconPath, imageIcon, GetSystemMetrics(49), GetSystemMetrics(50), loadFromFile);
            if (fileIcon != 0)
                return (fileIcon, true);
        }

        return (LoadIcon(0, 32512), false); // IDI_APPLICATION is shared by Windows.
    }

    private void OnShutdown(object? sender, EventArgs e) => Dispose();

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        if (IsRegistered)
        {
            var data = IconData();
            ShellNotifyIcon(NotifyDelete, ref data);
            IsRegistered = false;
        }

        _window.Dispatcher.ShutdownStarted -= OnShutdown;
        if (!_window.IsDisposed)
        {
            _window.RemoveHook(WindowProc);
            _window.Dispose();
        }
        if (_ownsIcon)
            DestroyIcon(_icon);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        internal uint Size;
        internal nint Window;
        internal uint Id;
        internal uint Flags;
        internal int CallbackMessage;
        internal nint Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] internal string Tip;
        internal uint State;
        internal uint StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] internal string Info;
        internal uint Version;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] internal string InfoTitle;
        internal uint InfoFlags;
        internal Guid Guid;
        internal nint BalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        internal int X;
        internal int Y;
    }

    [DllImport("shell32.dll", EntryPoint = "Shell_NotifyIconW", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShellNotifyIcon(uint message, ref NotifyIconData data);

    [DllImport("shell32.dll", EntryPoint = "ExtractIconExW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint ExtractIconEx(string file, int index, nint largeIcon, out nint smallIcon, uint count);

    [DllImport("user32.dll", EntryPoint = "RegisterWindowMessageW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint RegisterWindowMessage(string name);

    [DllImport("user32.dll")]
    private static extern nint CreatePopupMenu();

    [DllImport("user32.dll", EntryPoint = "AppendMenuW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AppendMenu(nint menu, uint flags, nuint item, string label);

    [DllImport("user32.dll")]
    private static extern uint TrackPopupMenuEx(nint menu, uint flags, int x, int y, nint window, nint parameters);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyMenu(nint menu);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out NativePoint point);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(nint window);

    [DllImport("user32.dll", EntryPoint = "PostMessageW", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(nint window, uint message, nint wParam, nint lParam);

    [DllImport("user32.dll", EntryPoint = "LoadImageW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint LoadImage(nint module, string path, uint type, int width, int height, uint flags);

    [DllImport("user32.dll", EntryPoint = "LoadIconW", ExactSpelling = true)]
    private static extern nint LoadIcon(nint module, nint resource);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(nint icon);
}
