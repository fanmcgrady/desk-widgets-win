using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using DeskWidgets.Services;
using DesktopBox;
using Markdig;
using Microsoft.Web.WebView2.Core;
using DrawingColor = System.Drawing.Color;
using DrawingIcon = System.Drawing.Icon;
using DrawingPoint = System.Drawing.Point;
using MediaBrush = System.Windows.Media.Brush;
using MediaBrushes = System.Windows.Media.Brushes;
using MediaColor = System.Windows.Media.Color;
using Microsoft.Win32;
using WpfButton = System.Windows.Controls.Button;
using WpfCursors = System.Windows.Input.Cursors;
using WpfHorizontalAlignment = System.Windows.HorizontalAlignment;
using WinForms = System.Windows.Forms;

namespace DeskWidgets;

public partial class MainWindow
{
    // ----- multi-monitor dock (physical pixels + MoveWindow) -----
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool MoveWindow(IntPtr hWnd, int x, int y, int nWidth, int nHeight, bool bRepaint);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

    private delegate IntPtr LowLevelMouseProc(int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", EntryPoint = "SetWindowsHookEx", SetLastError = true)]
    private static extern IntPtr SetWindowsHookExMouse(int idHook, LowLevelMouseProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    [StructLayout(LayoutKind.Sequential)]
    private struct KbdLlHookStruct
    {
        public uint VkCode;
        public uint ScanCode;
        public uint Flags;
        public uint Time;
        public IntPtr DwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MsLlHookStruct
    {
        public NativePoint Pt;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public IntPtr DwExtraInfo;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern IntPtr SetFocus(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

    private const uint KeyeventfKeyup = 0x0002;
    private const byte VkW = 0x57;

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out NativeRect lpRect);

    [DllImport("user32.dll")]
    private static extern bool IsZoomed(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, System.Text.StringBuilder lpClassName, int nMaxCount);

    private delegate bool EnumChildProc(IntPtr hwnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumChildWindows(IntPtr hwndParent, EnumChildProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hWnd, out NativeRect lpRect);

    [DllImport("user32.dll")]
    private static extern bool ClientToScreen(IntPtr hWnd, ref NativePoint lpPoint);

    private const uint WmMouseWheel = 0x020A;
    /// <summary>Windows 滚轮一格。Chromium 收到后按系统「一次滚动行数」换算，并做和鼠标相同的滑动。</summary>
    private const int WheelDeltaUnit = 120;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(NativePoint pt, uint dwFlags);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    private static WinForms.Screen PickDefaultDockScreen()
    {
        // 始终停在 Windows 主屏幕右侧，不跟扩展屏
        foreach (var s in WinForms.Screen.AllScreens)
        {
            if (s.Primary) return s;
        }
        return WinForms.Screen.PrimaryScreen ?? WinForms.Screen.AllScreens[0];
    }

    private static WinForms.Screen? ResolveScreen(WinForms.Screen? screen)
    {
        if (screen == null) return null;
        foreach (var s in WinForms.Screen.AllScreens)
        {
            if (s.DeviceName == screen.DeviceName) return s;
        }
        return null;
    }

    /// <summary>WPF 当前把 DIP 换成像素的比例。还没有视觉树时退回调用方给的比例。</summary>
    private double WpfDeviceScale(double fallback)
    {
        var src = PresentationSource.FromVisual(this);
        var m = src?.CompositionTarget?.TransformToDevice.M11 ?? 0;
        return m > 0.01 ? m : fallback;
    }

    private static double DpiScale(WinForms.Screen screen)
    {
        var c = new NativePoint
        {
            X = screen.Bounds.Left + screen.Bounds.Width / 2,
            Y = screen.Bounds.Top + screen.Bounds.Height / 2,
        };
        var mon = MonitorFromPoint(c, 2); // MONITOR_DEFAULTTONEAREST
        if (mon != IntPtr.Zero && GetDpiForMonitor(mon, 0, out uint dpiX, out _) == 0 && dpiX > 0)
            return dpiX / 96.0;
        return 1.0;
    }

    private static WinForms.Screen? ScreenNearLeftEdge(DrawingPoint mouse)
    {
        foreach (var s in WinForms.Screen.AllScreens)
        {
            var scale = DpiScale(s);
            var hit = Math.Max(6, (int)Math.Ceiling(EdgeHitDip * scale));
            var wa = s.WorkingArea;
            if (mouse.X >= wa.Left - 2 && mouse.X <= wa.Left + hit
                && mouse.Y >= wa.Top && mouse.Y <= wa.Bottom)
                return s;
        }
        return null;
    }

    /// <summary>
    /// 贴边展开只在「桌面」时生效：前台是桌面/任务栏才允许。
    /// 其它窗口（浏览器、IDE 等）在前台时不贴边唤出；托盘 / 双击 Ctrl 仍可开。
    /// </summary>
    private bool ShouldSuppressEdgeExpand(WinForms.Screen screen)
    {
        _ = screen;
        EnsureHwnd();
        var self = new WindowInteropHelper(this).Handle;
        var fg = GetForegroundWindow();
        if (fg == IntPtr.Zero || fg == self) return false;

        var cls = new System.Text.StringBuilder(64);
        if (GetClassName(fg, cls, cls.Capacity) <= 0) return true;
        var name = cls.ToString();
        // 只有桌面墙纸层 / 任务栏算「在桌面」
        return name is not ("Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd");
    }

    private void EnsureHwnd()
    {
        var helper = new WindowInteropHelper(this);
        if (helper.Handle == IntPtr.Zero)
            helper.EnsureHandle();
    }

    private double ActivePanelWidthDip => _tab switch
    {
        TabMode.Cyber or TabMode.Read => WideReadingWidthDip(),
        // 邮件 / 大模型 / 文件整页加宽；笔记可选手动加宽
        TabMode.Mail => PanelWidthMailDip,
        TabMode.Agent => PanelWidthMailDip,
        TabMode.Note when _noteWide => PanelWidthMailDip,
        TabMode.File => PanelWidthFileDip,
        _ => PanelWidthDip,
    };

    /// <summary>网安 / 读书：从左缘向右铺满当前屏工作区。</summary>
    private double WideReadingWidthDip()
    {
        var screen = ResolveScreen(_dockScreen)
                     ?? WinForms.Screen.PrimaryScreen
                     ?? PickDefaultDockScreen();
        return Math.Max(PanelWidthMailDip, screen.WorkingArea.Width / DpiScale(screen));
    }

    private double CapPanelWidthDip(WinForms.Screen screen, double dipW)
    {
        // 网安/读书允许满屏；其它页签仍限制约 55%，避免占满笔记本
        if (_tab is TabMode.Cyber or TabMode.Read)
            return dipW;
        var maxDip = screen.WorkingArea.Width / DpiScale(screen) * 0.55;
        return dipW > maxDip ? Math.Max(PanelWidthDip, maxDip) : dipW;
    }

    private void PlaceOnScreen(WinForms.Screen screen, bool expanded)
    {
        _dockScreen = screen;
        EnsureHwnd();
        var hwnd = new WindowInteropHelper(this).Handle;
        var scale = DpiScale(screen);
        var wpfScale = WpfDeviceScale(scale);
        // 收起时只留 1 像素在主屏左缘内侧。
        var dipW = expanded ? CapPanelWidthDip(screen, ActivePanelWidthDip) : 1.0 / scale;
        var widthPx = expanded ? Math.Max(1, (int)Math.Round(dipW * scale)) : 1;
        var wa = screen.WorkingArea;
        var x = wa.Left;
        var y = wa.Top;
        var h = Math.Max(1, wa.Height);
        dipW = widthPx / wpfScale;

        // 坐标未变则跳过 MoveWindow，减少投屏时闪跳
        if (x == _lastPlaceX && y == _lastPlaceY && widthPx == _lastPlaceW && h == _lastPlaceH
            && Math.Abs(Width - dipW) < 0.5)
        {
            if (expanded) Show();
            else Hide();
            return;
        }

        _lastPlaceX = x;
        _lastPlaceY = y;
        _lastPlaceW = widthPx;
        _lastPlaceH = h;

        // 宽高按这块屏的像素来，再换成 WPF 正在用的比例，避免 200% 和 125% 叠在一起把窗口撑大
        // MaxWidth 锁死窄栏：邮件 HTML / WebView2 内容最小宽常把窗口撑到 560+
        Width = dipW;
        MaxWidth = expanded && _tab is not (TabMode.Cyber or TabMode.Read)
            ? dipW
            : double.PositiveInfinity;
        Height = h / wpfScale;
        MoveWindow(hwnd, x, y, widthPx, h, true);
        if (expanded)
        {
            Show();
        }
        else
        {
            Hide();
        }
    }

    private void PlaceExpanded()
    {
        var prevW = _lastPlaceW;
        var screen = ResolveScreen(_dockScreen)
                     ?? WinForms.Screen.PrimaryScreen
                     ?? PickDefaultDockScreen();
        PlaceOnScreen(screen, expanded: true);
        // 网安满屏 → 窄页签：窗口骤缩后鼠标常落在新边界外，会被 EdgeTimer 当成离开而收起
        if (!_pinned && prevW > 0 && _lastPlaceW > 0 && _lastPlaceW < prevW - 40)
        {
            _dock.BeginAwaitEnter();
        }
    }

    private void PlaceCollapsed()
    {
        var screen = ResolveScreen(_dockScreen)
                     ?? WinForms.Screen.PrimaryScreen
                     ?? PickDefaultDockScreen();
        PlaceOnScreen(screen, expanded: false);
    }

    private void Expand()
    {
        _expanded = true;
        PlaceExpanded();
        Activate();
        Topmost = true;
        RegisterTabHotkeys();
        SyncEdgeTimerInterval();
        // 首次/每次展开都清输入焦点，保证 Alt+数字走热键而不是进 NoteEdit
        ScheduleShellFocusReclaim();
    }

    /// <summary>托盘 / 菜单唤起：展开后等鼠标进侧栏再启用自动收起。</summary>
    private void ExpandFromTray()
    {
        _dock.BeginAwaitEnter();
        Expand();
    }

    /// <summary>连按两下 Ctrl：展开侧栏。已经展开则置顶。</summary>
    private void WakeFromHotkey()
    {
        _lastCtrlTapUtc = DateTime.MinValue;
        if (_expanded)
        {
            Activate();
            Topmost = true;
            ScheduleShellFocusReclaim();
            return;
        }
        ExpandFromTray();
        ScheduleShellFocusReclaim();
    }

    /// <summary>
    /// 把键盘焦点收回壳层（立刻 + Input + ContextIdle），盖过 NoteEdit/AgentInput/WebView 抢焦点。
    /// activate：打开网安详情后顺带 Activate，避免还要点一下窗体。
    /// </summary>
    private void ScheduleShellFocusReclaim(bool activate = false, Func<bool>? when = null)
    {
        void Once()
        {
            try
            {
                if (when != null && !when()) return;
                if (activate && _expanded) Activate();
                // 刚要求聚焦大模型或文件搜索时，不要把焦点收走
                if (ShouldKeepAgentInputFocus())
                {
                    FocusAgentInputCore();
                    return;
                }
                if (ShouldKeepFileInputFocus())
                {
                    FocusFileSearchCore();
                    return;
                }
                BlurInputFocus();
            }
            catch { /* ignore */ }
        }

        Once();
        _ = Dispatcher.BeginInvoke(Once, DispatcherPriority.Input);
        _ = Dispatcher.BeginInvoke(Once, DispatcherPriority.ContextIdle);
    }

    private void RegisterWakeHotkey()
    {
        EnsureHwnd();
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        _hwndSource = HwndSource.FromHwnd(hwnd);
        _hwndSource?.AddHook(WndProc);

        InstallKeyboardHook();
        InstallMouseHook();
        UpdateTrayHotkeyTip();
    }

    private void InstallKeyboardHook()
    {
        if (_keyboardHookInstalled) return;
        _keyboardProc = KeyboardHookCallback;
        using var proc = Process.GetCurrentProcess();
        using var mod = proc.MainModule;
        var hMod = GetModuleHandle(mod?.ModuleName);
        _keyboardHook = SetWindowsHookEx(WhKeyboardLl, _keyboardProc, hMod, 0);
        _keyboardHookInstalled = _keyboardHook != IntPtr.Zero;
    }

    private void UninstallKeyboardHook()
    {
        if (_keyboardHook != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_keyboardHook);
            _keyboardHook = IntPtr.Zero;
        }
        _keyboardProc = null;
        _keyboardHookInstalled = false;
        UninstallMouseHook();
        _ctrlHeld = false;
        _ctrlChorded = false;
        _lastCtrlTapUtc = DateTime.MinValue;
        _altSpaceHeld = false;
        _ctrlSpaceHeld = false;
    }

    private void InstallMouseHook()
    {
        if (_mouseHookInstalled) return;
        _mouseProc = MouseHookCallback;
        using var proc = Process.GetCurrentProcess();
        using var mod = proc.MainModule;
        var hMod = GetModuleHandle(mod?.ModuleName);
        _mouseHook = SetWindowsHookExMouse(WhMouseLl, _mouseProc, hMod, 0);
        _mouseHookInstalled = _mouseHook != IntPtr.Zero;
    }

    private void UninstallMouseHook()
    {
        if (_mouseHook != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_mouseHook);
            _mouseHook = IntPtr.Zero;
        }
        _mouseProc = null;
        _mouseHookInstalled = false;
    }

    /// <summary>
    /// 鼠标侧键回退。WebView 会自己当成浏览器后退，所以在钩子里吞掉：
    /// 笔记页打开记事本；网安页下一篇；阅读邮件时返回列表。
    /// </summary>
    private IntPtr MouseHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            var msg = wParam.ToInt32();
            // 点到侧栏外立刻收起（不吞点击，其它程序照常收到）
            if (msg is WmLButtonDown or WmRButtonDown or WmMButtonDown)
            {
                if (_expanded && !_pinned && !_dock.AwaitingEnter && !_powerSuspended)
                {
                    var info = Marshal.PtrToStructure<MsLlHookStruct>(lParam);
                    var pt = new DrawingPoint(info.Pt.X, info.Pt.Y);
                    if (!IsPointOverExpandedPanel(pt))
                    {
                        _ = Dispatcher.BeginInvoke(() =>
                        {
                            if (_expanded && !_pinned) Collapse();
                        }, DispatcherPriority.Send);
                    }
                }
            }
            else if (msg is WmXButtonDown or WmXButtonUp)
            {
                var info = Marshal.PtrToStructure<MsLlHookStruct>(lParam);
                var button = (info.MouseData >> 16) & 0xFFFF;
                if (button == MouseXButton1 && _expanded && IsOurWindowForeground())
                {
                    if (_tab == TabMode.Note)
                    {
                        if (msg == WmXButtonDown)
                            _ = Dispatcher.BeginInvoke(() => BtnNotepad_Click(this, new RoutedEventArgs()));
                        return (IntPtr)1;
                    }
                    if (_tab == TabMode.Cyber)
                    {
                        if (msg == WmXButtonDown)
                            _ = Dispatcher.BeginInvoke(OpenCyberNewsNext, DispatcherPriority.Send);
                        return (IntPtr)1;
                    }
                    if (_tab == TabMode.Mail && _mailView == MailView.Read)
                    {
                        if (msg == WmXButtonDown)
                            _ = Dispatcher.BeginInvoke(() => BtnMailBack_Click(this, new RoutedEventArgs()));
                        return (IntPtr)1;
                    }
                }
            }
        }
        return CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    [DllImport("user32.dll")]
    private static extern bool IsChild(IntPtr hWndParent, IntPtr hWnd);

    /// <summary>
    /// 前台是侧栏本窗或其子 HWND（含 WebView2）时才算侧栏在前台。
    /// 不把同进程的 DesktopBox 围栏算进来，否则区内键盘会被侧栏钩子抢走。
    /// </summary>
    private bool IsOurWindowForeground()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return false;
        var fg = GetForegroundWindow();
        if (fg == IntPtr.Zero) return false;
        if (fg == hwnd) return true;
        if (GetAncestor(fg, GaRoot) == hwnd) return true;
        if (IsChild(hwnd, fg)) return true;

        // 笔记/邮件 WebView2 偶发异进程焦点：侧栏展开且鼠标仍在面板内也算
        if (_expanded && IsMouseOverOurPanel()) return true;
        return false;
    }

    private bool IsMouseOverOurPanel()
    {
        try
        {
            var screen = ResolveScreen(_dockScreen)
                         ?? WinForms.Screen.PrimaryScreen
                         ?? PickDefaultDockScreen();
            var scale = DpiScale(screen);
            var dipW = CapPanelWidthDip(screen, ActivePanelWidthDip);
            var widthPx = Math.Max(1, (int)Math.Round(dipW * scale));
            var wa = screen.WorkingArea;
            var mouse = WinForms.Control.MousePosition;
            return mouse.X >= wa.Left && mouse.X <= wa.Left + widthPx
                   && mouse.Y >= wa.Top && mouse.Y <= wa.Bottom;
        }
        catch { return false; }
    }

    /// <summary>
    /// 键盘钩子约定：
    /// - 侧栏展开且本窗（含 WebView 子 HWND）在前台：Esc 收起 / Alt+1..7 / F1 / 网安←→↑↓空格 由钩子吞掉并处理
    ///   （PreviewKeyDown 仅作钩子未装上时的后备）
    /// - 全局：Ctrl 连按两下唤醒侧栏；Alt+空格打开文件；Ctrl+空格打开大模型
    /// </summary>
    private IntPtr KeyboardHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            var info = Marshal.PtrToStructure<KbdLlHookStruct>(lParam);
            _lastHookFlags = info.Flags;
            var msg = wParam.ToInt32();
            var down = msg is WmKeyDown or WmSysKeyDown;
            var up = msg is WmKeyUp or WmSysKeyUp;

            // Alt+空格是系统菜单键，必须吞掉。现用来打开文件页。
            // Ctrl+空格打开大模型，同样吞掉，避免输入框吃掉空格。
            if (info.VkCode == VkSpace && (info.Flags & LlKhfInjected) == 0)
            {
                if (down && IsAltSpaceChord())
                {
                    if (!_altSpaceHeld)
                    {
                        _altSpaceHeld = true;
                        Dispatcher.BeginInvoke(FocusFileSearchFromHotkey);
                    }
                    return (IntPtr)1;
                }
                if (up && _altSpaceHeld)
                {
                    _altSpaceHeld = false;
                    return (IntPtr)1;
                }
                if (down && IsCtrlSpaceChord())
                {
                    if (!_ctrlSpaceHeld)
                    {
                        _ctrlSpaceHeld = true;
                        if (_ctrlHeld) _ctrlChorded = true;
                        Dispatcher.BeginInvoke(FocusAgentInputFromHotkey);
                    }
                    return (IntPtr)1;
                }
                if (up && _ctrlSpaceHeld)
                {
                    _ctrlSpaceHeld = false;
                    return (IntPtr)1;
                }
            }

            var ourFg = _expanded && IsOurWindowForeground();
            var isShift = IsShiftVk(info.VkCode);

            if (down && ourFg && !isShift && TryHandleInAppHotkeyFromHook(info.VkCode))
                return (IntPtr)1;

            // 展开中但前台判定失败（文件搜索切走焦点等）：Esc 仍收起。
            // 文件页切到别的程序时不吞键；仍在本侧栏面板上则吞掉，避免把 Esc 送给别的窗。
            if (down && (info.Flags & LlKhfInjected) == 0
                && _expanded && !ourFg
                && info.VkCode == VkEscape
                && !IsAltDown() && !IsCtrlDown() && !IsShiftDown())
            {
                var overPanel = IsMouseOverOurPanel() || _inputFocused;
                Dispatcher.BeginInvoke(TryHandleEscapeKey, DispatcherPriority.Send);
                if (overPanel) return (IntPtr)1;
            }

            // 双击 Ctrl → 唤醒。不吞键。低级钩子给出的是左右 Ctrl。
            // 按住 Ctrl 再按别的键（复制、保存、空格）不算连按。
            var sideCtrl = info.VkCode is VkLControl or VkRControl;
            if (sideCtrl && (info.Flags & LlKhfInjected) == 0)
            {
                if (down && !_ctrlHeld)
                {
                    var now = DateTime.UtcNow;
                    _ctrlHeld = true;
                    _ctrlChorded = false;
                    _ctrlDownUtc = now;
                    if (_lastCtrlTapUtc != DateTime.MinValue
                        && now - _lastCtrlTapUtc <= DoubleEscWindow)
                    {
                        _lastCtrlTapUtc = DateTime.MinValue;
                        Dispatcher.BeginInvoke(WakeFromHotkey);
                    }
                }
                else if (up && _ctrlHeld)
                {
                    _ctrlHeld = false;
                    var held = DateTime.UtcNow - _ctrlDownUtc;
                    _lastCtrlTapUtc = !_ctrlChorded && held <= EscTapMaxHold
                        ? DateTime.UtcNow
                        : DateTime.MinValue;
                    _ctrlChorded = false;
                }
            }
            else if (down && _ctrlHeld && (info.Flags & LlKhfInjected) == 0 && !IsCtrlVk(info.VkCode))
            {
                _ctrlChorded = true;
                _lastCtrlTapUtc = DateTime.MinValue;
            }
        }
        return CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
    }

    private static bool IsCtrlVk(uint vk) =>
        vk is VkControl or VkLControl or VkRControl;

    /// <summary>Alt 按下、Ctrl/Shift 都没按下。左右 Alt 都算。</summary>
    private static bool IsAltSpaceChord()
    {
        if (!IsAltDown()) return false;
        if (IsCtrlDown()) return false;
        if (IsShiftDown()) return false;
        return true;
    }

    /// <summary>Ctrl 按下、Alt/Shift 都没按下。</summary>
    private static bool IsCtrlSpaceChord()
    {
        if (!IsCtrlDown()) return false;
        if (IsAltDown()) return false;
        if (IsShiftDown()) return false;
        return true;
    }

    private static bool IsShiftVk(uint vk) =>
        vk is VkShift or VkLShift or VkRShift;

    private static bool IsAltDown() =>
        (GetAsyncKeyState((int)VkMenu) & 0x8000) != 0
        || (GetAsyncKeyState(0xA4 /* VK_LMENU */) & 0x8000) != 0
        || (GetAsyncKeyState(0xA5 /* VK_RMENU */) & 0x8000) != 0;

    private static bool IsCtrlDown() =>
        (GetAsyncKeyState((int)VkControl) & 0x8000) != 0;

    private static bool IsShiftDown() =>
        (GetAsyncKeyState((int)VkShift) & 0x8000) != 0;

    /// <summary>钩子层：Esc / F1 / 网安←→↑↓空格；Alt+1..7 在热键未注册时作后备。</summary>
    private bool TryHandleInAppHotkeyFromHook(uint vk)
    {
        var altDown = IsAltDown() || (_lastHookFlags & LlKhfAltDown) != 0;
        var ctrlDown = (GetAsyncKeyState((int)VkControl) & 0x8000) != 0;
        var shiftDown = (GetAsyncKeyState((int)VkShift) & 0x8000) != 0;

        if (vk == VkF1)
        {
            _ = Dispatcher.BeginInvoke(() => BtnPin_Click(this, new RoutedEventArgs()));
            return true;
        }

        if (!altDown && !ctrlDown && !shiftDown && vk == VkEscape)
        {
            _ = Dispatcher.BeginInvoke(TryHandleEscapeKey, DispatcherPriority.Send);
            return true;
        }

        // 不看 _inputFocused：WebView 不会置该标志
        // 网安：→ 下一条，← 刷新；详情 ↓/空格 下翻，↑/Shift+空格 上翻
        if (!altDown && !ctrlDown && _tab == TabMode.Cyber)
        {
            if (!shiftDown && vk == VkRight)
            {
                _ = Dispatcher.BeginInvoke(OpenCyberNewsNext, DispatcherPriority.Send);
                return true;
            }
            if (!shiftDown && vk == VkLeft)
            {
                _ = Dispatcher.BeginInvoke(RefreshCyberNewsFromHotkey, DispatcherPriority.Send);
                return true;
            }
            if (_cyberNewsOpen != null)
            {
                if (!shiftDown && (vk == VkDown || vk == VkUp))
                {
                    var forward = vk == VkDown;
                    _ = Dispatcher.BeginInvoke(() => ScrollCyberNewsPage(forward), DispatcherPriority.Send);
                    return true;
                }
                if (vk == VkSpace)
                {
                    var forward = !shiftDown; // 空格下翻，Shift+空格上翻
                    _ = Dispatcher.BeginInvoke(() => ScrollCyberNewsPage(forward), DispatcherPriority.Send);
                    return true;
                }
            }
        }

        // 邮件阅读：Ctrl+D 标记垃圾（正文 WebView2 获焦时 PreviewKeyDown 收不到）
        if (ctrlDown && !altDown && !shiftDown
            && vk == VkD
            && _tab == TabMode.Mail
            && _mailView == MailView.Read)
        {
            _ = Dispatcher.BeginInvoke(() =>
            {
                if (_tab == TabMode.Mail && _mailView == MailView.Read)
                    BtnMailJunk_Click(this, new RoutedEventArgs());
            }, DispatcherPriority.Send);
            return true;
        }

        // Alt+1..7：优先 RegisterHotKey（展开且前台）；未注册时钩子兜底。小键盘热键未登记，仍走钩子。
        if (!altDown || ctrlDown || shiftDown) return false;
        var numpad = vk is 0x61 or 0x62 or 0x63 or 0x64 or 0x65 or 0x66 or 0x67;
        if (_tabHotkeysRegistered && !numpad) return false;
        var digit = vk switch
        {
            0x31 or 0x61 => 1,
            0x32 or 0x62 => 2,
            0x33 or 0x63 => 3,
            0x34 or 0x64 => 4,
            0x35 or 0x65 => 5,
            0x36 or 0x66 => 6,
            0x37 or 0x67 => 7,
            _ => 0,
        };
        if (digit == 0) return false;
        _ = Dispatcher.BeginInvoke(() => TrySwitchTabByNumber(digit));
        return true;
    }

    /// <summary>Alt+1..7 / 钩子数字键共用。</summary>
    private bool TrySwitchTabByNumber(int digit) => digit switch
    {
        1 => InvokeTabClick(TabNote_Click),
        2 => InvokeTabClick(TabTodo_Click),
        3 => InvokeTabClick(TabMail_Click),
        4 => InvokeTabClick(TabCyber_Click),
        5 => InvokeTabClick(TabAgent_Click),
        6 => InvokeTabClick(TabFile_Click),
        7 => InvokeTabClick(TabWeread_Click),
        _ => false,
    };

    private void UpdateTrayHotkeyTip()
    {
        if (_tray == null) return;
        var parts = new List<string> { "工作区" };
        if (_keyboardHookInstalled)
        {
            parts.Add("连按两下 Ctrl");
            parts.Add("Alt+空格 文件");
            parts.Add("Ctrl+空格 大模型");
        }
        _tray.Text = string.Join(" · ", parts);
    }

    /// <summary>全局：Ctrl+空格，展开侧栏并切到大模型输入框。</summary>
    private void FocusAgentInputFromHotkey()
    {
        _agentFocusRequestedUtc = DateTime.UtcNow;
        if (!_expanded) ExpandFromTray();
        else
        {
            Activate();
            Topmost = true;
        }
        InvokeTabClick(TabAgent_Click);
        FocusAgentInputSoon();
    }

    /// <summary>全局：Alt+空格，展开侧栏并切到文件搜索框。</summary>
    private void FocusFileSearchFromHotkey()
    {
        _fileFocusRequestedUtc = DateTime.UtcNow;
        if (!_expanded) ExpandFromTray();
        else
        {
            Activate();
            Topmost = true;
        }
        InvokeTabClick(TabFile_Click);
        FocusFileSearchSoon();
    }

    private bool ShouldKeepAgentInputFocus() =>
        _expanded
        && _tab == TabMode.Agent
        && DateTime.UtcNow - _agentFocusRequestedUtc < TimeSpan.FromSeconds(2);

    private bool ShouldKeepFileInputFocus() =>
        _expanded
        && _tab == TabMode.File
        && DateTime.UtcNow - _fileFocusRequestedUtc < TimeSpan.FromSeconds(2);

    /// <summary>
    /// Alt+空格从别的程序唤起时，Activate 拿不到前台；Alt 还按着时菜单态也会把焦点打掉。
    /// 所以跟大模型一样抢前台，并在松 Alt 后再多补几次。
    /// </summary>
    private void FocusFileSearchSoon()
    {
        _fileFocusRequestedUtc = DateTime.UtcNow;
        _fileFocusTicks = 8;
        FocusFileSearchCore();
        Dispatcher.BeginInvoke(FocusFileSearchCore, DispatcherPriority.Input);
        Dispatcher.BeginInvoke(FocusFileSearchCore, DispatcherPriority.ContextIdle);
        Dispatcher.BeginInvoke(FocusFileSearchCore, DispatcherPriority.ApplicationIdle);
        if (_fileFocusTimer == null)
        {
            _fileFocusTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(80) };
            _fileFocusTimer.Tick += (_, _) =>
            {
                // Alt 还按着时焦点经常粘不住，松手后再放
                if (IsAltDown())
                {
                    FocusFileSearchCore();
                    return;
                }
                if (FileSearchBox.IsKeyboardFocused || --_fileFocusTicks <= 0)
                {
                    _fileFocusTimer?.Stop();
                    return;
                }
                FocusFileSearchCore();
            };
        }
        _fileFocusTimer.Stop();
        _fileFocusTimer.Start();
    }

    private void FocusFileSearchCore()
    {
        if (!ShouldKeepFileInputFocus() || _fileFocusBusy) return;
        _fileFocusBusy = true;
        try
        {
            ForceOurWindowForeground();
            FileSearchBox.Focusable = true;
            FocusManager.SetFocusedElement(this, FileSearchBox);
            Keyboard.Focus(FileSearchBox);
            FileSearchBox.Focus();
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero)
                SetFocus(hwnd);
            Keyboard.Focus(FileSearchBox);
            if (!FileSearchBox.IsKeyboardFocused)
                FileSearchBox.Focus();
        }
        catch { /* ignore */ }
        finally
        {
            _fileFocusBusy = false;
        }
    }

    /// <summary>WebView 子窗会在页签切过来之后把键盘焦点抢走，所以多补几次。</summary>
    private void FocusAgentInputSoon()
    {
        _agentFocusRequestedUtc = DateTime.UtcNow;
        _agentFocusTicks = 4;
        EnsureAgentFocusHooks();
        FocusAgentInputCore();
        Dispatcher.BeginInvoke(FocusAgentInputCore, DispatcherPriority.Input);
        Dispatcher.BeginInvoke(FocusAgentInputCore, DispatcherPriority.ContextIdle);
        Dispatcher.BeginInvoke(FocusAgentInputCore, DispatcherPriority.ApplicationIdle);
        if (_agentFocusTimer == null)
        {
            _agentFocusTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
            _agentFocusTimer.Tick += (_, _) =>
            {
                if (AgentInput.IsKeyboardFocused || --_agentFocusTicks <= 0)
                {
                    _agentFocusTimer?.Stop();
                    return;
                }
                FocusAgentInputCore();
            };
        }
        _agentFocusTimer.Stop();
        _agentFocusTimer.Start();
    }

    private void EnsureAgentFocusHooks()
    {
        if (_agentFocusHooked) return;
        _agentFocusHooked = true;
        AgentTimeline.Focusable = false;
        KeyboardNavigation.SetIsTabStop(AgentTimeline, false);
        AgentTimeline.PreviewGotKeyboardFocus += WebView_PreviewGotKeyboardFocus;
        CyberNewsWeb.PreviewGotKeyboardFocus += WebView_PreviewGotKeyboardFocus;
    }

    private void WebView_PreviewGotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (!ShouldKeepAgentInputFocus()) return;
        e.Handled = true;
        Dispatcher.BeginInvoke(FocusAgentInputCore, DispatcherPriority.Input);
    }

    private void FocusAgentInputCore()
    {
        if (!ShouldKeepAgentInputFocus() || _agentFocusBusy) return;
        _agentFocusBusy = true;
        try
        {
            ForceOurWindowForeground();
            AgentInput.Focusable = true;
            FocusManager.SetFocusedElement(this, AgentInput);
            Keyboard.Focus(AgentInput);
            AgentInput.Focus();
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero)
                SetFocus(hwnd);
            // SetFocus 会同步触发 WM_SETFOCUS，可能把焦点写回 WebView，再放一次
            Keyboard.Focus(AgentInput);
            if (!AgentInput.IsKeyboardFocused)
                AgentInput.Focus();
        }
        catch { /* ignore */ }
        finally
        {
            _agentFocusBusy = false;
        }
    }

    /// <summary>从别的程序按 Alt+空格 时，普通 Activate 经常拿不到前台，键盘仍留在原窗口。</summary>
    private void ForceOurWindowForeground()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        var fg = GetForegroundWindow();
        if (fg != hwnd)
        {
            uint fgThread = fg == IntPtr.Zero ? 0 : GetWindowThreadProcessId(fg, out _);
            var thisThread = GetCurrentThreadId();
            if (fgThread != 0 && fgThread != thisThread)
            {
                AttachThreadInput(fgThread, thisThread, true);
                SetForegroundWindow(hwnd);
                AttachThreadInput(fgThread, thisThread, false);
            }
            else
            {
                SetForegroundWindow(hwnd);
            }
        }
        Activate();
        Topmost = true;
    }

    private void UnregisterWakeHotkey()
    {
        UnregisterTabHotkeys();
        UninstallKeyboardHook();
        if (_hwndSource != null)
        {
            _hwndSource.RemoveHook(WndProc);
            _hwndSource = null;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowPos
    {
        public IntPtr hwnd;
        public IntPtr hwndInsertAfter;
        public int x, y, cx, cy;
        public uint flags;
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmWindowPosChanging && _lastPlaceX != int.MinValue && _lastPlaceW > 0 && _lastPlaceH > 0)
        {
            var pos = Marshal.PtrToStructure<WindowPos>(lParam);
            pos.x = _lastPlaceX;
            pos.y = _lastPlaceY;
            pos.cx = _lastPlaceW;
            pos.cy = _lastPlaceH;
            pos.flags &= ~3u; // 清掉不移动、不改大小，按上面的矩形来
            Marshal.StructureToPtr(pos, lParam, false);
        }
        if ((uint)msg != WmHotkey) return IntPtr.Zero;
        var id = wParam.ToInt32();
        if (id is >= HotkeyIdTabBase + 1 and <= HotkeyIdTabBase + 7)
        {
            handled = true;
            var digit = id - HotkeyIdTabBase;
            Dispatcher.BeginInvoke(() =>
            {
                if (!_expanded) ExpandFromTray();
                else
                {
                    Activate();
                    Topmost = true;
                }
                TrySwitchTabByNumber(digit);
                ScheduleShellFocusReclaim();
            });
        }
        return IntPtr.Zero;
    }

    private void Collapse()
    {
        try { FlushNoteSave(); }
        catch { /* 保存失败也不挡收起 */ }
        UnregisterTabHotkeys();
        _expanded = false;
        _pinned = false;
        _inputFocused = false;
        UpdatePinButton();
        // 收起后鼠标常还在原面板位置，短暂忽略贴边展开，避免 Esc 刚藏又被左缘唤回
        _edgeHoverSince = null;
        _dock.OnCollapsed();
        PlaceCollapsed();
        SyncEdgeTimerInterval();
    }

    /// <summary>收起/贴边/展开探测间隔。</summary>
    private void SyncEdgeTimerInterval()
    {
        int ms;
        if (!_expanded)
        {
            ms = ScreenNearLeftEdge(WinForms.Control.MousePosition) != null
                ? DesktopBox.Services.PowerBudget.EdgeNearMs
                : DesktopBox.Services.PowerBudget.EdgeIdleMs;
        }
        else
        {
            ms = _pinned
                ? DesktopBox.Services.PowerBudget.EdgePinnedMs
                : DesktopBox.Services.PowerBudget.EdgeExpandedMs;
        }
        var want = TimeSpan.FromMilliseconds(ms);
        if (_edgeTimer.Interval != want)
            _edgeTimer.Interval = want;
    }

    /// <summary>仅在侧栏展开且前台时注册，避免全局抢走其它程序的 Alt+数字。</summary>
    private void RegisterTabHotkeys()
    {
        if (_tabHotkeysRegistered || !_expanded) return;
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        var ok = true;
        for (var i = 1; i <= 7; i++)
        {
            var id = HotkeyIdTabBase + i;
            var vk = (uint)(0x30 + i); // '1'..'7'
            if (!RegisterHotKey(hwnd, id, ModAlt | ModNoRepeat, vk)
                && !RegisterHotKey(hwnd, id, ModAlt, vk))
                ok = false;
        }
        _tabHotkeysRegistered = ok;
    }

    private void UnregisterTabHotkeys()
    {
        if (!_tabHotkeysRegistered) return;
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            for (var i = 1; i <= 7; i++)
                UnregisterHotKey(hwnd, HotkeyIdTabBase + i);
        }
        _tabHotkeysRegistered = false;
    }

    private void BtnPin_Click(object sender, RoutedEventArgs e)
    {
        if (_pinned)
        {
            _pinned = false;
            UpdatePinButton();
            SyncEdgeTimerInterval();
            return;
        }

        _pinned = true;
        _dock.ClearAwait();
        if (!_expanded) Expand();
        else
        {
            Topmost = true;
            Activate();
        }
        UpdatePinButton();
        SyncEdgeTimerInterval();
    }

    private void UpdatePinButton()
    {
        var accent = (MediaBrush)FindResource("Accent");
        var muted = (MediaBrush)FindResource("Muted");
        PinIcon.Kind = _pinned
            ? MaterialDesignThemes.Wpf.PackIconKind.Pin
            : MaterialDesignThemes.Wpf.PackIconKind.PinOutline;
        PinIcon.Foreground = _pinned ? accent : muted;
        BtnPin.ToolTip = _pinned
            ? "已钉住：不自动收起（F1 取消钉住，Esc 收起）"
            : "钉子：固定展开、不自动收起（F1）";
    }

    private void EdgeTimer_Tick(object? sender, EventArgs e)
    {
        if (_powerSuspended) return;
        SyncEdgeTimerInterval();
        var mouse = WinForms.Control.MousePosition; // 物理像素
        var edgeScreen = ScreenNearLeftEdge(mouse);
        var dockLocked = IsDockLocked();

        if (!_expanded)
        {
            // Esc 刚收起 / 投屏复位：短暂禁止贴边再展开
            if (dockLocked)
            {
                _edgeHoverSince = null;
                return;
            }
            if (edgeScreen == null)
            {
                _edgeHoverSince = null;
                return;
            }
            // 只认主屏左缘，扩展屏贴边不把侧栏拉过去
            if (!edgeScreen.Primary)
            {
                _edgeHoverSince = null;
                return;
            }
            // 非桌面（其它应用在前台）不贴边展开；托盘 / 双击 Ctrl 仍可开
            if (ShouldSuppressEdgeExpand(edgeScreen))
            {
                _edgeHoverSince = null;
                return;
            }
            // 需在左缘停留一小段时间，减少路过时误触
            _edgeHoverSince ??= DateTime.UtcNow;
            if ((DateTime.UtcNow - _edgeHoverSince.Value).TotalMilliseconds < EdgeExpandDwellMs)
                return;

            _dockScreen = edgeScreen;
            _dock.ClearAwait();
            _edgeHoverSince = null;
            Expand();
            return;
        }

        // 钉住本来就不收，不必每拍算 DPI / 宽度
        if (_pinned)
        {
            return;
        }

        if (_dock.AwaitingEnter)
        {
            if (IsPointNearExpandedPanel(mouse, includeEdgeHit: true))
            {
                _dock.ClearAwait();
            }
            return; // 尚未进过侧栏：保持展开
        }

        // 投屏抖动时坐标常瞬移出屏，加长离开判定，避免侧栏自己收起又展开
        if (dockLocked)
        {
            return;
        }

        // 搜索框等仍记着焦点时，窗口已经不在前台就不要再挡住收起
        var editingHere = _inputFocused && IsOurWindowForeground();
        if (editingHere || IsPointNearExpandedPanel(mouse, includeEdgeHit: true))
        {
            return;
        }

        // 鼠标已离开：立刻收（点外侧由鼠标钩子更早触发）
        Collapse();
    }

    /// <summary>展开态下，点是否落在侧栏宽度内（物理像素）。</summary>
    private bool IsPointOverExpandedPanel(DrawingPoint mouse) =>
        IsPointNearExpandedPanel(mouse, includeEdgeHit: false);

    private bool IsPointNearExpandedPanel(DrawingPoint mouse, bool includeEdgeHit)
    {
        var screen = ResolveScreen(_dockScreen)
                     ?? WinForms.Screen.PrimaryScreen
                     ?? PickDefaultDockScreen();
        var scale = DpiScale(screen);
        var dipW = CapPanelWidthDip(screen, ActivePanelWidthDip);
        var widthPx = Math.Max(1, (int)Math.Round(dipW * scale));
        var wa = screen.WorkingArea;
        if (includeEdgeHit)
        {
            var hit = Math.Max(6, (int)Math.Ceiling(EdgeHitDip * scale));
            if (mouse.X >= wa.Left - 2 && mouse.X <= wa.Left + hit
                && mouse.Y >= wa.Top && mouse.Y <= wa.Bottom)
                return true;
        }
        return mouse.X >= wa.Left && mouse.X <= wa.Left + widthPx
               && mouse.Y >= wa.Top && mouse.Y <= wa.Bottom;
    }

}
