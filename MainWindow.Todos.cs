using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using DeskWidgets.Services;
using MediaBrush = System.Windows.Media.Brush;
using MediaBrushes = System.Windows.Media.Brushes;
using WpfCursors = System.Windows.Input.Cursors;
using WpfHorizontalAlignment = System.Windows.HorizontalAlignment;

namespace DeskWidgets;

public partial class MainWindow
{
    // ----- todos -----
    private void TodoInput_TextChanged(object sender, TextChangedEventArgs e) =>
        TodoPlaceholder.Visibility = TodoInput.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

    private void UpdateTodoPlaceholder()
    {
        TodoPlaceholder.Text = _filterByDay
            ? $"新任务（{_selected:MM-dd}），回车添加"
            : "新任务，回车添加";
        TodoPlaceholder.Visibility = string.IsNullOrEmpty(TodoInput.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void UpdateTodoSectionHeader()
    {
        var isToday = _selected.Date == DateTime.Today;
        TodoTodayFilter.IsChecked = _filterByDay && isToday;
        TodoAllFilter.IsChecked = !_filterByDay;
        TodoSectionTitle.Text = !_filterByDay ? "全部待办" : isToday
            ? $"今天 {_selected:M月d日}" : $"{_selected:M月d日} 待办";
    }

    private void ShowDone_Click(object sender, RoutedEventArgs e)
    {
        _showDone = ShowDoneCheck.IsChecked == true;
        ReloadTodos();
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
        RebuildCalendar();
        ReloadTodos();
        _ = TrySyncSilentAsync();
    }

    private void ReloadTodos()
    {
        CancelTodoDrag();
        UpdateTodoSectionHeader();
        var day = _filterByDay ? _selected.ToString("yyyy-MM-dd") : null;
        var (items, total, done) = _store.ReadTodoScope(day, _showDone);
        TodoProgress.Text = $"{total} 项 · 已完成 {done}";

        if (items.Count == 0)
        {
            var hint = total > 0 ? "待办均已完成，可勾选显示" : _filterByDay ? "这天还没有任务" : "暂无任务，在下方添加";
            if (TodoList.Children.Count == 1 && TodoList.Children[0] is Grid { Tag: string previous } && previous == hint)
                return;
            TodoList.Children.Clear();
            // 空状态居中，避免贴左或莫名缩进
            TodoList.Children.Add(new Grid
            {
                Tag = hint,
                MinHeight = 96,
                Children =
                {
                    new TextBlock
                    {
                        Text = hint,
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

        // 行事件捕获了 TodoItem，只有显示内容和编辑所用的值都相同才能复用。
        static bool Matches(UIElement row, TodoItem item) =>
            row is Border { Tag: TodoItem old } && old.Id == item.Id &&
            old.Title == item.Title && old.Body == item.Body &&
            old.Done == item.Done && old.DueDate == item.DueDate;

        var rows = TodoList.Children;
        var first = 0;
        while (first < rows.Count && first < items.Count && Matches(rows[first], items[first]))
            first++;

        var oldEnd = rows.Count;
        var newEnd = items.Count;
        while (oldEnd > first && newEnd > first && Matches(rows[oldEnd - 1], items[newEnd - 1]))
        {
            oldEnd--;
            newEnd--;
        }

        // 多行重排时保留可用的行，单项编辑、添加和删除无需建索引。
        Dictionary<string, Border>? reuse = null;
        if (oldEnd - first > 1 && newEnd - first > 1)
        {
            reuse = new();
            for (var i = first; i < oldEnd; i++)
                if (rows[i] is Border { Tag: TodoItem old } row)
                    reuse[old.Id] = row;
        }
        if (oldEnd > first)
            rows.RemoveRange(first, oldEnd - first);
        for (var i = first; i < newEnd; i++)
        {
            var item = items[i];
            rows.Insert(i, reuse != null && reuse.TryGetValue(item.Id, out var row) && Matches(row, item)
                ? row : BuildTodoRow(item));
        }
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
                if (!ReferenceEquals(_todoDragRow, row)) return;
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
            Tag = "nodrag",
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
            Tag = "nodrag",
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

        var subtitle = todo.DueDate;
        var body = todo.Body.AsSpan().Trim();
        if (!body.IsEmpty)
        {
            // CRLF 合并后只需前 32 个字符和一位截断判断。
            const int limit = 32;
            var preview = body[..Math.Min(body.Length, 2 * (limit + 1))].ToString()
                .Replace("\r\n", " ").Replace('\n', ' ');
            if (preview.Length > limit) preview = preview[..limit] + "…";
            subtitle = string.IsNullOrEmpty(subtitle) ? preview : $"{subtitle} · {preview}";
        }
        if (!string.IsNullOrEmpty(subtitle))
        {
            var sub = new TextBlock
            {
                Text = subtitle,
                FontSize = 10.5,
                Foreground = muted,
                Margin = new Thickness(6, 1, 6, 0),
                TextTrimming = TextTrimming.CharacterEllipsis,
                ToolTip = subtitle,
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
            if (src is FrameworkElement { Tag: "nodrag" }) return true;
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

    private void UpdateTodoInsertIndicator(double yInList)
    {
        if (_todoInsertLine == null || _todoDragRow == null) return;
        // 未完成项排在最前，直接使用 StackPanel 子项偏移，不为每次鼠标移动构造行列表。
        var rows = TodoList.Children;
        var insert = 0;
        for (var i = 0; i < rows.Count; i++)
        {
            if (ReferenceEquals(rows[i], _todoInsertLine)) continue;
            if (rows[i] is not Border { Tag: TodoItem { Done: false } } row) break;
            if (yInList < VisualTreeHelper.GetOffset(row).Y + row.ActualHeight / 2) break;
            insert++;
        }
        var from = rows.IndexOf(_todoDragRow);
        if (_todoInsertLine.Parent != null && _todoInsertIndex < from) from--;
        if (insert == from || insert == from + 1) insert = -1;
        if (_todoInsertIndex == insert) return;
        _todoInsertIndex = insert;
        if (_todoInsertLine.Parent != null) rows.Remove(_todoInsertLine);
        if (insert >= 0) rows.Insert(insert, _todoInsertLine);
    }

    private void FinishTodoDrag()
    {
        var dragId = _todoDragId;
        var insert = _todoInsertIndex;
        CancelTodoDrag();
        if (dragId != null && insert >= 0)
            ApplyTodoReorder(dragId, insert);
        _todoDragSuppressClick = true;
        _ = Dispatcher.BeginInvoke(() => { _todoDragSuppressClick = false; }, DispatcherPriority.Input);
    }

    private void CancelTodoDrag()
    {
        var row = _todoDragRow;
        _todoDragRow = null;
        if (row != null)
        {
            row.Opacity = 1;
            row.Background = MediaBrushes.Transparent;
            if (row.IsMouseCaptured) row.ReleaseMouseCapture();
        }
        if (_todoInsertLine?.Parent != null)
            TodoList.Children.Remove(_todoInsertLine);
        _todoDragId = null;
        _todoDragging = false;
        _todoInsertIndex = -1;
        _todoDragSuppressClick = false;
    }

    private void ApplyTodoReorder(string dragId, int insertAmongVisible)
    {
        var day = _filterByDay ? _selected.ToString("yyyy-MM-dd") : null;
        if (_store.MoveTodo(dragId, insertAmongVisible, day) is not int target) return;

        // 先移动被拖动的一行。其余行保持挂载，再核对期间可能到达的同步更新。
        var rows = TodoList.Children;
        for (var i = 0; i < rows.Count && target < rows.Count; i++)
        {
            if (rows[i] is not Border { Tag: TodoItem item } row || item.Id != dragId) continue;
            rows.RemoveAt(i);
            rows.Insert(target, row);
            break;
        }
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
        var finished = false;
        void EndInline()
        {
            _inlineEscCancel = null;
            _inputFocused = false;
        }
        void Commit()
        {
            if (finished || !titleHost.Children.Contains(box)) return;
            finished = true; // 移除编辑框时 LostFocus 可能重入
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
            finished = true;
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
            // 失焦保存；Esc 取消时 finished=true，跳过
            if (!finished && titleHost.Children.Contains(box))
                Commit();
        };
        titleHost.Children.Add(box);
        box.Focus();
        box.SelectAll();
        _inputFocused = true;
    }

    private void OpenTodoInNotes(string todoId)
    {
        if (!FlushNoteSave()) return;
        if (_store.FindById(todoId) is not { Deleted: false } todo) return;

        _editingTodoId = todoId;
        _tab = TabMode.Note;
        StyleTabs();
        UpdateNoteChrome();

        DetachNoteWatcher();
        SetNoteText(NoteFiles.JoinTitleBody(todo.Title, todo.Body));
        SetNoteStatus(null);
        NoteEdit.Focus();
        NoteEdit.CaretIndex = NoteEdit.Text.Length;
    }

    private static string TodoEditFileId(string todoId) => "todoedit_" + todoId;

    private void ExitTodoEditMode()
    {
        if (_editingTodoId == null) return;
        _editingTodoId = null;
        DetachNoteWatcher();
    }

}
