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
    // ----- 大模型（cursor agent · WebView 时间线） -----

    private Task EnsureAgentTimelineAsync()
    {
        if (_agentTimelineReady && AgentTimeline.CoreWebView2 != null)
            return Task.CompletedTask;
        return _agentTimelineInitTask ??= InitAgentTimelineCoreAsync();
    }

    private async Task InitAgentTimelineCoreAsync()
    {
        try
        {
            await AgentTimeline.EnsureCoreWebView2Async();
            if (AgentTimeline.CoreWebView2 == null)
                throw new InvalidOperationException("WebView2 初始化失败");

            var settings = AgentTimeline.CoreWebView2.Settings;
            settings.AreDefaultContextMenusEnabled = false;
            settings.IsStatusBarEnabled = false;
            settings.AreDevToolsEnabled = false;
            settings.IsZoomControlEnabled = false;

            var htmlPath = Path.Combine(AppContext.BaseDirectory, "Assets", "agent-timeline.html");
            if (!File.Exists(htmlPath))
                throw new FileNotFoundException("缺少 agent-timeline.html", htmlPath);

            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnNav(object? s, Microsoft.Web.WebView2.Core.CoreWebView2NavigationCompletedEventArgs e)
            {
                AgentTimeline.CoreWebView2.NavigationCompleted -= OnNav;
                if (e.IsSuccess) tcs.TrySetResult();
                else tcs.TrySetException(new InvalidOperationException("时间线页面加载失败"));
            }
            AgentTimeline.CoreWebView2.NavigationCompleted += OnNav;
            AgentTimeline.CoreWebView2.Navigate(new Uri(htmlPath).AbsoluteUri);
            await tcs.Task.WaitAsync(TimeSpan.FromSeconds(15));
            _agentTimelineReady = true;
        }
        catch (Exception ex)
        {
            AgentStatus.Text = "时间线加载失败：" + ShortErr(ex);
            _agentTimelineReady = false;
            _agentTimelineInitTask = null;
        }
    }

    private void PostAgentUi(object payload)
    {
        if (!_agentTimelineReady || AgentTimeline.CoreWebView2 == null) return;
        try
        {
            AgentTimeline.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(payload));
        }
        catch { /* ignore */ }
    }

    private static string AgentMarkdownToHtml(string markdown) =>
        Markdown.ToHtml(markdown ?? "", AgentMdPipeline);

    private async Task EnsureAgentWelcomeAsync()
    {
        if (_agentWelcomeShown)
        {
            UpdateAgentStatusLine();
            return;
        }

        AgentStatus.Text = "检测 agent…";
        var ws = CursorAgentClient.WorkspaceDir;
        // 探测 WSL / 扫 skills 都放到后台，避免卡死 UI
        var resolveTask = _agent.EnsureResolvedAsync();
        var skillsTask = Task.Run(AgentSkillCatalog.List);
        await Task.WhenAll(resolveTask, skillsTask);

        var path = _agent.ResolveAgentPath();
        var skills = (await skillsTask)
            .Select(s => new { id = s.Id, summary = s.Summary })
            .ToList();
        PostAgentUi(new
        {
            op = "welcome",
            ready = path != null,
            workspace = ws,
            skills,
        });
        _agentWelcomeShown = true;
        UpdateAgentStatusLine();
    }

    private void UpdateAgentStatusLine()
    {
        if (!_agent.IsResolved)
        {
            AgentStatus.Text = "检测 agent…";
            return;
        }
        var path = _agent.ResolveAgentPath();
        var kind = _agent.RuntimeKind;
        if (path == null)
        {
            AgentStatus.Text = "未检测到 agent";
            return;
        }
        var runtime = kind == AgentRuntimeKind.Windows ? "Win" : "WSL";
        AgentStatus.Text = $"{runtime} · Agent · {path}";
    }

    private async void BtnAgentNew_Click(object sender, RoutedEventArgs e)
    {
        if (_agentBusy) BtnAgentStop_Click(sender, e);
        _agentHasSession = false;
        _agentStreaming = false;
        _agentStreamText = "";
        _agentWelcomeShown = false;
        await EnsureAgentTimelineAsync();
        PostAgentUi(new { op = "clear" });
        _agent.Refresh();
        await EnsureAgentWelcomeAsync();
        FocusAgentInputSoon();
    }

    private void BtnAgentStop_Click(object sender, RoutedEventArgs e)
    {
        try { _agentCts?.Cancel(); } catch { /* ignore */ }
        AgentStatus.Text = "已停止";
    }

    private void AgentInput_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift)
        {
            var tb = AgentInput;
            var i = tb.CaretIndex;
            tb.Text = tb.Text.Insert(i, Environment.NewLine);
            tb.CaretIndex = i + Environment.NewLine.Length;
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            BtnAgentSend_Click(sender, new RoutedEventArgs());
        }
    }

    private async void BtnAgentSend_Click(object sender, RoutedEventArgs e)
    {
        if (_agentBusy) return;
        var prompt = (AgentInput.Text ?? "").Trim();
        if (prompt.Length == 0) return;

        await EnsureAgentTimelineAsync();
        if (!_agentTimelineReady) return;

        AgentInput.Text = "";
        AppendAgentUserBubble(prompt);

        _agentBusy = true;
        BtnAgentStop.Visibility = Visibility.Visible;
        AgentStatus.Text = "思考中…";
        _agentCts = new CancellationTokenSource();
        var continueSession = _agentHasSession;
        _agentStreaming = false;
        _agentStreamText = "";

        try
        {
            var final = await Task.Run(async () =>
                await _agent.ChatAsync(
                    prompt,
                    continueSession,
                    AgentChatMode.Agent,
                    delta => Dispatcher.BeginInvoke(() => AppendAgentDelta(delta)),
                    onLog: null,
                    onTool: info => Dispatcher.BeginInvoke(() => ApplyAgentToolCall(info)),
                    _agentCts.Token));

            SealAgentStreamBubble(fallbackIfEmpty: final);
            _agentHasSession = true;
            UpdateAgentStatusLine();
        }
        catch (OperationCanceledException)
        {
            SealAgentStreamBubble(fallbackIfEmpty: "（已取消）");
            AgentStatus.Text = "已取消";
        }
        catch (Exception ex)
        {
            if (_agentStreaming && !string.IsNullOrWhiteSpace(_agentStreamText))
            {
                SealAgentStreamBubble();
                AppendAgentSystem("出错：" + ShortErr(ex));
            }
            else
            {
                SealAgentStreamBubble(fallbackIfEmpty: "出错：" + ShortErr(ex));
            }
            AgentStatus.Text = "失败";
        }
        finally
        {
            _agentBusy = false;
            _agentStreaming = false;
            _agentStreamText = "";
            BtnAgentStop.Visibility = Visibility.Collapsed;
            _agentCts?.Dispose();
            _agentCts = null;
            if (AgentStatus.Text is "已取消" or "失败") { /* keep */ }
            else UpdateAgentStatusLine();
            PostAgentUi(new { op = "scroll" });
        }
    }

    private void AppendAgentDelta(string delta)
    {
        _agentStreaming = true;
        _agentStreamText += delta;
        PostAgentUi(new { op = "delta", text = delta });
    }

    private void SealAgentStreamBubble(string? fallbackIfEmpty = null)
    {
        var raw = _agentStreamText;
        if (string.IsNullOrWhiteSpace(raw))
        {
            if (!string.IsNullOrWhiteSpace(fallbackIfEmpty))
                raw = fallbackIfEmpty!;
            else
            {
                if (_agentStreaming) PostAgentUi(new { op = "dropStream" });
                _agentStreaming = false;
                _agentStreamText = "";
                return;
            }
        }

        PostAgentUi(new { op = "seal", html = AgentMarkdownToHtml(raw) });
        _agentStreaming = false;
        _agentStreamText = "";
    }

    private void ApplyAgentToolCall(AgentToolCallInfo info)
    {
        SealAgentStreamBubble();
        var label = AgentToolLabel(info.Kind);
        var state = !info.Completed ? "running" : (info.Failed ? "fail" : "done");
        var detail = info.Detail ?? "";
        PostAgentUi(new
        {
            op = "tool",
            callId = info.CallId,
            kind = info.Kind,
            label,
            detail,
            state,
            summary = info.ResultSummary ?? "",
        });
        AgentStatus.Text = info.Completed
            ? (info.Failed ? label + " 失败" : label + " 完成")
            : label + (string.IsNullOrEmpty(detail) ? "…" : " " + TruncateUi(detail, 28));
    }

    private static string AgentToolLabel(string kind) => kind.ToLowerInvariant() switch
    {
        "read" => "读取",
        "write" => "写入",
        "edit" => "编辑",
        "delete" => "删除",
        "shell" => "Shell",
        "grep" => "搜索",
        "glob" => "匹配文件",
        "ls" or "list" => "列出目录",
        "todo" => "待办",
        "semsearch" or "semanticsearch" => "语义搜索",
        _ => string.IsNullOrEmpty(kind) ? "工具" : kind,
    };

    private static string TruncateUi(string s, int n) =>
        string.IsNullOrEmpty(s) ? "" : (s.Length <= n ? s : s[..n] + "…");

    private void AppendAgentSystem(string text) =>
        PostAgentUi(new { op = "system", text });

    private void AppendAgentUserBubble(string text) =>
        PostAgentUi(new { op = "user", text });

    private void ShowDoneHit_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        ShowDoneCheck.IsChecked = ShowDoneCheck.IsChecked != true;
        PaintShowDoneBox();
    }

    private void PaintShowDoneBox()
    {
        var on = ShowDoneCheck.IsChecked == true;
        var accent = (MediaBrush)FindResource("Accent");
        var muted = (MediaBrush)FindResource("Muted");
        ShowDoneBox.Background = on ? accent : MediaBrushes.Transparent;
        ShowDoneBox.BorderBrush = on ? accent : muted;
        ShowDoneBox.Child = on
            ? new TextBlock
            {
                Text = "✓",
                Foreground = FreezeBrush(System.Windows.Media.Color.FromRgb(0x00, 0x1A, 0x0A)),
                FontSize = 9,
                FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = WpfHorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, -1, 0, 0),
            }
            : null;
    }

    private void ShowDone_Changed(object sender, RoutedEventArgs e)
    {
        _showDone = ShowDoneCheck.IsChecked == true;
        PaintShowDoneBox();
        if (_tab == TabMode.Todo) ReloadTodos();
    }

}
