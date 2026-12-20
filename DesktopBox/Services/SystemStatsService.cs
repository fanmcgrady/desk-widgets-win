using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace DesktopBox.Services;

/// <summary>采样工具用量、运行状态和开机时长。</summary>
internal sealed class SystemStatsService : IDisposable
{

    private readonly DispatcherTimer _timer;
    private readonly Dispatcher _dispatcher;
    private bool _started;
    private bool _suspended;
    private static readonly TimeSpan BotMuxInterval = TimeSpan.FromMinutes(3);
    private bool _botMuxReading;
    private long _nextBotMuxRead;
    private long _lastBotMuxRead;
    private LocalServiceStatus _botMux = LocalServiceStatus.Unknown;

    public event EventHandler<SystemStatsSample>? Sampled;

    public SystemStatsService()
    {
        _dispatcher = Dispatcher.CurrentDispatcher;
        _timer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = PowerBudget.StatsInterval
        };
        _timer.Tick += (_, _) => Tick();
    }

    public void Start()
    {
        if (_started) return;
        _started = true;
        _suspended = false;
        AlignNextSample();
        CursorUsageService.Updated -= OnCursorUsageUpdated;
        CursorUsageService.Updated += OnCursorUsageUpdated;
        CodexUsageService.Updated -= OnCodexUsageUpdated;
        CodexUsageService.Updated += OnCodexUsageUpdated;
        _ = CursorUsageService.PeekAndRefresh();
        _ = CodexUsageService.PeekAndRefresh();
        _ = RefreshBotMuxAsync();
        _timer.Start();
        PublishSample();
    }

    public void Stop()
    {
        _timer.Stop();
        _started = false;
        _suspended = false;
        CursorUsageService.Updated -= OnCursorUsageUpdated;
        CodexUsageService.Updated -= OnCodexUsageUpdated;
    }

    /// <summary>休眠前暂停采样。</summary>
    public void SuspendForSleep()
    {
        _suspended = true;
        _timer.Stop();
    }

    /// <summary>恢复后重新开始采样。</summary>
    public void ResumeAfterSleep()
    {
        if (!_started)
            return;
        _suspended = false;
        AlignNextSample();
        _timer.Start();
        PublishSample();
        _ = CodexUsageService.PeekAndRefresh();
        _ = RefreshBotMuxAsync();
    }

    public void Dispose()
    {
        Stop();
        Sampled = null;
    }

    private void OnCursorUsageUpdated()
    {
        if (_suspended) return;
        if (_dispatcher.CheckAccess())
            PublishSample();
        else
            _dispatcher.BeginInvoke(PublishSample);
    }

    private void OnCodexUsageUpdated()
    {
        if (_suspended) return;
        if (_dispatcher.CheckAccess())
            PublishSample();
        else
            _dispatcher.BeginInvoke(PublishSample);
    }

    private void AlignNextSample()
    {
        var period = (long)PowerBudget.StatsInterval.TotalMilliseconds;
        _timer.Interval = TimeSpan.FromMilliseconds(period - Environment.TickCount64 % period);
    }

    private void Tick()
    {
        if (_suspended || !_started) return;
        AlignNextSample();
        try
        {
            _ = CursorUsageService.PeekAndRefresh();
            _ = CodexUsageService.PeekAndRefresh();
            _ = RefreshBotMuxAsync();
            PublishSample();
        }
        catch
        {
            // 状态条采样失败不拖垮宿主
        }
    }

    private void PublishSample()
    {
        if (_suspended || !_started) return;
        try
        {
            var usage = CursorUsageService.Cached;
            var codex = CodexUsageService.Cached;
            var uptime = TimeSpan.FromMilliseconds(GetTickCount64());
            Sampled?.Invoke(this, new SystemStatsSample(usage, uptime, codex, _botMux));
        }
        catch
        {
            // ignore
        }
    }

    public void RefreshBotMuxNow()
    {
        if (_suspended || !_started || _botMuxReading)
            return;
        if (Environment.TickCount64 - _lastBotMuxRead < 15_000)
            return;
        _nextBotMuxRead = 0;
        _ = RefreshBotMuxAsync();
    }

    private async Task RefreshBotMuxAsync()
    {
        if (_botMuxReading || Environment.TickCount64 < _nextBotMuxRead)
            return;

        _botMuxReading = true;
        try
        {
            _botMux = await Task.Run(BotMuxStatusService.Probe);
            PublishSample();
        }
        finally
        {
            _botMuxReading = false;
            _lastBotMuxRead = Environment.TickCount64;
            _nextBotMuxRead = _lastBotMuxRead + (long)BotMuxInterval.TotalMilliseconds;
        }
    }

    [DllImport("kernel32.dll")]
    private static extern ulong GetTickCount64();

    public static string FormatUptime(TimeSpan t)
    {
        if (t.TotalDays >= 1)
            return $"{(int)t.TotalDays} 天 {t.Hours} 时";
        if (t.TotalHours >= 1)
            return $"{(int)t.TotalHours} 时 {t.Minutes} 分";
        return $"{(int)t.TotalMinutes} 分";
    }
}

internal readonly record struct SystemStatsSample(
    CursorUsageInfo Cursor,
    TimeSpan Uptime,
    CodexUsageInfo Codex,
    LocalServiceStatus BotMux);
