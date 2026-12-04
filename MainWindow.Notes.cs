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
        _activeNoteId = ScratchNoteId;
        if (_store.GetNote(ScratchNoteId) is not null)
            return;

        // 首次启用单文档：把最近一条旧笔记正文迁过来
        string body = "";
        var others = _store.ListNotes();
        if (others.Count > 0)
        {
            body = _notes.Read(others[0].Id);
            if (body.Length == 0)
                body = others[0].Body ?? "";
        }

        _store.EnsureNote(ScratchNoteId, NoteFiles.TitleFromBody(body), body);
        if (!System.IO.File.Exists(_notes.PathFor(ScratchNoteId)))
            _notes.Write(ScratchNoteId, body);
    }

    private void BtnAddTodoFromNote_Click(object sender, RoutedEventArgs e)
    {
        FlushNoteSave();

        if (_editingTodoId != null)
        {
            // 完成编辑 → 回待办
            ExitTodoEditMode();
            _tab = TabMode.Todo;
            StyleTabs();
            EnsureActiveNote();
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
        if (_editingTodoId != null) return;
        EnsureActiveNote();
        if (_activeNoteId == null)
        {
            _noteLoading = true;
            NoteEdit.Text = "";
            _noteLoading = false;
            return;
        }

        var note = _store.GetNote(_activeNoteId);
        var fromFile = _notes.Read(_activeNoteId);
        var body = fromFile.Length > 0 ? fromFile : (note?.Body ?? "");
        if (fromFile.Length == 0 && body.Length > 0)
            _notes.Write(_activeNoteId, body);

        DetachNoteWatcher();
        _noteLoading = true;
        NoteEdit.Text = body;
        _noteLoading = false;
    }

    private void BtnNotepad_Click(object sender, RoutedEventArgs e)
    {
        FlushNoteSave();
        if (_editingTodoId != null)
        {
            var fid = TodoEditFileId(_editingTodoId);
            _notes.OpenInNotepad(fid, NoteEdit.Text);
            AttachNoteWatcher(fid); // 仅记事本外部编辑时监视
            Collapse();
            return;
        }
        if (_activeNoteId == null) EnsureActiveNote();
        if (_activeNoteId == null) return;
        _notes.OpenInNotepad(_activeNoteId, NoteEdit.Text);
        AttachNoteWatcher(_activeNoteId);
        // 与 Esc 一样收起，把前台让给记事本
        Collapse();
    }

    private void NoteEdit_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        if (TryHandleEscapeKey())
            e.Handled = true;
    }

    private void NoteEdit_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_noteLoading) return;
        _noteSaveTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
        _noteSaveTimer.Stop();
        _noteSaveTimer.Tick -= NoteSaveTick;
        _noteSaveTimer.Tick += NoteSaveTick;
        _noteSaveTimer.Start();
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

    private void FlushNoteSave()
    {
        _noteSaveTimer?.Stop();
        if (_noteLoading) return;
        var body = NoteEdit.Text ?? "";

        if (_editingTodoId != null)
        {
            var (title, noteBody) = NoteFiles.SplitTitleBody(body);
            _noteWriting = true;
            try
            {
                _notes.Write(TodoEditFileId(_editingTodoId), body);
                _store.UpdateTodoContent(_editingTodoId, title, noteBody);
            }
            finally { _noteWriting = false; }
            // 不在按键保存时同步，避免 RebuildCalendar 导致编辑区跳动
            return;
        }

        EnsureActiveNote();
        if (_activeNoteId == null) return;
        _noteWriting = true;
        try
        {
            _notes.Write(_activeNoteId, body);
            _store.SaveNote(_activeNoteId, NoteFiles.TitleFromBody(body), body);
        }
        finally { _noteWriting = false; }
    }

    private void DetachNoteWatcher()
    {
        _noteWatcher?.Dispose();
        _noteWatcher = null;
        _noteReloadDebounce?.Stop();
    }

    private void AttachNoteWatcher(string fileId)
    {
        DetachNoteWatcher();
        _noteWatcher = _notes.Watch(fileId, () =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (_noteWriting) return;
                // 正在侧栏里打字时忽略外部回写
                if (NoteEdit.IsKeyboardFocused) return;
                var expect = _editingTodoId != null
                    ? TodoEditFileId(_editingTodoId)
                    : _activeNoteId;
                if (expect != fileId) return;

                _noteReloadDebounce ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
                _noteReloadDebounce.Stop();
                _noteReloadDebounce.Tick -= NoteReloadTick;
                _noteReloadDebounce.Tick += NoteReloadTick;
                _noteReloadDebounce.Tag = fileId;
                _noteReloadDebounce.Start();
            });
        });
    }

    private void NoteReloadTick(object? sender, EventArgs e)
    {
        _noteReloadDebounce?.Stop();
        if (NoteEdit.IsKeyboardFocused) return;
        var fileId = _noteReloadDebounce?.Tag as string;
        if (fileId == null) return;
        var text = _notes.Read(fileId);
        var cur = NoteEdit.Text ?? "";
        if (NormalizeNewlines(text) == NormalizeNewlines(cur)) return;

        var caret = NoteEdit.CaretIndex;
        _noteLoading = true;
        NoteEdit.Text = text;
        _noteLoading = false;
        NoteEdit.CaretIndex = Math.Clamp(caret, 0, NoteEdit.Text?.Length ?? 0);
        FlushNoteSave();
    }

    private static string NormalizeNewlines(string s) =>
        (s ?? "").Replace("\r\n", "\n").Replace('\r', '\n');

}
