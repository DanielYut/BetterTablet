using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using BetterTablet.Core;

namespace BetterTablet.UI
{
    /// <summary>
    /// System tray icon on plain Win32: Shell_NotifyIcon, a hidden window for its messages and a native popup menu
    /// (dark when Windows is). Replaces WinForms' NotifyIcon, which loaded WinForms and GDI+ (~5 MB private,
    /// ~16 MB working set) just for an icon and a menu.
    /// </summary>
    public sealed class TrayIcon : IDisposable
    {
        /// <summary>A menu entry; <c>Text == null</c> is a separator.</summary>
        public sealed record Item(string Text, Action OnClick = null, Func<bool> IsChecked = null);

        /// <summary>Left click (or Enter / Space on the icon).</summary>
        public event Action Activated;

        private const int WM_TRAY = 0x8000 + 1; // WM_APP + 1
        private const int WM_CONTEXTMENU = 0x007B, NIN_SELECT = 0x0400, NIN_KEYSELECT = 0x0401;
        private const int NIM_ADD = 0, NIM_MODIFY = 1, NIM_DELETE = 2, NIM_SETVERSION = 4;
        private const int NIF_MESSAGE = 0x1, NIF_ICON = 0x2, NIF_TIP = 0x4, NIF_INFO = 0x10, NIF_SHOWTIP = 0x80;
        private const int NIIF_INFO = 0x1;
        private const int NOTIFYICON_VERSION_4 = 4;

        private static readonly int WM_TASKBARCREATED = RegisterWindowMessageW("TaskbarCreated");

        private readonly IReadOnlyList<Item> _menu;
        private readonly WndProc _wndProc; // kept alive: Windows calls it
        private readonly IntPtr _hwnd;
        private IntPtr _icon;
        private bool _iconOwned;
        private string _tip = "BetterTablet";
        private bool _disposed;

        public TrayIcon(IReadOnlyList<Item> menu)
        {
            _menu = menu;
            _wndProc = OnMessage;
            var hInstance = GetModuleHandleW(null);
            var wc = new WNDCLASSEXW
            {
                cbSize = Marshal.SizeOf<WNDCLASSEXW>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
                hInstance = hInstance,
                lpszClassName = "BetterTablet.Tray",
            };
            RegisterClassExW(ref wc); // fails harmlessly if already registered in this process
            // A hidden top-level window (not message-only: the menu needs a window that can take the foreground).
            _hwnd = CreateWindowExW(0x80 /* WS_EX_TOOLWINDOW */, "BetterTablet.Tray", "BetterTablet", unchecked((int)0x80000000) /* WS_POPUP */,
                                    0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, hInstance, IntPtr.Zero);
            UseDarkMenus(_hwnd);
            _icon = LoadAppIcon(out _iconOwned);
            Add();
        }

        public string Text
        {
            get => _tip;
            set
            {
                value ??= "";
                if (value.Length > 127) value = value[..127];
                if (value == _tip) return;
                _tip = value;
                var d = NewData(NIF_TIP | NIF_SHOWTIP);
                Shell_NotifyIconW(NIM_MODIFY, ref d);
            }
        }

        /// <summary>A notification (Windows shows it as a toast).</summary>
        public void ShowBalloon(string title, string text)
        {
            var d = NewData(NIF_INFO);
            d.szInfoTitle = title.Length > 63 ? title[..63] : title;
            d.szInfo = text.Length > 255 ? text[..255] : text;
            d.dwInfoFlags = NIIF_INFO;
            Shell_NotifyIconW(NIM_MODIFY, ref d);
        }

        private void Add()
        {
            var d = NewData(NIF_MESSAGE | NIF_ICON | NIF_TIP | NIF_SHOWTIP);
            if (!Shell_NotifyIconW(NIM_ADD, ref d))
            {
                Log.Write("無法加入系統匣圖示（工作列還沒準備好時，等它出現會自動再加）");
                return;
            }
            d.uVersion = NOTIFYICON_VERSION_4;
            Shell_NotifyIconW(NIM_SETVERSION, ref d);
        }

        private NOTIFYICONDATAW NewData(int flags) => new()
        {
            cbSize = Marshal.SizeOf<NOTIFYICONDATAW>(),
            hWnd = _hwnd,
            uID = 1,
            uFlags = flags,
            uCallbackMessage = WM_TRAY,
            hIcon = _icon,
            szTip = _tip,
            szInfo = "",
            szInfoTitle = "",
        };

        private IntPtr OnMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam)
        {
            try
            {
                if (msg == WM_TRAY)
                {
                    int ev = (int)((long)lParam & 0xFFFF);
                    if (ev == NIN_SELECT || ev == NIN_KEYSELECT) Activated?.Invoke();
                    else if (ev == WM_CONTEXTMENU) ShowMenu();
                    return IntPtr.Zero;
                }
                if (msg == WM_TASKBARCREATED && WM_TASKBARCREATED != 0)
                {
                    Add(); // Explorer restarted: the icon has to be added again
                    return IntPtr.Zero;
                }
            }
            catch (Exception e)
            {
                Log.Write("系統匣錯誤：" + e.Message);
            }
            return DefWindowProcW(hwnd, msg, wParam, lParam);
        }

