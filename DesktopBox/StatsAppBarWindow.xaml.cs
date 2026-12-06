using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using DesktopBox.Services;
using WinForms = System.Windows.Forms;

namespace DesktopBox;

/// <summary>
/// 底边系统 AppBar：状态 + 剪切板。占工作区底边，其它窗口不会画到条下面；
/// 不挤顶边，关窗按钮仍在屏幕右上角。
/// </summary>
public partial class StatsAppBarWindow : Window
{
    public const double BarHeightDip = 28;

    private static readonly SolidColorBrush WifiBarGreen = CreateFrozenBrush(0x10, 0x7C, 0x10);
    private static readonly SolidColorBrush WifiBarOrange = CreateFrozenBrush(0xF7, 0x63, 0x0C);
    private static readonly SolidColorBrush WifiBarRed = CreateFrozenBrush(0xE8, 0x11, 0x23);
    private static readonly SolidColorBrush WifiBarGray = CreateFrozenBrush(0xA0, 0xA0, 0xA0);
    private static readonly SolidColorBrush WifiTextMuted = CreateFrozenBrush(0x99, 0x99, 0x99);
    private static readonly SolidColorBrush CursorBarOrange = CreateFrozenBrush(0xF7, 0x63, 0x0C);
    private static readonly SolidColorBrush CursorBarRed = CreateFrozenBrush(0xE8, 0x11, 0x23);
    private static readonly SolidColorBrush CursorBarBlue = CreateFrozenBrush(0x00, 0x78, 0xD4);
    private static readonly SolidColorBrush ValueText = CreateFrozenBrush(0x33, 0x33, 0x33);
    private static readonly SolidColorBrush PaseoRunningGreen = CreateFrozenBrush(0x10, 0x7C, 0x10);
    private static readonly SolidColorBrush NoticeFlashFg = CreateFrozenBrush(0x1B, 0x5E, 0x20);
    private static readonly SolidColorBrush NoticeBadgeGreen = CreateFrozenBrush(0x10, 0x7C, 0x10);
    private static readonly System.Windows.Media.Color NoticeFlashBg = System.Windows.Media.Color.FromRgb(0xE8, 0xF5, 0xE9);

    private readonly SystemStatsService _stats = new();
    private readonly ClipboardWatcher _clipboard = new();
    private Storyboard? _noticeStory;
    private HwndSource? _source;
    private IntPtr _hwnd;
    private uint _callbackMsg;
    private bool _registered;
    private bool _closing;
    private DispatcherTimer? _detailHideTimer;
    private string? _detailKind;
    private CursorUsageInfo _lastUsage = CursorUsageInfo.Unknown;
    private PaseoStatusInfo _lastPaseo = PaseoStatusInfo.Unknown;

    public StatsAppBarWindow()
    {
        InitializeComponent();
        Height = BarHeightDip;
        SourceInitialized += OnSourceInitialized;
        Closed += OnClosed;
        _stats.Sampled += OnStatsSampled;
        _clipboard.Changed += OnClipboardChanged;
        CursorChip.MouseEnter += (_, _) => ShowDetail("cursor");
        CursorChip.MouseLeave += (_, _) => ScheduleHideDetail();
        CursorChip.MouseLeftButtonUp += (_, _) => ShowDetail("cursor");
        PaseoChip.MouseEnter += (_, _) => ShowDetail("paseo");
        PaseoChip.MouseLeave += (_, _) => ScheduleHideDetail();
        PaseoChip.MouseLeftButtonUp += (_, _) => ShowDetail("paseo");
        DetailCard.MouseEnter += (_, _) => _detailHideTimer?.Stop();
        DetailCard.MouseLeave += (_, _) => ScheduleHideDetail();
    }

    public void Start()
    {
        if (!IsVisible)
            Show();
        RegisterOrReposition();
        _stats.Start();
        AttachClipboard();
    }

    public void Pause()
    {
        _stats.Stop();
        _clipboard.Detach();
        CloseDetail();
        UnregisterAppBar();
        Hide();
    }

    public void Resume() => Start();

    /// <summary>休眠前：停采样、摘剪切板监听，减轻醒来瞬间的 UI 压力。</summary>
    public void SuspendForSleep()
    {
        if (_closing) return;
        _stats.SuspendForSleep();
        _clipboard.Detach();
        CloseDetail();
    }

    /// <summary>休眠恢复：重挂剪切板、重摆 AppBar、恢复采样。</summary>
    public void ResumeAfterSleep()
    {
        if (_closing) return;
        if (!IsVisible)
            Show();
        RegisterOrReposition();
        AttachClipboard();
        _stats.ResumeAfterSleep();
    }

