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

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll", EntryPoint = "GetWindowLong")]
    private static extern int GetWindowLong32(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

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

    private IntPtr _coverForeground;
    private DateTime _coverCheckedUtc;
    private bool _foregroundFullscreen;
    private bool _coverHidden;

    private bool IsForegroundFullscreen()
    {
        var hwnd = GetForegroundWindow();
        var now = DateTime.UtcNow;
        if (hwnd == _coverForeground && (now - _coverCheckedUtc).TotalMilliseconds < 250)
            return _foregroundFullscreen;

        _coverForeground = hwnd;
        _coverCheckedUtc = now;
        var screen = WinForms.Screen.PrimaryScreen;
        _foregroundFullscreen = screen is not null && hwnd != IntPtr.Zero && IsWindowVisible(hwnd)
            && !IsZoomed(hwnd) && !IsCloaked(hwnd) && !IsShellClass(hwnd)
            && MonitorFromWindow(hwnd, 0) == MonitorFromPoint(
                new NativePoint { X = screen.Bounds.Left + 8, Y = screen.Bounds.Top + 8 }, 0)
            && (GetWindowLong32(hwnd, -16) & 0x00C00000) == 0
            && GetWindowRect(hwnd, out var rect)
            && rect.Left <= screen.Bounds.Left + 2 && rect.Top <= screen.Bounds.Top + 2
            && rect.Right >= screen.Bounds.Right - 2 && rect.Bottom >= screen.Bounds.Bottom - 2;
        return _foregroundFullscreen;
    }

    private static bool IsCloaked(IntPtr hwnd)
        => DwmGetWindowAttribute(hwnd, 14, out var cloaked, sizeof(int)) == 0 && cloaked != 0;

    private static bool IsShellClass(IntPtr hwnd)
    {
        var cls = new System.Text.StringBuilder(64);
        if (GetClassName(hwnd, cls, cls.Capacity) <= 0)
            return false;
        var name = cls.ToString();
        return name is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd";
    }

    private void FinishDockVisibility()
    {
        if (_coverHidden)
        {
            if (IsVisible)
                Hide();
            return;
        }
        if (!IsVisible)
            Show();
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

    private const double IslandHitWidthDip = 10;
    private const double IslandPillWidthDip = 4;
    private const double IslandPillHeightDip = 56;
    private static readonly MediaColor IslandIndicatorTone = MediaColor.FromArgb(0xD4, 0x90, 0x97, 0xA6);
    private static readonly SolidColorBrush IslandHitBrush = new(MediaColor.FromArgb(1, 0, 0, 0));
    private readonly SolidColorBrush _islandSurfaceBrush = new();
    private MediaColor _islandPanelTone;
    private const int IslandOpenMs = 320;
    private const double IslandCloseFactor = 0.75;
    private const double IslandKeyFactor = 0.6;

    private readonly RectangleGeometry _islandClip = new();
    private double _islandScale;
    private double _islandGrowth, _islandStartGrowth, _islandStartOpacity;
    private bool _islandAnimating;
    private bool _webHeld;
    private Visibility _cyberVis, _mailVis, _agentVis;
    private bool _islandShowContent;
    private bool _islandKeyboard;
    private bool _islandResizeOnly;
    private double _islandElapsedMs;
    private TimeSpan? _islandLastFrame;
    private int _islandFromX, _islandFromY, _islandFromW, _islandFromH;
    private int _islandToX, _islandToY, _islandToW, _islandToH;

    private void MeasureDockRect(WinForms.Screen screen, bool expanded,
        out int x, out int y, out int widthPx, out int heightPx)
    {
        var scale = DpiScale(screen);
        var wa = screen.WorkingArea;
        x = wa.Left;
        if (expanded)
        {
            var dipW = CapPanelWidthDip(screen, ActivePanelWidthDip);
            widthPx = Math.Max(1, (int)Math.Round(dipW * scale));
            y = wa.Top;
            heightPx = Math.Max(1, wa.Height);
            return;
        }

        widthPx = Math.Max(1, (int)Math.Round(IslandHitWidthDip * scale));
        heightPx = Math.Max(1, (int)Math.Round(IslandPillHeightDip * scale));
        y = wa.Top + Math.Max(0, (wa.Height - heightPx) / 2);
    }

    private void ApplyDockRect(WinForms.Screen screen, int x, int y, int widthPx, int heightPx, bool showContent)
    {
        EnsureHwnd();
        var hwnd = new WindowInteropHelper(this).Handle;
        var wpfScale = WpfDeviceScale(DpiScale(screen));
        var dipW = widthPx / wpfScale;
        var dipH = heightPx / wpfScale;

        _dockScreen = screen;
        _lastPlaceX = x;
        _lastPlaceY = y;
        _lastPlaceW = widthPx;
        _lastPlaceH = heightPx;

        Width = dipW;
        Height = dipH;
        // MaxWidth 锁死窄栏：邮件 HTML / WebView2 内容最小宽常把窗口撑到 560+
        MaxWidth = showContent && _tab is not (TabMode.Cyber or TabMode.Read)
            ? dipW
            : showContent
                ? double.PositiveInfinity
                : dipW;
        MoveWindow(hwnd, x, y, widthPx, heightPx, true);
        SetIslandChrome(showContent);
        if (_islandAnimating)
        {
            _islandScale = WpfDeviceScale(wpfScale);
            SetIslandClip(_islandStartGrowth);
            PanelBody.Opacity = _islandStartOpacity;
        }
        FinishDockVisibility();
    }

    private void SetIslandChrome(bool showContent)
    {
        PanelBody.Visibility = showContent ? Visibility.Visible : Visibility.Collapsed;
        PanelBody.Opacity = 1;
        PanelRevealOffset.X = 0;
        if (!_islandAnimating)
            PanelShell.Clip = null;
        IslandIndicator.Visibility = showContent ? Visibility.Collapsed : Visibility.Visible;
        if (showContent)
        {
            var background = (MediaBrush)FindResource("Bg");
            if (_islandAnimating && !_islandResizeOnly && background is SolidColorBrush solid)
            {
                _islandPanelTone = solid.Color;
                _islandSurfaceBrush.Color = solid.Color;
                PanelShell.Background = _islandSurfaceBrush;
            }
            else
            {
                PanelShell.Background = background;
            }
            PanelShell.BorderBrush = (MediaBrush)FindResource("Line");
            PanelShell.BorderThickness = new Thickness(0, 0, 1, 0);
            PanelShell.CornerRadius = new CornerRadius(0);
            return;
        }

        PanelShell.Background = IslandHitBrush;
        PanelShell.BorderThickness = new Thickness(0);
        PanelShell.CornerRadius = new CornerRadius(0);
    }

    private void StopIslandAnimation()
    {
        if (!_islandAnimating) return;
        CompositionTarget.Rendering -= IslandRendering;
        _islandAnimating = false;
    }

    private void PlaceOnScreen(WinForms.Screen screen, bool expanded)
    {
        StopIslandAnimation();
        MeasureDockRect(screen, expanded, out var x, out var y, out var widthPx, out var heightPx);
        var wpfScale = WpfDeviceScale(DpiScale(screen));
        var dipW = widthPx / wpfScale;
        if (x == _lastPlaceX && y == _lastPlaceY && widthPx == _lastPlaceW && heightPx == _lastPlaceH
            && Math.Abs(Width - dipW) < 0.5)
        {
            SetIslandChrome(expanded);
            ReleaseWebViews();
            FinishDockVisibility();
            return;
        }

        ApplyDockRect(screen, x, y, widthPx, heightPx, expanded);
        ReleaseWebViews();
    }

    private void AnimateDock(bool expanded, bool keyboard = false)
    {
        var wasAnimating = _islandAnimating && !_islandResizeOnly;
        _islandStartGrowth = wasAnimating ? _islandGrowth : expanded ? 0 : 1;
        _islandStartOpacity = wasAnimating ? PanelBody.Opacity : _islandStartGrowth;
        StopIslandAnimation();
        _islandResizeOnly = false;
        var screen = ResolveScreen(_dockScreen)
                     ?? WinForms.Screen.PrimaryScreen
                     ?? PickDefaultDockScreen();
        MeasureDockRect(screen, true, out _islandToX, out _islandToY, out _islandToW, out _islandToH);
        MeasureDockRect(screen, false, out _islandFromX, out _islandFromY, out _islandFromW, out _islandFromH);
        _islandShowContent = expanded;
        _islandKeyboard = keyboard;
        var currentRect = (_lastPlaceX, _lastPlaceY, _lastPlaceW, _lastPlaceH);
        var expandedRect = (_islandToX, _islandToY, _islandToW, _islandToH);
        var targetRect = expanded ? expandedRect : (_islandFromX, _islandFromY, _islandFromW, _islandFromH);
        if (_coverHidden || (!wasAnimating && currentRect == targetRect))
        {
            ApplyDockRect(screen, targetRect.Item1, targetRect.Item2, targetRect.Item3, targetRect.Item4, expanded);
            ReleaseWebViews();
            return;
        }

        // 窗口先停在展开尺寸。表面用裁剪从指示条长出来，内容按最终大小排好，只改透明度。
        // 网页是独立窗口，裁剪裁不到，动画期间先藏起来。
        _islandAnimating = true;
        HoldWebViews();
        if (wasAnimating && currentRect == expandedRect)
        {
            SetIslandChrome(showContent: true);
            SetIslandClip(_islandStartGrowth);
            PanelBody.Opacity = _islandStartOpacity;
        }
        else
        {
            ApplyDockRect(screen, _islandToX, _islandToY, _islandToW, _islandToH, showContent: true);
        }
        _islandElapsedMs = 0;
        _islandLastFrame = null;
        CompositionTarget.Rendering += IslandRendering;
    }

    private void IslandRendering(object? sender, EventArgs e)
    {
        if (e is not RenderingEventArgs frame || _islandLastFrame == frame.RenderingTime)
            return;

        if (_islandLastFrame is { } previousFrame)
            _islandElapsedMs += Math.Clamp((frame.RenderingTime - previousFrame).TotalMilliseconds, 0, 34);
        _islandLastFrame = frame.RenderingTime;

        var opening = _islandShowContent;
        var duration = _islandResizeOnly ? 180 : _islandKeyboard
            ? IslandOpenMs * IslandKeyFactor
            : opening ? IslandOpenMs : IslandOpenMs * IslandCloseFactor;
        var t = _islandElapsedMs / duration;
        if (t >= 1)
        {
            var screen = ResolveScreen(_dockScreen)
                         ?? WinForms.Screen.PrimaryScreen
                         ?? PickDefaultDockScreen();
            StopIslandAnimation();
            PlaceOnScreen(screen, expanded: opening);
            return;
        }

        if (_islandResizeOnly)
        {
            SetIslandClip(IslandBezier(0.22, 0.8, 0.28, 1, t));
            return;
        }

        // 内容比外形稍晚出现，向边缘退回时先淡出。
        var growthProgress = opening
            ? IslandBezier(0.26, 0.35, 0.24, 1, t)
            : IslandBezier(0.35, 0.12, 0.3, 1, IslandSpan(t, 0.06, 1));
        var opacityProgress = opening
            ? IslandBezier(0.22, 0.8, 0.28, 1, IslandSpan(t, 0.18, 0.86))
            : IslandBezier(0.22, 0.8, 0.28, 1, IslandSpan(t, 0, 0.42));
        var target = opening ? 1.0 : 0.0;
        var grown = _islandStartGrowth + (target - _islandStartGrowth) * growthProgress;
        PanelBody.Opacity = _islandStartOpacity + (target - _islandStartOpacity) * opacityProgress;
        SetIslandClip(grown);
    }

    private void HoldWebViews()
    {
        if (_webHeld) return;
        _webHeld = true;
        _cyberVis = _cyberWeb?.Visibility ?? Visibility.Collapsed;
        _mailVis = MailReadHtml.Visibility;
        _agentVis = AgentTimeline.Visibility;
        if (_cyberWeb is { } cyber)
            cyber.Visibility = Visibility.Collapsed;
        MailReadHtml.Visibility = Visibility.Collapsed;
        AgentTimeline.Visibility = Visibility.Collapsed;
    }

    private void ReleaseWebViews()
    {
        if (!_webHeld) return;
        _webHeld = false;
        if (_cyberWeb is { } cyber)
            cyber.Visibility = _cyberVis;
        MailReadHtml.Visibility = _mailVis;
        AgentTimeline.Visibility = _agentVis;
    }

    private void SetIslandClip(double grown)
    {
        _islandGrowth = grown;
        var scale = _islandScale;
        var heightGrowth = _islandResizeOnly ? grown : Math.Pow(grown, 1.3);
        var inset = _islandResizeOnly ? 0 : (IslandHitWidthDip - IslandPillWidthDip) / 2 * (1 - grown);
        var x = (_islandFromX + (_islandToX - _islandFromX) * grown - _islandToX) / scale + inset;
        var y = (_islandFromY + (_islandToY - _islandFromY) * heightGrowth - _islandToY) / scale;
        var w = (_islandFromW + (_islandToW - _islandFromW) * grown) / scale - inset * 2;
        var h = (_islandFromH + (_islandToH - _islandFromH) * heightGrowth) / scale;
        var radius = _islandResizeOnly ? 0 : Math.Min(w / 2, (2 + 24 * grown) * (1 - grown));
        _islandClip.Rect = new Rect(x, y, Math.Max(1, w), Math.Max(1, h));
        _islandClip.RadiusX = radius;
        _islandClip.RadiusY = radius;
        if (PanelShell.Clip != _islandClip)
            PanelShell.Clip = _islandClip;
        if (!_islandResizeOnly)
        {
            PanelRevealOffset.X = -10 * (1 - PanelBody.Opacity);
            if (ReferenceEquals(PanelShell.Background, _islandSurfaceBrush))
            {
                var tint = IslandSpan(grown, 0, 0.11);
                _islandSurfaceBrush.Color = IslandIndicatorTone + (_islandPanelTone - IslandIndicatorTone) * (float)tint;
            }
        }
    }

    private static double IslandSpan(double t, double start, double end)
        => t <= start ? 0 : t >= end ? 1 : (t - start) / (end - start);

    // CSS cubic-bezier，和 BrimDeck 的打开、收起曲线相同。
    private static double IslandBezier(double x1, double y1, double x2, double y2, double x)
    {
        x = Math.Clamp(x, 0, 1);
        var u = x;
        for (var i = 0; i < 8; i++)
        {
            var slope = IslandBezierSlope(u, x1, x2);
            if (Math.Abs(slope) < 1e-6) break;
            u = Math.Clamp(u - (IslandBezierSample(u, x1, x2) - x) / slope, 0, 1);
        }
        if (Math.Abs(IslandBezierSample(u, x1, x2) - x) > 1e-5)
        {
            double low = 0, high = 1;
            for (var i = 0; i < 30; i++)
            {
                u = (low + high) / 2;
                if (IslandBezierSample(u, x1, x2) < x) low = u;
                else high = u;
            }
        }
        return IslandBezierSample(u, y1, y2);
    }

    private static double IslandBezierSample(double u, double a1, double a2)
        => ((1 - 3 * a2 + 3 * a1) * u + (3 * a2 - 6 * a1)) * u * u + 3 * a1 * u;

    private static double IslandBezierSlope(double u, double a1, double a2)
        => 3 * (1 - 3 * a2 + 3 * a1) * u * u + 2 * (3 * a2 - 6 * a1) * u + 3 * a1;

    private void PlaceExpanded()
    {
        var screen = ResolveScreen(_dockScreen)
                     ?? WinForms.Screen.PrimaryScreen
                     ?? PickDefaultDockScreen();
        MeasureDockRect(screen, true, out var x, out var y, out var width, out var height);
        var previousWidth = _islandAnimating && _islandResizeOnly
            ? (int)Math.Round(_islandClip.Rect.Width * _islandScale)
            : _lastPlaceW;
        if (!_pinned && previousWidth > width + 40 &&
            !IsPointNearExpandedPanel(WinForms.Control.MousePosition, includeEdgeHit: true))
        {
            _dock.BeginAwaitEnter();
        }

        if (_coverHidden || _lastPlaceX != x || _lastPlaceY != y || _lastPlaceH != height ||
            previousWidth <= 0 || previousWidth == width || (_islandAnimating && !_islandResizeOnly))
        {
            PlaceOnScreen(screen, expanded: true);
            return;
        }

        StopIslandAnimation();
        _islandResizeOnly = true;
        _islandShowContent = true;
        _islandStartGrowth = 0;
        _islandStartOpacity = 1;
        _islandFromX = _islandToX = x;
        _islandFromY = _islandToY = y;
        _islandFromH = _islandToH = height;
        _islandFromW = previousWidth;
        _islandToW = width;
        _islandAnimating = true;
        HoldWebViews();
        ApplyDockRect(screen, x, y, Math.Max(previousWidth, width), height, showContent: true);
        _islandElapsedMs = 0;
        _islandLastFrame = null;
        CompositionTarget.Rendering += IslandRendering;
    }

    private void PlaceCollapsed()
    {
        var screen = ResolveScreen(_dockScreen)
                     ?? WinForms.Screen.PrimaryScreen
                     ?? PickDefaultDockScreen();
        PlaceOnScreen(screen, expanded: false);
    }

    private void Expand(bool keyboard = false, bool activate = true)
    {
        _expanded = true;
        _edgeLeaveSince = null;
        AnimateDock(expanded: true, keyboard);
        Topmost = true;
        SyncEdgeTimerInterval();
        if (activate)
        {
            Activate();
            RegisterTabHotkeys();
            ScheduleShellFocusReclaim();
        }
    }

    /// <summary>托盘 / 菜单唤起：展开后等鼠标进侧栏再启用自动收起。</summary>
    private void ExpandFromTray(bool keyboard = false)
    {
        _dock.BeginAwaitEnter();
        Expand(keyboard);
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
        ExpandFromTray(keyboard: true);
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
        StopIslandAnimation();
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
                if (!_expanded) ExpandFromTray(keyboard: true);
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

    private void Collapse(bool keyboard = false)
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
        AnimateDock(expanded: false, keyboard);
        SyncEdgeTimerInterval();
    }

    /// <summary>收起/贴边/展开探测间隔。</summary>
    private void SyncEdgeTimerInterval()
    {
        int ms;
        if (!_expanded)
        {
            ms = ScreenForEdgeWake(WinForms.Control.MousePosition) != null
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

    private WinForms.Screen? ScreenForEdgeWake(DrawingPoint mouse)
    {
        var edge = ScreenNearLeftEdge(mouse);
        if (edge != null)
            return edge;
        if (_expanded || _lastPlaceW <= 0 || _lastPlaceH <= 0 || _lastPlaceX == int.MinValue)
            return null;
        if (mouse.X < _lastPlaceX || mouse.X > _lastPlaceX + _lastPlaceW)
            return null;
        if (mouse.Y < _lastPlaceY || mouse.Y > _lastPlaceY + _lastPlaceH)
            return null;
        return ResolveScreen(_dockScreen) ?? WinForms.Screen.PrimaryScreen;
    }

    private bool IsPointOverIndicator(DrawingPoint mouse) =>
        !_expanded && !_islandAnimating && _lastPlaceW > 0 && _lastPlaceH > 0 &&
        mouse.X >= _lastPlaceX && mouse.X < _lastPlaceX + _lastPlaceW &&
        mouse.Y >= _lastPlaceY && mouse.Y < _lastPlaceY + _lastPlaceH;

    private void PanelShell_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        _edgeLeaveSince = null;
        if (!_expanded && !_powerSuspended && !_coverHidden && !IsDockLocked() &&
            IsPointOverIndicator(WinForms.Control.MousePosition))
        {
            _edgeHoverSince ??= DateTime.UtcNow;
            SyncEdgeTimerInterval();
        }
    }

    private DateTime? _edgeLeaveSince;

    private void EdgeTimer_Tick(object? sender, EventArgs e)
    {
        if (_powerSuspended) return;
        if (_islandAnimating)
            return;
        if (IsForegroundFullscreen())
        {
            _coverHidden = true;
            _edgeHoverSince = null;
            if (_expanded && !_pinned)
                Collapse();
            else if (IsVisible)
                Hide();
            return;
        }
        if (_coverHidden)
        {
            _coverHidden = false;
            if (!IsVisible)
                Show();
        }
        SyncEdgeTimerInterval();
        var mouse = WinForms.Control.MousePosition; // 物理像素
        var dockLocked = IsDockLocked();

        if (!_expanded)
        {
            // Esc 刚收起 / 投屏复位：短暂禁止贴边再展开
            if (dockLocked)
            {
                _edgeHoverSince = null;
                return;
            }
            var edgeScreen = ScreenForEdgeWake(mouse);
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
            // 只有指示条本身在应用前台时唤出侧栏，避免路过整条屏幕边缘误触。
            var foreground = GetForegroundWindow();
            if (!IsPointOverIndicator(mouse) && foreground != IntPtr.Zero && !IsShellClass(foreground))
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
            Expand(activate: false);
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
            _edgeLeaveSince = null;
            return;
        }

        _edgeLeaveSince ??= DateTime.UtcNow;
        if ((DateTime.UtcNow - _edgeLeaveSince.Value).TotalMilliseconds >= 150)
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
