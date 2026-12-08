using System.Net.Http;
using System.Text.Json;
using System.Windows;
using DesktopBox.Services;

namespace DesktopBox;

public partial class StatsAppBarWindow
{
    private CancellationTokenSource? _musicLyricsRequest;
    private LyricLine[] _musicLyrics = [];

    private void SetMusicLyrics(string? source = null, string title = "", string artist = "", TimeSpan duration = default)
    {
        _musicLyricsRequest?.Cancel();
        _musicLyricsRequest = null;
        _musicLyrics = [];
        MusicLyric.Text = "";
        var enabled = source is not null && SodaLyrics.IsSoda(source);
        MusicLyric.Visibility = enabled ? Visibility.Hidden : Visibility.Collapsed;
        if (enabled)
            _ = ReadMusicLyricsAsync(title, artist, duration);
    }

    private async Task ReadMusicLyricsAsync(string title, string artist, TimeSpan duration)
    {
        using var request = new CancellationTokenSource();
        _musicLyricsRequest = request;
        try
        {
            var lyrics = await Task.Run(() => SodaLyrics.FindAsync(title, artist, duration, request.Token), request.Token);
            if (_musicLyricsRequest != request)
                return;
            _musicLyrics = lyrics;
            UpdateMusicTimeline();
            UpdateMusicClock();
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or System.IO.IOException) { }
        finally
        {
            if (_musicLyricsRequest == request)
                _musicLyricsRequest = null;
        }
    }

    private void UpdateMusicLyric(TimeSpan position)
    {
        if (MusicLyric.Visibility == Visibility.Collapsed)
            return;

        string text = "";
        for (var i = _musicLyrics.Length - 1; i >= 0; i--)
        {
            var line = _musicLyrics[i];
            if (line.Start > position)
                continue;
            if (line.Duration is not { } duration || position <= line.Start + duration + TimeSpan.FromSeconds(1))
                text = line.Text;
            break;
        }
        if (MusicLyric.Text != text)
            MusicLyric.Text = text;
        MusicLyric.Visibility = text.Length == 0 ? Visibility.Hidden : Visibility.Visible;
    }
}
