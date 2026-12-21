using System.Windows;
using DeskWidgets.Services;

namespace DeskWidgets;

public partial class MainWindow
{
    private List<FollowUp>? _followUps;
    private List<string>? _hiddenFollowUps;
    private int _followIndex;
    private string? _draftFollowUp;

    private void CollapseFollowUps()
    {
        if (FollowDetails.Visibility != Visibility.Visible) return;
        FollowDetails.Visibility = Visibility.Collapsed;
        ShowFollowUp();
    }

    private bool _followQueued;

    private void QueueFollowUps()
    {
        if (_followQueued || _followUps != null || !_assistantReady || !_options.FollowUps) return;
        _followQueued = true;
        Dispatcher.BeginInvoke(() =>
        {
            _followQueued = false;
            if (_expanded && _tab == TabMode.Today) RenderFollowUps(DateTime.Now);
        }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
    }

    private void InvalidateFollowUps()
    {
        _followUps = null;
        FollowPanel.Visibility = FollowDetails.Visibility = Visibility.Collapsed;
        FollowText.Text = "";
        if (_expanded && _tab == TabMode.Today) QueueFollowUps();
    }

    private void RenderFollowUps(DateTime now)
    {
        if (_followUps != null || !_assistantReady || !_options.FollowUps) return;
        try
        {
            _hiddenFollowUps ??= _store.LoadAssistant<List<string>>("hiddenFollowUps") ?? new();
            var (note, edited) = _store.NoteTail(ScratchNoteId);
            _followUps = FollowUp.Collect(note, edited, _mailCache, now, _hiddenFollowUps);
            _followIndex = 0;
            ShowFollowUp();
        }
        catch { PlanHint.Text = "本机跟进建议暂时无法读取"; }
    }

    private void ShowFollowUp()
    {
        if (_followUps is not { Count: > 0 } items)
        {
            FollowPanel.Visibility = FollowDetails.Visibility = Visibility.Collapsed;
            FollowText.Text = "";
            return;
        }
        _followIndex %= items.Count;
        FollowPanel.Visibility = Visibility.Visible;
        var show = FollowDetails.Visibility == Visibility.Visible;
        FollowToggle.Content = $"建议跟进 · {items.Count} 条  " + (show ? "⌃" : "⌄");
        NextFollow.Visibility = show && items.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        if (!show) { FollowText.Text = ""; return; }
        var item = items[_followIndex];
        FollowSource.Text = $"{item.Source} · {item.Reference:MM-dd}    {_followIndex + 1}/{items.Count}";
        FollowText.Text = item.Text;
    }

    private void ToggleFollow_Click(object sender, RoutedEventArgs e)
    {
        FollowDetails.Visibility = FollowDetails.Visibility == Visibility.Visible
            ? Visibility.Collapsed : Visibility.Visible;
        ShowFollowUp();
    }

    private void NextFollow_Click(object sender, RoutedEventArgs e)
    {
        _followIndex++;
        ShowFollowUp();
    }

    private void PreviewFollow_Click(object sender, RoutedEventArgs e)
    {
        if (_followUps is not { Count: > 0 }) return;
        if (PlanInput.Text.Length > 0)
        {
            PlanHint.Text = "请先保存或清空正在输入的内容";
            PlanInput.Focus();
            return;
        }
        var item = _followUps[_followIndex];
        try
        {
            var plan = item.Preview(DateTime.Now);
            // 预览写明实际日期，避免修改标题时重新解释「明天」。
            PlanInput.Text = plan.Days != 0 ? item.Text :
                DayKey(plan.Date) + (plan.Timed ? $" {plan.Date:HH:mm} " : " ") + plan.Title;
            PreviewPlan(plan);
        }
        catch (FormatException ex)
        {
            PlanInput.Text = item.Text;
            PlanHint.Text = ex.Message;
            PlanButton.IsEnabled = false;
            PlanInput.SelectAll();
        }
        _draftFollowUp = item.Id;
        PlanInput.Focus();
    }

    private void IgnoreFollow_Click(object sender, RoutedEventArgs e)
    {
        if (_followUps is not { Count: > 0 }) return;
        var id = _followUps[_followIndex].Id;
        if (_draftFollowUp == id)
        {
            PlanHint.Text = "已在下方编辑，清空输入框后可忽略";
            return;
        }
        HideFollowUp(id);
    }

    private void HideFollowUp(string id)
    {
        var hidden = (_hiddenFollowUps ?? new()).Append(id).TakeLast(64).ToList();
        try
        {
            _store.SaveAssistant("hiddenFollowUps", hidden);
            _hiddenFollowUps = hidden;
        }
        catch { PlanHint.Text += " · 未能记住此条建议"; }
        _followUps?.RemoveAll(x => x.Id == id);
        ShowFollowUp();
    }
}
