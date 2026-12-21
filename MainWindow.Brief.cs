using System.Windows;
using DeskWidgets.Services;

namespace DeskWidgets;

public partial class MainWindow
{
    private void Options_Click(object sender, RoutedEventArgs e)
    {
        CloseMemory();
        NewBriefKey.Clear();
        if (AssistantSettings.Visibility == Visibility.Visible)
        {
            AssistantSettings.Visibility = Visibility.Collapsed;
            return;
        }
        AutomaticBrief.IsChecked = _options.Automatic;
        ExtraAnalysis.IsChecked = _options.ExtraAnalysis;
        ShareTitles.IsChecked = _options.IncludeTitles;
        QuietHours.IsChecked = _options.Quiet;
        LocalFollowUps.IsChecked = _options.FollowUps;
        KeyStatus.Text = HiokBrief.Configured ? "已配置密钥，留空不更改" : "请输入 HiOK API 密钥";
        AssistantSettings.Visibility = Visibility.Visible;
        TodayScroll.ScrollToTop();
    }

    private void SaveOptions_Click(object sender, RoutedEventArgs e)
    {
        if (!_assistantReady) return;
        try
        {
            var key = NewBriefKey.Password.Trim();
            if (key.Length > 0)
            {
                if (!key.StartsWith("sk-", StringComparison.Ordinal) || key.Any(char.IsWhiteSpace))
                {
                    KeyStatus.Text = "请检查密钥格式";
                    return;
                }
                HiokBrief.ChangeKey(key);
                NewBriefKey.Clear();
            }
            var options = new AssistantOptions(AutomaticBrief.IsChecked == true,
                ShareTitles.IsChecked == true, QuietHours.IsChecked == true, LocalFollowUps.IsChecked == true, ExtraAnalysis.IsChecked == true);
            _store.SaveAssistant("options", options);
            _briefRequest?.Cancel();
            var changed = options.FollowUps != _options.FollowUps;
            _options = options;
            if (changed) InvalidateFollowUps();
            _briefFailureDate = null;
            if (_brief?.IncludesTitles == true && !options.IncludeTitles)
            {
                _brief = null;
                _store.SaveAssistant<DailyBrief?>("brief", null);
            }
            AssistantSettings.Visibility = Visibility.Collapsed;
            PlanHint.Text = "设置已保存，可手动更新简报";
            CheckAssistant();
        }
        catch { KeyStatus.Text = "设置保存失败，请重试"; }
    }

    private async void Brief_Click(object sender, RoutedEventArgs e) =>
        await GenerateBriefAsync(automatic: false);

    private async Task GenerateBriefAsync(bool automatic)
    {
        if (_briefRequest != null || !_assistantReady) return;
        if (!HiokBrief.Configured)
        {
            PlanHint.Text = "请先在助理设置中填写 HiOK 密钥";
            return;
        }
        var now = DateTime.Now;
        var day = DayKey(now);
        int period = AnalysisSchedule.Period(now);
        var mark = new AnalysisStamp(DateOnly.FromDateTime(now), period);
        using var request = new CancellationTokenSource();
        _briefRequest = request;
        _briefFailureDate = null;
        try
        {
            // 分析所用任务顺序与本机关注词分离，只有明确授权后才提供记忆文字。
            var agenda = _store.ReadAgenda(now);
            var titles = _options.IncludeTitles;
            var items = _reminders;
            var snapshot = BriefStats.Read(agenda, items, now);
            if (automatic)
            {
                _store.SaveAssistant("lastAnalysis", mark);
                _lastAnalysis = mark;
                if (!AnalysisSchedule.HasWork(snapshot, period)) return;
            }
            var context = _memory.Context(now, snapshot);
            if (_memory.Learn)
            {
                var learned = _memory.Observe(now, snapshot);
                _store.SaveMemory(learned);
                _memory = learned;
            }
            if (_expanded) RenderToday();
            var text = await Task.Run(() => HiokBrief.GenerateAsync(
                HiokBrief.PlanningData(agenda, items, now, titles, snapshot, context), request.Token), request.Token);
            var finished = DateTime.Now;
            if (request.IsCancellationRequested || !_assistantReady || day != DayKey(finished)) return;
            var result = new DailyBrief(day, text, titles, finished.ToString("HH:mm"), snapshot,
                period, context.Focus != null || context.Preferences != null);
            _store.SaveBrief(result);
            _brief = result;
            if (!automatic && now.TimeOfDay >= AnalysisSchedule.Morning && now.Hour < 22 &&
                (_lastAnalysis?.Date != mark.Date || _lastAnalysis.Period < period))
            {
                _store.SaveAssistant("lastAnalysis", mark);
                _lastAnalysis = mark;
            }
            if (automatic && finished.Hour < 22 && !_powerSuspended && !_reminders.Any(r => r.Pending) &&
                snapshot == BriefStats.Read(_store.ReadAgenda(finished), _reminders, finished))
                NotifyToday($"{AnalysisSchedule.Name(period)}已准备好");
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch
        {
            _briefFailureDate = now.Date;
            if (!automatic) PlanHint.Text = "请检查网络或密钥后重试，本地提醒仍然有效";
        }
        finally
        {
            _briefRequest = null;
            if (_expanded && _assistantReady) RenderToday();
            // 请求恰好跨过下个时段时，补做一次到期检查。
            if (_assistantReady && !request.IsCancellationRequested && AnalysisSchedule.Period(DateTime.Now) != period)
                _ = Dispatcher.BeginInvoke(CheckAssistant);
        }
    }
}