        private void ShowMenu()
        {
            IntPtr menu = CreatePopupMenu();
            try
            {
                for (int i = 0; i < _menu.Count; i++)
                {
                    var item = _menu[i];
                    if (item.Text == null) AppendMenuW(menu, 0x800 /* MF_SEPARATOR */, IntPtr.Zero, null);
                    else AppendMenuW(menu, item.IsChecked?.Invoke() == true ? 0x8 /* MF_CHECKED */ : 0, (IntPtr)(i + 1), item.Text);
                }
                GetCursorPos(out var pt);
                SetForegroundWindow(_hwnd); // so the menu closes when clicking elsewhere
                int cmd = TrackPopupMenuEx(menu, 0x100 /* TPM_RETURNCMD */ | 0x80 /* TPM_NONOTIFY */ | 0x2 /* TPM_RIGHTBUTTON */,
                                           pt.X, pt.Y, _hwnd, IntPtr.Zero);
                PostMessageW(_hwnd, 0 /* WM_NULL */, IntPtr.Zero, IntPtr.Zero);
                if (cmd > 0 && cmd <= _menu.Count) _menu[cmd - 1].OnClick?.Invoke();
            }
            finally
            {
                DestroyMenu(menu);
            }
        }

        /// <summary>The exe's own icon (resource 32512) at the tray's size, crisp at any DPI.</summary>
        private static IntPtr LoadAppIcon(out bool owned)
        {
            int size = GetSystemMetrics(49 /* SM_CXSMICON */);
            var h = LoadImageW(GetModuleHandleW(null), (IntPtr)32512, 1 /* IMAGE_ICON */, size, size, 0);
            owned = h != IntPtr.Zero;
            return owned ? h : LoadImageW(IntPtr.Zero, (IntPtr)32512 /* IDI_APPLICATION */, 1, size, size, 0x8000 /* LR_SHARED */);
        }

        /// <summary>Let native menus follow Windows' dark mode (uxtheme exports by ordinal, Windows 10 1903+).</summary>
        private static void UseDarkMenus(IntPtr hwnd)
        {
            if (Environment.OSVersion.Version.Build < 18362) return;
            try
            {
                IntPtr ux = LoadLibraryW("uxtheme.dll");
                if (ux == IntPtr.Zero) return;
                IntPtr setMode = GetProcAddress(ux, (IntPtr)135);   // SetPreferredAppMode
                IntPtr allowWnd = GetProcAddress(ux, (IntPtr)133);  // AllowDarkModeForWindow
                IntPtr flush = GetProcAddress(ux, (IntPtr)136);     // FlushMenuThemes
                if (setMode != IntPtr.Zero) Marshal.GetDelegateForFunctionPointer<IntFn>(setMode)(1 /* AllowDark */);
                if (allowWnd != IntPtr.Zero) Marshal.GetDelegateForFunctionPointer<WndBoolFn>(allowWnd)(hwnd, true);
                if (flush != IntPtr.Zero) Marshal.GetDelegateForFunctionPointer<VoidFn>(flush)();
            }
            catch
            {
                // cosmetic only
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            var d = NewData(0);
            Shell_NotifyIconW(NIM_DELETE, ref d);
            if (_icon != IntPtr.Zero && _iconOwned) DestroyIcon(_icon);
            _icon = IntPtr.Zero;
            if (_hwnd != IntPtr.Zero) DestroyWindow(_hwnd);
        }

        // ---------------- Win32 ----------------
        private delegate IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate int IntFn(int value);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate bool WndBoolFn(IntPtr hwnd, bool allow);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate void VoidFn();

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WNDCLASSEXW
        {
            public int cbSize;
            public int style;
            public IntPtr lpfnWndProc;
            public int cbClsExtra;
            public int cbWndExtra;
            public IntPtr hInstance;
            public IntPtr hIcon;
            public IntPtr hCursor;
            public IntPtr hbrBackground;
            public string lpszMenuName;
            public string lpszClassName;
            public IntPtr hIconSm;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct NOTIFYICONDATAW
        {
            public int cbSize;
            public IntPtr hWnd;
            public int uID;
            public int uFlags;
            public int uCallbackMessage;
            public IntPtr hIcon;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
            public int dwState;
            public int dwStateMask;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
            public int uVersion;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
            public int dwInfoFlags;
            public Guid guidItem;
            public IntPtr hBalloonIcon;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT { public int X, Y; }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern bool Shell_NotifyIconW(int message, ref NOTIFYICONDATAW data);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int RegisterWindowMessageW(string name);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern ushort RegisterClassExW(ref WNDCLASSEXW wc);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateWindowExW(int exStyle, string className, string title, int style, int x, int y, int w, int h,
                                                     IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
        [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern IntPtr DefWindowProcW(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")] private static extern IntPtr CreatePopupMenu();
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool AppendMenuW(IntPtr menu, int flags, IntPtr id, string text);
        [DllImport("user32.dll")] private static extern bool DestroyMenu(IntPtr menu);
        [DllImport("user32.dll")] private static extern int TrackPopupMenuEx(IntPtr menu, int flags, int x, int y, IntPtr hwnd, IntPtr tpm);
        [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT pt);
        [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern bool PostMessageW(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr LoadImageW(IntPtr instance, IntPtr name, int type, int cx, int cy, int flags);
        [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr icon);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandleW(string name);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr LoadLibraryW(string name);
        [DllImport("kernel32.dll")] private static extern IntPtr GetProcAddress(IntPtr module, IntPtr ordinal);
    }
}
