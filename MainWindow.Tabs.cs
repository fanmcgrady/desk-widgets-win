using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using DeskWidgets.Services;
using DesktopBox;
using Microsoft.Web.WebView2.Core;
using MediaBrush = System.Windows.Media.Brush;
using MediaBrushes = System.Windows.Media.Brushes;

namespace DeskWidgets;

public partial class MainWindow
{
    // ----- tabs -----
    private void TabNote_Click(object sender, MouseButtonEventArgs e) => OpenTab(TabMode.Note);
    private void TabTodo_Click(object sender, MouseButtonEventArgs e) => OpenTab(TabMode.Todo);
    private void TabMail_Click(object sender, MouseButtonEventArgs e) => OpenTab(TabMode.Mail);
    private void TabCyber_Click(object sender, MouseButtonEventArgs e) => OpenTab(TabMode.Cyber);
    private void TabAgent_Click(object sender, MouseButtonEventArgs e) => OpenTab(TabMode.Agent);
    private void TabFile_Click(object sender, MouseButtonEventArgs e) => OpenTab(TabMode.File);
    private void TabWeread_Click(object sender, MouseButtonEventArgs e) => OpenTab(TabMode.Read);

    private bool TrySwitchTabByNumber(int digit)
    {
        if (digit is < 1 or > 7) return false;
        OpenTab((TabMode)digit);
        return true;
    }

    private void OpenTab(TabMode tab, bool wake = false)
    {
        if (!FlushNoteSave())
        {
            if (wake && !_expanded) ExpandFromTray(keyboard: true);
            return;
        }
        if (tab != TabMode.Note) ExitTodoEditMode();
        // 先按目标页宽度定位，再展开，避免打断动画。
        _tab = tab;
        StyleTabs();
        var opening = wake && !_expanded;
        if (opening) ExpandFromTray(keyboard: true);

        switch (tab)
        {
            case TabMode.Today:
                if (_expanded && !opening) RenderToday();
                break;
            case TabMode.Note:
                LoadActiveNote();
                UpdateNoteChrome();
                break;
            case TabMode.Todo:
                RefreshTodoScope();
                break;
            case TabMode.Mail:
                _ = EnterMailTabAsync();
                break;
            case TabMode.Cyber:
                _ = EnterCyberTabAsync();
                break;
            case TabMode.Read:
                _ = EnterWereadTabAsync();
                break;
            case TabMode.Agent:
                FocusInputSoon(TabMode.Agent);
                _ = EnterAgentTabAsync();
                break;
            case TabMode.File:
                FocusInputSoon(TabMode.File);
                EnsureFencesVisibleForFileTab();
                if (FileFenceExpander is { IsExpanded: true, Content: FenceSettingsPanel settings })
                    settings.ReloadFromDisk();
                _ = RunFileSearchAsync();
                break;
        }
    }

    private void PaintTab(Border border, TextBlock text, bool selected)
    {
        border.BorderBrush = selected ? (MediaBrush)FindResource("Accent") : MediaBrushes.Transparent;
        text.Foreground = (MediaBrush)FindResource(selected ? "Fg" : "Muted");
        text.FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal;
    }

    private void StyleTabs()
    {
        TodayPanel.Visibility = _tab == TabMode.Today ? Visibility.Visible : Visibility.Collapsed;
        HomeButton.Background = _tab == TabMode.Today ? (MediaBrush)FindResource("AccentSoft") : MediaBrushes.Transparent;
        if (_tab != TabMode.Today)
        {
            NewBriefKey.Clear();
            AssistantSettings.Visibility = Visibility.Collapsed;
            CloseMemory();
            CollapseFollowUps();
        }
        PaintTab(TabNoteBorder, TabNoteText, _tab == TabMode.Note);
        PaintTab(TabTodoBorder, TabTodoText, _tab == TabMode.Todo);
        PaintTab(TabMailBorder, TabMailText, _tab == TabMode.Mail);
        PaintTab(TabCyberBorder, TabCyberText, _tab == TabMode.Cyber);
        PaintTab(TabWereadBorder, TabWereadText, _tab == TabMode.Read);
        PaintTab(TabAgentBorder, TabAgentText, _tab == TabMode.Agent);
        PaintTab(TabFileBorder, TabFileText, _tab == TabMode.File);

        // 重新进入邮箱时默认显示列表，离开阅读页就可释放正文和附件控件。
        if (_tab != TabMode.Mail && MailPanel.Visibility == Visibility.Visible && _mailView == MailView.Read)
            ClearReadMessage();

        var leaveWeread = WereadPanel.Visibility == Visibility.Visible && _tab != TabMode.Read;
        var leaveCyber = CyberNewsPanel.Visibility == Visibility.Visible && _tab != TabMode.Cyber;

        NotePanel.Visibility = _tab == TabMode.Note ? Visibility.Visible : Visibility.Collapsed;
        TodoPanel.Visibility = _tab == TabMode.Todo ? Visibility.Visible : Visibility.Collapsed;
        MailPanel.Visibility = _tab == TabMode.Mail ? Visibility.Visible : Visibility.Collapsed;
        CyberNewsPanel.Visibility = _tab == TabMode.Cyber ? Visibility.Visible : Visibility.Collapsed;
        WereadPanel.Visibility = _tab == TabMode.Read ? Visibility.Visible : Visibility.Collapsed;
        AgentPanel.Visibility = _tab == TabMode.Agent ? Visibility.Visible : Visibility.Collapsed;
        if (_tab != TabMode.File)
            _filePickAfterSearch = null;
        FilePanel.Visibility = _tab == TabMode.File ? Visibility.Visible : Visibility.Collapsed;
        // 日历只在「待办事项」显示
        CalendarHost.Visibility = _tab == TabMode.Todo ? Visibility.Visible : Visibility.Collapsed;
        ScheduleInactiveWebViews(leaveCyber, leaveWeread);
        if (_expanded) PlaceExpanded();
    }

