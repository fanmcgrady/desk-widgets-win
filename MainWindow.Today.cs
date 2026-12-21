using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using DeskWidgets.Services;
using DesktopBox;
using Brush = System.Windows.Media.Brush;
using Button = System.Windows.Controls.Button;
using WinForms = System.Windows.Forms;

namespace DeskWidgets;

public partial class MainWindow
{
    private List<Reminder> _reminders = new();
    private AssistantOptions _options = new();
    private DailyBrief? _brief;
    private Plan? _plan;
    private bool _assistantReady, _allReminders;
    private List<AgendaItem>? _shownTasks;
    private List<Reminder>? _shownReminders;
    private DateTime _shownDate;
    private DateTime? _briefFailureDate;
    private CancellationTokenSource? _briefRequest;
    private readonly DispatcherTimer _assistantClock = new(DispatcherPriority.Background);

    private void StartAssistant()
    {
        if (_assistantReady || _allowClose) return;
        try
        {
            _reminders = _store.LoadAssistant<List<Reminder>>("reminders") ?? new();
            _options = _store.LoadAssistant<AssistantOptions>("options") ?? new();
            LoadAnalysis();
            _assistantReady = true;
            _assistantClock.Tick += AssistantTick;
            Microsoft.Win32.SystemEvents.TimeChanged += AssistantTimeChanged;
            if (_tray != null) _tray.BalloonTipClicked += (_, _) => Dispatcher.Invoke(OpenNotice);
            CheckAssistant();
        }
        catch { PlanHint.Text = "助理数据加载失败，请重启后重试"; }
    }

    private void AssistantTimeChanged(object? sender, EventArgs e) => Dispatcher.BeginInvoke(CheckAssistant);
    private void AssistantTick(object? sender, EventArgs e) => CheckAssistant();

    private void StopAssistant()
    {
        _assistantReady = false;
        _assistantClock.Stop();
        _assistantClock.Tick -= AssistantTick;
        _briefRequest?.Cancel();
        Microsoft.Win32.SystemEvents.TimeChanged -= AssistantTimeChanged;
    }

    private static bool Quiet(DateTime time) => time.Hour >= 22 || time.Hour < 8;

    internal static DateTime NextCheck(DateTime now, IEnumerable<Reminder> items, AssistantOptions options)
    {
        var next = options.Automatic ? AnalysisSchedule.Next(now, options.ExtraAnalysis) : now.Date.AddDays(1);
        foreach (var item in items)
        {
            if (item.Alert is not DateTime alert) continue;
            var due = alert < now ? now : alert;
            if (options.Quiet && Quiet(due))
                due = due.Date.AddDays(due.Hour >= 22 ? 1 : 0).AddHours(8);
            if (due < next) next = due;
        }
        return next;
    }

    private void ScheduleAssistant()
    {
        _assistantClock.Stop();
        if (!_assistantReady || _powerSuspended) return;
        var now = DateTime.Now;
        var delay = NextCheck(now, _reminders, _options) - now;
        _assistantClock.Interval = delay.TotalMilliseconds < 200 ? TimeSpan.FromMilliseconds(200) : delay;
        _assistantClock.Start();
    }

    private void CheckAssistant()
    {
        if (!_assistantReady || _powerSuspended) return;
        _assistantClock.Stop();
        var now = DateTime.Now;
        try
        {
            if (!_options.Quiet || !Quiet(now))
            {
                var due = _reminders.Where(r => r.Alert <= now).OrderBy(r => r.Alert).ToList();
                if (due.Count > 0)
                {
                    SaveReminders(_reminders.Select(r => r.Alert <= now ? r.Fire(now) : r).ToList());
                    var message = due.Count == 1 ? due[0].Title : $"{due[0].Title} 等 {due.Count} 项";
                    NotifyToday(message);
                }
            }
            if (_options.Automatic && !_syncing && _briefRequest == null &&
                AnalysisSchedule.Due(now, _options.ExtraAnalysis, _lastAnalysis) && HiokBrief.Configured)
                _ = GenerateBriefAsync(automatic: true);
            else if (_expanded && _tab == TabMode.Today) RenderToday();
            ScheduleAssistant();
        }
        catch
        {
            PlanHint.Text = "提醒处理失败，一分钟后重试";
            _assistantClock.Interval = TimeSpan.FromMinutes(1);
            _assistantClock.Start();
        }
    }

