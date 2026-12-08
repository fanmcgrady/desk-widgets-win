using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace DesktopBox.Services;

/// <summary>
/// 读取本机 Cursor 登录态，向 Dashboard 拉当前周期用量。
/// 优先解密 IDE state.vscdb；其次 WSL auth.json。HttpClient 失败时回退 curl。
/// </summary>
internal static class CursorUsageService
{
    private static readonly HttpClient Http = CreateHttp();
    private static readonly object Gate = new();
    private static CursorUsageInfo _cached = LoadDiskCache();
    private static DateTime _nextFetchUtc = DateTime.MinValue;
    private static int _busy;
    private static bool _liveReading;

    public static (bool Refreshing, bool Live) RefreshState
    {
        get { lock (Gate) return (Volatile.Read(ref _busy) != 0, _liveReading); }
    }

    private static string CachePath =>
        Path.Combine(AppConfig.ConfigDirectory, "cursor-usage.json");

    /// <summary>后台拉取结束后触发（任意线程）。</summary>
    public static event Action? Updated;

    public static CursorUsageInfo Cached
    {
        get { lock (Gate) return _cached; }
    }

    /// <summary>按节流触发后台刷新；立刻返回缓存。</summary>
    public static CursorUsageInfo PeekAndRefresh()
    {
        var now = DateTime.UtcNow;
        bool due;
        lock (Gate)
            due = now >= _nextFetchUtc;

        if (due && Interlocked.CompareExchange(ref _busy, 1, 0) == 0)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    var info = await FetchAsync().ConfigureAwait(false);
                    lock (Gate)
                    {
                        // 失败时保留上一次成功值，避免底栏空白
                        _liveReading = info.State == CursorUsageState.Ok;
                        if (_liveReading)
                            info = info with { UpdatedAt = DateTimeOffset.UtcNow };
                        if (info.State == CursorUsageState.Ok
                            || _cached.State != CursorUsageState.Ok)
                            _cached = info;
                        if (info.State == CursorUsageState.Ok)
                            SaveDiskCache(info);
                        _nextFetchUtc = DateTime.UtcNow + (
                            info.State == CursorUsageState.Ok
                                ? RefreshIntervalOk
                                : RefreshIntervalFail);
                    }
                }
                catch
                {
                    lock (Gate)
                    {
                        _liveReading = false;
                        if (_cached.State == CursorUsageState.Unknown)
                            _cached = CursorUsageInfo.Unavailable;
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

    private static readonly TimeSpan RefreshIntervalOk = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan RefreshIntervalFail = TimeSpan.FromMinutes(1);

    private static HttpClient CreateHttp()
    {
        // 本机 curl 正常、HttpClient 易超时：多半是代理自动探测 / HTTP2
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            ConnectTimeout = TimeSpan.FromSeconds(8),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            AutomaticDecompression = DecompressionMethods.All,
        };
        var c = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(15),
            DefaultRequestVersion = HttpVersion.Version11,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
        };
        c.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "DeskWidgets/1.0");
        return c;
    }

    private static async Task<CursorUsageInfo> FetchAsync()
    {
        foreach (var token in await EnumerateAccessTokensAsync().ConfigureAwait(false))
        {
            var statusTask = FetchCursorStatusAsync(token);
            var body = await FetchUsageJsonAsync(token).ConfigureAwait(false);
            var status = await statusTask.ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(body))
            {
                var info = ParseUsageJson(body, status);
                if (string.IsNullOrWhiteSpace(info.PlanName))
                {
                    var plan = await FetchAccountPlanAsync(token).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(plan))
                        info = info with { State = CursorUsageState.Ok, PlanName = plan };
                }
                if (info.State == CursorUsageState.Ok)
                    return info;
            }
            else if (status is { Unified: true, Percent: { } percent })
            {
                return new(CursorUsageState.Ok, percent, "", null, status.ResetAt, status.PlanName, "每周额度");
            }
        }

        return CursorUsageInfo.Unavailable;
    }

    private static async Task<CursorPeriodStatus> FetchCursorStatusAsync(string token)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post,
                "https://api2.cursor.sh/aiserver.v1.DashboardService/GetSandUsageStatus");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.TryAddWithoutValidation("Connect-Protocol-Version", "1");
            request.Content = new StringContent("{}", Encoding.UTF8, "application/json");
            using var response = await Http.SendAsync(request).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return default;

            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(false));
            var root = doc.RootElement;
            var unified = root.TryGetProperty("isUnified", out var flag) && flag.ValueKind == JsonValueKind.True;
            return new(unified, ReadText(root, "cursorPlanName"), ReadPercent(root, "usagePercent"),
                FormatDate(ReadDate(root, "nextResetTimestampUtc")));
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException)
        {
            return default;
        }
    }

    private static async Task<string?> FetchAccountPlanAsync(string token)
    {
        var parts = token.Split('.');
        if (parts.Length < 2)
            return null;

        try
        {
            var encoded = parts[1].Replace('-', '+').Replace('_', '/');
            using var jwt = JsonDocument.Parse(Convert.FromBase64String(encoded.PadRight((encoded.Length + 3) / 4 * 4, '=')));
            var subject = ReadText(jwt.RootElement, "sub");
            if (string.IsNullOrWhiteSpace(subject))
                return null;

            using var request = new HttpRequestMessage(HttpMethod.Get, "https://cursor.com/api/usage-summary");
            request.Headers.TryAddWithoutValidation("Cookie", "WorkosCursorSessionToken=" + Uri.EscapeDataString(subject + "::" + token));
            using var response = await Http.SendAsync(request).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return null;

            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(false));
            return ReadText(doc.RootElement, "membershipType");
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException or FormatException)
        {
            return null;
        }
    }

    private static async Task<List<string>> EnumerateAccessTokensAsync()
    {
        var list = new List<string>();
        void Add(string? t)
        {
            if (string.IsNullOrWhiteSpace(t)) return;
            if (list.Any(x => string.Equals(x, t, StringComparison.Ordinal))) return;
            list.Add(t);
        }

        Add(TryReadIdeAccessToken());
        Add(await TryReadWslAuthTokenAsync().ConfigureAwait(false));
        return list;
    }

    private static async Task<string?> FetchUsageJsonAsync(string token)
    {
        try
        {
            using var req = new HttpRequestMessage(
                HttpMethod.Post,
                "https://api2.cursor.sh/aiserver.v1.DashboardService/GetCurrentPeriodUsage");
            req.Version = HttpVersion.Version11;
            req.VersionPolicy = HttpVersionPolicy.RequestVersionOrLower;
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            req.Headers.TryAddWithoutValidation("Connect-Protocol-Version", "1");
            req.Content = new StringContent("{}", Encoding.UTF8, "application/json");

            using var resp = await Http.SendAsync(req).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
            if (resp.IsSuccessStatusCode && !string.IsNullOrWhiteSpace(body))
                return body;
        }
        catch
        {
            // 回退 curl
        }

        return await FetchUsageJsonViaCurlAsync(token).ConfigureAwait(false);
    }

    private static async Task<string?> FetchUsageJsonViaCurlAsync(string token)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "curl.exe",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
            };
            psi.ArgumentList.Add("-sS");
            psi.ArgumentList.Add("-m");
            psi.ArgumentList.Add("15");
            psi.ArgumentList.Add("-X");
            psi.ArgumentList.Add("POST");
            psi.ArgumentList.Add("https://api2.cursor.sh/aiserver.v1.DashboardService/GetCurrentPeriodUsage");
            psi.ArgumentList.Add("-H");
            psi.ArgumentList.Add($"Authorization: Bearer {token}");
            psi.ArgumentList.Add("-H");
            psi.ArgumentList.Add("Connect-Protocol-Version: 1");
            psi.ArgumentList.Add("-H");
            psi.ArgumentList.Add("Content-Type: application/json");
            psi.ArgumentList.Add("-d");
            psi.ArgumentList.Add("{}");

            using var proc = Process.Start(psi);
            if (proc is null) return null;
            var stdout = await proc.StandardOutput.ReadToEndAsync().ConfigureAwait(false);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(18));
            try { await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                try { proc.Kill(entireProcessTree: true); } catch { /* ignore */ }
                return null;
            }

            if (proc.ExitCode != 0 || string.IsNullOrWhiteSpace(stdout))
                return null;
            if (stdout.TrimStart().StartsWith('<'))
                return null;
            return stdout;
        }
        catch
        {
            return null;
        }
    }

    private static CursorUsageInfo ParseUsageJson(string body, CursorPeriodStatus status)
    {
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        var plan = root.TryGetProperty("planUsage", out var p) ? p : default;
        if (plan.ValueKind != JsonValueKind.Object && root.TryGetProperty("individualUsage", out var individual) &&
            individual.ValueKind == JsonValueKind.Object && individual.TryGetProperty("plan", out var individualPlan))
            plan = individualPlan;
        var msg = root.TryGetProperty("displayMessage", out var m) ? m.GetString() ?? "" : "";
        var total = ReadPercent(plan, "totalPercentUsed");
        var auto = status.Unified ? null : ReadPercent(plan, "autoPercentUsed");
        var api = status.Unified ? null : ReadPercent(plan, "apiPercentUsed");
        var pct = status.Unified ? total ?? status.Percent ?? -1 :
            auto is not null || api is not null ? Math.Max(auto ?? -1, api ?? -1) : total ?? -1;

        if (pct < 0 && !string.IsNullOrWhiteSpace(msg))
        {
            var i = msg.IndexOf('%');
            if (i > 0)
            {
                var s = i - 1;
                while (s >= 0 && (char.IsDigit(msg[s]) || msg[s] == '.'))
                    s--;
                if (double.TryParse(msg[(s + 1)..i], out var fromMsg))
                    pct = fromMsg;
            }
        }

        var begin = ReadDate(root, "billingCycleStart");
        var end = ReadDate(root, "billingCycleEnd");
        var usingWeeklyStatus = status.Unified && total is null && status.Percent is not null;
        var weekly = status.Unified && (usingWeeklyStatus ||
            (begin is { } from && end is { } till && Math.Round((till - from).TotalMinutes) == 10080));
        var resetAt = usingWeeklyStatus ? status.ResetAt : FormatDate(end);
        var planName = status.Unified && !string.IsNullOrWhiteSpace(status.PlanName)
            ? status.PlanName : ReadText(root, "membershipType");
        var separateGrok = status.Unified ? null : status.Percent;

        if (pct < 0 && separateGrok is null && string.IsNullOrWhiteSpace(planName))
            return CursorUsageInfo.Unavailable;

        return new(CursorUsageState.Ok, pct, msg, null, resetAt, planName, weekly ? "每周额度" : "账期额度",
            auto, api, separateGrok, separateGrok is null ? null : status.ResetAt);
    }

    private static CursorUsageInfo LoadDiskCache()
    {
        try
        {
            if (!File.Exists(CachePath))
                return CursorUsageInfo.Unknown;
            using var doc = JsonDocument.Parse(File.ReadAllText(CachePath));
            var root = doc.RootElement;
            if (!root.TryGetProperty("percentUsed", out var p) || !p.TryGetDouble(out var pct))
                return CursorUsageInfo.Unknown;
            var msg = root.TryGetProperty("message", out var m) ? m.GetString() ?? "" : "";
            var hint = root.TryGetProperty("resetHint", out var h) ? h.GetString() : null;
            var resetAt = root.TryGetProperty("resetAt", out var at) ? at.GetString() : null;
            return new(CursorUsageState.Ok, pct, msg, hint, resetAt, ReadText(root, "planName"),
                ReadText(root, "quotaLabel"), ReadPercent(root, "autoPercent"), ReadPercent(root, "apiPercent"),
                ReadPercent(root, "grokPercent"), ReadText(root, "grokResetAt"),
                root.TryGetProperty("savedAt", out var saved) && saved.ValueKind == JsonValueKind.String && saved.TryGetDateTimeOffset(out var stamp) ? stamp : null);
        }
        catch
        {
            return CursorUsageInfo.Unknown;
        }
    }

    private static void SaveDiskCache(CursorUsageInfo info)
    {
        try
        {
            Directory.CreateDirectory(AppConfig.ConfigDirectory);
            var json = JsonSerializer.Serialize(new
            {
                percentUsed = info.PercentUsed,
                message = info.Message,
                resetHint = info.ResetHint,
                resetAt = info.ResetAt,
                planName = info.PlanName,
                quotaLabel = info.QuotaLabel,
                autoPercent = info.AutoPercent,
                apiPercent = info.ApiPercent,
                grokPercent = info.GrokPercent,
                grokResetAt = info.GrokResetAt,
                savedAt = info.UpdatedAt,
            });
            File.WriteAllText(CachePath, json);
        }
        catch
        {
            // ignore
        }
    }

    private static bool TryReadDouble(JsonElement obj, string name, out double value)
    {
        value = 0;
        if (!obj.TryGetProperty(name, out var el))
            return false;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out value))
            return true;
        if (el.ValueKind == JsonValueKind.String && double.TryParse(el.GetString(), out value))
            return true;
        return false;
    }

    private static string? ReadText(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()?.Trim() : null;

    private static double? ReadPercent(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && TryReadDouble(obj, name, out var value) && double.IsFinite(value) && value >= 0
            ? Math.Clamp(value, 0, 100) : null;

    private static DateTimeOffset? ReadDate(JsonElement obj, string name)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out var value))
            return null;
        if (value.ValueKind == JsonValueKind.String && value.TryGetDateTimeOffset(out var date))
            return date;
        if (TryReadDouble(obj, name, out var unix) && unix is >= 1_000_000_000 and <= 253_402_300_799_999)
            return unix >= 1_000_000_000_000 ? DateTimeOffset.FromUnixTimeMilliseconds((long)unix)
                : DateTimeOffset.FromUnixTimeSeconds((long)unix);
        return null;
    }

    private static string? FormatDate(DateTimeOffset? date) =>
        date?.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    private readonly record struct CursorPeriodStatus(bool Unified, string? PlanName, double? Percent, string? ResetAt);

    private static async Task<string?> TryReadWslAuthTokenAsync()
    {
        try
        {
            // 先走 UNC，避免 wsl.exe 冷启动卡住
            var unc = TryFindWslAuthJsonUnc();
            if (unc is not null)
            {
                var text = await File.ReadAllTextAsync(unc).ConfigureAwait(false);
                var token = ParseAccessToken(text);
                if (!string.IsNullOrWhiteSpace(token))
                    return token;
            }

            var psi = new ProcessStartInfo
            {
                FileName = "wsl.exe",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
            };
            psi.ArgumentList.Add("-e");
            psi.ArgumentList.Add("bash");
            psi.ArgumentList.Add("-lc");
            psi.ArgumentList.Add("cat \"$HOME/.config/cursor/auth.json\" 2>/dev/null");

            using var proc = Process.Start(psi);
            if (proc is null) return null;

            var stdoutTask = proc.StandardOutput.ReadToEndAsync();
            var exited = await WaitForExitAsync(proc, TimeSpan.FromSeconds(4)).ConfigureAwait(false);
            if (!exited)
            {
                try { proc.Kill(entireProcessTree: true); } catch { /* ignore */ }
                return null;
            }

            var stdout = await stdoutTask.ConfigureAwait(false);
            if (proc.ExitCode != 0 || string.IsNullOrWhiteSpace(stdout))
                return null;

            return ParseAccessToken(stdout);
        }
        catch
        {
            return null;
        }
    }

    private static string? TryFindWslAuthJsonUnc()
    {
        foreach (var root in new[] { @"\\wsl.localhost", @"\\wsl$" })
        {
            try
            {
                if (!Directory.Exists(root))
                    continue;
                foreach (var distro in Directory.EnumerateDirectories(root))
                {
                    try
                    {
                        var homeRoot = Path.Combine(distro, "home");
                        if (!Directory.Exists(homeRoot))
                            continue;
                        foreach (var userDir in Directory.EnumerateDirectories(homeRoot))
                        {
                            var auth = Path.Combine(userDir, ".config", "cursor", "auth.json");
                            if (File.Exists(auth))
                                return auth;
                        }
                    }
                    catch { /* 单个发行版不可读则跳过 */ }
                }
            }
            catch { /* ignore */ }
        }

        return null;
    }

    private static string? ParseAccessToken(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("accessToken", out var t))
                return null;
            var token = t.GetString();
            if (!string.IsNullOrWhiteSpace(token) && token.Contains('.'))
                return token;
        }
        catch { /* ignore */ }

        return null;
    }

    private static async Task<bool> WaitForExitAsync(Process proc, TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        try
        {
            await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private static string? TryReadIdeAccessToken()
    {
        try
        {
            var db = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "Cursor", "User", "globalStorage", "state.vscdb");
            if (!File.Exists(db))
                return null;
            return ReadTokenFromVscdb(db);
        }
        catch
        {
            return null;
        }
    }

    private static string? ReadTokenFromVscdb(string dbPath)
    {
        try
        {
            using var con = new Microsoft.Data.Sqlite.SqliteConnection(
                $"Data Source={dbPath};Mode=ReadOnly;Cache=Shared");
            con.Open();
            using var cmd = con.CreateCommand();
            cmd.CommandText = "SELECT value FROM ItemTable WHERE key=$k LIMIT 1";
            cmd.Parameters.AddWithValue("$k", "cursorAuth/accessToken");
            var raw = cmd.ExecuteScalar() as string;
            if (string.IsNullOrWhiteSpace(raw))
                return null;
            if (raw.Contains('.'))
                return raw;
            if (raw.StartsWith("cursor-safe-storage:v1:", StringComparison.Ordinal))
                return DecryptSafeStorage(raw);
        }
        catch
        {
            return null;
        }

        return null;
    }

    private static string? DecryptSafeStorage(string stored)
    {
        try
        {
            var b64 = stored["cursor-safe-storage:v1:".Length..];
            var blob = Convert.FromBase64String(b64);
            if (blob.Length < 3 + 12 + 16)
                return null;
            if (blob[0] != (byte)'v' || blob[1] != (byte)'1' || blob[2] != (byte)'0')
                return null;

            var key = LoadOsCryptKey();
            if (key is null || key.Length != 32)
                return null;

            var nonce = blob.AsSpan(3, 12);
            var tag = blob.AsSpan(blob.Length - 16, 16);
            var cipher = blob.AsSpan(15, blob.Length - 3 - 12 - 16);
            var plain = new byte[cipher.Length];
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(nonce, cipher, tag, plain);
            return Encoding.UTF8.GetString(plain);
        }
        catch
        {
            return null;
        }
    }

    private static byte[]? LoadOsCryptKey()
    {
        foreach (var localState in CandidateLocalStatePaths())
        {
            try
            {
                if (!File.Exists(localState))
                    continue;
                using var doc = JsonDocument.Parse(File.ReadAllText(localState));
                if (!doc.RootElement.TryGetProperty("os_crypt", out var oc)
                    || !oc.TryGetProperty("encrypted_key", out var ek))
                    continue;
                var raw = Convert.FromBase64String(ek.GetString() ?? "");
                if (raw.Length < 6 || Encoding.ASCII.GetString(raw, 0, 5) != "DPAPI")
                    continue;
                return ProtectedData.Unprotect(raw.AsSpan(5).ToArray(), null, DataProtectionScope.CurrentUser);
            }
            catch
            {
                // 试下一个路径
            }
        }

        return null;
    }

    private static IEnumerable<string> CandidateLocalStatePaths()
    {
        yield return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Cursor", "Local State");
        yield return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Cursor", "Local State");
    }
}

internal enum CursorUsageState
{
    Unknown,
    Unavailable,
    Ok,
}

internal readonly record struct CursorUsageInfo(
    CursorUsageState State,
    double PercentUsed,
    string Message,
    string? ResetHint,
    string? ResetAt = null,
    string? PlanName = null,
    string? QuotaLabel = null,
    double? AutoPercent = null,
    double? ApiPercent = null,
    double? GrokPercent = null,
    string? GrokResetAt = null,
    DateTimeOffset? UpdatedAt = null)
{
    public static CursorUsageInfo Unknown => new(CursorUsageState.Unknown, -1, "", null);
    public static CursorUsageInfo Unavailable => new(CursorUsageState.Unavailable, -1, "", null);
}
