using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using DesktopBox.Services;
using WinForms = System.Windows.Forms;
using Rectangle = System.Drawing.Rectangle;

namespace DesktopBox;

/// <summary>
/// 统计与剪切板提示。优先停靠到任务栏空白处，空间不足时使用底边 AppBar。
/// </summary>
public partial class StatsAppBarWindow : Window
{
    public const double BarHeightDip = 28;

    private static readonly SolidColorBrush BotMuxIdleDot = CreateFrozenBrush(0x62, 0x69, 0x75);
    private static readonly SolidColorBrush DetailTitleText = CreateFrozenBrush(0x27, 0x30, 0x3D);
    private static readonly SolidColorBrush DetailLabelText = CreateFrozenBrush(0x62, 0x69, 0x75);
    private static readonly SolidColorBrush DetailSurface = System.Windows.Media.Brushes.White;
    private static readonly SolidColorBrush DetailOutline = CreateFrozenBrush(0xCC, 0xD3, 0xDE);
    private static readonly SolidColorBrush DetailTrack = CreateFrozenBrush(0xE8, 0xED, 0xF3);
    private static readonly SolidColorBrush DetailQuotaBlue = CreateFrozenBrush(0x00, 0x66, 0xB3);
    private static readonly SolidColorBrush DetailQuotaOrange = CreateFrozenBrush(0x98, 0x48, 0x00);
    private static readonly SolidColorBrush DetailQuotaRed = CreateFrozenBrush(0xB5, 0x24, 0x33);
    private static readonly SolidColorBrush CursorBarOrange = CreateFrozenBrush(0xF7, 0x63, 0x0C);
    private static readonly SolidColorBrush CursorBarRed = CreateFrozenBrush(0xE8, 0x11, 0x23);
    private static readonly SolidColorBrush CursorBarBlue = CreateFrozenBrush(0x00, 0x78, 0xD4);
    private static readonly SolidColorBrush ValueText = CreateFrozenBrush(0x33, 0x33, 0x33);
    private static readonly SolidColorBrush BotMuxRunningDot = CreateFrozenBrush(0x10, 0x7C, 0x10);
    private static readonly SolidColorBrush NoticeFlashFg = CreateFrozenBrush(0x1B, 0x5E, 0x20);
    private static readonly SolidColorBrush NoticeBadgeGreen = CreateFrozenBrush(0x10, 0x7C, 0x10);
    private static readonly System.Windows.Media.Color NoticeFlashBg = System.Windows.Media.Color.FromRgb(0xE8, 0xF5, 0xE9);

    private readonly SystemStatsService _stats = new();
    private readonly ClipboardWatcher _clipboard = new();
    private Storyboard? _noticeStory;
    private readonly DispatcherTimer _noticeTimeout = new(DispatcherPriority.Background);
    private HwndSource? _source;
    private HwndSource? _embeddedSource;
    private IntPtr _embeddedParent;
    private IntPtr _hwnd;
    private uint _callbackMsg;
    private bool _registered;
    private bool _closing;
    private static readonly TimeSpan TaskbarSearchInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan EmbeddedTaskbarCheckInterval = TimeSpan.FromSeconds(4);
    private readonly DispatcherTimer _taskbarTimer = new(DispatcherPriority.Background) { Interval = TaskbarSearchInterval };
    private readonly DispatcherTimer _windowOrderTimer = new(DispatcherPriority.Background)
    {
        Interval = TimeSpan.FromSeconds(1)
    };
    private bool _checkingTaskbar;
    private Rectangle? _taskbarSlot;
    private Rectangle _lastTaskbarBounds;
    private long _nextFullTaskbarScan;
    private Rectangle? _bottomPosition;
    private CursorUsageInfo _lastUsage = CursorUsageInfo.Unknown;
    private CodexUsageInfo _lastCodex = CodexUsageInfo.Unknown;
    private LocalServiceStatus _lastBotMux = LocalServiceStatus.Unknown;
    private bool _clipboardPreviewActive;
    private TimeSpan _uptime;

    public StatsAppBarWindow()
    {
        InitializeComponent();
        Height = BarHeightDip;
        SourceInitialized += OnSourceInitialized;
        Closed += OnClosed;
        _taskbarTimer.Tick += (_, _) => CheckTaskbarPosition();
        _windowOrderTimer.Tick += (_, _) => RestoreWindowOrder();
        _noticeTimeout.Tick += (_, _) => ClearNotice();
        _stats.Sampled += OnStatsSampled;
        BotMuxStatusChip.MouseEnter += (_, _) => _stats.RefreshBotMuxNow();
        _clipboard.Changed += OnClipboardChanged;
    }

