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

    public void Delete(string noteId)
    {
        try
        {
            var path = PathFor(noteId);
            if (File.Exists(path)) File.Delete(path);
        }
        catch { /* ignore */ }
        try
        {
            var oldTxt = LegacyIdTxtPathFor(noteId);
            if (File.Exists(oldTxt)) File.Delete(oldTxt);
        }
        catch { /* ignore */ }
        try
        {
            var legacy = LegacyMarkdownPathFor(noteId);
            if (File.Exists(legacy)) File.Delete(legacy);
        }
        catch { /* ignore */ }
    }

    public void OpenInNotepad(string noteId, string? seedBody = null)
    {
        if (seedBody != null || Read(noteId) == null)
            Write(noteId, seedBody ?? "");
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

    public static string TitleFromBody(string body)
    {
        foreach (var raw in (body ?? "").Replace("\r\n", "\n").Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            return line.Length > 24 ? line[..24] + "…" : line;
        }
        return "未命名笔记";
    }

    /// <summary>第一行=标题，其余=备注。</summary>
    public static (string Title, string Body) SplitTitleBody(string text)
    {
        var lines = (text ?? "").Replace("\r\n", "\n").Split('\n');
        string? title = null;
        var rest = new List<string>();
        foreach (var line in lines)
        {
            if (title == null)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                title = line.Trim();
            }
            else rest.Add(line);
        }
        while (rest.Count > 0 && string.IsNullOrWhiteSpace(rest[0]))
            rest.RemoveAt(0);
        while (rest.Count > 0 && string.IsNullOrWhiteSpace(rest[^1]))
            rest.RemoveAt(rest.Count - 1);
        return (string.IsNullOrWhiteSpace(title) ? "未命名" : title, string.Join("\n", rest));
    }

    public static string JoinTitleBody(string title, string? body)
    {
        title = (title ?? "").Trim();
        body = body ?? "";
        if (string.IsNullOrWhiteSpace(body)) return title;
        return title + "\n" + body.TrimStart('\r', '\n');
    }
}
