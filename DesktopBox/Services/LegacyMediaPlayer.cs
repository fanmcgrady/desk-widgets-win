using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Automation;

namespace DesktopBox.Services;

/// <summary>Windows Media Player Legacy exposes its playback state in the player window rather than SMTC.</summary>
internal static class LegacyMediaPlayer
{
    private static readonly Condition PauseControl = new AndCondition(
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
        new OrCondition(
            new PropertyCondition(AutomationElement.NameProperty, "暂停"),
            new PropertyCondition(AutomationElement.NameProperty, "Pause", PropertyConditionFlags.IgnoreCase)));

    public static LegacyPlayback? Read()
    {
        foreach (var process in Process.GetProcessesByName("wmplayer"))
        {
            using (process)
            {
                var window = process.MainWindowHandle;
                if (window == IntPtr.Zero)
                    continue;
                try
                {
                    var root = AutomationElement.FromHandle(window);
                    var pause = root.FindFirst(TreeScope.Descendants, PauseControl);
                    if (pause?.Current.IsEnabled != true)
                        continue;

                    var pane = root.FindFirst(TreeScope.Descendants, new OrCondition(
                        new PropertyCondition(AutomationElement.NameProperty, "“状态和命令栏”视图"),
                        new PropertyCondition(AutomationElement.NameProperty, "Status and Command Bar View"),
                        new PropertyCondition(AutomationElement.NameProperty, "\"Status and Command Bar\" View")));
                    var caption = pane?.FindFirst(TreeScope.Descendants,
                        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit))?.Current.Name;
                    return new LegacyPlayback(window, string.IsNullOrWhiteSpace(caption)
                        ? "Windows Media Player · 正在播放" : caption);
                }
                catch (Exception ex) when (IsPlayerWindowError(ex)) { }
            }
        }
        return null;
    }

    public static void Pause(IntPtr window)
    {
        try
        {
            var root = AutomationElement.FromHandle(window);
            var control = root.FindFirst(TreeScope.Descendants, PauseControl);
            if (control is not null && control.Current.IsEnabled &&
                control.TryGetCurrentPattern(InvokePattern.Pattern, out var pattern))
                ((InvokePattern)pattern).Invoke();
        }
        catch (Exception ex) when (IsPlayerWindowError(ex)) { }
    }

    private static bool IsPlayerWindowError(Exception ex) =>
        ex is ElementNotAvailableException or COMException or InvalidOperationException or ArgumentException or UnauthorizedAccessException;
}

internal readonly record struct LegacyPlayback(IntPtr Window, string Caption);
