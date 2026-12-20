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
        if (FileFenceExpander is { IsExpanded: true, Content: FenceSettingsPanel settings })
            settings.ReloadFromDisk();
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
        OpenEverythingHitAndCollapse(_fileHits[FileSearchList.SelectedIndex]);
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