    /// <summary>进文件页默认显示桌面围栏（电池下也允许手动拉起）。</summary>
    private static void EnsureFencesVisibleForFileTab()
    {
        try
        {
            if (!DesktopBoxRuntime.IsRunning)
                DesktopBoxRuntime.TryStart(allowOnBattery: true);
            if (DesktopBoxRuntime.IsPaused)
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
    private string _fileSearchedText = "";
    private IReadOnlyList<EverythingHit> _fileHits = Array.Empty<EverythingHit>();

    private void FileFenceExpander_Expanded(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource != FileFenceExpander) return;
        if (FileFenceExpander.Content is FenceSettingsPanel settings)
            settings.ReloadFromDisk();
        else
            FileFenceExpander.Content = new FenceSettingsPanel { MaxHeight = 220 };
    }

    private void FileSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _filePickAfterSearch = null;
        FileSearchList.SelectedIndex = -1;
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
            if (FileSearchList.SelectedIndex < 0)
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
            if (!_fileSearchBusy || text != _fileSearchedText)
                _ = RunFileSearchAsync();
            return;
        }
        if (_fileHits.Count == 0) return;
        if (FileSearchList.SelectedIndex < 0 || FileSearchList.SelectedIndex >= _fileHits.Count)
            SelectFile(0);
        OpenEverythingHit(_fileHits[FileSearchList.SelectedIndex], collapse: true);
    }

    private void MoveFileSelection(int delta)
    {
        if (_fileHits.Count == 0) return;
        var next = FileSearchList.SelectedIndex < 0 ? 0 : FileSearchList.SelectedIndex + delta;
        if (next < 0) next = 0;
        if (next >= _fileHits.Count) next = _fileHits.Count - 1;
        SelectFile(next);
    }

    private void SelectFile(int index)
    {
        if (index < 0 || index >= _fileHits.Count) return;
        FileSearchList.SelectedIndex = index;
        FileSearchList.ScrollIntoView(_fileHits[index]);
    }

    private bool HasCurrentFileResults() =>
        _tab == TabMode.File && _fileHits.Count > 0 &&
        string.Equals(FileSearchBox.Text.Trim(), _fileSearchedText, StringComparison.Ordinal);

    private void FileRow_Click(object sender, MouseButtonEventArgs e)
    {
        if (!HasCurrentFileResults() || sender is not Border { DataContext: EverythingHit hit }) return;
        var index = FileSearchList.Items.IndexOf(hit);
        if (index < 0) return;
        SelectFile(index);
        OpenEverythingHit(hit);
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
                    OpenEverythingHit(_fileHits[0], collapse: true);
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
        FileSearchList.SelectedIndex = -1;
        FileSearchList.ItemsSource = null;
        _fileHits = Array.Empty<EverythingHit>();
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
        _fileHits = hits;
        FileSearchHint.Text = hits.Count == 0 ? "没有匹配的文件" : $"{hits.Count} 条结果 · ↑↓ 选择，回车打开";
        FileSearchList.ItemsSource = hits;
    }

    private void OpenEverythingHit(EverythingHit hit, bool collapse = false)
    {
        try
        {
            Process.Start(new ProcessStartInfo(hit.FullPath) { UseShellExecute = true });
            if (collapse) Collapse();
        }
        catch (Exception ex)
        {
            FileSearchHint.Text = ShortErr(ex);
        }
    }

    /// <summary>释放空闲阅读器，保留 WebView2 登录目录。</summary>
    private void UnloadWereadWeb()
    {
        if (_wereadWeb is not null)
        {
            try
            {
                WereadWebHost.Children.Remove(_wereadWeb);
                _wereadWeb.Dispose();
            }
            catch { /* ignore */ }
            _wereadWeb = null;
        }

        _wereadWebReady = false;
        _wereadWebInit = null;
        _wereadNavigated = false;
        WereadHint.Text = "再次进入时加载微信读书。";
        WereadHint.Visibility = Visibility.Visible;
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
        if (_tab == TabMode.Agent && ShouldKeepInputFocus() && !AgentInput.IsKeyboardFocused)
            FocusInputSoon(TabMode.Agent);
    }

}
