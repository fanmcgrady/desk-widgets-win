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
    private void SetupTray()
    {
        _trayIcon?.Dispose();
        _trayIcon = CreateTrayIcon();
        _tray = new WinForms.NotifyIcon
        {
            Icon = _trayIcon,
            Visible = true,
            Text = "工作区",
        };
        var menu = new WinForms.ContextMenuStrip
        {
            Font = new System.Drawing.Font("Microsoft YaHei UI", 9.5f),
            ShowImageMargin = false,
            ShowCheckMargin = true,
            RenderMode = WinForms.ToolStripRenderMode.Professional,
            BackColor = TrayTheme.Panel,
            ForeColor = TrayTheme.Fg,
            Padding = new WinForms.Padding(4, 4, 4, 4),
        };
        menu.Renderer = new TrayMenuRenderer();
        void AddItem(string text, EventHandler onClick)
        {
            var item = new WinForms.ToolStripMenuItem(text)
            {
                ForeColor = TrayTheme.Fg,
                BackColor = TrayTheme.Panel,
                Padding = new WinForms.Padding(2, 4, 8, 4),
            };
            item.Click += onClick;
            menu.Items.Add(item);
        }
        AddItem("展开侧栏\t连按两下 Ctrl", (_, _) => Dispatcher.Invoke(WakeFromHotkey));
        AddItem("文件搜索\tAlt+空格", (_, _) => Dispatcher.Invoke(FocusFileSearchFromHotkey));
        AddItem("大模型输入\tCtrl+空格", (_, _) => Dispatcher.Invoke(FocusAgentInputFromHotkey));
        AddItem("收起侧栏", (_, _) => Dispatcher.Invoke(Collapse));
        _trayFencesItem = new WinForms.ToolStripMenuItem("显示桌面围栏")
        {
            CheckOnClick = true,
            ForeColor = TrayTheme.Fg,
            BackColor = TrayTheme.Panel,
            Padding = new WinForms.Padding(2, 4, 8, 4),
        };
        _trayFencesItem.CheckedChanged += (_, _) =>
        {
            if (_trayFenceMenuUpdating || _trayFencesItem is null) return;
            var show = _trayFencesItem.Checked;
            Dispatcher.Invoke(() =>
            {
                if (show)
                {
                    if (!DesktopBox.DesktopBoxRuntime.IsRunning)
                        DesktopBox.DesktopBoxRuntime.TryStart(allowOnBattery: true);
                    DesktopBox.DesktopBoxRuntime.SetPaused(false);
                }
                else
                {
                    DesktopBox.DesktopBoxRuntime.SetPaused(true);
                }
            });
        };
        menu.Items.Add(_trayFencesItem);
        menu.Items.Add(new WinForms.ToolStripSeparator { BackColor = TrayTheme.Panel });
        AddItem("登录并同步", async (_, _) => await Dispatcher.InvokeAsync(async () => await RunSyncAsync(true)));
        AddItem("打开同步配置", (_, _) => Dispatcher.Invoke(OpenSyncConfig));
        AddItem("退出微软账号", async (_, _) =>
        {
            await _sync.SignOutAsync();
            Dispatcher.Invoke(UpdateSyncHint);
        });
        menu.Items.Add(new WinForms.ToolStripSeparator { BackColor = TrayTheme.Panel });
        AddItem("邮箱设置", (_, _) => Dispatcher.Invoke(OpenMailSettingsFromTray));
        var pin = new WinForms.ToolStripMenuItem("钉住侧栏")
        {
            ForeColor = TrayTheme.Fg,
            BackColor = TrayTheme.Panel,
            Padding = new WinForms.Padding(2, 4, 8, 4),
        };
        pin.Click += (_, _) => Dispatcher.Invoke(() =>
        {
            BtnPin_Click(this, new RoutedEventArgs());
            pin.Checked = _pinned;
        });
        var auto = new WinForms.ToolStripMenuItem("开机自启")
        {
            CheckOnClick = true,
            ForeColor = TrayTheme.Fg,
            BackColor = TrayTheme.Panel,
            Padding = new WinForms.Padding(2, 4, 8, 4),
        };
        auto.CheckedChanged += (_, _) => Autostart.SetEnabled(auto.Checked);
        menu.Opening += (_, _) =>
        {
            pin.Checked = _pinned;
            auto.Checked = Autostart.IsEnabled();
            if (_trayFencesItem is not null)
            {
                _trayFenceMenuUpdating = true;
                _trayFencesItem.Checked = DesktopBox.DesktopBoxRuntime.IsRunning
                    && !DesktopBox.DesktopBoxRuntime.IsPaused;
                _trayFenceMenuUpdating = false;
            }
        };
        menu.Items.Add(pin);
        menu.Items.Add(auto);
        menu.Items.Add(new WinForms.ToolStripSeparator { BackColor = TrayTheme.Panel });
        AddItem("退出", (_, _) => Dispatcher.Invoke(Quit));
        _tray.ContextMenuStrip = menu;
        // 左键单击 / 双击：展开；已展开则置顶。右键仍出菜单。
        _tray.MouseClick += (_, e) =>
        {
            if (e.Button != WinForms.MouseButtons.Left) return;
            Dispatcher.Invoke(() =>
            {
                if (_expanded)
                {
                    Activate();
                    Topmost = true;
                }
                else ExpandFromTray();
            });
        };
        _tray.DoubleClick += (_, _) => Dispatcher.Invoke(ExpandFromTray);
    }

    /// <summary>工作区托盘图标：2×2 分格，黑绿启动风。</summary>
    private static DrawingIcon CreateTrayIcon()
    {
        var bmp = new System.Drawing.Bitmap(32, 32);
        using (var g = System.Drawing.Graphics.FromImage(bmp))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
            g.Clear(DrawingColor.Transparent);

            var soft = DrawingColor.FromArgb(0x33, 0x00, 0xFF, 0x66);
            var accent = DrawingColor.FromArgb(0x00, 0xFF, 0x66);
            var tile = DrawingColor.FromArgb(0xE6, 0x00, 0x1A, 0x0A);

            using (var softBrush = new System.Drawing.SolidBrush(soft))
                FillRoundRect(g, softBrush, 1, 1, 30, 30, 8);

            // 外框
            using (var accentBrush = new System.Drawing.SolidBrush(accent))
                FillRoundRect(g, accentBrush, 6, 6, 20, 20, 5);

            // 2×2 分格：工作区多页签
            using (var cell = new System.Drawing.SolidBrush(tile))
            {
                g.FillRectangle(cell, 9, 9, 6, 6);
                g.FillRectangle(cell, 17, 9, 6, 6);
                g.FillRectangle(cell, 9, 17, 6, 6);
            }
            using (var highlight = new System.Drawing.SolidBrush(DrawingColor.FromArgb(0x00, 0x1A, 0x0A)))
                g.FillRectangle(highlight, 17, 17, 6, 6);
        }

        // Clone 后释放 HICON，避免句柄泄漏；保留 bmp 直到 Icon 持有像素
        var hIcon = bmp.GetHicon();
        try
        {
            using var tmp = DrawingIcon.FromHandle(hIcon);
            return (DrawingIcon)tmp.Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
            bmp.Dispose();
        }
    }

    private static void FillRoundRect(System.Drawing.Graphics g, System.Drawing.Brush brush, int x, int y, int w, int h, int r)
    {
        using var path = new System.Drawing.Drawing2D.GraphicsPath();
        int d = r * 2;
        path.AddArc(x, y, d, d, 180, 90);
        path.AddArc(x + w - d, y, d, d, 270, 90);
        path.AddArc(x + w - d, y + h - d, d, d, 0, 90);
        path.AddArc(x, y + h - d, d, d, 90, 90);
        path.CloseFigure();
        g.FillPath(brush, path);
    }

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern bool DestroyIcon(IntPtr handle);

    /// <summary>与 App.xaml 主界面色板对齐：黑绿半透明启动风。</summary>
    private static class TrayTheme
    {
        public static readonly DrawingColor Panel = DrawingColor.FromArgb(0x12, 0x12, 0x12);
        public static readonly DrawingColor Fg = DrawingColor.FromArgb(0x00, 0xFF, 0x66);
        public static readonly DrawingColor Muted = DrawingColor.FromArgb(0x8A, 0x8A, 0x8A);
        public static readonly DrawingColor Accent = DrawingColor.FromArgb(0x00, 0xFF, 0x66);
        public static readonly DrawingColor AccentSoft = DrawingColor.FromArgb(0x33, 0x00, 0xFF, 0x66);
        public static readonly DrawingColor Hover = DrawingColor.FromArgb(0x22, 0x00, 0xFF, 0x66);
        public static readonly DrawingColor Line = DrawingColor.FromArgb(0x33, 0x00, 0xFF, 0x66);
        public static readonly DrawingColor Border = DrawingColor.FromArgb(0x44, 0x00, 0xFF, 0x66);
    }

    /// <summary>托盘菜单：黑底绿字，贴近启动窗观感。</summary>
    private sealed class TrayMenuRenderer : WinForms.ToolStripProfessionalRenderer
    {
        public TrayMenuRenderer() : base(new TrayColorTable())
        {
            RoundedEdges = false;
        }

        protected override void OnRenderToolStripBackground(WinForms.ToolStripRenderEventArgs e)
        {
            using var brush = new System.Drawing.SolidBrush(TrayTheme.Panel);
            e.Graphics.FillRectangle(brush, e.AffectedBounds);
        }

        protected override void OnRenderToolStripBorder(WinForms.ToolStripRenderEventArgs e)
        {
            using var pen = new System.Drawing.Pen(TrayTheme.Border);
            var r = e.AffectedBounds;
            e.Graphics.DrawRectangle(pen, r.X, r.Y, r.Width - 1, r.Height - 1);
        }

        protected override void OnRenderMenuItemBackground(WinForms.ToolStripItemRenderEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            var bounds = new System.Drawing.Rectangle(2, 0, e.Item.Width - 4, e.Item.Height);
            // 仅悬停铺软蓝底；已勾选不加底色，靠左侧对勾区分
            var fill = e.Item.Selected ? TrayTheme.AccentSoft : TrayTheme.Panel;
            using var brush = new System.Drawing.SolidBrush(fill);
            FillRoundRect(g, brush, bounds.X, bounds.Y + 1, bounds.Width, bounds.Height - 2, 6);
        }

        protected override void OnRenderItemText(WinForms.ToolStripItemTextRenderEventArgs e)
        {
            // 文字保持正文色；仅悬停时用 Accent，避免勾选项整行发蓝抢戏
            e.TextFont = new System.Drawing.Font("Microsoft YaHei UI", 9.5f);
            e.TextColor = e.Item.Selected ? TrayTheme.Accent : TrayTheme.Fg;
            base.OnRenderItemText(e);
        }

        protected override void OnRenderSeparator(WinForms.ToolStripSeparatorRenderEventArgs e)
        {
            var y = e.Item.ContentRectangle.Top + e.Item.ContentRectangle.Height / 2;
            using var pen = new System.Drawing.Pen(TrayTheme.Line);
            e.Graphics.DrawLine(pen, 10, y, e.Item.Width - 10, y);
        }

        protected override void OnRenderImageMargin(WinForms.ToolStripRenderEventArgs e)
        {
            using var brush = new System.Drawing.SolidBrush(TrayTheme.Panel);
            e.Graphics.FillRectangle(brush, e.AffectedBounds);
        }

        protected override void OnRenderItemCheck(WinForms.ToolStripItemImageRenderEventArgs e)
        {
            // 不画系统默认勾选框底，只留细对勾，贴近 Fluent 菜单
            var g = e.Graphics;
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;

            var cx = e.Item.ContentRectangle.X + 12;
            var cy = e.Item.ContentRectangle.Y + e.Item.Height / 2;
            using var pen = new System.Drawing.Pen(TrayTheme.Accent, 1.8f)
            {
                StartCap = System.Drawing.Drawing2D.LineCap.Round,
                EndCap = System.Drawing.Drawing2D.LineCap.Round,
                LineJoin = System.Drawing.Drawing2D.LineJoin.Round,
            };
            g.DrawLines(pen, new[]
            {
                new DrawingPoint(cx - 4, cy),
                new DrawingPoint(cx - 1, cy + 3),
                new DrawingPoint(cx + 5, cy - 4),
            });
        }
    }

    private sealed class TrayColorTable : WinForms.ProfessionalColorTable
    {
        public override DrawingColor MenuItemSelected => TrayTheme.AccentSoft;
        public override DrawingColor MenuItemSelectedGradientBegin => TrayTheme.AccentSoft;
        public override DrawingColor MenuItemSelectedGradientEnd => TrayTheme.AccentSoft;
        public override DrawingColor MenuItemBorder => TrayTheme.AccentSoft;
        public override DrawingColor MenuBorder => TrayTheme.Border;
        public override DrawingColor ToolStripDropDownBackground => TrayTheme.Panel;
        public override DrawingColor ImageMarginGradientBegin => TrayTheme.Panel;
        public override DrawingColor ImageMarginGradientMiddle => TrayTheme.Panel;
        public override DrawingColor ImageMarginGradientEnd => TrayTheme.Panel;
        public override DrawingColor SeparatorDark => TrayTheme.Line;
        public override DrawingColor SeparatorLight => TrayTheme.Panel;
        public override DrawingColor CheckBackground => TrayTheme.AccentSoft;
        public override DrawingColor CheckSelectedBackground => TrayTheme.AccentSoft;
        public override DrawingColor CheckPressedBackground => TrayTheme.AccentSoft;
    }

    private void Quit()
    {
        if (!FlushNoteSave())
        {
            ExpandFromTray();
            return;
        }
        UnregisterWakeHotkey();
        DetachNoteWatcher();
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        _edgeTimer.Stop();
        _syncTimer.Stop();
        StopWebCacheTimers();
        if (_displayDebounce != null)
        {
            _displayDebounce.Stop();
            _displayDebounce.Tick -= OnDisplayDebounceTick;
        }
        if (_powerResumeTimer != null)
        {
            _powerResumeTimer.Stop();
            _powerResumeTimer.Tick -= OnPowerResumeTick;
        }
        try { DesktopBoxRuntime.Stop(); } catch { /* ignore */ }
        if (_tray != null)
        {
            _tray.Visible = false;
            _tray.Dispose();
            _tray = null;
        }
        _trayIcon?.Dispose();
        _trayIcon = null;
        _allowClose = true;
        Close();
        System.Windows.Application.Current.Shutdown();
    }

}
