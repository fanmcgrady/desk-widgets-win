using System.Windows;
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
        else if (leaveCyber && _cyberWeb is not null)
            ScheduleWebRelease(ref _cyberReleaseTimer, TabMode.Cyber, UnloadCyberWeb);

        if (_tab == TabMode.Read)
            ResumeWebView(_wereadReleaseTimer, _wereadWeb);
        else if (leaveWeread && _wereadWeb is not null)
            ScheduleWebRelease(ref _wereadReleaseTimer, TabMode.Read, UnloadWereadWeb);
    }

    private static void ResumeWebView(DispatcherTimer? timer, WebView2? web)
    {
        timer?.Stop();
        try { web?.CoreWebView2?.Resume(); }
        catch (InvalidOperationException) { /* The controller was closed. */ }
        catch (System.Runtime.InteropServices.COMException) { /* The browser process exited. */ }
    }

    private void ScheduleWebRelease(ref DispatcherTimer? timer, TabMode page, Action unload)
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
    }

    private void OnPreviewWebVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is not WebView2 web) return;
        if (web.IsVisible)
            ResumeWebView(null, web);
        else
            _ = SuspendHiddenWebViewAsync(web);
    }

    private async Task SuspendHiddenWebViewAsync(WebView2 web)
    {
        await Dispatcher.Yield(DispatcherPriority.Background);
        if (web.IsVisible || web.CoreWebView2 is not { } core)
            return;

        try
        {
            if (await core.TrySuspendAsync() && web.IsVisible)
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
