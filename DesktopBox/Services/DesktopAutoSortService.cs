using System.IO;

namespace DesktopBox.Services;

/// <summary>
/// 按需监视用户桌面：开启后新文件/文件夹防抖移动到内存区（X:\）。
/// 关闭时不挂 FileSystemWatcher。
/// </summary>
internal sealed class DesktopAutoSortService : IDisposable
{
    private readonly AppConfig _config;
    private readonly string _desktop;
    private readonly string _fenceRoot;
    private readonly object _gate = new();
    private readonly HashSet<string> _pending = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _watchSession;
    private long _flushAfter;
    private bool _processing;
    private FileSystemWatcher? _watcher;
    private System.Threading.Timer? _debounceTimer;
    private bool _disposed;

    public DesktopAutoSortService(AppConfig config)
    {
        _config = config;
        _desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        _fenceRoot = Path.GetFullPath(AppConfig.DefaultRoot);
    }

    public bool IsEnabled
    {
        get
        {
            lock (_gate)
                return _watcher != null;
        }
    }

    public void Start()
    {
        lock (_gate)
        {
            if (_disposed || _watcher != null || _config.AutoSort?.Enabled != true)
                return;

            Directory.CreateDirectory(_desktop);
            var watcher = new FileSystemWatcher(_desktop)
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName,
                IncludeSubdirectories = false,
            };
            watcher.Created += OnCreated;
            watcher.Renamed += OnRenamed;
            _debounceTimer ??= new System.Threading.Timer(_ => FlushPending());
            _watchSession = new CancellationTokenSource();
            _watcher = watcher;
            try { watcher.EnableRaisingEvents = true; }
            catch
            {
                StopWatcher();
                throw;
            }
        }

