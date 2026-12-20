using System.Windows.Media;
using System.Windows.Threading;
using DesktopBox.Services;

namespace DesktopBox;

public partial class StatsAppBarWindow
{
    private DispatcherTimer? _musicLevelClock;
    private PlayerLevelMonitor? _musicLevelMonitor;
    private string? _musicLevelSource;
    private ScaleTransform[]? _musicBarScales;
    private readonly double[] _musicBarLevels = new double[SpectrumBands.Count];
    private readonly double[] _musicBarTargets = new double[SpectrumBands.Count];
    private long _lastMusicTick;

    private void SetMusicLevelSource(string? source)
    {
        if (string.Equals(_musicLevelSource, source, StringComparison.OrdinalIgnoreCase))
            return;

        StopMusicSampling();
        Array.Clear(_musicBarLevels);
        Array.Clear(_musicBarTargets);
        if (_musicBarScales is not null)
            foreach (var scale in _musicBarScales)
                scale.ScaleY = .16;

        _musicLevelSource = source;
        if (string.IsNullOrWhiteSpace(source))
            return;

        if (_musicLevelClock is null)
        {
            _musicBarScales = new ScaleTransform[SpectrumBands.Count];
            for (var i = 0; i < _musicBarScales.Length; i++)
                MusicLevelBars.Children[i].RenderTransform = _musicBarScales[i] = new ScaleTransform(1, .16);
            _musicLevelClock = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(33) };
            _musicLevelClock.Tick += (_, _) => UpdateMusicBars();
            MusicLevelBars.IsVisibleChanged += (_, _) => SyncMusicSampling();
        }
        SyncMusicSampling();
    }

    private void StopMusicSampling()
    {
        _musicLevelClock?.Stop();
        _musicLevelMonitor?.Stop();
        _musicLevelMonitor = null;
        _lastMusicTick = 0;
    }

    private void SyncMusicSampling()
    {
        if (!MusicLevelBars.IsVisible || string.IsNullOrWhiteSpace(_musicLevelSource))
        {
            StopMusicSampling();
            return;
        }
        _musicLevelMonitor ??= new PlayerLevelMonitor(_musicLevelSource);
        _musicLevelClock!.Start();
    }

    // 与采样共用一个时钟，避免高刷新率显示器上逐帧唤醒 WPF。
    private void UpdateMusicBars()
    {
        if (_musicLevelMonitor == null || !MusicLevelBars.IsVisible) return;
        _musicLevelMonitor.Read(_musicBarTargets);
        var now = Environment.TickCount64;
        var elapsed = _lastMusicTick == 0 ? .033 : (now - _lastMusicTick) / 1000.0;
        _lastMusicTick = now;
        var pixelStep = .5 / (MusicLevelBars.Height * VisualTreeHelper.GetDpi(MusicLevelBars).DpiScaleY);
        var rising = 1 - Math.Exp(-Math.Clamp(elapsed, 0, .1) / .043);
        var falling = 1 - Math.Exp(-Math.Clamp(elapsed, 0, .1) / .135);
        for (var i = 0; i < SpectrumBands.Count; i++)
        {
            var target = _musicBarTargets[i];
            var level = _musicBarLevels[i];
            level += (target - level) * (target > level ? rising : falling);
            var settled = Math.Abs(target - level) * .84 < pixelStep / 2;
            _musicBarLevels[i] = settled ? target : level;
            var height = .16 + .84 * _musicBarLevels[i];
            if (Math.Abs(_musicBarScales![i].ScaleY - height) >= pixelStep)
                _musicBarScales[i].ScaleY = height;
        }
    }
}
