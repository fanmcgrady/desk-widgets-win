using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;

namespace DesktopBox.Services;

/// <summary>
/// 只读 WSL Ubuntu-20.04 里的 Codex（~/.codex），不读 Windows 桌面版。
/// 登录态留在内存里，磁盘缓存只存额度数字。
/// </summary>
internal static class CodexUsageService
{
    private const string ProbeName = "deskwidgets-codex-usage.py";

    private static readonly object Gate = new();
    private static CodexUsageInfo _cached = LoadDiskCache();
    private static DateTime _nextFetchUtc = DateTime.MinValue;
    private static int _busy;
    private static bool _liveReading;

    public static (bool Refreshing, bool Live) RefreshState
    {
        get { lock (Gate) return (Volatile.Read(ref _busy) != 0, _liveReading); }
    }

    private static readonly TimeSpan RefreshIntervalOk = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan RefreshIntervalFail = TimeSpan.FromMinutes(5);

    private static string CachePath =>
        Path.Combine(AppConfig.ConfigDirectory, "codex-usage.json");

    public static event Action? Updated;

    public static CodexUsageInfo Cached
    {
        get { lock (Gate) return _cached; }
    }

    public static CodexUsageInfo PeekAndRefresh()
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
                    var info = Fetch();
                    lock (Gate)
                    {
                        _liveReading = info.State == CodexUsageState.Ok;
                        if (_liveReading)
                            info = info with { UpdatedAt = DateTimeOffset.UtcNow };
                        if (info.State == CodexUsageState.Ok
                            || _cached.State != CodexUsageState.Ok)
                            _cached = info;
                        if (info.State == CodexUsageState.Ok)
                            SaveDiskCache(info);
                        _nextFetchUtc = DateTime.UtcNow + (
                            info.State == CodexUsageState.Ok
                                ? RefreshIntervalOk
                                : RefreshIntervalFail);
                    }
                }
                catch
                {
                    lock (Gate)
                    {
                        _liveReading = false;
                        if (_cached.State == CodexUsageState.Unknown)
                            _cached = CodexUsageInfo.Failed("失败", "用量接口没有返回");
                        _nextFetchUtc = DateTime.UtcNow + RefreshIntervalFail;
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

    private static CodexUsageInfo Fetch()
    {
        var summary = RunUsageProbe();
        if (string.IsNullOrWhiteSpace(summary))
            return CodexUsageInfo.Failed("失败", "官方用量接口没有返回");

        using var doc = JsonDocument.Parse(summary);
        var root = doc.RootElement;
        if (!root.TryGetProperty("ok", out var ok) || ok.ValueKind != JsonValueKind.True)
        {
            var reason = ReadString(root, "reason");
            if (reason is "nologin")
                return CodexUsageInfo.Failed("未登录", "WSL 里的 Codex 还没登录 ChatGPT");
            if (reason is "expired")
                return CodexUsageInfo.Failed("未登录", "WSL 里的 Codex 登录已失效");
            return CodexUsageInfo.Failed("失败", "官方用量接口没有返回");
        }

        var primary = ReadWindow(root, "primary_window");
        var weekly = ReadWindow(root, "secondary_window");
        if (primary is null && weekly is null)
            return CodexUsageInfo.Failed("失败", "用量接口没有返回额度窗口");

        var chip = primary ?? weekly!.Value;
        var models = ReadStringList(root, "models");
        if (string.IsNullOrWhiteSpace(models))
            models = ReadString(root, "model");

        return new CodexUsageInfo(
            CodexUsageState.Ok,
            primary?.Used ?? -1,
            weekly?.Used ?? -1,
            FormatPercent(chip.Used),
            WindowLabel(chip.Seconds, primary is not null),
            FormatPlan(ReadString(root, "plan_type")),
            primary?.Reset ?? "",
            weekly?.Reset ?? "",
            "",
            models);
    }

    private static string? RunUsageProbe()
    {
        var script = Path.Combine(Path.GetTempPath(), ProbeName);
        File.WriteAllText(script, ProbePy, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return RunWsl(ToWslPath(script), 20000);
    }

    private static string ToWslPath(string windowsPath)
    {
        var full = Path.GetFullPath(windowsPath);
        var drive = char.ToLowerInvariant(full[0]);
        return "/mnt/" + drive + full[2..].Replace('\\', '/');
    }

    private const string ProbePy = """
        import json
        from pathlib import Path
        from urllib.request import Request, urlopen
        from urllib.error import HTTPError

        def main():
            auth_path = Path.home() / ".codex" / "auth.json"
            config_path = Path.home() / ".codex" / "config.toml"
            if not auth_path.exists():
                print(json.dumps({"ok": False, "reason": "nologin"}))
                return
            try:
                auth = json.loads(auth_path.read_text(encoding="utf-8"))
            except Exception:
                print(json.dumps({"ok": False, "reason": "nologin"}))
                return
            tokens = auth.get("tokens") or {}
            token = tokens.get("access_token") or ""
            account = tokens.get("account_id") or ""
            if not isinstance(token, str) or not token:
                print(json.dumps({"ok": False, "reason": "nologin"}))
                return
            model = ""
            if config_path.exists():
                for raw in config_path.read_text(encoding="utf-8").splitlines():
                    line = raw.strip()
                    if not line or line.startswith("#"):
                        continue
                    if line.startswith("["):
                        break
                    if "=" not in line:
                        continue
                    name, value = line.split("=", 1)
                    if name.strip() == "model":
                        model = value.strip().strip('"')
                        break
            req = Request("https://chatgpt.com/backend-api/wham/usage")
            req.add_header("Authorization", "Bearer " + token)
            req.add_header("Accept", "application/json")
            if isinstance(account, str) and account:
                req.add_header("ChatGPT-Account-Id", account)
            try:
                with urlopen(req, timeout=15) as resp:
                    body = json.loads(resp.read().decode("utf-8"))
            except HTTPError as ex:
                reason = "expired" if ex.code in (401, 403) else "http"
                print(json.dumps({"ok": False, "reason": reason}))
                return
            except Exception:
                print(json.dumps({"ok": False, "reason": "http"}))
                return

            def window(name):
                rate = body.get("rate_limit") or {}
                item = rate.get(name) if isinstance(rate, dict) else None
                if not isinstance(item, dict) or "used_percent" not in item:
                    return None
                return {
                    "used_percent": item.get("used_percent"),
                    "limit_window_seconds": item.get("limit_window_seconds") or 0,
                    "reset_after_seconds": item.get("reset_after_seconds"),
                    "reset_at": item.get("reset_at"),
                }

            models = []
            usage = body.get("model_usage") or {}
            if isinstance(usage, dict):
                for name, info in usage.items():
                    if isinstance(info, dict) and info.get("available") is False:
                        continue
                    models.append(name)
            print(json.dumps({
                "ok": True,
                "plan_type": body.get("plan_type") or "",
                "primary_window": window("primary_window"),
                "secondary_window": window("secondary_window"),
                "models": models,
                "model": model,
            }, ensure_ascii=False))

        main()
        """;

    private readonly record struct UsageWindow(double Used, string Reset, int Seconds);

    private static UsageWindow? ReadWindow(JsonElement limits, string name)
    {
        if (limits.ValueKind != JsonValueKind.Object
            || !limits.TryGetProperty(name, out var window)
            || window.ValueKind != JsonValueKind.Object
            || !TryReadDouble(window, "used_percent", out var used))
            return null;

        var seconds = (int)ReadDouble(window, "limit_window_seconds");
        return new UsageWindow(used, FormatReset(window), seconds);
    }

    private static string WindowLabel(int seconds, bool primary)
    {
        var minutes = seconds / 60;
        if (minutes == 300)
            return "5小时";
        if (minutes == 10080)
            return "每周";
        if (minutes >= 60 && minutes % 60 == 0)
            return (minutes / 60) + "小时";
        return primary ? "5小时" : "每周";
    }

    private static string ReadStringList(JsonElement obj, string name)
    {
        if (obj.ValueKind != JsonValueKind.Object
            || !obj.TryGetProperty(name, out var list)
            || list.ValueKind != JsonValueKind.Array)
            return "";
        var names = new List<string>();
        foreach (var item in list.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } text)
                names.Add(text);
        }

        return string.Join("、", names);
    }

    private static string FormatPlan(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "";
        return raw.ToLowerInvariant() switch
        {
            "plus" => "Plus",
            "pro" => "Pro",
            "team" => "Team",
            "free" => "Free",
            "business" => "Business",
            _ => raw,
        };
    }

    internal static string FormatPercent(double value)
    {
        var clamped = Math.Clamp(value, 0, 100);
        return Math.Abs(clamped - Math.Round(clamped)) < 0.05
            ? clamped.ToString("0", CultureInfo.InvariantCulture) + "%"
            : clamped.ToString("0.0", CultureInfo.InvariantCulture) + "%";
    }

    private static string FormatReset(JsonElement window)
    {
        var at = ReadDouble(window, "reset_at");
        DateTimeOffset? stamp = null;
        if (at > 1_000_000_000_000)
            stamp = DateTimeOffset.FromUnixTimeMilliseconds((long)at);
        else if (at > 1_000_000_000)
            stamp = DateTimeOffset.FromUnixTimeSeconds((long)at);
        else
        {
            var after = ReadDouble(window, "reset_after_seconds");
            if (after > 0 && after < 31_536_000)
                stamp = DateTimeOffset.UtcNow.AddSeconds(after);
        }

        return stamp is null
            ? ""
            : stamp.Value.ToLocalTime().ToString("MM-dd HH:mm", CultureInfo.InvariantCulture);
    }

    private static string ReadString(JsonElement obj, string name)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out var el))
            return "";
        return el.ValueKind == JsonValueKind.String ? el.GetString() ?? "" : "";
    }

    private static double ReadDouble(JsonElement obj, string name)
    {
        return TryReadDouble(obj, name, out var n) ? n : 0;
    }

    private static bool TryReadDouble(JsonElement obj, string name, out double value)
    {
        value = 0;
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out var el))
            return false;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out value))
            return true;
        return el.ValueKind == JsonValueKind.String
            && double.TryParse(el.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }

    private static CodexUsageInfo LoadDiskCache()
    {
        try
        {
            if (!File.Exists(CachePath))
                return CodexUsageInfo.Unknown;
            using var doc = JsonDocument.Parse(File.ReadAllText(CachePath));
            var root = doc.RootElement;
            if (!string.Equals(ReadString(root, "kind"), "official", StringComparison.Ordinal))
                return CodexUsageInfo.Unknown;
            var primary = root.TryGetProperty("percentUsed", out var p) && p.TryGetDouble(out var n) ? n : -1;
            var week = root.TryGetProperty("weekPercent", out var w) && w.TryGetDouble(out var wn) ? wn : -1;
            if (primary < 0 && week < 0)
                return CodexUsageInfo.Unknown;
            return new CodexUsageInfo(
                CodexUsageState.Ok,
                primary,
                week,
                ReadString(root, "valueText"),
                ReadString(root, "hint"),
                ReadString(root, "planName"),
                ReadString(root, "primaryReset"),
                ReadString(root, "weekResetText"),
                "",
                ReadString(root, "model"),
                root.TryGetProperty("savedAt", out var saved) && saved.ValueKind == JsonValueKind.String && saved.TryGetDateTimeOffset(out var stamp) ? stamp : null);
        }
        catch
        {
            return CodexUsageInfo.Unknown;
        }
    }

    private static void SaveDiskCache(CodexUsageInfo info)
    {
        try
        {
            Directory.CreateDirectory(AppConfig.ConfigDirectory);
            var json = JsonSerializer.Serialize(new
            {
                kind = "official",
                percentUsed = info.PercentUsed,
                weekPercent = info.WeekPercent,
                valueText = info.ValueText,
                hint = info.Hint,
                planName = info.PlanName,
                primaryReset = info.PrimaryReset,
                weekResetText = info.WeekResetText,
                model = info.Model,
                savedAt = info.UpdatedAt,
            });
            File.WriteAllText(CachePath, json);
        }
        catch
        {
            // ignore
        }
    }

    private static string? RunWsl(string scriptPath, int timeoutMs)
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
            psi.ArgumentList.Add("-d");
            psi.ArgumentList.Add("Ubuntu-20.04");
            psi.ArgumentList.Add("-e");
            psi.ArgumentList.Add("python3");
            psi.ArgumentList.Add(scriptPath);

            using var proc = Process.Start(psi);
            if (proc is null)
                return null;
            var stdoutTask = proc.StandardOutput.ReadToEndAsync();
            if (!proc.WaitForExit(timeoutMs))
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

internal enum CodexUsageState
{
    Unknown,
    Unavailable,
    Ok,
}

internal readonly record struct CodexUsageInfo(
    CodexUsageState State,
    double PercentUsed,
    double WeekPercent,
    string ValueText,
    string Hint,
    string PlanName,
    string PrimaryReset,
    string WeekResetText,
    string Message,
    string Model = "",
    DateTimeOffset? UpdatedAt = null)
{
    public static CodexUsageInfo Unknown => new(
        CodexUsageState.Unknown, -1, -1, "…", "读取中", "", "", "", "");

    public static CodexUsageInfo Failed(string hint, string message) => new(
        CodexUsageState.Unavailable, -1, -1, "—", hint, "", "", "", message);
}
