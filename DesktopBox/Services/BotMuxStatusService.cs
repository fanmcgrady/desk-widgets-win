using System.Diagnostics;
using System.Text;

namespace DesktopBox.Services;

internal static class BotMuxStatusService
{
    public static LocalServiceStatus Probe()
    {
        // Keep only worker names and connection states from the status table.
        var result = RunWsl("""
            bin=$(command -v botmux 2>/dev/null)
            [ -n "$bin" ] || bin="$HOME/.botmux/bin/botmux"
            if [ -x "$bin" ]; then
                status=$(timeout 4 "$bin" status 2>/dev/null)
                if printf '%s\n' "$status" | grep -Eqi 'supervisor (在线|online|running)'; then
                    printf 'online\n'
                    printf '%s\n' "$status" | awk '
                        $1 ~ /^botmux-[0-9]+$/ {
                            state = "未知"
                            if ($3 == "online") {
                                state = ($7 == "connected") ? "已连接" : "进程在线"
                                if ($7 != "connected" && $7 != "" && $7 != "—")
                                    state = "连接未就绪"
                            } else if ($3 ~ /^(offline|stopped|exited|errored|failed)$/) {
                                state = "离线"
                            }
                            print $1 " · " state
                        }'
                    exit
                fi
                if printf '%s\n' "$status" | grep -Eqi 'supervisor (离线|未运行|not running|offline|stopped)'; then
                    printf 'offline'
                    exit
                fi
            fi
            if pgrep -x botmux >/dev/null 2>&1; then
                printf 'process'
            else
                printf 'offline'
            fi
            """, TimeSpan.FromSeconds(6), "Ubuntu-20.04");

        var lines = result?.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (lines is { Length: > 1 } && lines[0] == "online")
        {
            var bots = lines[1..];
            var connected = bots.Count(bot => bot.EndsWith(" · 已连接", StringComparison.Ordinal));
            return new(LocalServiceRunState.Running, $"{connected}/{bots.Length}", string.Join(Environment.NewLine, bots));
        }

        return result switch
        {
            "online" => new(LocalServiceRunState.Running, "运行", "WSL · BotMux supervisor 在线"),
            "process" => new(LocalServiceRunState.Running, "运行", "WSL · BotMux 进程在，未读到 supervisor 状态"),
            "offline" => new(LocalServiceRunState.Stopped, "未启动", "WSL · 未发现 BotMux 进程"),
            _ => LocalServiceStatus.Unknown
        };
    }

    private static string? RunWsl(string bashLc, TimeSpan timeout, string? distribution = null)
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
}