    public void Start()
    {
        if (!IsVisible)
            Show();
        RefreshPosition();
        _stats.Start();
        AttachClipboard();
        StartMusic();
    }

    public void Pause()
    {
        StopMusic();
        _pendingQuotaNotice = null;
        ClearNotice();
        _stats.Stop();
        _clipboard.Detach();
        CloseDetail();
        _taskbarTimer.Stop();
        _windowOrderTimer.Stop();
        DetachEmbeddedContent();
        _taskbarSlot = null;
        _bottomPosition = null;
        UnregisterAppBar();
        Hide();
        Opacity = 0;
    }

    public void Resume() => Start();

    /// <summary>休眠前：停采样、摘剪切板监听，减轻醒来瞬间的 UI 压力。</summary>
    public void SuspendForSleep()
    {
        if (_closing) return;
        StopMusic();
        _taskbarTimer.Stop();
        _windowOrderTimer.Stop();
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
        RefreshPosition();
        AttachClipboard();
        _stats.ResumeAfterSleep();
        StartMusic();
    }

    public void RefreshPosition()
    {
        if (_closing || !IsVisible)
            return;
        if (PreferTaskbarItem.IsChecked)
        {
            if (_taskbarSlot is null)
            {
                RegisterOrReposition();
                _windowOrderTimer.Start();
            }
            _taskbarTimer.Start();
            CheckTaskbarPosition();
        }
        else
        {
            _taskbarTimer.Stop();
            UseBottomBar();
        }
    }

    private void OnPlacementChanged(object sender, RoutedEventArgs e) => RefreshPosition();

    private void RestoreWindowOrder()
    {
        if (_closing || !IsVisible || _hwnd == IntPtr.Zero || _embeddedSource is { IsDisposed: false } ||
            (_taskbarSlot ?? _bottomPosition) is not { } position)
            return;

        var style = NativeMethods.GetWindowLong(_hwnd, NativeMethods.GwlExstyle);
        if ((style & NativeMethods.WsExTopmost) == 0 || TaskbarSlot.IsCoveredByShell(_hwnd, position))
        {
            NativeMethods.SetWindowPos(_hwnd, NativeMethods.HwndTopmost, 0, 0, 0, 0,
                NativeMethods.SwpNoactivate | NativeMethods.SwpNomove | NativeMethods.SwpNosize);
        }
    }

    private async void CheckTaskbarPosition()
    {
        if (_checkingTaskbar || !_taskbarTimer.IsEnabled || _closing || !IsVisible)
            return;

        var screen = WinForms.Screen.PrimaryScreen;
        if (screen is null)
            return;

        var dpi = VisualTreeHelper.GetDpi(this);
        var bounds = screen.Bounds;
        var minWidth = (int)Math.Ceiling(260 * dpi.DpiScaleX);
        var maxWidth = (int)Math.Ceiling(330 * dpi.DpiScaleX);
        var height = (int)Math.Round(BarHeightDip * dpi.DpiScaleY);
        var padding = (int)Math.Ceiling(5 * dpi.DpiScaleX);
        var previousSlot = _taskbarSlot;

        if (_embeddedSource is { IsDisposed: false } && TaskbarSlot.TryGetBounds(out var barBounds))
        {
            var unchanged = barBounds == _lastTaskbarBounds;
            _lastTaskbarBounds = barBounds;
            if (unchanged && Environment.TickCount64 < _nextFullTaskbarScan)
                return;
        }

        _checkingTaskbar = true;
        try
        {
            var (layoutKnown, slot) = await Task.Run(
                () => TaskbarSlot.Find(bounds, previousSlot, minWidth, maxWidth, height, padding));
            if (_closing || !IsVisible || !_taskbarTimer.IsEnabled)
                return;

            // Keep the last usable position while Explorer rebuilds its accessibility tree.
            if (!layoutKnown && _taskbarSlot is { } current && bounds.Contains(current) &&
                _embeddedSource is not { IsDisposed: true })
                return;

            if (slot is not { } target)
            {
                UseBottomBar();
                return;
            }

            if (TryEmbed(target))
            {
                _taskbarSlot = target;
                _taskbarTimer.Interval = EmbeddedTaskbarCheckInterval;
                _nextFullTaskbarScan = Environment.TickCount64 + 30_000;
                if (TaskbarSlot.TryGetBounds(out var embeddedBounds))
                    _lastTaskbarBounds = embeddedBounds;
                _windowOrderTimer.Stop();
                return;
            }

            UseBottomBar();
        }
        finally
        {
            _checkingTaskbar = false;
        }
    }

