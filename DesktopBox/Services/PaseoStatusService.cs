using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace DesktopBox.Services;

/// <summary>经 WSL 探测 Paseo daemon 是否在跑（health / 进程）。</summary>
internal static class PaseoStatusService
{
    private static readonly object Gate = new();
    private static LocalServiceStatus _cached = LocalServiceStatus.Unknown;
    private static DateTime _nextFetchUtc = DateTime.MinValue;
    private static int _busy;

    public static event Action? Updated;

    public static LocalServiceStatus Cached
    {
        get { lock (Gate) return _cached; }
    }

    /// <summary>节流后台刷新；立刻返回缓存。</summary>
    public static LocalServiceStatus PeekAndRefresh()
    {
        var now = DateTime.UtcNow;
        bool due;
        lock (Gate)
            due = now >= _nextFetchUtc;

        if (due && Interlocked.CompareExchange(ref _busy, 1, 0) == 0)
        {
            _ = Task.Run(() =>
            {
                try
                {
                    var info = ProbeFromWsl();
                    lock (Gate)
                    {
                        _cached = info;
                        _nextFetchUtc = DateTime.UtcNow + NextDelay();
                    }
                }
                catch
                {
                    lock (Gate)
                    {
                        if (_cached.State == LocalServiceRunState.Unknown)
                            _cached = LocalServiceStatus.Stopped;
                        _nextFetchUtc = DateTime.UtcNow + NextDelay();
                    }
                }
                finally
                {
                    Interlocked.Exchange(ref _busy, 0);
                    try { Updated?.Invoke(); } catch { /* ignore */ }
                }
            });
        }

        lock (Gate) return _cached;
    }

    private static TimeSpan NextDelay() => TimeSpan.FromMinutes(3);

    private static LocalServiceStatus ProbeFromWsl()
    {
        // 1) health：最干净
        var health = RunWsl(
            "curl -s -m 2 http://127.0.0.1:6767/api/health 2>/dev/null || curl -s -m 2 http://127.0.0.1:6768/api/health 2>/dev/null",
            TimeSpan.FromSeconds(5));
        if (!string.IsNullOrWhiteSpace(health))
        {
            try
            {
                using var doc = JsonDocument.Parse(health);
                if (doc.RootElement.TryGetProperty("status", out var st)
                    && string.Equals(st.GetString(), "ok", StringComparison.OrdinalIgnoreCase))
                {
                    return new LocalServiceStatus(
                        LocalServiceRunState.Running,
                        "运行",
                        "WSL · http://127.0.0.1:6767/api/health");
                }
            }
            catch
            {
                // 非 JSON 时继续
            }
        }

        // 2) 进程兜底
        var pgrep = RunWsl(
            "pgrep -af '[p]aseo' 2>/dev/null | head -3",
            TimeSpan.FromSeconds(4));
        if (!string.IsNullOrWhiteSpace(pgrep)
            && pgrep.Contains("paseo", StringComparison.OrdinalIgnoreCase))
        {
            return new LocalServiceStatus(
                LocalServiceRunState.Running,
                "运行",
                "WSL · 进程在，health 未响应");
        }

        return new LocalServiceStatus(LocalServiceRunState.Stopped, "未启动", "WSL 内未探测到 Paseo daemon");
    }

    internal static string? RunWsl(string bashLc, TimeSpan timeout, string? distribution = null)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "wsl.exe",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
            };
            if (distribution is not null)
            {
                psi.ArgumentList.Add("-d");
                psi.ArgumentList.Add(distribution);
            }
            psi.ArgumentList.Add("-e");
            psi.ArgumentList.Add("bash");
            psi.ArgumentList.Add("-lc");
            psi.ArgumentList.Add(bashLc);

            using var proc = Process.Start(psi);
            if (proc is null) return null;

            var stdoutTask = proc.StandardOutput.ReadToEndAsync();
            if (!proc.WaitForExit((int)timeout.TotalMilliseconds))
            {
                try { proc.Kill(entireProcessTree: true); } catch { /* ignore */ }
                return null;
            }

            var stdout = stdoutTask.GetAwaiter().GetResult();
            return string.IsNullOrWhiteSpace(stdout) ? null : stdout.Trim();
        }
        catch
        {
            return null;
        }
    }
}

internal enum LocalServiceRunState
{
    Unknown,
    Running,
    Stopped,
}

internal readonly record struct LocalServiceStatus(LocalServiceRunState State, string Label, string? Detail)
{
    public static LocalServiceStatus Unknown => new(LocalServiceRunState.Unknown, "…", null);
    public static LocalServiceStatus Stopped => new(LocalServiceRunState.Stopped, "未启动", null);
}
