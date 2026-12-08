namespace DesktopBox.Services;

internal static class BotMuxStatusService
{
    public static LocalServiceStatus Probe()
    {
        // Emit only a status marker, even if the CLI includes bot names or connection details.
        var result = PaseoStatusService.RunWsl("""
            bin=$(command -v botmux 2>/dev/null)
            [ -n "$bin" ] || bin="$HOME/.botmux/bin/botmux"
            if [ -x "$bin" ]; then
                status=$(timeout 4 "$bin" status 2>/dev/null)
                if printf '%s\n' "$status" | grep -Eqi 'supervisor (在线|online|running)'; then
                    printf 'online'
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

        return result switch
        {
            "online" => new(LocalServiceRunState.Running, "运行", "WSL · BotMux supervisor 在线"),
            "process" => new(LocalServiceRunState.Running, "运行", "WSL · BotMux 进程在，未读到 supervisor 状态"),
            "offline" => new(LocalServiceRunState.Stopped, "未启动", "WSL · 未发现 BotMux 进程"),
            _ => LocalServiceStatus.Unknown
        };
    }
}
