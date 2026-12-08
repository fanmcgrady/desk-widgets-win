using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DesktopBox.Services;

internal static partial class SodaLyrics
{
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(5) };
    private static readonly string QueuePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SodaMusic", "LunaStorage", "QueueCache");

    internal static bool IsSoda(string source) =>
        source == "汽水音乐" || source.Contains("SodaMusic", StringComparison.OrdinalIgnoreCase);

    public static async Task<LyricLine[]> FindAsync(string title, string artist, TimeSpan duration, CancellationToken token)
    {
        string? id = null;
        for (var attempt = 0; attempt < 4 && id is null; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try { id = FindTrack(title, artist, duration); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
            if (id is null && attempt < 3)
                await Task.Delay(550, token).ConfigureAwait(false);
        }
        if (id is null)
            return [];

        using var response = await Client.GetAsync(
            $"https://api.qishui.com/luna/h5/seo_track?track_id={id}", token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            return [];
        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var data = await JsonDocument.ParseAsync(stream, cancellationToken: token).ConfigureAwait(false);
        return data.RootElement.ValueKind == JsonValueKind.Object &&
               data.RootElement.TryGetProperty("lyric", out var lyric) && lyric.ValueKind == JsonValueKind.Object
            ? Parse(ReadText(lyric, "content")) : [];
    }

    private static string? FindTrack(string title, string artist, TimeSpan duration)
    {
        using var file = new FileStream(QueuePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        Span<byte> signature = stackalloc byte[4];
        if (file.ReadAtLeast(signature, 4, throwOnEndOfStream: false) != 4 || !signature.SequenceEqual("LUNA"u8))
            return null;
        using var gzip = new GZipStream(file, CompressionMode.Decompress);
        using var buffer = new MemoryStream();
        var chunk = new byte[16384];
        int count;
        while ((count = gzip.Read(chunk)) > 0)
        {
            if (buffer.Length + count > 16 * 1024 * 1024)
                return null;
            buffer.Write(chunk, 0, count);
        }
        using var data = JsonDocument.Parse(buffer.GetBuffer().AsMemory(0, (int)buffer.Length));
        if (data.RootElement.ValueKind != JsonValueKind.Object)
            return null;

        string? candidate = null;
        foreach (var queue in data.RootElement.EnumerateObject())
        {
            if (queue.Value.ValueKind != JsonValueKind.Object ||
                !queue.Value.TryGetProperty("playables", out var playables) || playables.ValueKind != JsonValueKind.Array)
                continue;
            var lastKey = ReadText(queue.Value, "lastPlayedKey");
            foreach (var entry in playables.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object || !entry.TryGetProperty("track", out var track) ||
                    track.ValueKind != JsonValueKind.Object || !SameTitle(title, ReadText(track, "name")))
                    continue;
                if (duration > TimeSpan.Zero && track.TryGetProperty("duration", out var length) &&
                    length.ValueKind == JsonValueKind.Number && length.TryGetDouble(out var milliseconds) &&
                    Math.Abs(duration.TotalMilliseconds - milliseconds) > 6000)
                    continue;
                if (!string.IsNullOrWhiteSpace(artist) &&
                    (!track.TryGetProperty("artists", out var artists) || artists.ValueKind != JsonValueKind.Array ||
                     !artists.EnumerateArray().Any(item => item.ValueKind == JsonValueKind.Object &&
                         ReadText(item, "name") is { Length: > 0 } name &&
                         artist.Contains(name, StringComparison.OrdinalIgnoreCase))))
                    continue;
                var id = ReadText(track, "id");
                if (id.Length is < 1 or > 20 || !id.All(char.IsAsciiDigit))
                    continue;
                if (lastKey.Length > 0 && lastKey == ReadText(entry, "key"))
                    return id;
                candidate ??= id;
            }
        }
        return candidate;
    }

    private static bool SameTitle(string left, string right) =>
        string.Equals(left.Trim(), right.Trim(), StringComparison.OrdinalIgnoreCase) ||
        string.Equals(NormalizeTitle(left), NormalizeTitle(right), StringComparison.OrdinalIgnoreCase);

    private static string NormalizeTitle(string value) =>
        string.Concat(value.Where(char.IsLetterOrDigit));

    private static string ReadText(JsonElement element, string key) =>
        element.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

    private static LyricLine[] Parse(string content)
    {
        var lines = new List<LyricLine>();
        foreach (var row in content.Split('\n'))
        {
            var timed = KrcLine().Match(row);
            if (timed.Success)
            {
                var text = KrcWord().Replace(row[timed.Length..], "").Trim();
                if (text.Length > 0)
                    lines.Add(new LyricLine(TimeSpan.FromMilliseconds(long.Parse(timed.Groups[1].Value, CultureInfo.InvariantCulture)),
                        TimeSpan.FromMilliseconds(long.Parse(timed.Groups[2].Value, CultureInfo.InvariantCulture)), text));
                continue;
            }
            var tags = LrcTag().Matches(row);
            if (tags.Count == 0)
                continue;
            var last = tags[^1];
            var lyric = row[(last.Index + last.Length)..].Trim();
            if (lyric.Length == 0)
                continue;
            foreach (Match tag in tags)
            {
                var minutes = int.Parse(tag.Groups[1].Value, CultureInfo.InvariantCulture);
                var seconds = double.Parse(tag.Groups[2].Value, CultureInfo.InvariantCulture);
                lines.Add(new LyricLine(TimeSpan.FromSeconds(minutes * 60 + seconds), null, lyric));
            }
        }
        return lines.OrderBy(line => line.Start).ToArray();
    }

    [GeneratedRegex(@"^\s*\[(\d{1,9}),(\d{1,9})\]")]
    private static partial Regex KrcLine();
    [GeneratedRegex(@"<\d{1,9},\d{1,9},-?\d{1,9}>")]
    private static partial Regex KrcWord();
    [GeneratedRegex(@"\[(\d{1,3}):(\d{1,2}(?:\.\d{1,3})?)\]")]
    private static partial Regex LrcTag();
}

internal readonly record struct LyricLine(TimeSpan Start, TimeSpan? Duration, string Text);
