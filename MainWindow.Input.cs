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
    private void Input_GotFocus(object sender, RoutedEventArgs e)
    {
        _inputFocused = true;
        // 回到侧栏编辑时关掉文件监视，避免自动保存触发回写导致光标乱跳
        if (ReferenceEquals(sender, NoteEdit))
        {
            ReloadWatchedNote();
            DetachNoteWatcher();
        }
    }

    private void Input_LostFocus(object sender, RoutedEventArgs e)
    {
        _inputFocused = false;
        if (ReferenceEquals(sender, NoteEdit))
        {
            FlushNoteSave();
            RefreshNoteChipTitlesIfNeeded();
        }
    }

    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        // F1 → 钉住 / 取消钉住（含 System 键路径，避免输入框吞掉）
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.Space
            && (Keyboard.Modifiers & ModifierKeys.Alt) == ModifierKeys.Alt
            && (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) == ModifierKeys.None)
        {
            FocusFileSearchFromHotkey();
            e.Handled = true;
            return;
        }
        if (key == Key.Space
            && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control
            && (Keyboard.Modifiers & (ModifierKeys.Alt | ModifierKeys.Shift)) == ModifierKeys.None)
        {
            FocusAgentInputFromHotkey();
            e.Handled = true;
            return;
        }
        if (key == Key.F1)
        {
            BtnPin_Click(sender, new RoutedEventArgs());
            e.Handled = true;
            return;
        }

        // Alt+1..7：钩子未装上时的后备
        if ((Keyboard.Modifiers & ModifierKeys.Alt) == ModifierKeys.Alt
            && (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) == ModifierKeys.None)
        {
            var digit = key switch
            {
                Key.D1 or Key.NumPad1 => 1,
                Key.D2 or Key.NumPad2 => 2,
                Key.D3 or Key.NumPad3 => 3,
                Key.D4 or Key.NumPad4 => 4,
                Key.D5 or Key.NumPad5 => 5,
                Key.D6 or Key.NumPad6 => 6,
                Key.D7 or Key.NumPad7 => 7,
                _ => 0,
            };
            if (digit != 0 && TrySwitchTabByNumber(digit))
            {
                e.Handled = true;
                return;
            }
        }

        // 网安：→ 下一条，← 刷新；详情 ↓/空格 下翻，↑/Shift+空格 上翻（与钩子一致）
        if (_tab == TabMode.Cyber
            && (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Alt)) == ModifierKeys.None)
        {
            var shift = (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift;
            if (!shift && key == Key.Right)
            {
                OpenCyberNewsNext();
                e.Handled = true;
                return;
            }
            if (!shift && key == Key.Left)
            {
                RefreshCyberNewsFromHotkey();
                e.Handled = true;
                return;
            }
            if (_cyberNewsOpen != null)
            {
                if (!shift && (key == Key.Down || key == Key.Up))
                {
                    ScrollCyberNewsPage(forward: key == Key.Down);
                    e.Handled = true;
                    return;
                }
                if (key == Key.Space)
                {
                    ScrollCyberNewsPage(forward: !shift);
                    e.Handled = true;
                    return;
                }
            }
        }

        // 邮件阅读：Ctrl+D → 标记垃圾（钩子未装时的后备；WebView 获焦时走钩子）
        if (_tab == TabMode.Mail
            && _mailView == MailView.Read
            && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control
            && e.Key == Key.D)
        {
            BtnMailJunk_Click(sender, new RoutedEventArgs());
            e.Handled = true;
            return;
        }

        // 邮件阅读：Backspace / 浏览器后退键 → 返回列表
        if (!_inputFocused
            && _tab == TabMode.Mail
            && _mailView == MailView.Read
            && (e.Key == Key.Back || e.Key == Key.BrowserBack))
        {
            BtnMailBack_Click(sender, new RoutedEventArgs());
            e.Handled = true;
            return;
        }

        if (e.Key != Key.Escape) return;
        if (TryHandleEscapeKey())
            e.Handled = true;
    }

    /// <summary>Esc 收起侧栏。行内改标题时先取消编辑；笔记编辑框有焦点时直接收起。</summary>
    private bool TryHandleEscapeKey()
    {
        if (!_expanded) return false;

        if (_inlineEscCancel != null)
        {
            var cancel = _inlineEscCancel;
            _inlineEscCancel = null;
            cancel();
            _inputFocused = false;
            return true;
        }

        try
        {
            if (NoteEdit.IsKeyboardFocused || _inputFocused)
                BlurInputFocus();
        }
        catch { /* ignore */ }

        Collapse(keyboard: true);
        return true;
    }

    private void BlurInputFocus()
    {
        _inputFocused = false;
        FocusManager.SetFocusedElement(this, this);
        Keyboard.ClearFocus();
        Focusable = true;
        Keyboard.Focus(this);
    }

    private static bool IsDescendantOf(DependencyObject? node, DependencyObject ancestor)
    {
        while (node != null)
        {
            if (ReferenceEquals(node, ancestor)) return true;
            node = VisualTreeHelper.GetParent(node)
                   ?? (node is FrameworkElement fe ? fe.Parent as DependencyObject : null);
        }
        return false;
    }

    /// <summary>鼠标侧键回退：网安页下一篇；阅读邮件时返回列表。网页区域由鼠标钩子处理。</summary>
    private void Window_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!_expanded && !_coverHidden && e.ChangedButton == MouseButton.Left)
        {
            _dock.ClearAwait();
            _edgeHoverSince = null;
            _edgeLeaveSince = null;
            Expand();
            e.Handled = true;
            return;
        }
        if (e.ChangedButton != MouseButton.XButton1) return;
        if (_tab == TabMode.Cyber)
        {
            OpenCyberNewsNext();
            e.Handled = true;
            return;
        }
        if (_tab != TabMode.Mail || _mailView != MailView.Read) return;
        BtnMailBack_Click(sender, new RoutedEventArgs());
        e.Handled = true;
    }

}
