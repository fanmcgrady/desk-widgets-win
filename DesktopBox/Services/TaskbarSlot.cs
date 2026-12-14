using System.Runtime.InteropServices;
using System.Windows.Automation;
using Rectangle = System.Drawing.Rectangle;

namespace DesktopBox.Services;

internal static class TaskbarSlot
{
    private static readonly Condition InteractiveControls = new OrCondition(
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit),
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Hyperlink),
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.MenuItem));

    public static bool TryGetBounds(out Rectangle bounds)
    {
        bounds = Rectangle.Empty;
        var handle = NativeMethods.FindWindow("Shell_TrayWnd", null);
        if (handle == IntPtr.Zero || !GetWindowRect(handle, out var rect))
            return false;
        bounds = Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
        return true;
    }

    // Runs off the UI thread because Explorer supplies the automation elements.
    public static (bool LayoutKnown, Rectangle? Slot) Find(
        Rectangle screen, Rectangle? previousSlot, int minWidth, int maxWidth, int height, int padding)
    {
        var handle = NativeMethods.FindWindow("Shell_TrayWnd", null);
        if (handle == IntPtr.Zero || !GetWindowRect(handle, out var rect))
            return (false, null);

        var bar = Rectangle.Intersect(screen, Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom));
        if (bar.Height < height + 2 * padding || bar.Width < 2 * bar.Height)
            return (true, null);

        try
        {
            var taskbar = AutomationElement.FromHandle(handle);
            var properties = new CacheRequest { AutomationElementMode = AutomationElementMode.None };
            properties.Add(AutomationElement.BoundingRectangleProperty);
            properties.Add(AutomationElement.IsOffscreenProperty);
            properties.Add(AutomationElement.ProcessIdProperty);
            AutomationElementCollection controls;
            using (properties.Activate())
                controls = taskbar.FindAll(TreeScope.Descendants, InteractiveControls);

            var occupied = new List<(int Left, int Right)>(controls.Count);
            foreach (AutomationElement control in controls)
            {
                var item = control.Cached;
                var bounds = item.BoundingRectangle;
                // Explorer exposes our embedded WPF buttons as descendants of the taskbar.
                if (item.ProcessId == Environment.ProcessId || item.IsOffscreen || bounds.IsEmpty ||
                    bounds.Bottom <= bar.Top || bounds.Top >= bar.Bottom)
                    continue;

                var left = Math.Max(bar.Left, (int)Math.Floor(bounds.Left));
                var right = Math.Min(bar.Right, (int)Math.Ceiling(bounds.Right));
                if (left < right)
                    occupied.Add((left, right));
            }

            // Require both the task-button area and the notification area to be exposed.
            if (!occupied.Any(item => item.Left < bar.Left + bar.Width / 2) ||
                !occupied.Any(item => item.Right > bar.Right - bar.Width / 5))
                return (false, null);

            AddMusicOverlayBounds(bar, occupied);
            var top = bar.Top + (bar.Height - height) / 2;
            var cursor = bar.Left + padding;
            Rectangle? firstSlot = null;
            foreach (var item in occupied.OrderBy(item => item.Left).Append((Left: bar.Right, Right: bar.Right)))
            {
                var right = item.Left - padding;
                var available = right - cursor;
                if (available >= minWidth)
                {
                    if (previousSlot is { } previous && previous.Top == top && previous.Height == height &&
                        previous.Width >= minWidth && previous.Width <= maxWidth &&
                        previous.Left >= cursor && previous.Right <= right)
                        return (true, previous);

                    firstSlot ??= new Rectangle(cursor, top, Math.Min(available, maxWidth), height);
                }

                cursor = Math.Max(cursor, item.Right + padding);
            }
            return (true, firstSlot);
        }
        catch (Exception ex) when (ex is ElementNotAvailableException or COMException or InvalidOperationException or UnauthorizedAccessException)
        {
            // Explorer may restart or rebuild the taskbar while its controls are being read.
        }

        return (false, null);
    }

    // Soda Music draws its taskbar controls in a top-level window outside Explorer's automation tree.
    private static void AddMusicOverlayBounds(Rectangle bar, List<(int Left, int Right)> occupied)
    {
        var players = System.Diagnostics.Process.GetProcessesByName("SodaMusic");
        if (players.Length == 0)
            return;

        var playerIds = new HashSet<uint>();
        foreach (var player in players)
        {
            using (player)
                playerIds.Add((uint)player.Id);
        }

        var windowClass = new System.Text.StringBuilder(64);
        NativeMethods.EnumWindows((window, _) =>
        {
            NativeMethods.GetWindowThreadProcessId(window, out var processId);
            if (!playerIds.Contains(processId) || !IsWindowVisible(window) ||
                !GetWindowRect(window, out var bounds))
                return true;

            var overlay = Rectangle.FromLTRB(bounds.Left, bounds.Top, bounds.Right, bounds.Bottom);
            var overlap = Rectangle.Intersect(bar, overlay);
            if (overlap.Width > 0 && overlap.Height >= overlay.Height / 2 &&
                overlay.Height > 0 && overlay.Height <= bar.Height * 2 &&
                NativeMethods.GetClassName(window, windowClass, windowClass.Capacity) > 0 &&
                windowClass.ToString() == "Chrome_WidgetWin_1")
                occupied.Add((overlap.Left, overlap.Right));
            return true;
        }, IntPtr.Zero);
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hwnd, out AppBarNative.Rect rect);

    public static IntPtr GetHost(Rectangle slot, out System.Drawing.Point clientPosition)
    {
        var host = NativeMethods.FindWindow("Shell_TrayWnd", null);
        clientPosition = slot.Location;
        if (host == IntPtr.Zero || !GetWindowRect(host, out var bounds) ||
            !Rectangle.FromLTRB(bounds.Left, bounds.Top, bounds.Right, bounds.Bottom).Contains(slot) ||
            !ScreenToClient(host, ref clientPosition))
            return IntPtr.Zero;

        return host;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ScreenToClient(IntPtr hwnd, ref System.Drawing.Point point);

    public static bool AttachWindow(IntPtr child, IntPtr parent)
    {
        const int windowStyle = -16;
        const int popup = unchecked((int)0x80000000);
        const int childStyle = 0x40000000;
        var style = NativeMethods.GetWindowLong(child, windowStyle);
        NativeMethods.SetWindowLong(child, windowStyle, (style & ~popup) | childStyle);
        SetParent(child, parent);
        return GetAncestor(child, 1 /* GA_PARENT */) == parent;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr SetParent(IntPtr child, IntPtr parent);

    public static bool IsCoveredByShell(IntPtr panel, Rectangle slot)
    {
        var hit = WindowFromPoint(new System.Drawing.Point(slot.Left + slot.Width / 2, slot.Top + slot.Height / 2));
        var root = GetAncestor(hit, 2 /* GA_ROOT */);
        if (root == IntPtr.Zero || root == panel)
            return false;

        var windowClass = new System.Text.StringBuilder(32);
        NativeMethods.GetClassName(root, windowClass, windowClass.Capacity);
        return windowClass.ToString() is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "Progman" or "WorkerW";
    }

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(System.Drawing.Point point);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
}
