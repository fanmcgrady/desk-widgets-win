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
    // ----- notes（单文档，无标题列表） -----
    private const string ScratchNoteId = "main";

    private void UpdateNoteChrome()
    {
        BtnAddTodoFromNote.Content = _editingTodoId != null ? "完成编辑" : "加入待办";
    }

    private void EnsureActiveNote()
    {
        if (_store.GetNote(ScratchNoteId) is not null)
            return;

        // 首次启用单文档：把最近一条旧笔记正文迁过来
        string body = "";
        var others = _store.ListNotes();
        if (others.Count > 0)
        {
            body = _notes.Read(others[0].Id) ?? others[0].Body;
        }

        _store.EnsureNote(ScratchNoteId, NoteFiles.TitleFromBody(body), body);
    }

    private void BtnAddTodoFromNote_Click(object sender, RoutedEventArgs e)
    {
        if (!FlushNoteSave() || NoteEdit.IsReadOnly) return;

        if (_editingTodoId != null)
        {
            // 完成编辑 → 回待办
            ExitTodoEditMode();
            _tab = TabMode.Todo;
            StyleTabs();
            RebuildCalendar();
            ReloadTodos();
            return;
        }

        var text = NoteEdit.Text ?? "";
        var (title, body) = NoteFiles.SplitTitleBody(text);
        if (string.IsNullOrWhiteSpace(title)) return;

        var today = DateTime.Today.ToString("yyyy-MM-dd");
        _store.AddTodo(title, today, body);
        _selected = DateTime.Today;
        _year = _selected.Year;
        _month = _selected.Month;
        _filterByDay = true;
        _tab = TabMode.Todo;
        StyleTabs();
        RebuildCalendar();
        UpdateDueHint();
        UpdateTodoPlaceholder();
        ReloadTodos();
        _ = TrySyncSilentAsync();
    }

    private void ReloadNoteList()
    {
        // 单文档：不再渲染标题 chip
    }

    private void LoadActiveNote()
    {
        if (_editingTodoId != null || _noteDirty) return;
        NoteItem? backup = null;
        try
        {
            EnsureActiveNote();
            backup = _store.GetNote(ScratchNoteId);
            var file = _notes.Read(ScratchNoteId);
            SetNoteText(file ?? backup?.Body ?? "");
            SetNoteStatus(null);

            if (file != null && NormalizeNewlines(file) != NormalizeNewlines(backup?.Body ?? ""))
            {
                _noteDirty = true;
                FlushNoteSave();
            }
        }
        catch (Exception ex)
        {
            SetNoteText(backup?.Body ?? "");
            NoteEdit.IsReadOnly = true;
            SetNoteStatus("读取笔记失败，按 Ctrl+S 重试 · " + ShortErr(ex));
        }
    }

    private void SetNoteText(string text)
    {
        _noteLoading = true;
        try
        {
            NoteEdit.Text = text;
            NoteEdit.IsReadOnly = false;
        }
        finally { _noteLoading = false; }
    }

    private void SetNoteStatus(string? message)
    {
        NoteSaveStatus.Text = message ?? "";
        NoteSaveStatus.Visibility = message == null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void BtnNotepad_Click(object sender, RoutedEventArgs e)
    {
        if (!FlushNoteSave() || NoteEdit.IsReadOnly) return;

        try
        {
            var fileId = _editingTodoId != null ? TodoEditFileId(_editingTodoId) : ScratchNoteId;
            if (_editingTodoId != null || _notes.Read(fileId) == null)
                _notes.Write(fileId, NoteEdit.Text ?? "");

            AttachNoteWatcher(fileId);
            _notes.OpenInNotepad(fileId);
            Collapse();
        }
        catch (Exception ex)
        {
            DetachNoteWatcher();
            SetNoteStatus("打开记事本失败 · " + ShortErr(ex));
        }
    }

    private void NoteEdit_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.S && Keyboard.Modifiers == ModifierKeys.Control)
        {
            e.Handled = true;
            if (NoteEdit.IsReadOnly)
                LoadActiveNote();
            else
                FlushNoteSave();
            return;
        }

        if (e.Key != Key.Escape) return;
        if (TryHandleEscapeKey())
            e.Handled = true;
    }

    private DispatcherTimer? _noteCountTimer;

    private void NoteEdit_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_noteCountTimer == null)
        {
            _noteCountTimer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(200),
            };
            _noteCountTimer.Tick += (_, _) =>
            {
                _noteCountTimer.Stop();
                NoteCharacterCount.Text = $"{CountNoteCharacters(NoteEdit.Text):N0} 字";
            };
        }
        _noteCountTimer.Stop();
        _noteCountTimer.Start();

        if (_noteLoading) return;
        _noteDirty = true;
        _noteFilePending = true;
        if (_noteSaveTimer == null)
        {
            _noteSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
            _noteSaveTimer.Tick += NoteSaveTick;
        }
        _noteSaveTimer.Stop();
        _noteSaveTimer.Start();
    }

    private static int CountNoteCharacters(string text)
    {
        var count = 0;
        for (var index = 0; index < text.Length;)
        {
            if (!char.IsWhiteSpace(text, index))
                count++;
            index += System.Globalization.StringInfo.GetNextTextElementLength(text.AsSpan(index));
        }
        return count;
    }

    private static string NoteWidthPrefPath =>
        System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "DeskWidgets",
            "note-width.pref");

    private void LoadNoteWidthPref()
    {
        try
        {
            var path = NoteWidthPrefPath;
            if (!System.IO.File.Exists(path)) return;
            var raw = System.IO.File.ReadAllText(path).Trim();
            _noteWide = string.Equals(raw, "wide", StringComparison.OrdinalIgnoreCase);
        }
        catch { /* keep default narrow */ }
    }

    private void SaveNoteWidthPref()
    {
        try
        {
            var dir = System.IO.Path.GetDirectoryName(NoteWidthPrefPath)!;
            Directory.CreateDirectory(dir);
            System.IO.File.WriteAllText(NoteWidthPrefPath, _noteWide ? "wide" : "narrow");
        }
        catch { /* ignore */ }
    }

    private void BtnNoteWidth_Click(object sender, RoutedEventArgs e)
    {
        SetNoteWide(!_noteWide);
    }

    private void SetNoteWide(bool wide)
    {
        if (_noteWide == wide)
        {
            UpdateNoteWidthButton();
            return;
        }
        var wasWide = _noteWide;
        _noteWide = wide;
        SaveNoteWidthPref();
        UpdateNoteWidthButton();
        if (_expanded && _tab == TabMode.Note)
            PlaceExpanded();
        // 宽→窄：鼠标常还在原加宽区域，先锁自动隐藏
        if (wasWide && !wide && _expanded && !_pinned)
        {
            _dock.BeginAwaitEnter();
        }
    }

    private void UpdateNoteWidthButton()
    {
        if (_noteWide)
        {
            NoteWidthIcon.Kind = MaterialDesignThemes.Wpf.PackIconKind.ArrowCollapseHorizontal;
            NoteWidthLabel.Text = "收窄";
            BtnNoteWidth.ToolTip = "收成窄栏（与待办同宽）";
        }
        else
        {
            NoteWidthIcon.Kind = MaterialDesignThemes.Wpf.PackIconKind.ArrowExpandHorizontal;
            NoteWidthLabel.Text = "加宽";
            BtnNoteWidth.ToolTip = "展开为宽栏（与邮件详情同宽）";
        }
    }

    private void NoteSaveTick(object? sender, EventArgs e)
    {
        _noteSaveTimer?.Stop();
        // 编辑中只写库/文件，不刷新标题 chip，避免列表重排导致正文跳动
        FlushNoteSave();
    }

    private void RefreshNoteChipTitlesIfNeeded()
    {
        // 单文档：无标题 chip
    }

    private bool FlushNoteSave()
    {
        _noteSaveTimer?.Stop();
        if (_noteLoading || !_noteDirty) return true;

        var body = NoteEdit.Text ?? "";
        try
        {
            var todoId = _editingTodoId;
            var fileId = todoId != null ? TodoEditFileId(todoId) : ScratchNoteId;
            if (_noteFilePending)
            {
                _notes.Write(fileId, body);
                _noteFilePending = false;
            }

            if (todoId != null)
            {
                var (title, noteBody) = NoteFiles.SplitTitleBody(body);
                _store.UpdateTodoContent(todoId, title, noteBody);
            }
            else
            {
                _store.SaveNote(fileId, NoteFiles.TitleFromBody(body), body);
            }

            _noteDirty = false;
            SetNoteStatus(null);
            return true;
        }
        catch (Exception ex)
        {
            SetNoteStatus("保存失败，编辑内容仍在侧栏。按 Ctrl+S 重试 · " + ShortErr(ex));
            return false;
        }
    }

    private void DetachNoteWatcher()
    {
        _noteWatcher?.Dispose();
        _noteWatcher = null;
        _noteWatchedFileId = null;
        _noteReloadDebounce?.Stop();
    }

    private void AttachNoteWatcher(string fileId)
    {
        DetachNoteWatcher();
        var watcher = _notes.Watch(fileId, () =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (_noteWatchedFileId != fileId || _noteDirty) return;

                _noteReloadDebounce ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
                _noteReloadDebounce.Stop();
                _noteReloadDebounce.Tick -= NoteReloadTick;
                _noteReloadDebounce.Tick += NoteReloadTick;
                _noteReloadDebounce.Start();
            });
        });
        _noteWatcher = watcher;
        _noteWatchedFileId = fileId;
    }

    private void NoteReloadTick(object? sender, EventArgs e)
    {
        _noteReloadDebounce?.Stop();
        if (!NoteEdit.IsKeyboardFocused)
            ReloadWatchedNote();
    }

    private void ReloadWatchedNote()
    {
        var fileId = _noteWatchedFileId;
        if (fileId == null || _noteDirty) return;

        try
        {
            var text = _notes.Read(fileId);
            if (text == null || NormalizeNewlines(text) == NormalizeNewlines(NoteEdit.Text))
                return;

            var caret = NoteEdit.CaretIndex;
            SetNoteText(text);
            NoteEdit.CaretIndex = Math.Clamp(caret, 0, text.Length);
            _noteDirty = true;
            FlushNoteSave();
        }
        catch (Exception ex)
        {
            SetNoteStatus("读取记事本内容失败 · " + ShortErr(ex));
        }
    }

    private static string NormalizeNewlines(string s) =>
        (s ?? "").Replace("\r\n", "\n").Replace('\r', '\n');

}
