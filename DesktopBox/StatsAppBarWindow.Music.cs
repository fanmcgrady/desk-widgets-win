using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using DesktopBox.Services;
using Windows.Media;
using Windows.Media.Control;
using Windows.Storage.Streams;
using MediaManager = Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager;
using MediaSession = Windows.Media.Control.GlobalSystemMediaTransportControlsSession;
using PlaybackStatus = Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus;

namespace DesktopBox;

public partial class StatsAppBarWindow
{
    private readonly DispatcherTimer _musicClock = new(DispatcherPriority.Background)
    {
        Interval = TimeSpan.FromMilliseconds(750)
    };
    private readonly HashSet<MediaSession> _musicSources = [];
    private MediaManager? _musicManager;
    private MediaSession? _playingSession;
    private LegacyPlayback? _legacyPlayback;
    private GlobalSystemMediaTransportControlsSessionPlaybackInfo? _playingInfo;
    private GlobalSystemMediaTransportControlsSessionTimelineProperties? _musicTimes;
    private (MediaSession Session, string Title, string Artist, string Album)? _musicTrack;
    private int _musicCardVersion;
    private bool _musicCardPending;
    private bool _musicActive, _musicReading, _musicRequested, _musicCommand;
    private int _musicGeneration, _musicRevision;
    private DateTimeOffset _retryMusicAt;
    private DateTimeOffset _legacyRefreshAt;

    private void StartMusic()
    {
        if (_musicActive)
            return;
        _musicActive = true;
        _musicGeneration++;
        _retryMusicAt = DateTimeOffset.MinValue;
        _musicClock.Tick += OnMusicClock;
        QueueMusicRead();
    }

    private void StopMusic()
    {
        if (!_musicActive)
            return;
        _musicActive = false;
        _musicGeneration++;
        _musicRevision++;
        _musicClock.Stop();
        _musicClock.Tick -= OnMusicClock;
        if (_musicManager is { } manager)
        {
            manager.SessionsChanged -= OnMusicSessionsChanged;
            manager.CurrentSessionChanged -= OnMusicCurrentChanged;
            _musicManager = null;
        }
        foreach (var session in _musicSources)
            UnsubscribeMusic(session);
        _musicSources.Clear();
        ShowMusic(false);
    }

    private async void QueueMusicRead()
    {
        if (!_musicActive)
            return;
        _musicRevision++;
        _musicRequested = true;
        if (_musicReading)
            return;

        _musicReading = true;
        try
        {
            while (_musicActive && _musicRequested)
            {
                _musicRequested = false;
                var generation = _musicGeneration;
                var revision = _musicRevision;
                try
                {
                    await ReadMusicAsync(generation, revision);
                }
                catch (Exception ex) when (IsMusicError(ex))
                {
                    if (generation == _musicGeneration && revision == _musicRevision)
                        ShowMusic(false);
                }
            }
        }
        finally
        {
            _musicReading = false;
            UpdateMusicClock();
        }
    }

    private async Task ReadMusicAsync(int generation, int revision)
    {
        if (_musicManager is null)
        {
            _retryMusicAt = DateTimeOffset.UtcNow.AddSeconds(15);
            var manager = await MediaManager.RequestAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(4));
            if (generation != _musicGeneration)
                return;

            _musicManager = manager;
            manager.SessionsChanged += OnMusicSessionsChanged;
            manager.CurrentSessionChanged += OnMusicCurrentChanged;
        }

        var current = _musicManager.GetCurrentSession();
        var sessions = _musicManager.GetSessions()
            .OrderByDescending(session => Equals(session, _playingSession))
            .ThenByDescending(session => Equals(session, current))
            .ToArray();
        foreach (var removed in _musicSources.Except(sessions).ToArray())
        {
            UnsubscribeMusic(removed);
            _musicSources.Remove(removed);
        }
        foreach (var session in sessions)
        {
            if (_musicSources.Add(session))
            {
                session.MediaPropertiesChanged += OnMusicMetadataChanged;
                session.PlaybackInfoChanged += OnMusicPlaybackChanged;
                session.TimelinePropertiesChanged += OnMusicTimelineChanged;
            }
        }

