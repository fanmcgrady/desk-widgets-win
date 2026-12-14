using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using DrawingPoint = System.Drawing.Point;
using MediaBrush = System.Windows.Media.Brush;
using MediaColor = System.Windows.Media.Color;
using WinForms = System.Windows.Forms;

namespace DeskWidgets;

public partial class MainWindow
{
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

}