    private bool TryEmbed(Rectangle slot)
    {
        var parent = TaskbarSlot.GetHost(slot, out var position);
        if (parent == IntPtr.Zero)
            return false;

        if (_embeddedSource is { IsDisposed: false } current && _embeddedParent == parent)
        {
            return _taskbarSlot == slot ||
                NativeMethods.SetWindowPos(current.Handle, IntPtr.Zero, position.X, position.Y,
                    slot.Width, slot.Height, NativeMethods.SwpNoactivate | NativeMethods.SwpNozorder);
        }

        DetachEmbeddedContent();
        CloseDetail();
        var parameters = new HwndSourceParameters("DeskWidgets.Taskbar", slot.Width, slot.Height)
        {
            PositionX = slot.Left,
            PositionY = slot.Top,
            WindowStyle = unchecked((int)0x84000000), // WS_POPUP | WS_CLIPSIBLINGS
            ExtendedWindowStyle = NativeMethods.WsExNoactivate | NativeMethods.WsExToolwindow,
            UsesPerPixelOpacity = true
        };

        try
        {
            _embeddedSource = new HwndSource(parameters);
            _embeddedParent = parent;
            Content = null;
            SetCompactLayout(true);
            _embeddedSource.RootVisual = StatsContent;
            StatsContent.UpdateLayout();
            if (!TaskbarSlot.AttachWindow(_embeddedSource.Handle, parent) ||
                !NativeMethods.SetWindowPos(_embeddedSource.Handle, IntPtr.Zero, position.X, position.Y,
                slot.Width, slot.Height, NativeMethods.SwpNoactivate | NativeMethods.SwpShowwindow))
                return false;

            UnregisterAppBar();
            _bottomPosition = null;
            Opacity = 0;
            return true;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }

    private void DetachEmbeddedContent()
    {
        if (_embeddedSource is not { } source)
            return;

        _embeddedSource = null;
        _embeddedParent = IntPtr.Zero;
        CloseDetail();
        if (!source.IsDisposed)
        {
            source.RootVisual = null;
            source.Dispose();
        }
        if (Content is null)
            Content = StatsContent;
    }

    private void UseBottomBar()
    {
        if (_taskbarSlot is not null)
            CloseDetail();
        _taskbarSlot = null;
        _taskbarTimer.Interval = TaskbarSearchInterval;
        DetachEmbeddedContent();
        SetCompactLayout(false);
        RegisterOrReposition();
        if (IsVisible && !_closing)
            _windowOrderTimer.Start();
    }

    private void SetCompactLayout(bool compact)
    {
        MusicContent.HorizontalAlignment = compact ? System.Windows.HorizontalAlignment.Stretch : System.Windows.HorizontalAlignment.Left;
        MusicContent.Width = compact ? double.NaN : 307;
        StatsBorder.CornerRadius = new CornerRadius(compact ? 9 : 0);
        StatsBorder.BorderThickness = compact ? new Thickness(1) : new Thickness(0, 1, 0, 0);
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
        StopMusic();
        _taskbarTimer.Stop();
        _windowOrderTimer.Stop();
        DetachEmbeddedContent();
        CloseDetail();
        _stats.Sampled -= OnStatsSampled;
        _clipboard.Changed -= OnClipboardChanged;
        _noticeStory?.Stop();
        _noticeTimeout.Stop();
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
        var barPx = Math.Max(24, (int)Math.Round(BarHeightDip * dpi.DpiScaleY));
        var workArea = screen.WorkingArea;
        var target = new Rectangle(workArea.Left, Math.Max(workArea.Top, workArea.Bottom - barPx),
            workArea.Width, Math.Min(barPx, workArea.Height));

        if (!_registered)
        {
            if (_callbackMsg == 0)
                _callbackMsg = AppBarNative.RegisterWindowMessage("DesktopBox.StatsAppBar");

            var dataNew = NewData();
            dataNew.UCallbackMessage = _callbackMsg;
            _registered = AppBarNative.SHAppBarMessage(AppBarNative.AbmNew, ref dataNew) != 0;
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

        if (_registered)
        {
            var queried = AppBarNative.SHAppBarMessage(AppBarNative.AbmQueryPos, ref data) != 0;
            data.Rc.Top = data.Rc.Bottom - barPx;
            if (queried && data.Rc.Right > data.Rc.Left && data.Rc.Top >= bounds.Top &&
                AppBarNative.SHAppBarMessage(AppBarNative.AbmSetPos, ref data) != 0 &&
                data.Rc.Right > data.Rc.Left && data.Rc.Bottom > data.Rc.Top &&
                bounds.Contains(Rectangle.FromLTRB(data.Rc.Left, data.Rc.Top, data.Rc.Right, data.Rc.Bottom)))
            {
                target = Rectangle.FromLTRB(data.Rc.Left, data.Rc.Top, data.Rc.Right, data.Rc.Bottom);
            }
            else
            {
                UnregisterAppBar();
            }
        }

        if (target.Width <= 0 || target.Height <= 0 || _bottomPosition == target)
            return;

        Width = target.Width / dpi.DpiScaleX;
        Height = target.Height / dpi.DpiScaleY;
        if (NativeMethods.SetWindowPos(_hwnd, NativeMethods.HwndTopmost,
            target.Left, target.Top, target.Width, target.Height,
            NativeMethods.SwpNoactivate | NativeMethods.SwpShowwindow))
        {
            _bottomPosition = target;
            Opacity = 1;
        }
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

        if (_registered && _callbackMsg != 0 && unchecked((uint)msg) == _callbackMsg)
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

    private Action? _openReminder;

    internal bool ShowReminder(string text, Action open)
    {
        if (_closing || !IsVisible) return false;
        _openReminder = open;
        ShowCapsuleNotice("提醒", text, 12);
        StatsBorder.Cursor = System.Windows.Input.Cursors.Hand;
        SetNoticePreviewLayout(true);
        return true;
    }

    private void OnClipboardChanged(object? sender, ClipboardNotice notice)
    {
        if (_openReminder == null)
            ShowCapsuleNotice("已复制", notice.Preview?.Trim() ?? "", 5);
    }

    private void ShowCapsuleNotice(string badge, string preview, int seconds)
    {
        _clipboardPreviewActive = true;
        CloseDetail();
        UpdateCapsuleView();
        NoticeBadge.Visibility = Visibility.Visible;
        NoticeBadge.Background = NoticeBadgeGreen;
        NoticeBadgeText.Text = badge;
        NoticeText.Text = preview;
        NoticeText.ToolTip = string.IsNullOrEmpty(preview) ? badge : preview;
        NoticeText.Foreground = NoticeFlashFg;
        PlayNotice(NoticeFlashBg, seconds, fadeIn: false);
    }

    private void PlayNotice(System.Windows.Media.Color background, double seconds, bool fadeIn = true)
    {
        _noticeTimeout.Stop();
        _noticeStory?.Stop();
        NoticePanel.Background = new SolidColorBrush(background);
        NoticeContent.Opacity = fadeIn ? 0 : 1;

        var sb = new Storyboard();

        if (fadeIn)
        {
            var appear = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
            };
            Storyboard.SetTarget(appear, NoticeContent);
            Storyboard.SetTargetProperty(appear, new PropertyPath(UIElement.OpacityProperty));
            sb.Children.Add(appear);
        }

        var fadeOut = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(280))
        {
            BeginTime = TimeSpan.FromSeconds(seconds),
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn }
        };
        Storyboard.SetTarget(fadeOut, NoticeContent);
        Storyboard.SetTargetProperty(fadeOut, new PropertyPath(UIElement.OpacityProperty));
        sb.Children.Add(fadeOut);

        _noticeStory = sb;
        sb.Begin();
        _noticeTimeout.Interval = TimeSpan.FromSeconds(seconds) + fadeOut.Duration.TimeSpan;
        _noticeTimeout.Start();
    }