        foreach (var session in sessions)
        {
            try
            {
                var info = session.GetPlaybackInfo();
                if (info.PlaybackStatus != PlaybackStatus.Playing || info.PlaybackType == MediaPlaybackType.Video)
                    continue;

                var track = await session.TryGetMediaPropertiesAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
                if (revision != _musicRevision)
                    return;
                info = session.GetPlaybackInfo();
                if (info.PlaybackStatus != PlaybackStatus.Playing || info.PlaybackType == MediaPlaybackType.Video ||
                    string.IsNullOrWhiteSpace(track.Title))
                    continue;

                _playingSession = session;
                _legacyPlayback = null;
                _playingInfo = info;
                _musicTimes = session.GetTimelineProperties();
                var key = (session, track.Title, track.Artist, track.AlbumTitle);
                if (!Equals(_musicTrack, key))
                {
                    _musicTrack = key;
                    _musicCardPending = true;
                    _ = UpdateMusicCardAsync(track.Thumbnail, key, ++_musicCardVersion);
                }
                UpdateMusicButtons();
                OnMusicClock(null, EventArgs.Empty);
                if (!_musicCardPending || MusicContent.Visibility == Visibility.Visible)
                    ShowMusic(true);
                return;
            }
            catch (Exception ex) when (IsMusicError(ex))
            {
                // Another active player may still provide its metadata.
            }
        }

        if (revision != _musicRevision)
            return;

        var legacy = await Task.Run(LegacyMediaPlayer.Read);
        if (generation != _musicGeneration || revision != _musicRevision)
            return;

        // 现代播放器走会话变化事件。这里只补旧版 Media Player，没在播时不必 3 秒扫一次进程。
        _legacyRefreshAt = DateTimeOffset.UtcNow.AddSeconds(15);
        if (legacy is not { } playback)
        {
            ShowMusic(false);
            return;
        }

