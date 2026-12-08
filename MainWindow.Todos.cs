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
    // ----- todos -----
    private void TodoInput_TextChanged(object sender, TextChangedEventArgs e) => UpdateTodoPlaceholder();

    private void UpdateTodoPlaceholder()
    {
        TodoPlaceholder.Text = _filterByDay
            ? $"新任务（{_selected:MM-dd}），回车添加"
            : "新任务，回车添加";
        TodoPlaceholder.Visibility = string.IsNullOrEmpty(TodoInput.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;
        UpdateTodoSectionHeader();
    }

    private void UpdateTodoSectionHeader()
    {
        if (_filterByDay && _selected.Date == DateTime.Today)
            TodoSectionTitle.Text = "今日待办";
        else if (_filterByDay)
            TodoSectionTitle.Text = $"{_selected:MM-dd} 待办";
        else
            TodoSectionTitle.Text = "全部待办";
        TodoSectionTitle.ToolTip = _filterByDay ? "点击查看全部待办" : null;
    }

    private void BtnAddTodo_Click(object sender, RoutedEventArgs e) => CommitTodoInput();

    private void TodoInput_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        CommitTodoInput();
        e.Handled = true;
    }

    private void CommitTodoInput()
    {
        var title = TodoInput.Text.Trim();
        if (title.Length == 0) return;
        _store.AddTodo(title, _selected.ToString("yyyy-MM-dd"));
        TodoInput.Clear();
        UpdateTodoPlaceholder();
        RebuildCalendar();
        ReloadTodos();
        _ = TrySyncSilentAsync();
    }

    private void ReloadTodos()
    {
        CancelTodoDrag();
        TodoList.Children.Clear();
        UpdateTodoSectionHeader();
        var day = _selected.ToString("yyyy-MM-dd");
        var items = _store.ListTodos(true)
            .Where(t =>
            {
                if (_filterByDay) return t.DueDate == day;
                return true;
            })
            .Where(t => _showDone || !t.Done)
            .ToList();

        // 进度：当天（或全部）已完成/总数
        var scope = _store.ListTodos(true).Where(t => !_filterByDay || t.DueDate == day).ToList();
        int done = scope.Count(t => t.Done);
        TodoProgress.Text = scope.Count == 0 ? "" : $"{done}/{scope.Count}";

        if (items.Count == 0)
        {
            // 空状态居中，避免贴左或莫名缩进
            TodoList.Children.Add(new Grid
            {
                MinHeight = 96,
                Children =
                {
                    new TextBlock
                    {
                        Text = _filterByDay ? "这天还没有任务" : "暂无任务，在下方添加",
                        Foreground = (MediaBrush)FindResource("Muted"),
                        FontSize = 12.5,
                        HorizontalAlignment = WpfHorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center,
                        TextAlignment = TextAlignment.Center,
                    },
                },
            });
            return;
        }

        foreach (var todo in items)
            TodoList.Children.Add(BuildTodoRow(todo));
    }

    private UIElement BuildTodoRow(TodoItem todo)
    {
        // 两行结构：第1行 勾选+标题+删除（垂直居中）；第2行 副标题缩进在标题列
        var accent = (MediaBrush)FindResource("Accent");
        var muted = (MediaBrush)FindResource("Muted");
        var fg = (MediaBrush)FindResource("Fg");
        var hover = (MediaBrush)FindResource("Hover");
        var line = (MediaBrush)FindResource("Line");

        var row = new Border
        {
            Background = MediaBrushes.Transparent,
            BorderBrush = line,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(8, 4, 7, 4),
            Tag = todo,
            Cursor = todo.Done ? WpfCursors.Arrow : WpfCursors.SizeAll,
            ToolTip = todo.Done ? null : "拖拽调整顺序",
        };
        row.MouseEnter += (_, _) =>
        {
            if (!_todoDragging) row.Background = hover;
        };
        row.MouseLeave += (_, _) =>
        {
            if (!_todoDragging || !ReferenceEquals(row, _todoDragRow))
                row.Background = MediaBrushes.Transparent;
        };
        if (!todo.Done)
        {
            row.PreviewMouseLeftButtonDown += TodoRow_PreviewMouseLeftButtonDown;
            row.PreviewMouseMove += TodoRow_PreviewMouseMove;
            row.PreviewMouseLeftButtonUp += TodoRow_PreviewMouseLeftButtonUp;
            row.LostMouseCapture += (_, _) =>
            {
                if (_todoDragging) FinishTodoDrag();
                else CancelTodoDrag();
            };
        }

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // 紧凑显示时，外层仍留出比方框更大的点击区。
        var checkHit = new Border
        {
            Width = 24,
            Height = 24,
            Background = MediaBrushes.Transparent,
            Cursor = WpfCursors.Hand,
            Tag = "nodrag:" + todo.Id,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(-2, 0, 0, 0),
            Child = new Border
            {
                Width = 16,
                Height = 16,
                CornerRadius = new CornerRadius(4),
                BorderThickness = new Thickness(1.5),
                BorderBrush = todo.Done ? accent : muted,
                Background = todo.Done ? accent : MediaBrushes.Transparent,
                HorizontalAlignment = WpfHorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false,
                Child = todo.Done
                    ? new TextBlock
                    {
                        Text = "✓",
                        Foreground = (MediaBrush)FindResource("OnAccent"),
                        FontSize = 10,
                        FontWeight = FontWeights.SemiBold,
                        HorizontalAlignment = WpfHorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(0, -1, 0, 0),
                    }
                    : null,
            },
        };
        checkHit.PreviewMouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            if (_todoDragging) return;
            _todoToggleGuardUtc = DateTime.UtcNow.AddSeconds(4);
            _store.ToggleTodo(todo.Id);
            RebuildCalendar();
            ReloadTodos();
            ScheduleTodoSync();
        };
        Grid.SetColumn(checkHit, 0);
        Grid.SetRow(checkHit, 0);

        var titleHost = new Grid
        {
            Margin = new Thickness(6, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        var title = new TextBlock
        {
            Text = todo.Title,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = todo.Done ? muted : fg,
            TextDecorations = todo.Done ? TextDecorations.Strikethrough : null,
            Cursor = todo.Done ? WpfCursors.Hand : WpfCursors.SizeAll,
            ToolTip = todo.Done ? "单击编辑" : "拖拽排序 · 单击编辑",
        };
        title.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            if (_todoDragging || _todoDragSuppressClick) return;
            BeginInlineTodoEdit(todo, titleHost, title);
        };
        titleHost.Children.Add(title);
        Grid.SetColumn(titleHost, 1);
        Grid.SetRow(titleHost, 0);

        var actions = new StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Tag = "nodrag",
        };
        var edit = new TextBlock
        {
            Text = "编辑",
            FontSize = 11.5,
            Foreground = accent,
            Cursor = WpfCursors.Hand,
            Padding = new Thickness(4, 0, 3, 0),
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = "编辑标题与备注",
            Tag = "nodrag",
        };
        edit.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            if (_todoDragging) return;
            OpenTodoInNotes(todo.Id);
        };
        var del = new TextBlock
        {
            Text = "×",
            FontSize = 15,
            Foreground = muted,
            Opacity = 0.45,
            Cursor = WpfCursors.Hand,
            Padding = new Thickness(4, 0, 2, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Tag = "nodrag:" + todo.Id,
            ToolTip = "删除",
        };
        del.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            if (_todoDragging) return;
            _store.DeleteTodo(todo.Id);
            RebuildCalendar();
            ReloadTodos();
            _ = TrySyncSilentAsync();
        };
        actions.Children.Add(edit);
        actions.Children.Add(del);
        Grid.SetColumn(actions, 2);
        Grid.SetRow(actions, 0);

        grid.Children.Add(checkHit);
        grid.Children.Add(titleHost);
        grid.Children.Add(actions);

        var subParts = new List<string>();
        if (!string.IsNullOrEmpty(todo.DueDate)) subParts.Add(todo.DueDate);
        if (!string.IsNullOrWhiteSpace(todo.Body))
        {
            var preview = todo.Body.Replace("\r\n", " ").Replace("\n", " ").Trim();
            if (preview.Length > 32) preview = preview[..32] + "…";
            subParts.Add(preview);
        }
        if (subParts.Count > 0)
        {
            var sub = new TextBlock
            {
                Text = string.Join(" · ", subParts),
                FontSize = 10.5,
                Foreground = muted,
                Margin = new Thickness(6, 1, 6, 0),
                TextTrimming = TextTrimming.CharacterEllipsis,
                ToolTip = string.Join(" · ", subParts),
            };
            Grid.SetColumn(sub, 1);
            Grid.SetRow(sub, 1);
            grid.Children.Add(sub);
        }

        row.Child = grid;
        return row;
    }

    private static bool IsTodoNoDragSource(DependencyObject? src, DependencyObject row)
    {
        while (src != null && !ReferenceEquals(src, row))
        {
            if (src is FrameworkElement fe)
            {
                var tag = fe.Tag as string;
                if (tag != null && tag.StartsWith("nodrag", StringComparison.Ordinal))
                    return true;
            }
            src = VisualTreeHelper.GetParent(src)
                  ?? (src is FrameworkElement f ? f.Parent as DependencyObject : null);
        }
        return false;
    }

    private void TodoRow_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Border row || row.Tag is not TodoItem todo || todo.Done) return;
        if (IsTodoNoDragSource(e.OriginalSource as DependencyObject, row)) return;
        _todoDragId = todo.Id;
        _todoDragStart = e.GetPosition(TodoList);
        _todoDragging = false;
        _todoDragSuppressClick = false;
        _todoDragRow = row;
        _todoInsertIndex = -1;
        row.CaptureMouse();
    }

    private void TodoRow_PreviewMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_todoDragId == null || e.LeftButton != MouseButtonState.Pressed) return;
        if (sender is not Border row || !ReferenceEquals(row, _todoDragRow)) return;

        var pos = e.GetPosition(TodoList);
        if (!_todoDragging)
        {
            if (Math.Abs(pos.Y - _todoDragStart.Y) < TodoDragThreshold
                && Math.Abs(pos.X - _todoDragStart.X) < TodoDragThreshold)
                return;
            _todoDragging = true;
            _todoDragSuppressClick = true;
            row.Opacity = 0.55;
            row.Background = (MediaBrush)FindResource("AccentSoft");
            EnsureTodoInsertLine();
        }

        UpdateTodoInsertIndicator(pos.Y);
    }

    private void TodoRow_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_todoDragId == null) return;
        if (_todoDragging) FinishTodoDrag();
        else CancelTodoDrag();
    }

    private void EnsureTodoInsertLine()
    {
        if (_todoInsertLine != null) return;
        _todoInsertLine = new Border
        {
            Height = 2,
            Margin = new Thickness(8, 0, 8, 0),
            Background = (MediaBrush)FindResource("Accent"),
            IsHitTestVisible = false,
            CornerRadius = new CornerRadius(1),
        };
    }

    private List<Border> GetTodoDragRows()
    {
        var rows = new List<Border>();
        foreach (UIElement child in TodoList.Children)
        {
            if (child is Border b && b.Tag is TodoItem t && !t.Done
                && !ReferenceEquals(b, _todoInsertLine))
                rows.Add(b);
        }
        return rows;
    }

    private void UpdateTodoInsertIndicator(double yInList)
    {
        var rows = GetTodoDragRows();
        if (rows.Count == 0 || _todoInsertLine == null) return;

        // 插入下标：落在行上半 → 该行前；下半 → 该行后
        var insert = rows.Count;
        for (var i = 0; i < rows.Count; i++)
        {
            var r = rows[i];
            var top = r.TranslatePoint(new System.Windows.Point(0, 0), TodoList).Y;
            var mid = top + r.ActualHeight / 2;
            if (yInList < mid)
            {
                insert = i;
                break;
            }
        }

        // 拖的是自己：插在自己前后等价于不动
        var from = rows.FindIndex(r => ReferenceEquals(r, _todoDragRow));
        if (from >= 0 && (insert == from || insert == from + 1))
        {
            _todoInsertIndex = from;
            if (TodoList.Children.Contains(_todoInsertLine))
                TodoList.Children.Remove(_todoInsertLine);
            return;
        }

        _todoInsertIndex = insert;
        if (TodoList.Children.Contains(_todoInsertLine))
            TodoList.Children.Remove(_todoInsertLine);

        // 插入线放在目标行之前；若目标是「末尾」则加在最后一条未完成行之后
        var visualIndex = 0;
        for (var i = 0; i < TodoList.Children.Count; i++)
        {
            if (ReferenceEquals(TodoList.Children[i], _todoInsertLine)) continue;
            if (TodoList.Children[i] is not Border b || b.Tag is not TodoItem t || t.Done)
                continue;
            if (visualIndex == insert)
            {
                TodoList.Children.Insert(i, _todoInsertLine);
                return;
            }
            visualIndex++;
        }
        TodoList.Children.Add(_todoInsertLine);
    }

    private void FinishTodoDrag()
    {
        var dragId = _todoDragId;
        var insert = _todoInsertIndex;
        var dragRow = _todoDragRow;
        if (dragRow != null)
        {
            dragRow.Opacity = 1;
            dragRow.Background = MediaBrushes.Transparent;
            if (dragRow.IsMouseCaptured) dragRow.ReleaseMouseCapture();
        }
        if (_todoInsertLine != null && TodoList.Children.Contains(_todoInsertLine))
            TodoList.Children.Remove(_todoInsertLine);

        _todoDragId = null;
        _todoDragging = false;
        _todoDragRow = null;
        _todoInsertIndex = -1;

        if (string.IsNullOrEmpty(dragId) || insert < 0)
        {
            _todoDragSuppressClick = false;
            return;
        }

        ApplyTodoReorder(dragId, insert);
        _ = Dispatcher.BeginInvoke(() => { _todoDragSuppressClick = false; }, DispatcherPriority.Input);
    }

    private void CancelTodoDrag()
    {
        if (_todoDragRow != null)
        {
            _todoDragRow.Opacity = 1;
            _todoDragRow.Background = MediaBrushes.Transparent;
            if (_todoDragRow.IsMouseCaptured) _todoDragRow.ReleaseMouseCapture();
        }
        if (_todoInsertLine != null && TodoList.Children.Contains(_todoInsertLine))
            TodoList.Children.Remove(_todoInsertLine);
        _todoDragId = null;
        _todoDragging = false;
        _todoDragRow = null;
        _todoInsertIndex = -1;
        _todoDragSuppressClick = false;
    }

    /// <summary>
    /// 把 dragId 挪到可见未完成列表的 insert 下标，再合并进全局未完成顺序并写库。
    /// </summary>
    private void ApplyTodoReorder(string dragId, int insertAmongVisible)
    {
        var day = _selected.ToString("yyyy-MM-dd");
        var visible = _store.ListTodos(includeDone: false)
            .Where(t => !_filterByDay || t.DueDate == day)
            .Select(t => t.Id)
            .ToList();
        if (visible.Count == 0) return;

        var from = visible.IndexOf(dragId);
        if (from < 0) return;

        // insert 是「含拖拽行」时的目标缝；先去掉自身再插入
        var adjusted = insertAmongVisible;
        if (adjusted > from) adjusted--;
        adjusted = Math.Clamp(adjusted, 0, visible.Count - 1);

        visible.RemoveAt(from);
        visible.Insert(adjusted, dragId);

        // 全局未完成：可见子集按新顺序填回原坑位
        var global = _store.ListTodos(includeDone: false).Select(t => t.Id).ToList();
        var visibleSet = visible.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var q = new Queue<string>(visible);
        var merged = global
            .Select(id => visibleSet.Contains(id) ? q.Dequeue() : id)
            .ToList();
        if (q.Count > 0) return; // 数据不一致则放弃

        // 顺序未变则不写库
        if (merged.SequenceEqual(global, StringComparer.OrdinalIgnoreCase)) return;

        _store.ReorderTodos(merged);
        ReloadTodos();
    }

    /// <summary>行内改标题：回车保存，Esc 取消。</summary>
    private void BeginInlineTodoEdit(TodoItem todo, Grid titleHost, TextBlock titleBlock)
    {
        titleHost.Children.Clear();
        var box = new System.Windows.Controls.TextBox
        {
            Text = todo.Title,
            FontSize = 13.5,
            Style = (Style)FindResource("PlainInput"),
            MinHeight = 26,
            VerticalContentAlignment = VerticalAlignment.Center,
            Tag = todo.Id,
        };
        var cancelled = false;
        void EndInline()
        {
            _inlineEscCancel = null;
            _inputFocused = false;
        }
        void Commit()
        {
            if (cancelled || !titleHost.Children.Contains(box)) return;
            EndInline();
            var newTitle = (box.Text ?? "").Trim();
            if (newTitle.Length == 0)
            {
                titleHost.Children.Clear();
                titleHost.Children.Add(titleBlock);
                return;
            }
            if (newTitle != todo.Title)
            {
                _store.UpdateTodoContent(todo.Id, newTitle, todo.Body ?? "");
                RebuildCalendar();
                ReloadTodos();
                _ = TrySyncSilentAsync();
                return;
            }
            titleHost.Children.Clear();
            titleBlock.Text = newTitle;
            titleHost.Children.Add(titleBlock);
        }
        void Cancel()
        {
            if (!titleHost.Children.Contains(box)) return;
            cancelled = true;
            EndInline();
            titleHost.Children.Clear();
            titleHost.Children.Add(titleBlock);
        }
        _inlineEscCancel = Cancel;
        box.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                Commit();
            }
            else if (e.Key == Key.Escape)
            {
                e.Handled = true;
                Cancel();
            }
        };
        box.LostKeyboardFocus += (_, _) =>
        {
            // 失焦保存；Esc 取消时 cancelled=true，跳过
            if (!cancelled && titleHost.Children.Contains(box))
                Commit();
        };
        titleHost.Children.Add(box);
        box.Focus();
        box.SelectAll();
        _inputFocused = true;
    }

    private void OpenTodoInNotes(string todoId)
    {
        FlushNoteSave();
        var todo = _store.GetTodo(todoId);
        if (todo == null) return;

        _editingTodoId = todoId;
        _activeNoteId = null;
        _tab = TabMode.Note;
        StyleTabs();
        UpdateNoteChrome();

        DetachNoteWatcher();
        _noteLoading = true;
        NoteEdit.Text = NoteFiles.JoinTitleBody(todo.Title, todo.Body);
        _noteLoading = false;
        NoteEdit.Focus();
        NoteEdit.CaretIndex = NoteEdit.Text?.Length ?? 0;

        // 仅落盘，不监视；点「记事本」时再监视
        _notes.Write(TodoEditFileId(todoId), NoteEdit.Text ?? "");
    }

    private static string TodoEditFileId(string todoId) => "todoedit_" + todoId;

    private void ExitTodoEditMode()
    {
        if (_editingTodoId == null) return;
        _editingTodoId = null;
        DetachNoteWatcher();
    }

}
