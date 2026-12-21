using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace DeskWidgets.Services;

internal static class AnalysisSchedule
{
    internal static readonly TimeSpan Morning = new(8, 30, 0);
    private static readonly TimeSpan Noon = new(13, 30, 0);
    private static readonly TimeSpan Evening = new(18, 0, 0);

    internal static int Period(DateTime now) =>
        now.TimeOfDay >= Evening ? 2 : now.TimeOfDay >= Noon ? 1 : 0;

    internal static string Name(int period) => period switch
    {
        1 => "午间检查", 2 => "晚间复盘", _ => "早间计划"
    };

    internal static DateTime Next(DateTime now, bool extra)
    {
        if (now.TimeOfDay < Morning) return now.Date + Morning;
        if (extra && now.TimeOfDay < Noon) return now.Date + Noon;
        if (extra && now.TimeOfDay < Evening) return now.Date + Evening;
        return now.Date.AddDays(1);
    }

    internal static bool Due(DateTime now, bool extra, AnalysisStamp? last)
    {
        if (now.TimeOfDay < Morning || now.Hour >= 22) return false;
        return last == null || last.Date != DateOnly.FromDateTime(now) ||
               extra && last.Period < Period(now);
    }

    internal static bool HasWork(BriefStats stats, int period) =>
        stats.Total > stats.Done || stats.Overdue + stats.Pending + stats.Morning + stats.Later > 0 ||
        period == 2 && (stats.Tomorrow > 0 || stats.Done > 0);
}

internal sealed record AnalysisStamp(DateOnly Date, int Period);
internal sealed record ProgressSample(DateOnly Date, int Period, int Open, int Done, int Overdue);
internal sealed record WorkTrend(int Days, double AverageOpen, double AverageOverdue);
internal sealed record AnalysisContext(int Period, int? DoneChange, WorkTrend? Trend, string? Focus, string? Preferences);

internal sealed record AssistantMemory(string Focus, string Preferences, bool Share, bool Learn, ProgressSample[] History)
{
    internal static AssistantMemory Empty => new("", "", false, true, []);
    internal bool HasText => Focus.Length > 0 || Preferences.Length > 0;

    internal AssistantMemory Trim(DateOnly today) => this with
    {
        History = Learn ? History.Where(x => x.Date > today.AddDays(-30) && x.Date <= today).TakeLast(90).ToArray() : []
    };

    internal AssistantMemory Observe(DateTime now, BriefStats stats)
    {
        if (!Learn) return this;
        var day = DateOnly.FromDateTime(now);
        int period = AnalysisSchedule.Period(now);
        var sample = new ProgressSample(day, period, stats.Total - stats.Done, stats.Done, stats.Overdue);
        return this with { History = Trim(day).History.Where(x => x.Date != day || x.Period != period)
            .Append(sample).TakeLast(90).ToArray() };
    }

    internal AnalysisContext Context(DateTime now, BriefStats stats)
    {
        var day = DateOnly.FromDateTime(now);
        var period = AnalysisSchedule.Period(now);
        var samples = Trim(day).History;
        var previous = samples.LastOrDefault(x => x.Date == day && x.Period < period);
        var past = samples.Where(x => x.Date < day && x.Period == period).ToList();
        var trend = past.Count < 3 ? null : new WorkTrend(past.Count,
            Math.Round(past.Average(x => x.Open), 1), Math.Round(past.Average(x => x.Overdue), 1));
        return new(period, stats.Done - previous?.Done, trend,
            Share && Focus.Length > 0 ? Focus : null, Share && Preferences.Length > 0 ? Preferences : null);
    }
}

internal static class AssistantProtection
{
    private static readonly byte[] Entropy = "DeskWidgets/assistant/v1"u8.ToArray();
    internal static string Protect(string value)
    {
        var data = Encoding.UTF8.GetBytes(value);
        try { return Convert.ToBase64String(ProtectedData.Protect(data, Entropy, DataProtectionScope.CurrentUser)); }
        finally { CryptographicOperations.ZeroMemory(data); }
    }

    internal static string Read(string ciphertext)
    {
        var data = ProtectedData.Unprotect(Convert.FromBase64String(ciphertext), Entropy, DataProtectionScope.CurrentUser);
        try { return Encoding.UTF8.GetString(data); }
        finally { CryptographicOperations.ZeroMemory(data); }
    }
}

public sealed partial class Store
{
    internal void SaveMemory(AssistantMemory value) =>
        SaveAssistant("memory", AssistantProtection.Protect(JsonSerializer.Serialize(value)));

    internal AssistantMemory ReadMemory()
    {
        var encrypted = LoadAssistant<string>("memory");
        if (string.IsNullOrEmpty(encrypted)) return AssistantMemory.Empty;
        return JsonSerializer.Deserialize<AssistantMemory>(AssistantProtection.Read(encrypted))
            ?? throw new JsonException();
    }

    internal void SaveBrief(DailyBrief value) => SaveAssistant("brief",
        value with { Text = AssistantProtection.Protect(value.Text), Protected = true });

    internal DailyBrief? ReadBrief()
    {
        var brief = LoadAssistant<DailyBrief>("brief");
        return brief?.Protected == true
            ? brief with { Text = AssistantProtection.Read(brief.Text), Protected = false }
            : brief;
    }
}