    private void ClearNotice()
    {
        _noticeTimeout.Stop();
        _noticeStory?.Stop();
        _openReminder = null;
        _clipboardPreviewActive = false;
        SetNoticePreviewLayout(false);
        NoticeBadge.Visibility = Visibility.Collapsed;
        NoticeBadgeText.Text = "";
        NoticeText.Text = "";
        NoticeText.ToolTip = null;
        NoticeContent.Opacity = 0;
        NoticePanel.Background = System.Windows.Media.Brushes.Transparent;
        UpdateCapsuleView();
        if (!_closing && MusicContent.Visibility != Visibility.Visible && _pendingQuotaNotice is { } pending)
        {
            _pendingQuotaNotice = null;
            ShowQuotaNotice(pending);
        }
    }

    private void SetNoticePreviewLayout(bool showPreview)
    {
        var labels = showPreview ? Visibility.Collapsed : Visibility.Visible;
        CodexLabel.Visibility = labels;
        CursorLabel.Visibility = labels;
        BotMuxLabel.Visibility = labels;
    }

    private void OnStatsSampled(object? sender, SystemStatsSample sample)
    {
        CheckQuotaAlerts(sample);
        var codexChanged = _lastCodex != sample.Codex;
        var cursorChanged = _lastUsage != sample.Cursor;
        var botMuxChanged = _lastBotMux != sample.BotMux;
        var detailsChanged = codexChanged || cursorChanged || botMuxChanged ||
            (int)_uptime.TotalMinutes != (int)sample.Uptime.TotalMinutes;
        if (detailsChanged)
            _detailBuiltAt = null;
        _lastCodex = sample.Codex;
        _lastUsage = sample.Cursor;
        _lastBotMux = sample.BotMux;
        _uptime = sample.Uptime;

        if (codexChanged)
        {
            double primary = sample.Codex.State == CodexUsageState.Ok ? sample.Codex.PercentUsed : -1;
            double weekly = sample.Codex.State == CodexUsageState.Ok ? sample.Codex.WeekPercent : -1;
            SetQuotaRing(CodexPrimaryRing, primary, 8);
            SetQuotaRing(CodexWeekRing, weekly, 5.3);
            SetQuotaText(StatsCodexPct, primary >= 0 ? primary : weekly, sample.Codex.State == CodexUsageState.Unknown);
        }
        if (cursorChanged)
        {
            double used = sample.Cursor.State == CursorUsageState.Ok ? sample.Cursor.PercentUsed : -1;
            SetQuotaRing(CursorQuotaRing, used, 8);
            SetQuotaText(StatsCursorPct, used, sample.Cursor.State == CursorUsageState.Unknown);
        }
        if (botMuxChanged)
        {
            BotMuxDot.Fill = sample.BotMux.State switch
            {
                LocalServiceRunState.Running => BotMuxRunningDot,
                LocalServiceRunState.Degraded => DetailQuotaOrange,
                _ => BotMuxIdleDot
            };
            BotMuxLabel.Text = $"BotMux {sample.BotMux.Label}";
            BotMuxStatusChip.ToolTip = CompactBotMuxDetails(sample.BotMux.Detail) ?? sample.BotMux.Detail ?? BotMuxLabel.Text;
        }

        if (DetailPopup.IsOpen)
        {
            if (detailsChanged)
                FillDetails();
            UpdateQuotaReadStatus();
        }
    }

