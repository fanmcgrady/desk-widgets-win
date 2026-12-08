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
    private TimeSpan? _lastMusicRender;
    private double _musicBarPixelStep;
    private bool _musicBarsRendering;

    private void SetMusicLevelSource(string? source)
    {
        if (string.Equals(_musicLevelSource, source, StringComparison.OrdinalIgnoreCase))
            return;

        _musicLevelClock?.Stop();
        StopMusicBarRendering();
        _musicLevelMonitor?.Stop();
        _musicLevelMonitor = null;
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
            _musicLevelClock.Tick += (_, _) => ReadMusicBarTargets();
        }
        _musicLevelMonitor = new PlayerLevelMonitor(source);
        _musicLevelClock.Start();
    }

    private void ReadMusicBarTargets()
    {
        _musicLevelMonitor?.Read(_musicBarTargets);
        if (_musicBarsRendering || !MusicLevelBars.IsVisible)
            return;

        _musicBarPixelStep = .5 / (MusicLevelBars.Height * VisualTreeHelper.GetDpi(MusicLevelBars).DpiScaleY);
        for (var i = 0; i < SpectrumBands.Count; i++)
        {
            if (Math.Abs(_musicBarScales![i].ScaleY - (.16 + .84 * _musicBarTargets[i])) < _musicBarPixelStep)
                continue;
            _musicBarsRendering = true;
            CompositionTarget.Rendering += RenderMusicBars;
            break;
        }
    }

    private void RenderMusicBars(object? sender, EventArgs e)
    {
        if (!MusicLevelBars.IsVisible || e is not RenderingEventArgs frame)
        {
            StopMusicBarRendering();
            return;
        }
        if (_lastMusicRender == frame.RenderingTime)
            return;
        var elapsed = _lastMusicRender is { } last ? (frame.RenderingTime - last).TotalSeconds : 1.0 / 60;
        _lastMusicRender = frame.RenderingTime;

        var rising = 1 - Math.Exp(-Math.Clamp(elapsed, 0, .1) / .043);
        var falling = 1 - Math.Exp(-Math.Clamp(elapsed, 0, .1) / .135);
        var moving = false;
        for (var i = 0; i < SpectrumBands.Count; i++)
        {
            var target = _musicBarTargets[i];
            var level = _musicBarLevels[i];
            level += (target - level) * (target > level ? rising : falling);
            var settled = Math.Abs(target - level) * .84 < _musicBarPixelStep / 2;
            _musicBarLevels[i] = settled ? target : level;
            moving |= !settled;
            var height = .16 + .84 * _musicBarLevels[i];
            if (Math.Abs(_musicBarScales![i].ScaleY - height) >= _musicBarPixelStep)
                _musicBarScales[i].ScaleY = height;
        }
        if (!moving)
            StopMusicBarRendering();
    }

    private void StopMusicBarRendering()
    {
        if (!_musicBarsRendering)
            return;
        CompositionTarget.Rendering -= RenderMusicBars;
        _musicBarsRendering = false;
        _lastMusicRender = null;
    }
}
