using System.Diagnostics;
using System.Text;

namespace DesktopBox.Services;

/// <summary>启动 wsl.exe。短命令超时后结束进程，长命令只复用启动参数。</summary>
internal static class WslRunner
{
    public readonly record struct Output(int ExitCode, string Stdout, bool TimedOut);

    public static ProcessStartInfo Create(IReadOnlyList<string> arguments, bool redirectError = false)
    {
        var start = new ProcessStartInfo
        {
            FileName = "wsl.exe",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = redirectError,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        if (redirectError)
            start.StandardErrorEncoding = Encoding.UTF8;
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        return start;
    }

    public static Output Capture(IReadOnlyList<string> arguments, TimeSpan timeout, bool redirectError = false)
    {
        try
        {
            using var proc = Process.Start(Create(arguments, redirectError));
            if (proc is null)
                return new(-1, "", true);

            var stdoutTask = proc.StandardOutput.ReadToEndAsync();
            var stderrTask = redirectError ? proc.StandardError.ReadToEndAsync() : null;
            if (!proc.WaitForExit((int)timeout.TotalMilliseconds))
            {
                try { proc.Kill(entireProcessTree: true); } catch { /* ignore */ }
                return new(-1, "", true);
            }

            if (stderrTask is not null)
                stderrTask.GetAwaiter().GetResult();
            return new(proc.ExitCode, stdoutTask.GetAwaiter().GetResult() ?? "", false);
        }
        catch
        {
            return new(-1, "", true);
        }
    }

    public static async Task<Output> CaptureAsync(
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        bool redirectError,
        CancellationToken cancellationToken)
    {
        using var proc = Process.Start(Create(arguments, redirectError));
        if (proc is null)
            return new(-1, "", true);

        var stdoutTask = proc.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderrTask = redirectError ? proc.StandardError.ReadToEndAsync(cancellationToken) : null;
        var exitTask = proc.WaitForExitAsync(cancellationToken);
        var finished = await Task.WhenAny(exitTask, Task.Delay(timeout, cancellationToken)).ConfigureAwait(false);
        if (finished != exitTask)
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { /* ignore */ }
            return new(-1, "", true);
        }

        await exitTask.ConfigureAwait(false);
        if (stderrTask is not null)
            await stderrTask.ConfigureAwait(false);
        return new(proc.ExitCode, await stdoutTask.ConfigureAwait(false) ?? "", false);
    }
}
