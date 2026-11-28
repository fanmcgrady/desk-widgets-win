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

    private void MigrateLegacyPaths(string noteId)
    {
        var path = PathFor(noteId);
        if (File.Exists(path)) return;

        // main.txt → 笔记.txt
        if (string.Equals(noteId, "main", StringComparison.Ordinal))
        {
            var oldTxt = LegacyIdTxtPathFor(noteId);
            if (File.Exists(oldTxt))
            {
                try { File.Move(oldTxt, path); return; }
                catch { /* fall through */ }
            }
        }

        var legacyMd = LegacyMarkdownPathFor(noteId);
        if (!File.Exists(legacyMd)) return;
        try
        {
            var text = File.ReadAllText(legacyMd, Encoding.UTF8);
            File.WriteAllText(path, text, new UTF8Encoding(false));
            File.Delete(legacyMd);
        }
        catch { /* ignore */ }
    }

    public string Read(string noteId)
    {
        MigrateLegacyPaths(noteId);
        var path = PathFor(noteId);
        if (!File.Exists(path)) return "";
        try { return File.ReadAllText(path, Encoding.UTF8); }
        catch { return ""; }
    }

    public void Write(string noteId, string body)
    {
        MigrateLegacyPaths(noteId);
        File.WriteAllText(PathFor(noteId), body ?? "", new UTF8Encoding(false));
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
        if (seedBody != null || !File.Exists(PathFor(noteId)))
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
            EnableRaisingEvents = true,
        };
        void Handler(object _, FileSystemEventArgs __)
        {
            try { onChanged(); } catch { /* ignore */ }
        }
        watcher.Changed += Handler;
        watcher.Created += Handler;
        watcher.Renamed += (_, __) => Handler(_, null!);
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