    private SolidColorBrush QuotaColor(double percent) =>
        percent >= QuotaCriticalThreshold ? CursorBarRed : percent >= QuotaWarningThreshold ? CursorBarOrange : CursorBarBlue;

    private void SetQuotaText(TextBlock text, double percent, bool loading)
    {
        text.Text = percent >= 0 ? CodexUsageService.FormatPercent(Math.Clamp(percent, 0, 100)) : loading ? "…" : "—";
        text.Foreground = percent >= 0 ? QuotaColor(percent) : ValueText;
    }

    private void SetQuotaRing(System.Windows.Shapes.Path path, double percent, double radius)
    {
        path.Stroke = QuotaColor(percent);
        if (percent <= 0)
        {
            path.Data = null;
            return;
        }

        var center = new System.Windows.Point(10, 10);
        if (percent >= 100)
        {
            path.Data = new EllipseGeometry(center, radius, radius);
            return;
        }

        var angle = Math.Tau * percent / 100;
        var end = new System.Windows.Point(center.X + radius * Math.Sin(angle), center.Y - radius * Math.Cos(angle));
        var figure = new PathFigure { StartPoint = new System.Windows.Point(center.X, center.Y - radius) };
        figure.Segments.Add(new ArcSegment(end, new System.Windows.Size(radius, radius), 0, percent > 50,
            SweepDirection.Clockwise, true));
        path.Data = new PathGeometry(new[] { figure });
    }

