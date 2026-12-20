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
    // ----- tabs -----
    private bool InvokeTabClick(MouseButtonEventHandler handler)
    {
        var args = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
        {
            RoutedEvent = UIElement.MouseLeftButtonUpEvent,
        };
        handler(this, args);
        return true;
    }

    private void TabNote_Click(object sender, MouseButtonEventArgs e)
    {
        if (!FlushNoteSave()) return;
        _tab = TabMode.Note;
        if (_editingTodoId == null)
        {
            ReloadNoteList();
            LoadActiveNote();
        }
        StyleTabs();
        UpdateNoteChrome();
    }

    private void TabTodo_Click(object sender, MouseButtonEventArgs e)
    {
        if (!FlushNoteSave()) return;
        RefreshNoteChipTitlesIfNeeded();
        ExitTodoEditMode();
        _tab = TabMode.Todo;
        StyleTabs();
        RefreshTodoScope();
    }

    private void TabMail_Click(object sender, MouseButtonEventArgs e)
    {
        if (!FlushNoteSave()) return;
        RefreshNoteChipTitlesIfNeeded();
        ExitTodoEditMode();
        _tab = TabMode.Mail;
        StyleTabs();
        _ = EnterMailTabAsync();
    }

    private void TabAgent_Click(object sender, MouseButtonEventArgs e) => OpenInputTab(TabMode.Agent);

    private void TabFile_Click(object sender, MouseButtonEventArgs e) => OpenInputTab(TabMode.File);

    private void OpenInputTab(TabMode tab, bool wake = false)
    {
        if (!FlushNoteSave())
        {
            if (wake && !_expanded) ExpandFromTray(keyboard: true);
            return;
        }
        RefreshNoteChipTitlesIfNeeded();
        ExitTodoEditMode();
        // 先切页再展开，避免按上一页的宽度显示一次，随后又中止动画重新定位。
        _tab = tab;
        StyleTabs();
        if (wake && !_expanded)
            ExpandFromTray(keyboard: true);

        if (tab == TabMode.Agent)
        {
            FocusAgentInputSoon();
            _ = EnterAgentTabAsync();
            return;
        }

        FocusFileSearchSoon();
        EnsureFencesVisibleForFileTab();
        FenceSettings.ReloadFromDisk();
        _ = RunFileSearchAsync();
    }

    /// <summary>进文件页默认显示桌面围栏（电池下也允许手动拉起）。</summary>
    private static void EnsureFencesVisibleForFileTab()
    {
        try
        {
            if (!DesktopBoxRuntime.IsRunning)
                DesktopBoxRuntime.TryStart(allowOnBattery: true);
            if (DesktopBoxRuntime.IsRunning)
                DesktopBoxRuntime.SetPaused(false);
        }
        catch
        {
            // 围栏失败不挡文件搜索
        }
    }

    private readonly DispatcherTimer _fileSearchTimer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private bool _fileSearchBusy;
    private bool _fileSearchQueued;
    private string? _filePickAfterSearch;
    private bool _filePicking;
    private int _fileSelected = -1;
    private string _fileSearchedText = "";
    private List<EverythingHit> _fileHits = new();
    private readonly List<Border> _fileRows = new();
    private static readonly SolidColorBrush FileFolderIconBrush = FreezeBrush(System.Windows.Media.Color.FromRgb(0x00, 0x66, 0xB3));
    private static readonly SolidColorBrush FileDocIconBrush = FreezeBrush(System.Windows.Media.Color.FromRgb(0x62, 0x69, 0x75));
    private static readonly System.Windows.Media.FontFamily FileGlyphFont =
        new("Segoe Fluent Icons, Segoe MDL2 Assets");

    private void FileSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _filePicking = false;
        _filePickAfterSearch = null;
        if (_fileSelected >= 0)
        {
            var previous = _fileSelected;
            _fileSelected = -1;
            PaintFileRow(previous);
        }
        _fileSearchTimer.Stop();
        _fileSearchTimer.Start();
    }

    private void FileSearchBox_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key is Key.Down or Key.Up)
        {
            if (_fileSearchBusy || !HasCurrentFileResults()) return;
            e.Handled = true;
            // 结果已实时列出，方向键直接进入选中，不必先回车
            if (!_filePicking || _fileSelected < 0)
                SelectFile(e.Key == Key.Down ? 0 : _fileHits.Count - 1);
            else
                MoveFileSelection(e.Key == Key.Down ? 1 : -1);
            return;
        }
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        _fileSearchTimer.Stop();
        var text = FileSearchBox.Text.Trim();
        if (_fileSearchBusy || !string.Equals(text, _fileSearchedText, StringComparison.Ordinal))
        {
            _filePickAfterSearch = text;
            _ = RunFileSearchAsync();
            return;
        }
        if (_fileHits.Count == 0) return;
        if (!_filePicking || _fileSelected < 0 || _fileSelected >= _fileHits.Count)
            SelectFile(0);
        OpenEverythingHitAndCollapse(_fileHits[_fileSelected]);
    }

    private void MoveFileSelection(int delta)
    {
        if (_fileHits.Count == 0) return;
        var next = _fileSelected < 0 ? 0 : _fileSelected + delta;
        if (next < 0) next = 0;
        if (next >= _fileHits.Count) next = _fileHits.Count - 1;
        SelectFile(next);
    }

    private void SelectFile(int index)
    {
        if (index < 0 || index >= _fileRows.Count) return;
        var previous = _fileSelected;
        _filePicking = true;
        _fileSelected = index;
        PaintFileRow(previous);
        PaintFileRow(index);
        _fileRows[index].BringIntoView();
    }

    private bool HasCurrentFileResults() =>
        _tab == TabMode.File && _fileHits.Count > 0 &&
        string.Equals(FileSearchBox.Text.Trim(), _fileSearchedText, StringComparison.Ordinal);

    private void PaintFileRow(int index)
    {
        if (index < 0 || index >= _fileRows.Count) return;

        var row = _fileRows[index];
        var selected = index == _fileSelected;
        row.BorderBrush = selected ? (MediaBrush)FindResource("Accent") : MediaBrushes.Transparent;
        row.Background = selected ? (MediaBrush)FindResource("AccentSoft")
            : row.IsMouseOver ? (MediaBrush)FindResource("Hover") : MediaBrushes.Transparent;
    }

    private static SolidColorBrush FreezeBrush(System.Windows.Media.Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private void BtnEverythingStart_Click(object sender, RoutedEventArgs e)
    {
        if (!EverythingSearch.TryStart())
        {
            FileSearchHint.Text = "没找到 Everything.exe";
            return;
        }
        FileSearchHint.Text = "正在启动…";
        BtnEverythingStart.IsEnabled = false;
        var wait = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        var tries = 0;
        wait.Tick += (_, _) =>
        {
            tries++;
            if (EverythingSearch.IsRunning() || tries >= 12)
            {
                wait.Stop();
                BtnEverythingStart.IsEnabled = true;
                _ = RunFileSearchAsync();
            }
        };
        wait.Start();
    }

    private async Task RunFileSearchAsync()
    {
        if (_fileSearchBusy)
        {
            _fileSearchQueued = true;
            return;
        }
        _fileSearchBusy = true;
        try
        {
            do
            {
                _fileSearchQueued = false;
                await RunFileSearchOnceAsync();
            }
            while (_fileSearchQueued);
            if (_filePickAfterSearch is { } requestedText)
            {
                _filePickAfterSearch = null;
                if (requestedText == _fileSearchedText && HasCurrentFileResults())
                {
                    SelectFile(0);
                    OpenEverythingHitAndCollapse(_fileHits[0]);
                }
            }
        }
        finally
        {
            _fileSearchBusy = false;
        }
    }

    private async Task RunFileSearchOnceAsync()
    {
        if (_tab != TabMode.File) return;
        var text = FileSearchBox.Text.Trim();
        FileSearchList.Children.Clear();
        _fileRows.Clear();
        _fileHits = new List<EverythingHit>();
        _fileSelected = -1;
        _filePicking = false;
        _fileSearchedText = text;
        if (!EverythingSearch.IsRunning())
        {
            FileSearchHint.Text = EverythingSearch.InstalledExe() == null
                ? "没找到 Everything"
                : "Everything 没在运行";
            BtnEverythingStart.Visibility = EverythingSearch.InstalledExe() == null
                ? Visibility.Collapsed
                : Visibility.Visible;
            return;
        }
        BtnEverythingStart.Visibility = Visibility.Collapsed;
        if (text.Length == 0)
        {
            FileSearchHint.Text = "输入文件名";
            return;
        }
        FileSearchHint.Text = "正在搜索…";
        IReadOnlyList<EverythingHit> hits;
        try
        {
            hits = await Task.Run(() => EverythingSearch.Query(text));
        }
        catch (Exception ex)
        {
            _fileSearchedText = "";
            FileSearchHint.Text = ShortErr(ex);
            return;
        }
        if (_tab != TabMode.File) return;
        if (!string.Equals(text, FileSearchBox.Text.Trim(), StringComparison.Ordinal))
            return;
        _fileHits = hits.ToList();
        FileSearchHint.Text = hits.Count == 0 ? "没有匹配的文件" : $"{hits.Count} 条结果 · ↑↓ 选择，回车打开";
        foreach (var hit in hits)
        {
            var capture = hit;
            // E8B7 Folder / E8A5 Document（Segoe Fluent / MDL2）
            var icon = new TextBlock
            {
                Text = capture.IsFolder ? "\uE8B7" : "\uE8A5",
                FontFamily = FileGlyphFont,
                FontSize = 15,
                Width = 22,
                Margin = new Thickness(0, 0, 8, 0),
                Foreground = capture.IsFolder ? FileFolderIconBrush : FileDocIconBrush,
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = capture.IsFolder ? "文件夹" : "文件",
            };
            var name = new TextBlock
            {
                Text = capture.Name,
                FontSize = 14,
                FontWeight = FontWeights.SemiBold,
                Foreground = (MediaBrush)FindResource("Fg"),
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            var dir = new TextBlock
            {
                Text = capture.Directory,
                FontSize = 12,
                Foreground = (MediaBrush)FindResource("Muted"),
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 2, 0, 0),
            };
            var textCol = new StackPanel();
            textCol.Children.Add(name);
            textCol.Children.Add(dir);
            var content = new DockPanel();
            DockPanel.SetDock(icon, Dock.Left);
            content.Children.Add(icon);
            content.Children.Add(textCol);

            var index = _fileRows.Count;
            var row = new Border
            {
                Child = content,
                Margin = new Thickness(4, 2, 4, 2),
                Padding = new Thickness(8, 6, 8, 6),
                CornerRadius = new CornerRadius(5),
                BorderThickness = new Thickness(3, 0, 0, 0),
                BorderBrush = MediaBrushes.Transparent,
                Background = MediaBrushes.Transparent,
                Cursor = WpfCursors.Hand,
                ToolTip = capture.FullPath,
            };
            row.MouseEnter += (_, _) => PaintFileRow(index);
            row.MouseLeave += (_, _) => PaintFileRow(index);
            row.MouseLeftButtonUp += (_, _) =>
            {
                if (!HasCurrentFileResults() || index >= _fileRows.Count || _fileRows[index] != row)
                    return;
                SelectFile(index);
                OpenEverythingHit(capture);
            };
            _fileRows.Add(row);
            FileSearchList.Children.Add(row);
        }
    }

    private void OpenEverythingHit(EverythingHit hit)
    {
        try
        {
            Process.Start(new ProcessStartInfo(hit.FullPath) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            FileSearchHint.Text = ShortErr(ex);
        }
    }

    /// <summary>回车打开选中项后收起侧栏，把前台让给打开的文件/目录。</summary>
    private void OpenEverythingHitAndCollapse(EverythingHit hit)
    {
        try
        {
            Process.Start(new ProcessStartInfo(hit.FullPath) { UseShellExecute = true });
            Collapse();
        }
        catch (Exception ex)
        {
            FileSearchHint.Text = ShortErr(ex);
        }
    }

    private void TabCyber_Click(object sender, MouseButtonEventArgs e)
    {
        if (!FlushNoteSave()) return;
        RefreshNoteChipTitlesIfNeeded();
        ExitTodoEditMode();
        _tab = TabMode.Cyber;
        StyleTabs();
        _ = EnterCyberTabAsync();
    }

    private void TabWeread_Click(object sender, MouseButtonEventArgs e)
    {
        if (!FlushNoteSave()) return;
        RefreshNoteChipTitlesIfNeeded();
        ExitTodoEditMode();
        _tab = TabMode.Read;
        StyleTabs();
        _ = EnterWereadTabAsync();
    }

    private async Task EnterWereadTabAsync()
    {
        if (!_wereadNavigated)
        {
            WereadHint.Text = "正在打开微信读书…";
            WereadHint.Visibility = Visibility.Visible;
        }
        await EnsureWereadWebAsync();
    }

    private async void BtnWereadRefresh_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await EnsureWereadWebAsync();
            _wereadWeb?.CoreWebView2?.Reload();
        }
        catch { /* ignore */ }
    }

    private void BtnWereadExternal_Click(object sender, RoutedEventArgs e)
    {
        var url = _wereadWeb?.CoreWebView2?.Source;
        OpenExternalUrl(string.IsNullOrWhiteSpace(url) ? WereadHomeUrl : url);
    }

    private async Task EnsureWereadWebAsync()
    {
        if (_wereadWeb is null)
        {
            _wereadWeb = new Microsoft.Web.WebView2.Wpf.WebView2
            {
                Visibility = Visibility.Collapsed,
                DefaultBackgroundColor = System.Drawing.Color.White
            };
            _wereadWeb.IsVisibleChanged += OnPreviewWebVisibilityChanged;
            WereadWebHost.Children.Add(_wereadWeb);
        }
        var web = _wereadWeb;
        if (!_wereadWebReady)
        {
            var initialization = _wereadWebInit ??= InitializeWereadWebAsync(web);
            await initialization;
            if (ReferenceEquals(_wereadWebInit, initialization) && !_wereadWebReady)
                _wereadWebInit = null;
        }

        if (ReferenceEquals(web, _wereadWeb) && _wereadWebReady && !_wereadNavigated && web.CoreWebView2 is { } core)
        {
            try
            {
                core.Resume();
                core.Navigate(WereadHomeUrl);
                _wereadNavigated = true;
            }
            catch (Exception ex) when (ex is InvalidOperationException or COMException)
            {
                WereadHint.Text = "页面加载失败，可点「刷新」或「浏览器」。";
                WereadHint.Visibility = Visibility.Visible;
            }
        }
    }

    private async Task InitializeWereadWebAsync(Microsoft.Web.WebView2.Wpf.WebView2 web)
    {
        try
        {
            var dataDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "DeskWidgets",
                "WereadWebView2");
            Directory.CreateDirectory(dataDir);
            var env = await CoreWebView2Environment.CreateAsync(userDataFolder: dataDir);
            if (!ReferenceEquals(web, _wereadWeb)) return;
            await web.EnsureCoreWebView2Async(env);
            if (!ReferenceEquals(web, _wereadWeb)) return;
            if (web.CoreWebView2 is not { } core)
            {
                WereadHint.Text = "未安装 WebView2 Runtime，可点「浏览器」打开。";
                return;
            }

            var settings = core.Settings;
            settings.AreDefaultContextMenusEnabled = true;
            settings.IsStatusBarEnabled = false;
            settings.AreDevToolsEnabled = false;
            settings.IsZoomControlEnabled = true;
            web.ZoomFactor = 1.0;
            core.NewWindowRequested += (_, e) =>
            {
                e.Handled = true;
                if (IsHttpOrHttps(e.Uri))
                    OpenExternalUrl(e.Uri);
            };
            core.NavigationCompleted += (_, e) =>
            {
                if (!ReferenceEquals(web, _wereadWeb)) return;
                if (e.IsSuccess)
                {
                    WereadHint.Visibility = Visibility.Collapsed;
                    web.Visibility = Visibility.Visible;
                }
                else
                {
                    WereadHint.Text = "页面加载失败，可点「刷新」或「浏览器」。";
                    WereadHint.Visibility = Visibility.Visible;
                }
                if (!web.IsVisible)
                    _ = SuspendHiddenWebViewAsync(web);
            };
            _wereadWebReady = true;
        }
        catch (Exception ex)
        {
            if (!ReferenceEquals(web, _wereadWeb)) return;
            _wereadWebReady = false;
            WereadHint.Text = "无法启动阅读页：" + ShortErr(ex);
            WereadHint.Visibility = Visibility.Visible;
        }
    }

    private async Task EnterCyberTabAsync()
    {
        StyleCyberModeTabs();
        ScheduleShellFocusReclaim(when: () => _tab == TabMode.Cyber);

        if (_cyberListMode == CyberListMode.Sources)
        {
            ShowCyberSourceList();
            return;
        }
        if (_cyberListMode == CyberListMode.Fav)
        {
            ShowCyberFavList();
            return;
        }

        // ShowCyberHot… 里若联网刷新，结束时会自己打开第一条；这里只在未刷新时补一次
        var willFetch = _cyberNews.CachedCount == 0 || _cyberNews.IsFetchDue;
        await ShowCyberHotFromCacheThenMaybeFetchAsync();
        if (!willFetch)
            TryOpenFirstCyberNewsIfEmpty();
    }

    private async Task EnterAgentTabAsync()
    {
        AgentStatus.Text = "加载时间线…";
        await EnsureAgentTimelineAsync();
        await EnsureAgentWelcomeAsync();
        if (ShouldKeepAgentInputFocus() && !AgentInput.IsKeyboardFocused)
            FocusAgentInputSoon();
    }

}
