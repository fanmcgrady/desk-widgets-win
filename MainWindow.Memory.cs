using System.Windows;
using DeskWidgets.Services;

namespace DeskWidgets;

public partial class MainWindow
{
    private AssistantMemory _memory = AssistantMemory.Empty;
    private AnalysisStamp? _lastAnalysis;
    private bool _memoryUnavailable;
    private bool _confirmForget;

    private void LoadAnalysis()
    {
        try
        {
            _memory = _store.ReadMemory();
            var recent = _memory.Trim(DateOnly.FromDateTime(DateTime.Now));
            if (recent.History.Length != _memory.History.Length) _store.SaveMemory(recent);
            _memory = recent;
        }
        catch
        {
            _memoryUnavailable = true;
            _memory = AssistantMemory.Empty with { Learn = false };
            PlanHint.Text = "记忆读取失败，已暂停学习。可在「记忆」中重置";
        }
        try { _lastAnalysis = _store.LoadAssistant<AnalysisStamp>("lastAnalysis"); }
        catch (System.Text.Json.JsonException) { _lastAnalysis = null; }
        try { _brief = _store.ReadBrief(); }
        catch { _brief = null; }
        if (_lastAnalysis == null && _brief?.Day == DayKey(DateTime.Now))
        {
            // 兼容此前只生成早报的版本。
            _lastAnalysis = new(DateOnly.FromDateTime(DateTime.Now), _brief.Period);
            _store.SaveAssistant("lastAnalysis", _lastAnalysis);
        }
        if (_brief?.IncludesMemory == true && (!_memory.Share || _memoryUnavailable)) _brief = null;
    }

    private void CloseMemory()
    {
        if (MemoryPanel.Visibility != Visibility.Visible) return;
        MemoryPanel.Visibility = Visibility.Collapsed;
        MemoryFocus.Clear();
        MemoryNotes.Clear();
        _confirmForget = false;
    }

    private void Memory_Click(object sender, RoutedEventArgs e)
    {
        if (MemoryPanel.Visibility == Visibility.Visible) CloseMemory();
        else OpenMemory();
    }

    private void OpenMemory()
    {
        if (!_assistantReady) return;
        AssistantSettings.Visibility = Visibility.Collapsed;
        NewBriefKey.Clear();
        MemoryPanel.Visibility = Visibility.Visible;
        _confirmForget = false;
        ForgetButton.Content = "清空记忆";
        SaveMemoryButton.IsEnabled = !_memoryUnavailable;
        MemoryFocus.Text = _memory.Focus;
        MemoryNotes.Text = _memory.Preferences;
        ShareMemory.IsChecked = _memory.Share;
        LearnProgress.IsChecked = _memory.Learn;
        var now = DateTime.Now;
        var trend = _memory.Context(now, default).Trend;
        var days = _memory.History.Select(x => x.Date).Distinct().Count();
        MemoryStatus.Text = _memoryUnavailable ? "无法解密本机记忆，重置前请确认当前账户。" :
            trend != null ? $"过去 {trend.Days} 天同一时段，平均还有 {trend.AverageOpen:0.#} 项当日待办、{trend.AverageOverdue:0.#} 项逾期。" :
            $"已记录 {days} 天。同一时段积累 3 天后开始比较。";
        TodayScroll.ScrollToTop();
    }

    private bool TryRemember(string input)
    {
        var text = input.Trim();
        string? prefix = text.StartsWith("记住") ? "记住" : text.StartsWith("请记住") ? "请记住" :
            text.StartsWith("帮我记住") ? "帮我记住" : null;
        if (prefix == null || _draftFollowUp != null) return false;
        var note = text[prefix.Length..].TrimStart(' ', '：', ':');
        if (MemoryPanel.Visibility == Visibility.Visible)
        {
            PlanHint.Text = "请先保存或关闭正在编辑的记忆";
            return true;
        }
        OpenMemory();
        if (_memoryUnavailable) return true;
        var added = _memory.Preferences.Length == 0 ? note : _memory.Preferences + "\r\n" + note;
        if (added.Length > MemoryNotes.MaxLength)
        {
            PlanHint.Text = "记忆将超过 500 字，请先精简";
            return true;
        }
        MemoryNotes.Text = added;
        ShareMemory.IsChecked = false;
        PlanInput.Clear();
        PlanHint.Text = "请核对记忆内容，再点「保存记忆」";
        MemoryNotes.Focus();
        MemoryNotes.CaretIndex = MemoryNotes.Text.Length;
        return true;
    }

    private void SaveMemory_Click(object sender, RoutedEventArgs e)
    {
        if (_memoryUnavailable) return;
        var focus = MemoryFocus.Text.Trim();
        var notes = MemoryNotes.Text.Trim();
        var learn = LearnProgress.IsChecked == true;
        var share = ShareMemory.IsChecked == true && (focus.Length > 0 || notes.Length > 0);
        CommitMemory(new(focus, notes, share, learn, learn ? _memory.History : []), false);
    }

    private void Forget_Click(object sender, RoutedEventArgs e)
    {
        if (!_confirmForget)
        {
            _confirmForget = true;
            ForgetButton.Content = "确认清空";
            MemoryStatus.Text = "将清除关注词、偏好、进度历史和简报缓存，并暂停学习。";
            return;
        }
        CommitMemory(AssistantMemory.Empty with { Learn = false }, true);
    }

    private void CommitMemory(AssistantMemory next, bool forget)
    {
        if (!_assistantReady) return;
        try
        {
            if (forget || next != _memory)
            {
                _briefRequest?.Cancel();
                _store.SaveAssistant<DailyBrief?>("brief", null);
                _brief = null;
                _briefFailureDate = null;
                _store.SaveMemory(next);
                _memory = next;
                _memoryUnavailable = false;
                _shownTasks = null;
            }
            CloseMemory();
            PlanHint.Text = forget ? "记忆已清空，学习已暂停" : "记忆已保存，可点「生成简报」立即分析";
            RenderToday();
        }
        catch { MemoryStatus.Text = "未能保存，请检查本机存储后重试"; }
    }
}
