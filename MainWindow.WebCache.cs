using System.Windows.Threading;
using Microsoft.Web.WebView2.Wpf;

namespace DeskWidgets;

public partial class MainWindow
{
    private static readonly TimeSpan WebViewKeepAlive = TimeSpan.FromSeconds(90);
    private DispatcherTimer? _cyberReleaseTimer;
    private DispatcherTimer? _wereadReleaseTimer;

    private void ScheduleInactiveWebViews(bool leaveCyber, bool leaveWeread)
    {
        if (_tab == TabMode.Cyber)
            ResumeWebView(_cyberReleaseTimer, _cyberWeb);
        else if (leaveCyber && _cyberWeb is { } cyber)
            ScheduleWebRelease(ref _cyberReleaseTimer, TabMode.Cyber, cyber, UnloadCyberWeb);

        if (_tab == TabMode.Read)
            ResumeWebView(_wereadReleaseTimer, _wereadWeb);
        else if (leaveWeread && _wereadWeb is { } weread)
            ScheduleWebRelease(ref _wereadReleaseTimer, TabMode.Read, weread, UnloadWereadWeb);
    }

    private static void ResumeWebView(DispatcherTimer? timer, WebView2? web)
    {
        timer?.Stop();
        try { web?.CoreWebView2?.Resume(); }
        catch (InvalidOperationException) { /* The controller was closed. */ }
        catch (System.Runtime.InteropServices.COMException) { /* The browser process exited. */ }
    }

    private void ScheduleWebRelease(ref DispatcherTimer? timer, TabMode page, WebView2 web, Action unload)
    {
        if (timer is null)
        {
            var release = new DispatcherTimer(DispatcherPriority.ApplicationIdle) { Interval = WebViewKeepAlive };
            release.Tick += (_, _) =>
            {
                release.Stop();
                if (_tab != page)
                    unload();
            };
            timer = release;
        }
        timer.Stop();
        timer.Start();
        _ = SuspendInactiveWebViewAsync(web, page);
    }

    private async Task SuspendInactiveWebViewAsync(WebView2 web, TabMode page)
    {
        await Dispatcher.Yield(DispatcherPriority.Background);
        if (_tab == page || web.IsVisible || web.CoreWebView2 is not { } core)
            return;

        try
        {
            if (await core.TrySuspendAsync() && _tab == page)
                ResumeWebView(null, web);
        }
        catch (InvalidOperationException) { /* Hidden state may change during the request. */ }
        catch (System.Runtime.InteropServices.COMException) { /* The browser process exited. */ }
    }

    private void StopWebCacheTimers()
    {
        CancelCyberNavigation();
        _cyberReleaseTimer?.Stop();
        _wereadReleaseTimer?.Stop();
    }
}