        Log("auto-sort started");
    }

    public void SetRuntimeEnabled(bool enabled)
    {
        lock (_gate)
        {
            if (_disposed)
                return;

            _config.AutoSort ??= new AutoSortConfig();
            var previouslyEnabled = _config.AutoSort.Enabled;
            _config.AutoSort.Enabled = enabled;
            try { _config.Save(); }
            catch
            {
                _config.AutoSort.Enabled = previouslyEnabled;
                throw;
            }

            if (enabled)
                Start();
            else
                StopWatcher();
        }
    }

    // 调用方持有 _gate。旧监视器的回调不能进入新会话。
    private void StopWatcher()
    {
        _pending.Clear();
        _debounceTimer?.Change(Timeout.Infinite, Timeout.Infinite);
        _watchSession?.Cancel();
        _watchSession?.Dispose();
        _watchSession = null;

        var watcher = _watcher;
        _watcher = null;
        if (watcher != null)
        {
            watcher.Created -= OnCreated;
            watcher.Renamed -= OnRenamed;
            watcher.Dispose();
        }
    }

    private void OnCreated(object sender, FileSystemEventArgs e) => Queue(sender, e.FullPath);

    private void OnRenamed(object sender, RenamedEventArgs e) => Queue(sender, e.FullPath);

    private void Queue(object sender, string path)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(sender, _watcher)) return;

            _pending.Add(path);
            _flushAfter = Environment.TickCount64 + 500;
            if (!_processing)
                ScheduleFlush();
        }
    }

    private void ScheduleFlush()
    {
        if (_pending.Count > 0)
            _debounceTimer?.Change((int)Math.Max(0, _flushAfter - Environment.TickCount64), Timeout.Infinite);
    }

    private void FlushPending()
    {
        string[] paths;
        CancellationToken token;
        lock (_gate)
        {
            if (_processing || _watchSession == null || _pending.Count == 0)
                return;

            if (Environment.TickCount64 < _flushAfter)
            {
                ScheduleFlush();
                return;
            }

            _processing = true;
            token = _watchSession.Token;
            paths = _pending.ToArray();
            _pending.Clear();
        }

        _ = ProcessPendingAsync(paths, token);
    }

    private async Task ProcessPendingAsync(string[] paths, CancellationToken token)
    {
        try
        {
            for (var attempt = 0; attempt < 8 && paths.Length > 0; attempt++)
            {
                var retry = new List<string>();
                foreach (var path in paths)
                {
                    token.ThrowIfCancellationRequested();
                    if (!TryMoveOnce(path, token))
                        retry.Add(path);
                }

                paths = retry.ToArray();
                if (paths.Length > 0 && attempt < 7)
                    await Task.Delay(400 + attempt * 200, token).ConfigureAwait(false);
            }

            foreach (var path in paths)
                Log($"give up (locked?): {path}");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        finally
        {
            lock (_gate)
            {
                _processing = false;
                ScheduleFlush();
            }
        }
    }

    private bool TryMoveOnce(string path, CancellationToken token)
    {
        try
        {
            return MoveIfReady(path, token);
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log($"move fail {path}: {ex.Message}");
            return true;
        }
    }

    private bool MoveIfReady(string path, CancellationToken token)
    {
        if (!File.Exists(path) && !Directory.Exists(path))
            return true; // 已消失

        var full = Path.GetFullPath(path);
        if (ShouldSkip(full))
            return true;

        if (File.Exists(full) && !IsFileReady(full))
            return false;

        var targetRoot = ResolveTargetFolder();
        token.ThrowIfCancellationRequested();
        Directory.CreateDirectory(targetRoot);

        var name = Path.GetFileName(full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrEmpty(name))
            return true;

        var dest = UniquePath(Path.Combine(targetRoot, name));
        token.ThrowIfCancellationRequested();
        if (Directory.Exists(full))
            Directory.Move(full, dest);
        else
            File.Move(full, dest);

        Log($"moved -> {dest}");
        return true;
    }

    private string ResolveTargetFolder()
    {
        var id = _config.AutoSort?.TargetZoneId ?? "todo";
        var zone = _config.FindZone(id) ?? _config.FindZone("todo");
        var folder = zone?.Folder;
        if (string.IsNullOrWhiteSpace(folder))
            folder = AppConfig.DefaultMemoryRoot;
        return Path.GetFullPath(folder);
    }

    private bool ShouldSkip(string full)
    {
        var name = Path.GetFileName(full);
        if (string.IsNullOrEmpty(name))
            return true;

        if (name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("Thumbs.db", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("$RECYCLE.BIN", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("~$", StringComparison.Ordinal))
            return true;

        // 围栏根及其子项
        if (PathsEqual(full, _fenceRoot) || IsUnder(full, _fenceRoot))
            return true;

        // 内存区（X:）及其子项
        var memoryRoot = Path.GetFullPath(AppConfig.DefaultMemoryRoot);
        if (PathsEqual(full, memoryRoot) || IsUnder(full, memoryRoot))
            return true;

        var target = ResolveTargetFolder();
        if (PathsEqual(full, target) || IsUnder(full, target))
            return true;

        // 只处理桌面根下的直接子项
        var parent = Path.GetDirectoryName(full);
        if (parent is null || !PathsEqual(parent, _desktop))
            return true;

        return false;
    }

    private static bool IsFileReady(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string UniquePath(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path))
            return path;

        var dir = Path.GetDirectoryName(path) ?? "";
        var fileName = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path);
        for (var i = 1; i < 1000; i++)
        {
            var candidate = Path.Combine(dir, $"{fileName} ({i}){ext}");
            if (!File.Exists(candidate) && !Directory.Exists(candidate))
                return candidate;
        }

        return Path.Combine(dir, $"{fileName}-{Guid.NewGuid():N}{ext}");
    }

    private static bool PathsEqual(string a, string b) =>
        string.Equals(
            Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            StringComparison.OrdinalIgnoreCase);

    private static bool IsUnder(string path, string root)
    {
        var p = Path.GetFullPath(path)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var r = Path.GetFullPath(root)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return p.StartsWith(r, StringComparison.OrdinalIgnoreCase);
    }

    private static void Log(string message) =>
        DiagLog.Append(AppConfig.ConfigDirectory, "debug.log", $"{DateTime.Now:HH:mm:ss.fff} {message}\n");

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;

            _disposed = true;
            StopWatcher();
            _debounceTimer?.Dispose();
            _debounceTimer = null;
        }
    }
}