    private void OnStatsClicked(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (_openReminder is { } open)
        {
            e.Handled = true;
            ClearNotice();
            Dispatcher.BeginInvoke(open);
            return;
        }
        if (_clipboardPreviewActive || MusicContent.Visibility == Visibility.Visible)
            return;

        e.Handled = true;
        if (DetailPopup.IsOpen)
        {
            CloseDetail();
            return;
        }

        DetailPopup.PlacementTarget = StatsBorder;
        FillDetails();
        UpdateQuotaReadStatus();
        DetailPopup.IsOpen = true;
    }

    private void CloseDetail() => DetailPopup.IsOpen = false;

    private long? _detailBuiltAt;

    private void FillDetails()
    {
        var minute = DateTime.Now.Ticks / TimeSpan.TicksPerMinute;
        if (_detailBuiltAt == minute)
            return;

        DetailRows.Children.Clear();

        var columns = new Grid();
        columns.ColumnDefinitions.Add(new ColumnDefinition());
        columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        columns.ColumnDefinitions.Add(new ColumnDefinition());
        DetailRows.Children.Add(columns);

        var codex = AddDetailCard(columns, 0, "Codex", _lastCodex.PlanName);
        _codexReadStatus = DetailText("");
        codex.Children.Add(_codexReadStatus);
        if (_lastCodex.State == CodexUsageState.Ok)
        {
            if (_lastCodex.PercentUsed >= 0)
                AddQuotaRow(codex, string.IsNullOrWhiteSpace(_lastCodex.Hint) ? "5 小时" : _lastCodex.Hint,
                    _lastCodex.PercentUsed, _lastCodex.PrimaryReset);
            if (_lastCodex.WeekPercent >= 0)
                AddQuotaRow(codex, "每周", _lastCodex.WeekPercent, _lastCodex.WeekResetText);
            if (_lastCodex.PercentUsed < 0 && _lastCodex.WeekPercent < 0)
                codex.Children.Add(DetailText("暂未读到额度"));
        }
        else
        {
            codex.Children.Add(DetailText(_lastCodex.State == CodexUsageState.Unknown ? "读取中" :
                _lastCodex.Message ?? "未登录或额度不可用"));
        }

        var cursor = AddDetailCard(columns, 2, "Cursor", _lastUsage.PlanName);
        _cursorReadStatus = DetailText("");
        cursor.Children.Add(_cursorReadStatus);
        if (_lastUsage.State == CursorUsageState.Ok)
        {
            var reset = _lastUsage.ResetAt ?? _lastUsage.ResetHint;
            if (_lastUsage.AutoPercent is { } auto)
                AddQuotaRow(cursor, "Cursor 模型", auto, reset);
            if (_lastUsage.ApiPercent is { } api)
                AddQuotaRow(cursor, "其他模型", api, reset);
            if (_lastUsage.AutoPercent is null && _lastUsage.ApiPercent is null && _lastUsage.PercentUsed >= 0)
                AddQuotaRow(cursor, _lastUsage.QuotaLabel ?? "账期额度", _lastUsage.PercentUsed, reset);
            if (_lastUsage.GrokPercent is { } grok)
                AddQuotaRow(cursor, "Grok Bot", grok, _lastUsage.GrokResetAt);
            if (_lastUsage.PercentUsed < 0 && _lastUsage.GrokPercent is null)
                cursor.Children.Add(DetailText("暂未读到额度"));
        }
        else
        {
            cursor.Children.Add(DetailText(_lastUsage.State == CursorUsageState.Unavailable ? "未登录" : "读取中"));
        }

        var bots = CompactBotMuxDetails(_lastBotMux.Detail);
        var botSummary = bots is null ? "" : $"  {bots}";
        var footer = DetailText($"BotMux {_lastBotMux.Label}{botSummary}   ·   开机 {SystemStatsService.FormatUptime(_uptime)}");
        DetailRows.Children.Add(footer);
        _detailBuiltAt = minute;
    }

