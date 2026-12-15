using System.Collections.ObjectModel;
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
    // ----- 网安热点 -----
    private ulong? _cyberNavigationId;
    private DispatcherTimer? _cyberNavigationTimeout;

    private void StyleCyberModeTabs()
    {
        var accent = (MediaBrush)FindResource("Accent");
        var muted = (MediaBrush)FindResource("Muted");
        var fg = (MediaBrush)FindResource("Fg");
        var hot = _cyberListMode == CyberListMode.Hot;
        var fav = _cyberListMode == CyberListMode.Fav;
        var sources = _cyberListMode == CyberListMode.Sources;
        CyberModeHotBorder.BorderBrush = hot ? accent : MediaBrushes.Transparent;
        CyberModeHotText.Foreground = hot ? fg : muted;
        CyberModeHotText.FontWeight = hot ? FontWeights.SemiBold : FontWeights.Normal;
        CyberModeFavBorder.BorderBrush = fav ? accent : MediaBrushes.Transparent;
        CyberModeFavText.Foreground = fav ? fg : muted;
        CyberModeFavText.FontWeight = fav ? FontWeights.SemiBold : FontWeights.Normal;
        CyberModeSourceBorder.BorderBrush = sources ? accent : MediaBrushes.Transparent;
        CyberModeSourceText.Foreground = sources ? fg : muted;
        CyberModeSourceText.FontWeight = sources ? FontWeights.SemiBold : FontWeights.Normal;
        CyberNewsBody.Visibility = sources ? Visibility.Collapsed : Visibility.Visible;
        CyberSourceHost.Visibility = sources ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void CyberModeHot_Click(object sender, MouseButtonEventArgs e)
    {
        _cyberListMode = CyberListMode.Hot;
        StyleCyberModeTabs();
        HideCyberNewsDetail();
        await ShowCyberHotFromCacheThenMaybeFetchAsync();
        TryOpenFirstCyberNewsIfEmpty();
    }

    private void BtnCyberNewsRefresh_Click(object sender, RoutedEventArgs e) =>
        RefreshCyberNewsFromHotkey();

    /// <summary>← / 刷新按钮：热点强制拉取；收藏只重画列表。</summary>
    private void RefreshCyberNewsFromHotkey()
    {
        if (_tab != TabMode.Cyber) return;
        if (_cyberListMode == CyberListMode.Fav)
        {
            ShowCyberFavList();
            return;
        }
        _ = RefreshCyberNewsAsync(force: true);
    }

    private void CyberModeFav_Click(object sender, MouseButtonEventArgs e)
    {
        _cyberListMode = CyberListMode.Fav;
        StyleCyberModeTabs();
        HideCyberNewsDetail();
        ShowCyberFavList();
    }

    private void CyberModeSource_Click(object sender, MouseButtonEventArgs e)
    {
        _cyberListMode = CyberListMode.Sources;
        StyleCyberModeTabs();
        HideCyberNewsDetail();
        ShowCyberSourceList();
    }

    private void ShowCyberSourceList()
    {
        CyberNewsHint.Text = $"{_cyberNews.Sources.Count} 个源";
        CyberSourceStatus.Text = "名称可空，地址必填";
        CyberSourceList.Children.Clear();
        foreach (var feed in _cyberNews.Sources)
        {
            var capture = feed;
            var name = new TextBlock
            {
                Text = capture.Label,
                FontWeight = FontWeights.SemiBold,
                FontSize = 13,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var url = new TextBlock
            {
                Text = capture.Url,
                FontSize = 11,
                Foreground = (MediaBrush)FindResource("Muted"),
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 2, 0, 0),
            };
            var text = new StackPanel();
            text.Children.Add(name);
            text.Children.Add(url);
            var del = new System.Windows.Controls.Button
            {
                Content = "删除",
                Style = (Style)FindResource("MailGhostBtn"),
                Height = 28,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 0, 0),
            };
            del.Click += (_, _) =>
            {
                _cyberNews.RemoveSource(capture.Url);
                ShowCyberSourceList();
                UpdateCyberBadge();
            };
            var row = new DockPanel { Margin = new Thickness(0, 6, 0, 6) };
            DockPanel.SetDock(del, Dock.Right);
            row.Children.Add(del);
            row.Children.Add(text);
            CyberSourceList.Children.Add(row);
        }
    }

    private void BtnCyberSourceAdd_Click(object sender, RoutedEventArgs e)
    {
        var error = _cyberNews.TryAddSource(CyberSourceName.Text, CyberSourceUrl.Text);
        if (error != null)
        {
            CyberSourceStatus.Text = error;
            return;
        }
        CyberSourceName.Text = "";
        CyberSourceUrl.Text = "";
        CyberSourceStatus.Text = "已添加";
        ShowCyberSourceList();
        _ = RefreshCyberNewsAsync(force: true);
    }

    private void SetCyberHotHint(int? count = null)
    {
        var unread = count ?? _cyberNews.UnreadCount;
        var total = _cyberNews.CachedCount;
        var when = _cyberNews.LastFetchLocalText;
        if (total == 0)
        {
            CyberNewsHint.Text = string.IsNullOrEmpty(when)
                ? "暂无资讯（可点刷新）"
                : $"暂无资讯 · 上次拉取 {when}（可点刷新）";
            return;
        }
        CyberNewsHint.Text = unread > 0
            ? $"未读 {unread} / 共 {total}"
            : string.IsNullOrEmpty(when)
                ? $"共 {total} · 全部已读"
                : $"共 {total} · 全部已读 · 拉取 {when}";
    }

    private void SetCyberFavHint()
    {
        var n = _cyberNews.Favorites.Count;
        CyberNewsHint.Text = n == 0 ? "暂无收藏" : $"{n} 条";
    }

    private void ShowCyberFavList()
    {
        RenderCyberNewsList(_cyberNews.Favorites, fromHot: false);
        SetCyberFavHint();
    }

    private void ShowCyberHotList(IReadOnlyList<CyberNewsItem>? items = null)
    {
        var list = items ?? _cyberNews.CachedUnread;
        RenderCyberNewsList(list, fromHot: true);
        SetCyberHotHint(list.Count);
    }

    /// <summary>先画本地收件箱；无缓存或已到间隔再联网。</summary>
    private async Task ShowCyberHotFromCacheThenMaybeFetchAsync()
    {
        var cached = _cyberNews.CachedUnread;
        ShowCyberHotList(cached);
        UpdateCyberBadge();
        if (cached.Count == 0 || _cyberNews.IsFetchDue)
            await RefreshCyberNewsAsync(force: cached.Count == 0);
    }

    /// <summary>热点页无详情时，优先打开第一条未读；不立刻标已读。</summary>
    private void TryOpenFirstCyberNewsIfEmpty()
    {
        if (_tab != TabMode.Cyber || _cyberListMode != CyberListMode.Hot) return;
        if (_cyberNewsOpen != null) return;
        var list = _cyberNews.CachedUnread;
        if (list.Count == 0) return;
        var first = list.FirstOrDefault(i => !_cyberNews.IsRead(i)) ?? list[0];
        OpenCyberNewsDetail(first, dismissFromHot: false);
    }

    private async Task PollCyberNewsAsync(bool silent)
    {
        try
        {
            // 静默/整点遵守拉取间隔；手动刷新走 RefreshCyberNewsAsync(force: true)
            await _cyberNews.RefreshAsync(force: false);
            UpdateCyberBadge();
            // 停留在热点页时刷新列表（手动/整点共用）
            if (_tab == TabMode.Cyber && _cyberListMode == CyberListMode.Hot
                && (!silent || !_cyberNewsLoading))
                ShowCyberHotList();
        }
        catch
        {
            if (!silent) CyberNewsHint.Text = "拉取失败";
        }
    }

    private void UpdateCyberBadge()
    {
        var n = _cyberNews.UnreadCount;
        var text = n.ToString();
        CyberTabBadgeText.Text = text;
        CyberTabBadge.Visibility = n > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_tab == TabMode.Cyber && _cyberListMode == CyberListMode.Hot)
            SetCyberHotHint(n);
    }

    private async Task RefreshCyberNewsAsync(bool force = false)
    {
        if (_cyberNewsLoading) return;
        _cyberNewsLoading = true;
        CyberNewsHint.Text = "拉取中…";
        try
        {
            var items = await _cyberNews.RefreshAsync(force);
            UpdateCyberBadge();
            if (_tab != TabMode.Cyber)
                return;
            if (_cyberListMode == CyberListMode.Sources)
            {
                CyberNewsHint.Text = $"{_cyberNews.Sources.Count} 个源";
                return;
            }
            if (_cyberListMode != CyberListMode.Hot) return;
            ShowCyberHotList(items);
            // 进页/刷新后若还没打开详情，默认看第一条
            TryOpenFirstCyberNewsIfEmpty();
        }
        catch
        {
            if (_tab == TabMode.Cyber)
            {
                CyberNewsHint.Text = "拉取失败";
                if (_cyberListMode == CyberListMode.Hot && CyberNewsList.Items.Count == 0)
                    ShowCyberHotList(Array.Empty<CyberNewsItem>());
            }
        }
        finally
        {
            _cyberNewsLoading = false;
        }
    }

    private ObservableCollection<CyberNewsRow> _cyberRows = new();

    private sealed record CyberNewsRow(CyberNewsItem Item, bool FromHot, bool Read)
    {
        public string Preview => FormatCyberListPreview(Item);

        public string Meta
        {
            get
            {
                var published = Item.Published?.ToLocalTime().ToString("MM-dd HH:mm");
                var source = string.IsNullOrEmpty(published) ? Item.Source : $"{Item.Source} · {published}";
                return Read ? source + " · 已读" : source;
            }
        }
    }

    private void RenderCyberNewsList(IReadOnlyList<CyberNewsItem> items, bool fromHot)
    {
        CyberNewsEmpty.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        CyberNewsEmpty.Text = fromHot ? "暂无热点，稍后再试" : "还没有收藏，在详情里点「收藏」";
        var rows = items.Select(item => new CyberNewsRow(item, fromHot, fromHot && _cyberNews.IsRead(item)));
        if (_cyberRows.SequenceEqual(rows))
            return;

        _cyberRows = new ObservableCollection<CyberNewsRow>(rows);
        CyberNewsList.ItemsSource = _cyberRows;
    }

    private void CyberNewsRow_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: CyberNewsRow row })
            return;

        e.Handled = true;
        OpenCyberNewsDetail(row.Item, dismissFromHot: row.FromHot);
    }

    private static string FormatCyberListPreview(CyberNewsItem item)
    {
        var s = (item.Summary ?? "").Trim();
        if (s.Length == 0) return "";
        if (s.Length > 110) s = s[..110] + "…";
        return s;
    }

    private async void OpenCyberNewsDetail(CyberNewsItem item, bool dismissFromHot)
    {
        if (dismissFromHot)
        {
            _cyberNews.MarkRead(item.Id);
            UpdateCyberBadge();
            for (var i = 0; i < _cyberRows.Count; i++)
            {
                var row = _cyberRows[i];
                if (row.FromHot && !row.Read && _cyberNews.IsRead(row.Item))
                    _cyberRows[i] = row with { Read = true };
            }
        }

        var wasEmpty = _cyberNewsOpen == null;
        _cyberNewsOpen = item;
        var when = item.Published?.ToLocalTime().ToString("MM-dd HH:mm");
        CyberNewsDetailSource.Text = string.IsNullOrEmpty(when)
            ? $"{item.Source} · {item.Title}"
            : $"{item.Source} · {when} · {item.Title}";
        BtnCyberNewsFav.Visibility = Visibility.Visible;
        BtnCyberNewsWeixin.Visibility = Visibility.Visible;
        BtnCyberNewsWeixin.Content = "分享";
        UpdateCyberFavButton();
        UpdateCyberFallbackSummary(item);
        await NavigateCyberWebAsync(item.Link);
        // 仅首次打开详情时 Activate；连切新闻时抢焦点会让 WebView 停在旧页
        if (wasEmpty && ReferenceEquals(_cyberNewsOpen, item))
        {
            ScheduleShellFocusReclaim(
                activate: true,
                when: () => _expanded && _tab == TabMode.Cyber);
        }
    }

    private void UpdateCyberFavButton()
    {
        if (_cyberNewsOpen == null) return;
        var fav = _cyberNews.IsFavorite(_cyberNewsOpen.Id);
        BtnCyberNewsFav.Content = fav ? "取消收藏" : "收藏";
    }

    private void HideCyberNewsDetail()
    {
        if (_cyberNewsOpen is null && _cyberWebTargetUrl is null && _cyberWeb?.Visibility != Visibility.Visible)
            return;

        _cyberNewsOpen = null;
        CancelCyberNavigation();
        CyberNewsDetailSource.Text = "→ 下一条 · ← 刷新 · ↓/空格下翻 · ↑/Shift+空格上翻";
        BtnCyberNewsFav.Content = "收藏";
        BtnCyberNewsFav.Visibility = Visibility.Collapsed;
        BtnCyberNewsWeixin.Content = "分享";
        BtnCyberNewsWeixin.Visibility = Visibility.Collapsed;
        UpdateCyberFallbackSummary(null);
        ShowCyberFallback("从左侧选择一条新闻");
        if (_cyberWeb is { } web)
            BlankCyberWeb(web);
    }

    private void UnloadCyberWeb()
    {
        if (_cyberWeb is not { } web)
            return;

        _cyberWeb = null;
        _cyberWebInit = null;
        _cyberWebReady = false;
        HideCyberNewsDetail();
        CyberNewsWebHost.Children.Remove(web);
        web.Dispose();
    }

    private static void BlankCyberWeb(Microsoft.Web.WebView2.Wpf.WebView2 web)
    {
        try
        {
            if (web.CoreWebView2 == null) return;
            web.CoreWebView2.Stop();
            web.CoreWebView2.Navigate("about:blank");
        }
        catch { /* ignore */ }
    }

    private void BtnCyberNewsNext_Click(object sender, RoutedEventArgs e) => OpenCyberNewsNext();

    /// <summary>详情页翻页：↓/空格 下翻，↑/Shift+空格 上翻。走 WM_MOUSEWHEEL，滑动曲线与鼠标滚轮相同。</summary>
    private void ScrollCyberNewsPage(bool forward)
    {
        if (_tab != TabMode.Cyber || _cyberNewsOpen == null) return;
        if (_cyberWeb is not { CoreWebView2: not null, Visibility: Visibility.Visible } web) return;

        // 按住方向键时系统会连发；略作间隔，避免一秒钟滚出十几格。
        // 间隔短于 Chromium 滚轮动画时长，连续格会接在同一段滑动上，而不是一跳一跳。
        var now = DateTime.UtcNow;
        if (now - _cyberScrollAtUtc < TimeSpan.FromMilliseconds(80)) return;
        _cyberScrollAtUtc = now;

        // 滚轮向前（离开用户）是正值，页面向下的内容上移；下翻用负值。
        var delta = forward ? -WheelDeltaUnit : WheelDeltaUnit;
        if (!TryPostMouseWheel(web, delta))
            SmoothScrollCyberFallback(web, forward);
    }

    /// <summary>把滚轮消息投到 WebView2 的渲染窗。命中点取页面中部，和光标停在正文上滚轮一样。</summary>
    private static bool TryPostMouseWheel(Microsoft.Web.WebView2.Wpf.WebView2 web, int delta)
    {
        try
        {
            var host = web.Handle;
            if (host == IntPtr.Zero) return false;
            var target = FindRenderWidgetHost(host);
            if (target == IntPtr.Zero) target = host;
            if (!GetClientRect(target, out var rc)) return false;
            var width = rc.Right - rc.Left;
            var height = rc.Bottom - rc.Top;
            if (width < 2 || height < 2) return false;

            var pt = new NativePoint { X = width / 2, Y = height / 2 };
            if (!ClientToScreen(target, ref pt)) return false;
            return PostMessage(target, WmMouseWheel, MakeWheelWParam(delta), MakeLParam(pt.X, pt.Y));
        }
        catch
        {
            return false;
        }
    }

    private static IntPtr FindRenderWidgetHost(IntPtr root)
    {
        IntPtr found = IntPtr.Zero;
        var bestArea = 0;
        EnumChildProc proc = (hwnd, _) =>
        {
            var sb = new System.Text.StringBuilder(256);
            if (GetClassName(hwnd, sb, sb.Capacity) > 0
                && sb.ToString().Contains("Chrome_RenderWidgetHostHWND", StringComparison.Ordinal)
                && GetClientRect(hwnd, out var rc))
            {
                var area = Math.Max(0, rc.Right - rc.Left) * Math.Max(0, rc.Bottom - rc.Top);
                if (area >= bestArea)
                {
                    bestArea = area;
                    found = hwnd;
                }
            }
            return true;
        };
        EnumChildWindows(root, proc, IntPtr.Zero);
        return found;
    }

    private static IntPtr MakeWheelWParam(int delta)
    {
        unchecked
        {
            return (IntPtr)((uint)(ushort)(short)delta << 16);
        }
    }

    private static IntPtr MakeLParam(int x, int y)
    {
        unchecked
        {
            var packed = ((uint)(ushort)(short)y << 16) | (ushort)(short)x;
            return (IntPtr)(int)packed;
        }
    }

    /// <summary>渲染窗还没建好时的退路：追着目标滚动，连续按键接在同一段上。</summary>
    private static void SmoothScrollCyberFallback(Microsoft.Web.WebView2.Wpf.WebView2 web, bool forward)
    {
        var step = forward ? 100 : -100;
        _ = web.CoreWebView2.ExecuteScriptAsync(
            "(function(dy){"
            + "var s=window.__dwWheel||(window.__dwWheel={raf:0,target:null,el:null});"
            + "var cx=Math.floor(innerWidth/2),cy=Math.floor(innerHeight/2);"
            + "function find(x,y){var n=document.elementFromPoint(x,y),h=0;"
            + "while(n&&h++<25){if(n===document.body||n===document.documentElement)break;"
            + "var oy=getComputedStyle(n).overflowY;"
            + "if((oy==='auto'||oy==='scroll'||oy==='overlay')&&n.scrollHeight>n.clientHeight+4)return n;"
            + "n=n.parentElement;}"
            + "return document.scrollingElement||document.documentElement;}"
            + "var el=find(cx,cy);if(!el)return;"
            + "if(s.el!==el){s.el=el;s.target=null;}"
            + "var max=Math.max(0,el.scrollHeight-el.clientHeight);"
            + "var base=s.target==null?el.scrollTop:s.target;"
            + "s.target=Math.max(0,Math.min(max,base+dy));"
            + "if(s.raf)return;"
            + "var last=performance.now();"
            + "function frame(now){"
            + "var dt=Math.min(48,now-last);last=now;"
            + "var live=Math.max(0,el.scrollHeight-el.clientHeight);"
            + "s.target=Math.max(0,Math.min(live,s.target));"
            + "var left=s.target-el.scrollTop;"
            + "if(Math.abs(left)<0.6){el.scrollTop=s.target;s.raf=0;s.target=null;return;}"
            + "el.scrollTop+=left*(1-Math.exp(-dt/80));"
            + "s.raf=requestAnimationFrame(frame);}"
            + "s.raf=requestAnimationFrame(frame);"
            + "})(" + step + ")");
    }

    /// <summary>无详情 → 列表第一条；已有详情 → 下一条。</summary>
    private void OpenCyberNewsNext()
    {
        if (_tab != TabMode.Cyber) return;

        if (_cyberListMode == CyberListMode.Hot)
        {
            // → ：当前条标已读，优先下一条未读；没有未读则按列表顺序下一条
            if (_cyberNewsOpen != null)
                _cyberNews.MarkRead(_cyberNewsOpen.Id);
            var list = _cyberNews.CachedUnread;
            if (list.Count == 0)
            {
                UpdateCyberBadge();
                ShowCyberHotList();
                CyberNewsHint.Text = "没有更多资讯";
                return;
            }
            CyberNewsItem? next = null;
            if (_cyberNewsOpen != null)
            {
                var hotIdx = -1;
                for (var i = 0; i < list.Count; i++)
                {
                    if (string.Equals(list[i].Id, _cyberNewsOpen.Id, StringComparison.OrdinalIgnoreCase))
                    {
                        hotIdx = i;
                        break;
                    }
                }
                for (var i = hotIdx + 1; i < list.Count; i++)
                {
                    if (!_cyberNews.IsRead(list[i]))
                    {
                        next = list[i];
                        break;
                    }
                }
                if (next == null && hotIdx >= 0 && hotIdx + 1 < list.Count)
                    next = list[hotIdx + 1];
            }
            next ??= list.FirstOrDefault(i => !_cyberNews.IsRead(i)) ?? list[0];
            OpenCyberNewsDetail(next, dismissFromHot: false);
            UpdateCyberBadge();
            ShowCyberHotList();
            return;
        }

        var favs = _cyberNews.Favorites;
        if (favs.Count == 0)
        {
            CyberNewsHint.Text = "暂无收藏";
            return;
        }

        // 无详情：打开第一条
        if (_cyberNewsOpen == null)
        {
            OpenCyberNewsDetail(favs[0], dismissFromHot: false);
            return;
        }

        var idx = -1;
        for (var i = 0; i < favs.Count; i++)
        {
            if (string.Equals(favs[i].Id, _cyberNewsOpen.Id, StringComparison.OrdinalIgnoreCase))
            {
                idx = i;
                break;
            }
        }

        if (idx < 0)
        {
            OpenCyberNewsDetail(favs[0], dismissFromHot: false);
            return;
        }

        if (idx + 1 >= favs.Count)
        {
            CyberNewsHint.Text = "已是最后一条";
            return;
        }

        OpenCyberNewsDetail(favs[idx + 1], dismissFromHot: false);
    }

    private async Task EnsureCyberWebAsync()
    {
        if (_cyberWeb is null)
        {
            _cyberWeb = new Microsoft.Web.WebView2.Wpf.WebView2
            {
                Visibility = Visibility.Collapsed,
                DefaultBackgroundColor = System.Drawing.Color.White
            };
            _cyberWeb.PreviewGotKeyboardFocus += WebView_PreviewGotKeyboardFocus;
            _cyberWeb.IsVisibleChanged += OnPreviewWebVisibilityChanged;
            CyberNewsWebHost.Children.Add(_cyberWeb);
        }
        var web = _cyberWeb;
        if (_cyberWebReady && web.CoreWebView2 is not null)
            return;

        var initialization = _cyberWebInit ??= InitializeCyberWebAsync(web);
        await initialization;
        if (ReferenceEquals(_cyberWebInit, initialization) && !_cyberWebReady)
            _cyberWebInit = null;
    }

    private async Task InitializeCyberWebAsync(Microsoft.Web.WebView2.Wpf.WebView2 web)
    {
        try
        {
            await web.EnsureCoreWebView2Async();
            if (!ReferenceEquals(web, _cyberWeb) || web.CoreWebView2 is not { } core) return;
            var settings = core.Settings;
            settings.AreDefaultContextMenusEnabled = true;
            settings.IsStatusBarEnabled = false;
            settings.AreDevToolsEnabled = false;
            settings.IsZoomControlEnabled = true;
            web.ZoomFactor = 1.0;
            try { await core.AddScriptToExecuteOnDocumentCreatedAsync(CyberPageCleaner.Script); }
            catch (Exception ex) when (ex is COMException or InvalidOperationException) { /* Articles can still load. */ }
            if (!ReferenceEquals(web, _cyberWeb)) return;
            core.NewWindowRequested += (_, e) =>
            {
                e.Handled = true;
                if (IsHttpOrHttps(e.Uri))
                    OpenExternalUrl(e.Uri);
            };
            core.NavigationStarting += CyberWeb_NavigationStarting;
            core.NavigationCompleted += CyberWeb_NavigationCompleted;
            _cyberWebReady = true;
        }
        catch
        {
            if (ReferenceEquals(web, _cyberWeb))
                _cyberWebReady = false;
        }
    }

    private void CyberWeb_NavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        if (!ReferenceEquals(sender, _cyberWeb?.CoreWebView2) || _cyberWebTargetUrl == null ||
            _cyberNavigationId != null || e.IsRedirected)
            return;

        if (Uri.TryCreate(e.Uri, UriKind.Absolute, out var requested) &&
            Uri.TryCreate(_cyberWebTargetUrl, UriKind.Absolute, out var target) &&
            requested.Equals(target))
            _cyberNavigationId = e.NavigationId;
    }

    private void CyberWeb_NavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        if (_cyberWeb is not { CoreWebView2: { } core } web || !ReferenceEquals(sender, core) ||
            _cyberNavigationId != e.NavigationId)
            return;

        _cyberNavigationTimeout?.Stop();
        _cyberNavigationId = null;
        _cyberWebTargetUrl = null;
        if (!e.IsSuccess || e.HttpStatusCode >= 400)
        {
            ShowCyberFallback(e.HttpStatusCode >= 400
                ? $"原网页返回 HTTP {e.HttpStatusCode}，可点「浏览器」打开"
                : "页面加载失败，可点「浏览器」打开");
            return;
        }

        CyberNewsFallback.Visibility = Visibility.Collapsed;
        web.Visibility = Visibility.Visible;
        if (!web.IsVisible)
            _ = SuspendHiddenWebViewAsync(web);
    }

    private void UpdateCyberFallbackSummary(CyberNewsItem? item)
    {
        var summary = item?.Summary?.Trim() ?? "";
        CyberNewsWebSummary.Text = summary.Length > 540 ? summary[..540] + "…" : summary;
        CyberNewsWebSummary.Visibility = summary.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowCyberFallback(string message)
    {
        if (_cyberWeb is { } web)
            web.Visibility = Visibility.Collapsed;
        CyberNewsWebHint.Text = message;
        CyberNewsFallback.Visibility = Visibility.Visible;
    }

    private void CancelCyberNavigation()
    {
        _cyberWebNavEpoch++;
        _cyberNavCts?.Cancel();
        _cyberWebTargetUrl = null;
        _cyberNavigationId = null;
        _cyberNavigationTimeout?.Stop();
        try { _cyberWeb?.CoreWebView2?.Stop(); }
        catch (InvalidOperationException) { /* WebView 已关闭。 */ }
        catch (COMException) { /* 浏览器进程已退出。 */ }
    }

    private void CyberNavigationTimeout_Tick(object? sender, EventArgs e)
    {
        CancelCyberNavigation();
        ShowCyberFallback("页面加载超时，可点「浏览器」打开或重新选择新闻");
    }

    private async Task NavigateCyberWebAsync(string? url)
    {
        CancelCyberNavigation();
        if (!IsHttpOrHttps(url) || !Uri.TryCreate(url!.Trim(), UriKind.Absolute, out var target))
        {
            ShowCyberFallback("这条新闻没有可用的原文链接");
            return;
        }

        var cts = new CancellationTokenSource();
        _cyberNavCts = cts;
        var epoch = _cyberWebNavEpoch;
        ShowCyberFallback("正在加载原文…");
        if (_cyberNavigationTimeout == null)
        {
            _cyberNavigationTimeout = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
            _cyberNavigationTimeout.Tick += CyberNavigationTimeout_Tick;
        }
        _cyberNavigationTimeout.Start();

        try
        {
            // 合并连续切换，等侧栏尺寸稳定后再创建或导航。
            await Task.Delay(50, cts.Token);
            while (_islandAnimating)
                await Task.Delay(32, cts.Token);

            await EnsureCyberWebAsync();
            if (epoch != _cyberWebNavEpoch) return;
            if (!_cyberWebReady || _cyberWeb is not { CoreWebView2: { } core } web)
            {
                _cyberNavigationTimeout.Stop();
                ShowCyberFallback("内置浏览器不可用，可点「浏览器」打开");
                return;
            }

            core.Resume();
            web.ZoomFactor = 1.0;
            _cyberWebTargetUrl = target.AbsoluteUri;
            if (string.Equals(core.Source, _cyberWebTargetUrl, StringComparison.Ordinal))
                core.Reload();
            else
                core.Navigate(_cyberWebTargetUrl);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (Exception ex) when (ex is InvalidOperationException or COMException or ArgumentException)
        {
            if (epoch != _cyberWebNavEpoch) return;
            CancelCyberNavigation();
            ShowCyberFallback("页面加载失败，可点「浏览器」打开");
        }
        finally
        {
            if (ReferenceEquals(_cyberNavCts, cts))
                _cyberNavCts = null;
            cts.Dispose();
        }
    }

    private void BtnCyberNewsOpen_Click(object sender, RoutedEventArgs e)
    {
        var link = _cyberNewsOpen?.Link;
        if (!IsHttpOrHttps(link)) return;
        OpenExternalUrl(link);
    }

    /// <summary>
    /// 分享到微信：先复制标题+链接，再发 Ctrl+Alt+W（微信唤醒热键），会话里粘贴即可。
    /// </summary>
    private void BtnCyberNewsWeixin_Click(object sender, RoutedEventArgs e)
    {
        var item = _cyberNewsOpen;
        if (item == null) return;
        var link = (item.Link ?? "").Trim();
        if (string.IsNullOrWhiteSpace(link))
        {
            BtnCyberNewsWeixin.Content = "无链接";
            return;
        }

        var text = string.IsNullOrWhiteSpace(item.Source)
            ? $"{item.Title}\n{link}"
            : $"【{item.Source}】{item.Title}\n{link}";
        try
        {
            System.Windows.Clipboard.SetText(text);
        }
        catch
        {
            BtnCyberNewsWeixin.Content = "复制失败";
            return;
        }

        // 稍后再发热键，避免本窗还占着键盘焦点时被吃掉
        _ = Dispatcher.BeginInvoke(() =>
        {
            SendCtrlAltW();
            BtnCyberNewsWeixin.Content = "已复制";
            var reset = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            reset.Tick += (_, _) =>
            {
                reset.Stop();
                if (BtnCyberNewsWeixin.Visibility == Visibility.Visible)
                    BtnCyberNewsWeixin.Content = "分享";
            };
            reset.Start();
        }, DispatcherPriority.ApplicationIdle);
    }

    /// <summary>模拟 Ctrl+Alt+W，走微信桌面端已登记的唤醒快捷键。</summary>
    private static void SendCtrlAltW()
    {
        try
        {
            keybd_event((byte)VkControl, 0, 0, UIntPtr.Zero);
            keybd_event((byte)VkMenu, 0, 0, UIntPtr.Zero);
            keybd_event(VkW, 0, 0, UIntPtr.Zero);
            keybd_event(VkW, 0, KeyeventfKeyup, UIntPtr.Zero);
            keybd_event((byte)VkMenu, 0, KeyeventfKeyup, UIntPtr.Zero);
            keybd_event((byte)VkControl, 0, KeyeventfKeyup, UIntPtr.Zero);
        }
        catch { /* ignore */ }
    }

    private void BtnCyberNewsFav_Click(object sender, RoutedEventArgs e)
    {
        if (_cyberNewsOpen == null) return;
        if (_cyberNews.IsFavorite(_cyberNewsOpen.Id))
        {
            _cyberNews.RemoveFavorite(_cyberNewsOpen.Id);
            if (_cyberListMode == CyberListMode.Fav)
            {
                ShowCyberFavList();
                HideCyberNewsDetail();
                return;
            }
        }
        else
        {
            _cyberNews.AddFavorite(_cyberNewsOpen);
        }
        UpdateCyberFavButton();
    }

}