    public void RefreshPosition()
    {
        if (_closing || !IsVisible)
            return;
        RegisterOrReposition();
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        _source = HwndSource.FromHwnd(_hwnd);
        _source?.AddHook(WndProc);
        ApplyToolWindowStyle();
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _closing = true;
        CloseDetail();
        _stats.Sampled -= OnStatsSampled;
        _clipboard.Changed -= OnClipboardChanged;
        _noticeStory?.Stop();
        _stats.Dispose();
        _clipboard.Dispose();
        UnregisterAppBar();
        if (_source is not null)
        {
            _source.RemoveHook(WndProc);
            _source = null;
        }
    }

    private void AttachClipboard()
    {
        if (_hwnd == IntPtr.Zero || _closing)
            return;
        _clipboard.Attach(_hwnd);
    }

    private void ApplyToolWindowStyle()
    {
        if (_hwnd == IntPtr.Zero)
            return;
        var ex = NativeMethods.GetWindowLong(_hwnd, NativeMethods.GwlExstyle);
        ex |= NativeMethods.WsExToolwindow | NativeMethods.WsExNoactivate;
        NativeMethods.SetWindowLong(_hwnd, NativeMethods.GwlExstyle, ex);
    }

    private void RegisterOrReposition()
    {
        if (_hwnd == IntPtr.Zero || _closing)
            return;

        var screen = WinForms.Screen.PrimaryScreen;
        if (screen is null)
            return;

        var dpi = VisualTreeHelper.GetDpi(this);
        var barPx = (int)Math.Round(BarHeightDip * dpi.PixelsPerDip);
        if (barPx < 24)
            barPx = 24;

        if (!_registered)
        {
            if (_callbackMsg == 0)
                _callbackMsg = AppBarNative.RegisterWindowMessage("DesktopBox.StatsAppBar");

            var dataNew = NewData();
            dataNew.UCallbackMessage = _callbackMsg;
            AppBarNative.SHAppBarMessage(AppBarNative.AbmNew, ref dataNew);
            _registered = true;

            var state = NewData();
            state.LParam = new IntPtr(AppBarNative.AbsAlwaysOnTop);
            AppBarNative.SHAppBarMessage(AppBarNative.AbmSetState, ref state);
        }

        var bounds = screen.Bounds;
        // 先贴底边整条；QUERYPOS 会避开任务栏等已有 AppBar
        var data = NewData();
        data.UEdge = AppBarNative.AbeBottom;
        data.Rc = new AppBarNative.Rect
        {
            Left = bounds.Left,
            Top = bounds.Bottom - barPx,
            Right = bounds.Right,
            Bottom = bounds.Bottom
        };

        AppBarNative.SHAppBarMessage(AppBarNative.AbmQueryPos, ref data);
        // 保持预定高度，贴在查询结果的底边之上
        data.Rc.Top = data.Rc.Bottom - barPx;
        AppBarNative.SHAppBarMessage(AppBarNative.AbmSetPos, ref data);

        Left = data.Rc.Left / dpi.DpiScaleX;
        Top = data.Rc.Top / dpi.DpiScaleY;
        Width = (data.Rc.Right - data.Rc.Left) / dpi.DpiScaleX;
        Height = (data.Rc.Bottom - data.Rc.Top) / dpi.DpiScaleY;

        NativeMethods.SetWindowPos(
            _hwnd,
            NativeMethods.HwndTopmost,
            data.Rc.Left,
            data.Rc.Top,
            data.Rc.Right - data.Rc.Left,
            data.Rc.Bottom - data.Rc.Top,
            NativeMethods.SwpNoactivate | NativeMethods.SwpShowwindow);

        var act = NewData();
        AppBarNative.SHAppBarMessage(AppBarNative.AbmActivate, ref act);
        AppBarNative.SHAppBarMessage(AppBarNative.AbmWindowPosChanged, ref act);
    }

    private void UnregisterAppBar()
    {
        if (!_registered || _hwnd == IntPtr.Zero)
            return;
        var data = NewData();
        AppBarNative.SHAppBarMessage(AppBarNative.AbmRemove, ref data);
        _registered = false;
    }

