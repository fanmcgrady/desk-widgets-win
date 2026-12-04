using System.Runtime.InteropServices;

namespace DesktopBox.Services.Shell;

/// <summary>把滚轮格数换成 ListView 滚动。不安装全局鼠标钩子。</summary>
internal static class ShellWheelHook
{
    private const int SpiGetWheelScrollLines = 0x0068;
    private const uint LvmScroll = 0x1014;
    private const uint LvmGetItemRect = 0x100E;
    private const int LvirBounds = 0;

    internal static int GetWheelScrollLines()
    {
        uint lines = 3;
        if (!SystemParametersInfo(SpiGetWheelScrollLines, 0, ref lines, 0) || lines == 0)
            return 3;
        if (lines >= 0xFFFFFFFF / 2)
            return 3;
        return (int)lines;
    }

    internal static int MeasureListItemHeight(IntPtr listView)
    {
        var rc = new Rect { Left = LvirBounds };
        if (SendMessageRect(listView, LvmGetItemRect, IntPtr.Zero, ref rc) != IntPtr.Zero)
        {
            var h = rc.Bottom - rc.Top;
            if (h > 0 && h < 200)
                return h;
        }

        return 22;
    }

    /// <summary>只发 LVM_SCROLL，不抢焦点，避免移出围栏后滚轮仍留在列表上。</summary>
    internal static void ScrollListView(IntPtr listView, int wheelDelta, bool horizontal, int screenX = 0, int screenY = 0)
    {
        _ = screenX;
        _ = screenY;
        if (listView == IntPtr.Zero)
            return;

        var lines = GetWheelScrollLines();
        var notches = wheelDelta / 120;
        if (notches == 0)
            notches = wheelDelta > 0 ? 1 : -1;

        if (horizontal)
        {
            SendMessage(listView, LvmScroll, (IntPtr)(-notches * 40), IntPtr.Zero);
            return;
        }

        var itemHeight = MeasureListItemHeight(listView);
        var dy = -notches * lines * itemHeight;
        if (dy == 0)
            dy = notches > 0 ? -itemHeight : itemHeight;
        SendMessage(listView, LvmScroll, IntPtr.Zero, (IntPtr)dy);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SystemParametersInfo(int uiAction, uint uiParam, ref uint pvParam, uint fWinIni);

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern IntPtr SendMessageRect(IntPtr hWnd, uint msg, IntPtr wParam, ref Rect lParam);
}