    private static string? CompactBotMuxDetails(string? detail)
    {
        if (detail is null || !detail.StartsWith("botmux-", StringComparison.Ordinal))
            return null;

        return detail.Replace("botmux-", "#", StringComparison.Ordinal)
            .Replace(" · ", " ", StringComparison.Ordinal)
            .Replace(Environment.NewLine, " · ", StringComparison.Ordinal);
    }

    private static StackPanel AddDetailCard(Grid columns, int column, string title, string? subtitle = null)
    {
        var content = new StackPanel();
        content.Children.Add(DetailHeader(title, subtitle));
        var card = new Border
        {
            Child = content,
            Background = DetailSurface,
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(10, 7, 10, 8),
            Margin = new Thickness(0, 0, 0, 6)
        };
        Grid.SetColumn(card, column);
        columns.Children.Add(card);
        return content;
    }

    private static FrameworkElement DetailHeader(string title, string? subtitle)
    {
        var header = new System.Windows.Controls.WrapPanel { Margin = new Thickness(0, 0, 0, 3) };
        header.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = DetailTitleText,
            VerticalAlignment = VerticalAlignment.Center
        });
        if (!string.IsNullOrWhiteSpace(subtitle))
        {
            var planName = subtitle.Trim();
            var label = DetailText(planName.ToLowerInvariant() switch
            {
                "prolite" => "Pro Lite",
                "pro" => "Pro",
                "plus" => "Plus",
                "premium" => "Premium",
                "free" => "Free",
                "max" => "Max",
                "team" => "Team",
                "business" => "Business",
                "ent26" or "enterprise" => "Enterprise",
                _ => planName
            });
            label.Margin = new Thickness(0);
            header.Children.Add(new Border
            {
                Child = label,
                Margin = new Thickness(6, 0, 0, 0),
                Padding = new Thickness(4, 1, 4, 1),
                BorderBrush = DetailOutline,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                VerticalAlignment = VerticalAlignment.Center
            });
        }
        return header;
    }

    private static TextBlock DetailText(string text) => new()
    {
        Text = text,
        FontSize = 10,
        Foreground = DetailLabelText,
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(0, 2, 0, 0)
    };

    private void AddQuotaRow(StackPanel card, string title, double percent, string? reset)
    {
        var used = Math.Clamp(percent, 0, 100);
        var accent = used >= QuotaCriticalThreshold ? DetailQuotaRed :
            used >= QuotaWarningThreshold ? DetailQuotaOrange : DetailQuotaBlue;
        card.Children.Add(DetailText(title));
        var labels = new DockPanel { Margin = new Thickness(0, 1, 0, 3) };
        if (!string.IsNullOrWhiteSpace(reset))
        {
            var resetLabel = DetailText(FormatQuotaReset(reset));
            resetLabel.ToolTip = reset;
            resetLabel.VerticalAlignment = VerticalAlignment.Bottom;
            DockPanel.SetDock(resetLabel, Dock.Right);
            labels.Children.Add(resetLabel);
        }
        var usage = DetailText($"{CodexUsageService.FormatPercent(used)} 已用");
        usage.FontSize = 15;
        usage.FontWeight = FontWeights.SemiBold;
        usage.Foreground = accent;
        labels.Children.Add(usage);
        card.Children.Add(labels);
        card.Children.Add(new System.Windows.Controls.ProgressBar
        {
            Height = 4,
            Maximum = 100,
            Value = used,
            Foreground = accent,
            Background = DetailTrack,
            BorderThickness = new Thickness(0)
        });
    }

    private static string FormatQuotaReset(string reset)
    {
        var now = DateTime.Now;
        if (!DateTime.TryParseExact(reset, new[] { "yyyy-MM-dd HH:mm", "MM-dd HH:mm" },
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var timestamp))
            return reset;

        if (reset.Length == 11 && timestamp < now.AddMonths(-6))
            timestamp = timestamp.AddYears(1);

        var remaining = timestamp - now;
        if (remaining <= TimeSpan.Zero)
            return "待刷新";
        if (remaining.TotalDays >= 1)
            return $"{remaining.Days} 天 {remaining.Hours} 时后";
        if (remaining.TotalHours >= 1)
            return $"{remaining.Hours} 时 {remaining.Minutes} 分后";
        return $"{Math.Max(1, (int)Math.Ceiling(remaining.TotalMinutes))} 分后";
    }

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}