    private AppBarNative.AppBarData NewData() => new()
    {
        CbSize = Marshal.SizeOf<AppBarNative.AppBarData>(),
        Hwnd = _hwnd,
        UCallbackMessage = _callbackMsg,
        UEdge = AppBarNative.AbeBottom
    };

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == ClipboardWatcher.WmClipboardUpdate)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Background, () => _clipboard.HandleUpdate());
            handled = true;
            return IntPtr.Zero;
        }

        if (_callbackMsg != 0 && unchecked((uint)msg) == _callbackMsg)
        {
            switch (wParam.ToInt32())
            {
                case AppBarNative.AbnPosChanged:
                case AppBarNative.AbnStateChange:
                    RegisterOrReposition();
                    break;
            }
            handled = true;
        }

        const int WmActivate = 0x0006;
        const int WmWindowPosChanged = 0x0047;
        if ((msg == WmActivate || msg == WmWindowPosChanged) && _registered)
        {
            var data = NewData();
            AppBarNative.SHAppBarMessage(AppBarNative.AbmActivate, ref data);
            AppBarNative.SHAppBarMessage(AppBarNative.AbmWindowPosChanged, ref data);
        }

        return IntPtr.Zero;
    }

    private void OnClipboardChanged(object? sender, ClipboardNotice notice)
    {
        var preview = notice.Preview?.Trim() ?? "";
        NoticeBadge.Visibility = Visibility.Visible;
        NoticeBadge.Background = NoticeBadgeGreen;
        NoticeBadgeText.Text = "已复制";
        NoticeText.Text = preview;
        NoticeText.ToolTip = string.IsNullOrEmpty(preview) ? "已复制" : preview;
        NoticeText.Foreground = NoticeFlashFg;
        PlayCopyTip();
    }

    /// <summary>淡入 → 保留约 10s → 淡出清空。</summary>
    private void PlayCopyTip()
    {
        _noticeStory?.Stop();
        NoticePanel.Background = new SolidColorBrush(NoticeFlashBg);
        NoticeContent.Opacity = 0;

        var sb = new Storyboard();

        var fadeIn = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        };
        Storyboard.SetTarget(fadeIn, NoticeContent);
        Storyboard.SetTargetProperty(fadeIn, new PropertyPath(UIElement.OpacityProperty));
        sb.Children.Add(fadeIn);

        var fadeOut = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(280))
        {
            BeginTime = TimeSpan.FromSeconds(10),
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn }
        };
        Storyboard.SetTarget(fadeOut, NoticeContent);
        Storyboard.SetTargetProperty(fadeOut, new PropertyPath(UIElement.OpacityProperty));
        sb.Children.Add(fadeOut);

        sb.Completed += (_, _) => ClearNotice();
        _noticeStory = sb;
        sb.Begin();
    }

    private void ClearNotice()
    {
        NoticeBadge.Visibility = Visibility.Collapsed;
        NoticeText.Text = "";
        NoticeText.ToolTip = null;
        NoticeContent.Opacity = 0;
        NoticePanel.Background = System.Windows.Media.Brushes.Transparent;
    }

    private void OnStatsSampled(object? sender, SystemStatsSample sample)
    {
        ApplyAgentStatusUi(sample.Cursor, sample.Paseo);
        StatsUptime.Text = SystemStatsService.FormatUptime(sample.Uptime);
        ApplyWifiUi(sample.Wifi);
    }

    private void ApplyAgentStatusUi(CursorUsageInfo usage, PaseoStatusInfo paseo)
    {
        _lastUsage = usage;
        _lastPaseo = paseo;
        var track = Math.Max(1, StatsCursorTrack.Width);
        if (usage.State == CursorUsageState.Ok && usage.PercentUsed >= 0)
        {
            var used = Math.Clamp(usage.PercentUsed, 0, 100);
            var color = used >= 90 ? CursorBarRed
                : used >= 70 ? CursorBarOrange
                : CursorBarBlue;
            StatsCursorPct.Text = $"{used:0}%";
            StatsCursorPct.Foreground = color;
            StatsCursorHint.Text = string.IsNullOrWhiteSpace(usage.ResetHint)
                ? "已用"
                : usage.ResetHint!;
            StatsCursorBar.Background = color;
            StatsCursorBar.Width = track * (used / 100.0);
        }
        else
        {
            StatsCursorBar.Width = 0;
            StatsCursorBar.Background = CursorBarBlue;
            StatsCursorPct.Foreground = ValueText;
            if (usage.State == CursorUsageState.Unavailable)
            {
                StatsCursorPct.Text = "—";
                StatsCursorHint.Text = "未登录";
            }
            else
            {
                StatsCursorPct.Text = "…%";
                StatsCursorHint.Text = "读取中";
            }
        }

        switch (paseo.State)
        {
            case PaseoRunState.Running:
                StatsPaseoState.Text = "运行";
                StatsPaseoState.Foreground = PaseoRunningGreen;
                break;
            case PaseoRunState.Stopped:
                StatsPaseoState.Text = "未启动";
                StatsPaseoState.Foreground = ValueText;
                break;
            default:
                StatsPaseoState.Text = "…";
                StatsPaseoState.Foreground = ValueText;
                break;
        }

        if (DetailPopup.IsOpen && _detailKind is not null)
            FillDetail(_detailKind);
    }

    private void ShowDetail(string kind)
    {
        _detailHideTimer?.Stop();
        _detailKind = kind;
        DetailPopup.PlacementTarget = kind == "paseo" ? PaseoChip : CursorChip;
        FillDetail(kind);
        DetailPopup.IsOpen = true;
    }

    private void ScheduleHideDetail()
    {
        if (!DetailPopup.IsOpen)
            return;
        _detailHideTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(280) };
        _detailHideTimer.Stop();
        _detailHideTimer.Tick -= OnDetailHideTick;
        _detailHideTimer.Tick += OnDetailHideTick;
        _detailHideTimer.Start();
    }

    private void OnDetailHideTick(object? sender, EventArgs e)
    {
        _detailHideTimer?.Stop();
        CloseDetail();
    }

    private void CloseDetail()
    {
        _detailHideTimer?.Stop();
        _detailKind = null;
        if (DetailPopup.IsOpen)
            DetailPopup.IsOpen = false;
    }

    private void FillDetail(string kind)
    {
        DetailRows.Children.Clear();
        if (kind == "paseo")
        {
            var stateBrush = _lastPaseo.State == PaseoRunState.Running ? PaseoRunningGreen : ValueText;
            DetailRows.Children.Add(DetailLine("状态", StatsPaseoState.Text, stateBrush));
            DetailRows.Children.Add(DetailLine(
                "探测",
                string.IsNullOrWhiteSpace(_lastPaseo.Detail) ? "尚无探测结果" : _lastPaseo.Detail!));
            return;
        }

        if (_lastUsage.State == CursorUsageState.Ok && _lastUsage.PercentUsed >= 0)
        {
            DetailRows.Children.Add(DetailLine("已用", StatsCursorPct.Text, StatsCursorPct.Foreground));
            DetailRows.Children.Add(DetailLine("重置", FormatResetDetail(_lastUsage)));
            if (!string.IsNullOrWhiteSpace(_lastUsage.Message))
                DetailRows.Children.Add(DetailLine("说明", _lastUsage.Message));
            return;
        }

        if (_lastUsage.State == CursorUsageState.Unavailable)
        {
            DetailRows.Children.Add(DetailLine("状态", "未登录"));
            DetailRows.Children.Add(DetailLine("说明", "未读到 Cursor token（WSL auth.json 或 IDE 登录态）"));
            return;
        }

        DetailRows.Children.Add(DetailLine("状态", "读取中"));
    }

    private static string FormatResetDetail(CursorUsageInfo usage)
    {
        if (!string.IsNullOrWhiteSpace(usage.ResetAt))
            return usage.ResetAt!;
        if (string.IsNullOrWhiteSpace(usage.ResetHint))
            return "未读到";
        var hint = usage.ResetHint!;
        return hint.StartsWith("重置 ", StringComparison.Ordinal) ? hint[3..] : hint;
    }

    private static DockPanel DetailLine(string label, string value, System.Windows.Media.Brush? valueBrush = null)
    {
        var line = new DockPanel { Margin = new Thickness(0, 1, 0, 1) };
        var lab = new TextBlock
        {
            Text = label,
            FontSize = 9,
            Foreground = WifiTextMuted,
            Width = 32,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
        };
        var val = new TextBlock
        {
            Text = value,
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Foreground = valueBrush ?? ValueText,
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 280,
        };
        DockPanel.SetDock(lab, Dock.Left);
        line.Children.Add(lab);
        line.Children.Add(val);
        return line;
    }

    private void ApplyWifiUi(WifiInfo wifi)
    {
        var track = Math.Max(1, StatsWifiTrack.Width);
        if (!wifi.HasAdapterOrLink)
        {
            StatsWifi.Text = "无网卡";
            StatsWifi.Foreground = WifiTextMuted;
            StatsWifiSsid.Text = "";
            StatsWifiBar.Width = 0;
            StatsWifiBar.Background = WifiBarGray;
            return;
        }

        if (!wifi.Connected)
        {
            StatsWifi.Text = "未连接";
            StatsWifi.Foreground = WifiTextMuted;
            StatsWifiSsid.Text = "";
            StatsWifiBar.Width = 0;
            StatsWifiBar.Background = WifiBarGray;
            return;
        }

        var q = wifi.SignalPercent >= 0 ? wifi.SignalPercent : 50;
        string level;
        SolidColorBrush color;
        if (q >= 70)
        {
            level = "强";
            color = WifiBarGreen;
        }
        else if (q >= 40)
        {
            level = "中";
            color = WifiBarOrange;
        }
        else
        {
            level = "弱";
            color = WifiBarRed;
        }

        StatsWifi.Text = level;
        StatsWifi.Foreground = color;
        StatsWifiSsid.Text = string.IsNullOrWhiteSpace(wifi.Ssid) ? "" : wifi.Ssid;
        StatsWifiBar.Background = color;
        StatsWifiBar.Width = track * Math.Clamp(q / 100.0, 0.08, 1);
    }

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}