        _playingSession = null;
        _playingInfo = null;
        _musicTimes = null;
        _musicTrack = null;
        _musicCardPending = false;
        _musicCardVersion++;
        SetMusicLyrics();
        _legacyPlayback = playback;
        MusicTitle.Text = playback.Caption;
        MusicTitle.ToolTip = $"Windows Media Player Legacy · {playback.Caption}";
        MusicArt.Source = null;
        SetMusicCoverGlow(null);
        UpdateMusicButtons();
        UpdateMusicTimeline();
        ShowMusic(true);
    }

    private void ShowMusic(bool show)
    {
        if (show)
            CloseDetail();
        var wasShowing = MusicContent.Visibility == Visibility.Visible;
        if (!show)
        {
            _playingSession = null;
            _legacyPlayback = null;
            _playingInfo = null;
            _musicTimes = null;
            _musicTrack = null;
            _musicCardPending = false;
            _musicCardVersion++;
            SetMusicLyrics();
            MusicArt.Source = null;
            SetMusicCoverGlow(null);
        }
        UpdateCapsuleView();
        if (wasShowing && _musicActive && NoticeBadge.Visibility != Visibility.Visible && _pendingQuotaNotice is { } pending)
        {
            _pendingQuotaNotice = null;
            ShowQuotaNotice(pending);
        }
    }

    private void UpdateCapsuleView()
    {
        var showMusic = (_legacyPlayback is not null || _playingSession is not null &&
            (!_musicCardPending || MusicContent.Visibility == Visibility.Visible)) && !_clipboardPreviewActive;
        MusicContent.Visibility = showMusic ? Visibility.Visible : Visibility.Collapsed;
        QuotaContent.Visibility = showMusic ? Visibility.Collapsed : Visibility.Visible;
        QuotaIndicators.Visibility = _clipboardPreviewActive ? Visibility.Collapsed : Visibility.Visible;
        StatsBorder.Cursor = showMusic || _clipboardPreviewActive ? System.Windows.Input.Cursors.Arrow : System.Windows.Input.Cursors.Hand;
        SetMusicLevelSource(showMusic
            ? _playingSession?.SourceAppUserModelId ?? "wmplayer"
            : null);
        UpdateMusicClock();
    }

    private void OnMusicSessionsChanged(MediaManager sender, SessionsChangedEventArgs e) => Dispatcher.BeginInvoke(QueueMusicRead);
    private void OnMusicCurrentChanged(MediaManager sender, CurrentSessionChangedEventArgs e) => Dispatcher.BeginInvoke(QueueMusicRead);
    private void OnMusicMetadataChanged(MediaSession sender, MediaPropertiesChangedEventArgs e) => Dispatcher.BeginInvoke(QueueMusicRead);
    private void OnMusicPlaybackChanged(MediaSession sender, PlaybackInfoChangedEventArgs e) => Dispatcher.BeginInvoke(QueueMusicRead);

    private void OnMusicTimelineChanged(MediaSession sender, TimelinePropertiesChangedEventArgs e) =>
        Dispatcher.BeginInvoke(() =>
        {
            if (!Equals(_playingSession, sender))
                return;
            try { _musicTimes = sender.GetTimelineProperties(); }
            catch (Exception ex) when (IsMusicError(ex)) { _musicTimes = null; }
            UpdateMusicTimeline();
            UpdateMusicClock();
        });

    private void UnsubscribeMusic(MediaSession session)
    {
        session.MediaPropertiesChanged -= OnMusicMetadataChanged;
        session.PlaybackInfoChanged -= OnMusicPlaybackChanged;
        session.TimelinePropertiesChanged -= OnMusicTimelineChanged;
    }

    private void OnMusicClock(object? sender, EventArgs e)
    {
        if (!_musicActive)
            return;
        if (_musicManager is null && DateTimeOffset.UtcNow >= _retryMusicAt)
        {
            _musicClock.Stop();
            QueueMusicRead();
            return;
        }
        if (_musicManager is not null && _playingSession is null && DateTimeOffset.UtcNow >= _legacyRefreshAt)
        {
            _musicClock.Stop();
            QueueMusicRead();
            return;
        }

        UpdateMusicTimeline();
    }

    private void UpdateMusicClock()
    {
        TimeSpan interval;
        if (_musicActive && _musicManager is null && !_musicReading)
            interval = TimeSpan.FromMilliseconds(Math.Max(100, (_retryMusicAt - DateTimeOffset.UtcNow).TotalMilliseconds));
        else if (_musicActive && _musicManager is not null && _playingSession is null && !_musicReading)
            interval = TimeSpan.FromMilliseconds(Math.Max(100, (_legacyRefreshAt - DateTimeOffset.UtcNow).TotalMilliseconds));
        else if (_musicActive && _playingSession is not null && _musicTimes is { } timeline &&
                 timeline.EndTime > timeline.StartTime && !_clipboardPreviewActive)
            interval = TimeSpan.FromMilliseconds(_musicLyrics.Length > 0 ? 250 : 750);
        else
        {
            _musicClock.Stop();
            return;
        }
        if (_musicClock.Interval != interval)
            _musicClock.Interval = interval;
        _musicClock.Start();
    }

    private void UpdateMusicTimeline()
    {
        if (_musicCardPending)
            return;

        if (_musicTimes is not { } times || times.EndTime <= times.StartTime)
        {
            MusicProgress.Visibility = Visibility.Hidden;
            UpdateMusicLyric(TimeSpan.MinValue);
            return;
        }
        var total = times.EndTime - times.StartTime;
        var position = times.Position - times.StartTime;
        var age = DateTimeOffset.UtcNow - times.LastUpdatedTime;
        if (age > TimeSpan.Zero)
            position += TimeSpan.FromSeconds(age.TotalSeconds * (_playingInfo?.PlaybackRate ?? 1));

        MusicProgress.Maximum = total.TotalSeconds;
        MusicProgress.Value = Math.Clamp(position.TotalSeconds, 0, total.TotalSeconds);
        MusicProgress.Visibility = Visibility.Visible;
        MusicProgress.IsEnabled = _playingInfo?.Controls.IsPlaybackPositionEnabled == true;
        UpdateMusicLyric(position);
    }

    private async Task UpdateMusicCardAsync(IRandomAccessStreamReference? reference,
        (MediaSession Session, string Title, string Artist, string Album) key, int version)
    {
        (BitmapImage? Image, System.Windows.Media.Color? Tint) artwork = default;
        if (reference is not null)
        {
            try
            {
                using var budget = new CancellationTokenSource(TimeSpan.FromMilliseconds(650));
                artwork = await ReadMusicArtworkAsync(reference, budget.Token);
            }
            catch (Exception ex) when (IsMusicError(ex) || ex is IOException or ArgumentException or
                NotSupportedException or OperationCanceledException) { }
        }
        if (version != _musicCardVersion)
            return;

        _musicCardPending = false;
        MusicTitle.Text = string.IsNullOrWhiteSpace(key.Artist) ? key.Title : $"{key.Title} · {key.Artist}";
        MusicTitle.ToolTip = MusicTitle.Text;
        MusicArt.Source = artwork.Image;
        SetMusicCoverGlow(artwork.Tint);
        var duration = _musicTimes is { } timeline ? timeline.EndTime - timeline.StartTime : TimeSpan.Zero;
        SetMusicLyrics(key.Session.SourceAppUserModelId, key.Title, key.Artist, duration);
        UpdateMusicTimeline();
        ShowMusic(true);
    }

    private static async Task<(BitmapImage? Image, System.Windows.Media.Color? Tint)> ReadMusicArtworkAsync(
        IRandomAccessStreamReference reference, CancellationToken token)
    {
        using var stream = await reference.OpenReadAsync().AsTask(token).ConfigureAwait(false);
        if (stream.Size is 0 or > 8_388_608)
            return default;
        using var reader = new DataReader(stream);
        var size = (uint)stream.Size;
        if (await reader.LoadAsync(size).AsTask(token).ConfigureAwait(false) != size)
            return default;
        var bytes = new byte[(int)size];
        reader.ReadBytes(bytes);
        return await Task.Run(() => DecodeMusicCover(bytes), token).WaitAsync(token).ConfigureAwait(false);
    }

    private static (BitmapImage Image, System.Windows.Media.Color? Tint) DecodeMusicCover(byte[] bytes)
    {
        using var input = new MemoryStream(bytes, writable: false);
        var cover = new BitmapImage();
        cover.BeginInit();
        cover.CacheOption = BitmapCacheOption.OnLoad;
        cover.DecodePixelWidth = 64;
        cover.StreamSource = input;
        cover.EndInit();
        cover.Freeze();
        return (cover, SampleMusicCoverTint(cover));
    }

    private static System.Windows.Media.Color? SampleMusicCoverTint(BitmapSource cover)
    {
        var image = new FormatConvertedBitmap(cover, PixelFormats.Bgra32, null, 0);
        var stride = image.PixelWidth * 4;
        var pixels = new byte[stride * image.PixelHeight];
        image.CopyPixels(pixels, stride, 0);

        double red = 0, green = 0, blue = 0, total = 0;
        for (var i = 0; i < pixels.Length; i += 4)
        {
            var b = pixels[i];
            var g = pixels[i + 1];
            var r = pixels[i + 2];
            var max = Math.Max(r, Math.Max(g, b));
            var min = Math.Min(r, Math.Min(g, b));
            var weight = pixels[i + 3] / 255.0 * (max - min);
            red += r * weight;
            green += g * weight;
            blue += b * weight;
            total += weight;
        }
        return total > 0
            ? System.Windows.Media.Color.FromRgb((byte)(red / total), (byte)(green / total), (byte)(blue / total))
            : null;
    }

    private void SetMusicCoverGlow(System.Windows.Media.Color? tint)
    {
        var current = MusicGlowCenter.Color;
        var hue = tint ?? current;
        var center = System.Windows.Media.Color.FromArgb((byte)(tint.HasValue ? 39 : 0), hue.R, hue.G, hue.B);
        var edge = System.Windows.Media.Color.FromArgb(0, hue.R, hue.G, hue.B);
        if (MusicGlowCenter.Color == center && MusicGlowEdge.Color == edge)
            return;

        MusicGlowEdge.Color = edge;
        MusicGlowCenter.BeginAnimation(GradientStop.ColorProperty, null);
        MusicGlowCenter.Color = center;
        if (SystemParameters.ClientAreaAnimation)
        {
            if (current.A == 0)
                current = edge;
            MusicGlowCenter.BeginAnimation(GradientStop.ColorProperty,
                new ColorAnimation(current, center, TimeSpan.FromMilliseconds(240)) { FillBehavior = FillBehavior.Stop });
        }
    }

    private void UpdateMusicButtons()
    {
        var controls = _playingInfo?.Controls;
        MusicPreviousButton.IsEnabled = !_musicCommand && controls?.IsPreviousEnabled == true;
        MusicPauseButton.IsEnabled = !_musicCommand && (_legacyPlayback is not null ||
            controls?.IsPauseEnabled == true || controls?.IsPlayPauseToggleEnabled == true);
        MusicNextButton.IsEnabled = !_musicCommand && controls?.IsNextEnabled == true;
    }

    private async void OnMusicPrevious(object sender, RoutedEventArgs e) =>
        await RunMusicCommandAsync(session => session.TrySkipPreviousAsync().AsTask());

    private async void OnMusicNext(object sender, RoutedEventArgs e) =>
        await RunMusicCommandAsync(session => session.TrySkipNextAsync().AsTask());

    private async void OnMusicPause(object sender, RoutedEventArgs e)
    {
        if (_legacyPlayback is { } legacy && !_musicCommand)
        {
            _musicCommand = true;
            UpdateMusicButtons();
            try { await Task.Run(() => LegacyMediaPlayer.Pause(legacy.Window)); }
            finally
            {
                _musicCommand = false;
                UpdateMusicButtons();
                QueueMusicRead();
            }
            return;
        }
        var directPause = _playingInfo?.Controls.IsPauseEnabled == true;
        await RunMusicCommandAsync(session => directPause ? session.TryPauseAsync().AsTask() : session.TryTogglePlayPauseAsync().AsTask());
    }

    private async void OnMusicSeek(object sender, MouseButtonEventArgs e)
    {
        if (_musicCardPending || _musicTimes is not { } times || times.EndTime <= times.StartTime ||
            MusicProgress.ActualWidth <= 0)
            return;

        e.Handled = true;
        var fraction = Math.Clamp(e.GetPosition(MusicProgress).X / MusicProgress.ActualWidth, 0, 1);
        var target = times.StartTime.Ticks + (long)((times.EndTime - times.StartTime).Ticks * fraction);
        if (times.MaxSeekTime > times.MinSeekTime)
            target = Math.Clamp(target, times.MinSeekTime.Ticks, times.MaxSeekTime.Ticks);
        await RunMusicCommandAsync(session => session.TryChangePlaybackPositionAsync(target).AsTask());
    }

    private async Task RunMusicCommandAsync(Func<MediaSession, Task<bool>> command)
    {
        if (_musicCommand || _playingSession is not { } session)
            return;

        _musicCommand = true;
        UpdateMusicButtons();
        try { await command(session).WaitAsync(TimeSpan.FromSeconds(3)); }
        catch (Exception ex) when (IsMusicError(ex)) { }
        finally
        {
            _musicCommand = false;
            UpdateMusicButtons();
            QueueMusicRead();
        }
    }

    private static bool IsMusicError(Exception ex) =>
        ex is COMException or InvalidOperationException or UnauthorizedAccessException or TimeoutException;
}
