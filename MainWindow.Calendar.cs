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
    // ----- calendar -----
    private void PrevMonth_Click(object sender, RoutedEventArgs e)
    {
        _month--;
        if (_month < 1) { _month = 12; _year--; }
        RebuildCalendar();
    }

    private void NextMonth_Click(object sender, RoutedEventArgs e)
    {
        _month++;
        if (_month > 12) { _month = 1; _year++; }
        RebuildCalendar();
    }

    private void Today_Click(object sender, RoutedEventArgs e) => SelectTodoDay(DateTime.Today);

    private void AllTodos_Click(object sender, RoutedEventArgs e)
    {
        _filterByDay = false;
        RefreshTodoScope();
    }

    private void SelectTodoDay(DateTime date)
    {
        _selected = date.Date;
        _year = date.Year;
        _month = date.Month;
        _filterByDay = true;
        RefreshTodoScope();
    }

    private void RefreshTodoScope()
    {
        RebuildCalendar();
        UpdateDueHint();
        UpdateTodoPlaceholder();
        ReloadTodos();
    }

    private (int Year, int Month, DateTime Today, DateTime? Selection) _calendarState;
    private Dictionary<string, int>? _calendarCounts;

    private void RebuildCalendar()
    {
        var today = DateTime.Today;
        var state = (_year, _month, today, _filterByDay ? _selected.Date : (DateTime?)null);
        var counts = _store.DayTodoCounts(_year, _month);
        if (state == _calendarState && _calendarCounts is { } previous &&
            counts.Count == previous.Count &&
            counts.All(pair => previous.TryGetValue(pair.Key, out var value) && value == pair.Value))
            return;

        MonthLabel.Text = $"{_year}年{_month}月";
        DayGrid.Children.Clear();
        var first = new DateTime(_year, _month, 1);
        int start = (int)first.DayOfWeek; // 周日为一周起点
        int days = DateTime.DaysInMonth(_year, _month);
        int cells = (int)Math.Ceiling((start + days) / 7.0) * 7;
        // 按周数定高（每格 36），避免 DockPanel 填满时把末行挤没/裁切
        var rows = Math.Max(5, cells / 7);
        DayGrid.Height = rows * 36;
        DayGrid.MinHeight = rows * 36;
        var accent = (MediaBrush)FindResource("Accent");
        var accentSoft = (MediaBrush)FindResource("AccentSoft");
        var muted = (MediaBrush)FindResource("Muted");
        var fg = (MediaBrush)FindResource("Fg");

        // 去掉默认 Button 铬，避免宽屏下悬停蓝块把格子撑丑
        var bareBtn = new ControlTemplate(typeof(WpfButton));
        bareBtn.VisualTree = new FrameworkElementFactory(typeof(ContentPresenter));

        for (int i = 0; i < cells; i++)
        {
            int dayNum = i - start + 1;
            DateTime date;
            bool inMonth = dayNum >= 1 && dayNum <= days;
            if (!inMonth)
            {
                if (dayNum < 1)
                    date = first.AddDays(dayNum - 1);
                else
                    date = new DateTime(_year, _month, days).AddDays(dayNum - days);
            }
            else date = new DateTime(_year, _month, dayNum);

            var key = date.ToString("yyyy-MM-dd");
            bool isSel = _filterByDay && date.Date == _selected.Date;
            bool isToday = date.Date == today && inMonth;
            counts.TryGetValue(key, out int count);
            bool hasDot = count > 0 && inMonth;

            MediaBrush numFg;
            MediaBrush chipBg;
            if (!inMonth)
            {
                numFg = muted;
                chipBg = MediaBrushes.Transparent;
            }
            else if (isSel)
            {
                numFg = (MediaBrush)FindResource("OnAccent");
                chipBg = accent;
            }
            else if (isToday)
            {
                numFg = accent;
                chipBg = accentSoft;
            }
            else
            {
                numFg = fg;
                chipBg = MediaBrushes.Transparent;
            }

            var num = new TextBlock
            {
                Text = date.Day.ToString(),
                FontSize = 13,
                FontWeight = isSel || isToday ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = numFg,
                HorizontalAlignment = WpfHorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 0, hasDot ? 2 : 0),
            };

            var chipInner = new Grid();
            chipInner.Children.Add(num);
            if (hasDot)
            {
                chipInner.Children.Add(new System.Windows.Shapes.Ellipse
                {
                    Width = 4,
                    Height = 4,
                    Fill = isSel ? MediaBrushes.White : accent,
                    HorizontalAlignment = WpfHorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Bottom,
                    Margin = new Thickness(0, 0, 0, 3),
                });
            }

            var dayChrome = new Border
            {
                Width = 32,
                Height = 32,
                CornerRadius = new CornerRadius(16),
                Background = chipBg,
                BorderBrush = MediaBrushes.Transparent,
                BorderThickness = new Thickness(0),
                Opacity = inMonth ? 1 : 0.4,
                Child = chipInner,
                HorizontalAlignment = WpfHorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };

            // 按钮拉满格子，圆点仍居中，与「日一二…」列对齐、铺满卡片宽
            var btn = new WpfButton
            {
                Margin = new Thickness(0),
                Padding = new Thickness(0),
                BorderThickness = new Thickness(0),
                Background = MediaBrushes.Transparent,
                Cursor = WpfCursors.Hand,
                Template = bareBtn,
                Content = dayChrome,
                HorizontalAlignment = WpfHorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
                HorizontalContentAlignment = WpfHorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
            };

            btn.Tag = date;
            System.Windows.Automation.AutomationProperties.SetName(btn, $"{date:yyyy年M月d日}，{count} 项待办");
            btn.Click += (_, _) =>
            {
                var restoreFocus = btn.IsKeyboardFocused;
                SelectTodoDay(date);
                if (restoreFocus)
                    DayGrid.Children.OfType<WpfButton>().FirstOrDefault(day => day.Tag is DateTime value && value == date)?.Focus();
            };

            DayGrid.Children.Add(btn);
        }
        _calendarState = state;
        _calendarCounts = counts;
    }

    private void UpdateDueHint()
    {
        if (_filterByDay)
        {
            var isToday = _selected.Date == DateTime.Today;
            DueHint.Text = isToday
                ? $"这天 · 今天 {_selected:MM-dd}"
                : $"这天 · {_selected:yyyy-MM-dd}";
        }
        else DueHint.Text = $"全部未完成 · 新待办挂到 {_selected:MM-dd}";
    }

}
