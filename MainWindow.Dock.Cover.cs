using System.Text;
using WinForms = System.Windows.Forms;

namespace DeskWidgets;

public partial class MainWindow
{
    private IntPtr _coverForeground;
    private DateTime _coverCheckedUtc;
    private bool _foregroundFullscreen;
    private bool _coverHidden;

    private bool IsForegroundFullscreen()
    {
        var hwnd = GetForegroundWindow();
        var now = DateTime.UtcNow;
        if (hwnd == _coverForeground && (now - _coverCheckedUtc).TotalMilliseconds < 250)
            return _foregroundFullscreen;

        _coverForeground = hwnd;
        _coverCheckedUtc = now;
        var screen = WinForms.Screen.PrimaryScreen;
        _foregroundFullscreen = screen is not null && hwnd != IntPtr.Zero && IsWindowVisible(hwnd)
            && !IsZoomed(hwnd) && !IsCloaked(hwnd) && !IsShellClass(hwnd)
            && MonitorFromWindow(hwnd, 0) == MonitorFromPoint(
                new NativePoint { X = screen.Bounds.Left + 8, Y = screen.Bounds.Top + 8 }, 0)
            && (GetWindowLong32(hwnd, -16) & 0x00C00000) == 0
            && GetWindowRect(hwnd, out var rect)
            && rect.Left <= screen.Bounds.Left + 2 && rect.Top <= screen.Bounds.Top + 2
            && rect.Right >= screen.Bounds.Right - 2 && rect.Bottom >= screen.Bounds.Bottom - 2;
        return _foregroundFullscreen;
    }

    private static bool IsCloaked(IntPtr hwnd)
        => DwmGetWindowAttribute(hwnd, 14, out var cloaked, sizeof(int)) == 0 && cloaked != 0;

    private static bool IsShellClass(IntPtr hwnd)
    {
        var cls = new System.Text.StringBuilder(64);
        if (GetClassName(hwnd, cls, cls.Capacity) <= 0)
            return false;
        var name = cls.ToString();
        return name is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd";
    }

    private void FinishDockVisibility()
    {
        if (_coverHidden)
        {
            if (IsVisible)
                Hide();
            return;
        }
        if (!IsVisible)
            Show();
    }


    private bool HideForFullscreen()
    {
        if (IsForegroundFullscreen())
        {
            _coverHidden = true;
            _edgeHoverSince = null;
            if (_expanded && !_pinned)
                Collapse();
            else if (IsVisible)
                Hide();
            return true;
        }

        if (_coverHidden)
        {
            _coverHidden = false;
            if (!IsVisible)
                Show();
        }

        return false;
    }
}
