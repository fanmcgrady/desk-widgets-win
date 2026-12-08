using System.Windows;
using System.Windows.Controls;
using DesktopBox.Services;

namespace DesktopBox;

public partial class StatsAppBarWindow
{
    private const int QuotaWarningThreshold = 70;
    private const int QuotaCriticalThreshold = 90;
    private QuotaNotice? _pendingQuotaNotice;
    private TextBlock? _codexReadStatus;
    private TextBlock? _cursorReadStatus;

    private void UpdateQuotaReadStatus()
    {
        var codex = CodexUsageService.RefreshState;
        var cursor = CursorUsageService.RefreshState;
        if (_codexReadStatus is not null)
            _codexReadStatus.Text = FormatReadStatus(_lastCodex.UpdatedAt, codex);
        if (_cursorReadStatus is not null)
            _cursorReadStatus.Text = FormatReadStatus(_lastUsage.UpdatedAt, cursor);
    }

    private static string FormatReadStatus(DateTimeOffset? updatedAt, (bool Refreshing, bool Live) state)
    {
        if (updatedAt is not { } updated)
            return state.Refreshing ? "正在读取…" : "暂无成功读取";

        var local = updated.ToLocalTime();
        var time = local.ToString(local.Date == DateTime.Today ? "HH:mm" : "MM-dd HH:mm");
        var cached = !state.Live || DateTimeOffset.UtcNow - updated > TimeSpan.FromMinutes(12);
        return $"上次读取 {time}" + (state.Refreshing ? " · 刷新中" : cached ? " · 缓存" : "");
    }

    private void CheckQuotaAlerts(SystemStatsSample sample)
    {
        QuotaNotice? notice = null;
        void Check(string label, double? previous, double? current, string? reset)
        {
            if (previous is not >= 0 || current is not { } used)
                return;
            var critical = previous < QuotaCriticalThreshold && used >= QuotaCriticalThreshold;
            if (!critical && !(previous < QuotaWarningThreshold && used >= QuotaWarningThreshold))
                return;
            if (notice is null || used > notice.Value.Used)
                notice = new QuotaNotice(label, used, reset, critical);
        }

        var codex = sample.Codex;
        if (codex.UpdatedAt > _lastCodex.UpdatedAt)
        {
            var period = string.IsNullOrWhiteSpace(codex.Hint) ? "短周期" : codex.Hint;
            if (string.Equals(codex.Hint, _lastCodex.Hint, StringComparison.Ordinal))
                Check("Codex " + period, _lastCodex.PercentUsed, codex.PercentUsed, codex.PrimaryReset);
            Check("Codex 每周", _lastCodex.WeekPercent, codex.WeekPercent, codex.WeekResetText);
        }

        var cursor = sample.Cursor;
        if (cursor.UpdatedAt > _lastUsage.UpdatedAt)
        {
            if (cursor.AutoPercent is null && cursor.ApiPercent is null && _lastUsage.AutoPercent is null &&
                _lastUsage.ApiPercent is null && string.Equals(cursor.QuotaLabel, _lastUsage.QuotaLabel, StringComparison.Ordinal))
                Check("Cursor", _lastUsage.PercentUsed, cursor.PercentUsed, cursor.ResetAt);

            Check("Cursor 模型", _lastUsage.AutoPercent, cursor.AutoPercent, cursor.ResetAt);
            Check("其他模型", _lastUsage.ApiPercent, cursor.ApiPercent, cursor.ResetAt);
            Check("Grok Bot", _lastUsage.GrokPercent, cursor.GrokPercent, cursor.GrokResetAt);
        }

        if (notice is not { } alert)
            return;

        if (MusicContent.Visibility == Visibility.Visible ||
            (NoticeBadgeText.Text == "已复制" && NoticeBadge.Visibility == Visibility.Visible))
        {
            if (_pendingQuotaNotice is not { } pending || alert.Used >= pending.Used)
                _pendingQuotaNotice = alert;
        }
        else
        {
            ShowQuotaNotice(alert);
        }
    }

    private void ShowQuotaNotice(QuotaNotice notice)
    {
        var usage = $"{notice.Label} {CodexUsageService.FormatPercent(notice.Used)}";
        var message = string.IsNullOrWhiteSpace(notice.Reset) ? usage : $"{usage} · {FormatQuotaReset(notice.Reset)}";
        var accent = notice.Critical ? DetailQuotaRed : DetailQuotaOrange;
        NoticeBadge.Visibility = Visibility.Visible;
        NoticeBadge.Background = accent;
        NoticeBadgeText.Text = notice.Critical ? "告警" : "预警";
        NoticeText.Text = message;
        NoticeText.ToolTip = message;
        NoticeText.Foreground = accent;
        SetNoticePreviewLayout(true);
        PlayNotice(System.Windows.Media.Color.FromRgb(0xFF, 0xF1, 0xE0), 5);
    }

    private readonly record struct QuotaNotice(string Label, double Used, string? Reset, bool Critical);
}
