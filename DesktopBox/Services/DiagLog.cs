using System.IO;

namespace DesktopBox.Services;

/// <summary>
/// 诊断追加写盘。Release 默认关闭，设环境变量 DESKWIDGETS_DIAG=1 才写。
/// </summary>
public static class DiagLog
{
    public static bool Enabled { get; } =
        string.Equals(Environment.GetEnvironmentVariable("DESKWIDGETS_DIAG"), "1", StringComparison.OrdinalIgnoreCase)
#if DEBUG
        || true
#endif
        ;

    public static void Append(string directory, string fileName, string line)
    {
        if (!Enabled)
            return;
        try
        {
            Directory.CreateDirectory(directory);
            File.AppendAllText(Path.Combine(directory, fileName), line);
        }
        catch
        {
            // ignore
        }
    }
}