    private void NotifyToday(string text)
    {
        try
        {
            if (!DesktopBoxRuntime.ShowReminder(text, OpenNotice))
                _tray?.ShowBalloonTip(10000, "工作区 · 提醒", text, WinForms.ToolTipIcon.Info);
        }
        catch { PlanHint.Text = "有提醒待处理，请查看「本机提醒」"; }
    }

    private void SaveReminders(List<Reminder> items)
    {
        _store.SaveAssistant("reminders", items);
        _reminders = items;
    }

    private static string ShortTitle(string text) => text.Length > 28 ? text[..28] + "…" : text;

    private static string DayKey(DateTime date) =>
        date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    private void Home_Click(object sender, RoutedEventArgs e) => ShowToday();

    private void OpenNotice()
    {
        ShowToday();
        if (_tab != TabMode.Today || !_reminders.Any(r => r.Pending)) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (_tab == TabMode.Today && TodayReminders.Children.Count > 0)
                ((FrameworkElement)TodayReminders.Children[0]).BringIntoView();
        }, DispatcherPriority.Loaded);
    }

    private void ShowToday()
    {
        OpenTab(TabMode.Today, wake: true);
        if (_tab == TabMode.Today)
        {
            if (!IsActive) Activate();
            TodayScroll.ScrollToTop();
        }
    }

    private void AllTasks_Click(object sender, RoutedEventArgs e)
    {
        _filterByDay = false;
        OpenTab(TabMode.Todo);
    }

    private void RenderToday()
    {
        if (_tab != TabMode.Today) return;
        try
        {
            var now = DateTime.Now;
            var day = DayKey(now);
            var agenda = _store.ReadAgenda(now, _memory.Focus);
            TodayDate.Text = now.ToString("M月d日  ddd", System.Globalization.CultureInfo.GetCultureInfo("zh-CN"));
            TodayProgress.Text = $"今日完成 {agenda.Done} / {agenda.Total}    逾期 {agenda.Overdue}    待处理提醒 {_reminders.Count(r => r.Pending)}";
            TodayRatio.ScaleX = agenda.Total == 0 ? 0 : (double)agenda.Done / agenda.Total;
            var cached = _brief?.Day == day && !string.IsNullOrEmpty(_brief.Text) &&
                         (!_brief.IncludesTitles || _options.IncludeTitles) && (!_brief.IncludesMemory || _memory.Share);
            var stale = cached && _brief!.Snapshot != null && _brief.Snapshot != BriefStats.Read(agenda, _reminders, now);
            BriefLabel.Text = _briefRequest != null ? "AI 正在整理…" :
                _briefFailureDate == now.Date ? "分析未更新" :
                stale ? "事项有变 · 本机建议" :
                cached ? $"AI {AnalysisSchedule.Name(_brief!.Period)} · {_brief.Time}" : "今日建议";
            BriefText.Text = cached && !stale ? _brief!.Text : LocalSuggestion(agenda, now);
            BriefButton.IsEnabled = _briefRequest == null;
            BriefButton.Content = cached ? "更新简报" : "生成简报";
            var newDay = _shownDate != now.Date;
            if (newDay || _shownTasks == null || !_shownTasks.SequenceEqual(agenda.Tasks))
            {
                RenderAgenda(agenda, day);
                _shownTasks = agenda.Tasks;
            }
            if (newDay || !ReferenceEquals(_shownReminders, _reminders))
            {
                RenderReminders(now);
                _shownReminders = _reminders;
            }
            if (newDay) InvalidateFollowUps();
            QueueFollowUps();
            _shownDate = now.Date;
        }
        catch { PlanHint.Text = "今日概览暂时无法读取，请稍后重试"; }
    }

    private void RenderAgenda(Agenda agenda, string day)
    {
        TodayTasks.Children.Clear();
        foreach (var task in agenda.Tasks)
        {
            var row = new DockPanel { Margin = new Thickness(0, 1, 0, 1) };
            var check = new Button { Content = new System.Windows.Shapes.Ellipse
            {
                Width = 14, Height = 14, Stroke = (Brush)FindResource("Accent"), StrokeThickness = 1.2,
            }, Width = 27, Height = 29, ToolTip = "标记完成",
                Foreground = (Brush)FindResource("Accent") };
            System.Windows.Automation.AutomationProperties.SetName(check, $"完成 {task.Title}");
            check.Click += (_, _) =>
            {
                try
                {
                    _store.CompleteTodayTask(task.Id);
                    RenderToday();
                    ScheduleTodoSync();
                }
                catch { PlanHint.Text = "完成失败，请稍后重试"; }
            };
            row.Children.Add(check);
            if (task.Day != day)
            {
                var badge = Label("逾期", "Muted");
                DockPanel.SetDock(badge, Dock.Right);
                row.Children.Add(badge);
            }
            var title = Label(task.Title, "Fg");
            if (IsFocusTask(task)) title.SetResourceReference(TextBlock.ForegroundProperty, "Accent");
            title.Cursor = System.Windows.Input.Cursors.Hand;
            title.ToolTip = task.Title;
            title.MouseLeftButtonUp += (_, _) => OpenTodoInNotes(task.Id);
            row.Children.Add(title);
            TodayTasks.Children.Add(row);
        }
        if (agenda.Tasks.Count == 0) TodayTasks.Children.Add(Label("今天没有未完成或逾期的待办", "Muted"));
    }

    private static TextBlock Label(string text, string color)
    {
        var label = new TextBlock { Text = text, FontSize = 12.5, Margin = new Thickness(2, 2, 3, 2),
            TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        label.SetResourceReference(TextBlock.ForegroundProperty, color);
        return label;
    }

    private bool IsFocusTask(AgendaItem task) => _memory.Focus.Length > 0 &&
        task.Title.Contains(_memory.Focus, StringComparison.OrdinalIgnoreCase);

    private string LocalSuggestion(Agenda agenda, DateTime now)
    {
        var next = _reminders.OrderByDescending(r => r.Pending).ThenBy(r => r.Display).FirstOrDefault();
        if (next?.Pending == true) return $"有提醒待处理，先看看「{ShortTitle(next.Title)}」。";
        if (next != null && next.Display.Date == now.Date && next.Display > now)
            return $"{next.Display:HH:mm} 要做「{ShortTitle(next.Title)}」，记得留出准备时间。";
        if (agenda.Tasks.Count > 0 && IsFocusTask(agenda.Tasks[0]))
            return $"先推进关注事项「{ShortTitle(agenda.Tasks[0].Title)}」。";
        if (agenda.Overdue > 0) return $"还有 {agenda.Overdue} 项逾期。先处理一件，其他的重新安排时间。";
        if (agenda.Tasks.Count > 0) return $"先从「{ShortTitle(agenda.Tasks[0].Title)}」开始，完成后再看下一项。";
        if (agenda.Tomorrow > 0) return $"明天有 {agenda.Tomorrow} 项待办到期，可以提前准备。";
        return "今天暂时没有紧急事项。在下方写一件想做的事，我会帮你记下来。";
    }

    private void RenderReminders(DateTime now)
    {
        TodayReminders.Children.Clear();
        if (_reminders.Count == 0)
            TodayReminders.Children.Add(Label("还没有提醒，支持单次、每天和每周", "Muted"));
        var ordered = _reminders.OrderByDescending(r => r.Pending).ThenBy(r => r.Display);
        foreach (var item in ordered.Take(_allReminders ? int.MaxValue : 5))
        {
            var box = new StackPanel { Margin = new Thickness(1, 3, 1, 5) };
            var line = new DockPanel();
            var recurrence = item.Days == 1 ? " · 每天" : item.Days == 7 ? " · 每周" : "";
            var date = item.Display.Date == now.Date ? "" : item.Display.ToString("MM-dd ");
            var stamp = item.Pending ? "待处理" : date + item.Display.ToString("HH:mm");
            line.Children.Add(Label(stamp + recurrence, "Accent"));
            var title = Label(item.Title, "Fg");
            title.ToolTip = item.Title;
            line.Children.Add(title);
            box.Children.Add(line);
            var actions = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
            void ActionButton(string text, Func<Reminder?> change, bool confirm = false)
            {
                var button = new Button { Content = text, FontSize = 11.5, Height = 24,
                    Foreground = (Brush)FindResource("Muted"), Margin = new Thickness(0, 0, 6, 0) };
                button.Click += (_, _) =>
                {
                    if (confirm) { button.Content = "确认删除"; confirm = false; return; }
                    try
                    {
                        var list = new List<Reminder>(_reminders);
                        var i = list.IndexOf(item);
                        if (i < 0) return;
                        if (change() is { } updated) list[i] = updated;
                        else list.RemoveAt(i);
                        SaveReminders(list);
                        ScheduleAssistant();
                        RenderToday();
                    }
                    catch { PlanHint.Text = "提醒未能更新，请重试"; }
                };
                actions.Children.Add(button);
            }
            ActionButton(item.Days == 0 ? "完成" : "完成本次", () => item.Complete(DateTime.Now));
            if (item.Pending) ActionButton("10 分钟后提醒", () => item with { Alert = DateTime.Now.AddMinutes(10), Pending = false });
            ActionButton(item.Days == 0 ? "删除" : "取消重复", () => null, true);
            box.Children.Add(actions);
            TodayReminders.Children.Add(box);
        }
        ShowReminders.Visibility = _reminders.Count > 5 ? Visibility.Visible : Visibility.Collapsed;
        ShowReminders.Content = _allReminders ? "收起" : $"查看全部 {_reminders.Count} 条提醒";
    }

    private void ShowReminders_Click(object sender, RoutedEventArgs e)
    {
        _allReminders = !_allReminders;
        RenderReminders(DateTime.Now);
    }

    private void NewReminder_Click(object sender, RoutedEventArgs e)
    {
        if (PlanInput.Text.Length == 0) PlanInput.Text = "提醒我";
        PlanInput.Focus();
        PlanInput.CaretIndex = PlanInput.Text.Length;
    }

    private void Plan_Changed(object sender, TextChangedEventArgs e)
    {
        _plan = null;
        if (PlanInput.Text.Length == 0) _draftFollowUp = null;
        PlanPlaceholder.Visibility = PlanInput.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        PlanButton.IsEnabled = true;
        PlanButton.Content = "识别";
        PlanHint.Text = "如「10分钟后喝水」或「每周五 17:00 写周报」";
    }

    private void Plan_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        if (!e.IsRepeat) Plan_Click(sender, e);
    }

    private void PreviewPlan(Plan plan)
    {
        _plan = plan;
        PlanHint.Text = plan.Summary + (plan.Timed && _options.Quiet && Quiet(plan.Date) ? "（静音时段，08:00 补提醒）" : "");
        PlanButton.Content = "确认";
    }

    private void Plan_Click(object sender, RoutedEventArgs e)
    {
        if (!PlanButton.IsEnabled) return;
        if (!_assistantReady) { PlanHint.Text = "助理尚未就绪"; return; }
        try
        {
            var now = DateTime.Now;
            if (_plan == null)
            {
                if (TryRemember(PlanInput.Text)) return;
                PreviewPlan(Plan.Parse(PlanInput.Text, now));
                return;
            }
            var plan = _plan;
            var origin = _draftFollowUp;
            if (origin != null && (plan.Timed
                ? _reminders.Any(r => r.At == plan.Date && r.Days == plan.Days && r.Title == plan.Title)
                : _store.HasTask(plan.Title, DayKey(plan.Date))))
            {
                PlanInput.Clear();
                PlanHint.Text = "已有相同事项，未重复添加";
                HideFollowUp(origin);
                return;
            }
            if (plan.Timed)
            {
                if (plan.Date <= now)
                {
                    _plan = null;
                    PlanButton.Content = "识别";
                    PlanHint.Text = "确认时间已过，请重新识别";
                    return;
                }
                var reminder = new Reminder(Guid.NewGuid().ToString("N"), plan.Title, plan.Date, plan.Days, plan.Date);
                SaveReminders(new List<Reminder>(_reminders) { reminder });
                ScheduleAssistant();
            }
            else
            {
                _store.AddTodo(plan.Title, DayKey(plan.Date));
                ScheduleTodoSync();
            }
            PlanInput.Clear();
            PlanHint.Text = "已保存 · " + plan.Summary;
            if (origin != null) HideFollowUp(origin);
            RenderToday();
        }
        catch (FormatException ex) { PlanHint.Text = ex.Message; }
        catch { PlanHint.Text = "保存失败，内容已保留，请重试"; }
    }
}
