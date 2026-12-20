using System.Windows.Forms;

namespace DesktopBox.Services;

/// <summary>边栏探测、底栏采样，以及围栏启动策略。</summary>
public static class PowerBudget
{
    /// <summary>是否在用电池（离线供电）。</summary>
    public static bool OnBattery
    {
        get
        {
            try { return SystemInformation.PowerStatus.PowerLineStatus == PowerLineStatus.Offline; }
            catch { return false; }
        }
    }

    /// <summary>侧栏收起且远离左缘时的探测间隔。</summary>
    public const int EdgeIdleMs = 800;

    /// <summary>侧栏收起且靠近左缘。</summary>
    public const int EdgeNearMs = 60;

    /// <summary>侧栏展开未钉住。</summary>
    public const int EdgeExpandedMs = 50;

    /// <summary>侧栏已钉住。</summary>
    public const int EdgePinnedMs = 250;

    /// <summary>底栏按分钟显示开机时长，用量变化由服务事件推送。</summary>
    public static readonly TimeSpan StatsInterval = TimeSpan.FromMinutes(1);

}
