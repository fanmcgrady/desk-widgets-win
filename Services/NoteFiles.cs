using System.Diagnostics;
using System.IO;
using System.Text;

namespace DeskWidgets.Services;

/// <summary>主题笔记本地纯文本（.txt），可用记事本打开并回写。</summary>
public sealed class NoteFiles
{
    private readonly string _dir;

    public NoteFiles()
    {
        _dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "DeskWidgets",
            "notes");
        Directory.CreateDirectory(_dir);
    }

    /// <summary>单文档主笔记用「笔记.txt」，记事本标题即为该名。</summary>
    public string PathFor(string noteId)
    {
        var name = string.Equals(noteId, "main", StringComparison.Ordinal)
            ? "笔记.txt"
            : noteId + ".txt";
        return Path.Combine(_dir, name);
    }

    private string LegacyMarkdownPathFor(string noteId) => Path.Combine(_dir, noteId + ".md");

    private string LegacyIdTxtPathFor(string noteId) => Path.Combine(_dir, noteId + ".txt");

    // null 表示文件不存在，空字符串表示用户保存了空文件。其余读取错误交给调用方。
    public string? Read(string noteId)
    {
        var path = PathFor(noteId);
        var body = ReadIfPresent(path);
        if (body != null)
            return body;

        var legacy = string.Equals(noteId, "main", StringComparison.Ordinal) ? LegacyIdTxtPathFor(noteId) : null;
        if (legacy != null)
            body = ReadIfPresent(legacy);
        if (body == null)
        {
            legacy = LegacyMarkdownPathFor(noteId);
            body = ReadIfPresent(legacy);
        }

        if (body == null)
            return null;

        try { WriteAtomically(path, body, overwrite: false); }
        catch (IOException) when (File.Exists(path)) { return ReadIfPresent(path); }

        try { File.Delete(legacy!); }
        catch (IOException) { /* The migrated copy is already saved. */ }
        catch (UnauthorizedAccessException) { /* The migrated copy is already saved. */ }
        return body;
    }

    private static string? ReadIfPresent(string path)
    {
        try { return File.ReadAllText(path, Encoding.UTF8); }
        catch (FileNotFoundException) { return null; }
    }

    public void Write(string noteId, string body)
    {
        WriteAtomically(PathFor(noteId), body ?? "", overwrite: true);
        try
        {
            var legacy = LegacyMarkdownPathFor(noteId);
            if (File.Exists(legacy))
                File.Delete(legacy);
        }
        catch { /* ignore */ }
        // 主笔记已迁到 笔记.txt 后清掉残留 main.txt
        if (string.Equals(noteId, "main", StringComparison.Ordinal))
        {
            try
            {
                var oldTxt = LegacyIdTxtPathFor(noteId);
                if (File.Exists(oldTxt) && !string.Equals(oldTxt, PathFor(noteId), StringComparison.OrdinalIgnoreCase))
                    File.Delete(oldTxt);
            }
            catch { /* ignore */ }
        }
    }

    private static void WriteAtomically(string path, string body, bool overwrite)
    {
        var tempPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                using (var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true))
                    writer.Write(body);
                stream.Flush(flushToDisk: true);
            }
            File.Move(tempPath, path, overwrite);
        }
        finally
        {
            try { File.Delete(tempPath); }
            catch (IOException) { /* Preserve the original save error. */ }
            catch (UnauthorizedAccessException) { /* Preserve the original save error. */ }
        }
    }

    public void OpenInNotepad(string noteId)
    {
        Process.Start(new ProcessStartInfo
        {
            FileName = "notepad.exe",
            Arguments = "\"" + PathFor(noteId) + "\"",
            UseShellExecute = true,
        });
    }

    public FileSystemWatcher Watch(string noteId, Action onChanged)
    {
        var watcher = new FileSystemWatcher(_dir)
        {
            Filter = Path.GetFileName(PathFor(noteId)),
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName,
        };
        void Handler(object _, FileSystemEventArgs __)
        {
            try { onChanged(); } catch { /* ignore */ }
        }
        watcher.Changed += Handler;
        watcher.Created += Handler;
        watcher.Renamed += Handler;
        watcher.EnableRaisingEvents = true;
        return watcher;
    }

    // 只读到第一行非空文字。保存长笔记时无需拆分全文。
    private static ReadOnlySpan<char> FirstTitle(string text, out int rest)
    {
        rest = 0;
        while (rest < text.Length)
        {
            var start = rest;
            var end = text.IndexOf('\n', start);
            rest = end < 0 ? text.Length : end + 1;
            var line = text.AsSpan(start, (end < 0 ? text.Length : end) - start).Trim();
            if (!line.IsEmpty) return line;
        }
        return default;
    }

    public static string TitleFromBody(string body)
    {
        var title = FirstTitle(body, out _);
        if (title.IsEmpty) return "未命名笔记";
        return title.Length > 24 ? string.Concat(title[..24], "…") : title.ToString();
    }

    /// <summary>仅去掉备注前后的空白行，保留正文缩进和行尾空格。</summary>
    public static (string Title, string Body) SplitTitleBody(string text)
    {
        var title = FirstTitle(text, out var start);
        if (title.IsEmpty) return ("未命名", "");
        var rest = text.AsSpan(start);
        var trimmed = rest.Trim();
        if (trimmed.IsEmpty) return (title.ToString(), "");
        var first = rest[..(rest.Length - rest.TrimStart().Length)].LastIndexOf('\n') + 1;
        var last = rest.TrimEnd().Length;
        var end = rest[last..].IndexOf('\n');
        if (end < 0) last = rest.Length;
        else
        {
            last += end;
            if (rest[last - 1] == '\r') last--;
        }
        return (title.ToString(), rest[first..last].ToString().Replace("\r\n", "\n"));
    }

    public static string JoinTitleBody(string title, string? body)
    {
        title = (title ?? "").Trim();
        body = body ?? "";
        if (string.IsNullOrWhiteSpace(body)) return title;
        return title + "\n" + body.TrimStart('\r', '\n');
    }
}
