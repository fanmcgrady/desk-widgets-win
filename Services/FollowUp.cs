using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace DeskWidgets.Services;

// 只记录用户处理过的建议标识，原文不进入简报请求。
internal sealed record FollowUp(string Id, string Source, string Text, DateTime Reference)
{
    private static readonly Regex Marker = new(
        @"^(?:[-*]\s*)?(?:\[ \]|☐|待办[：:\s]|TODO[：:\s]|提醒我|记得|跟进[：:\s])\s*",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex ActionSubject = new(
        "请.{0,8}(?:回复|确认|提交|报送|填写|反馈|查收|参会|审核|签署)|截止|截至|报名通知|会议通知|待审批|待处理|需回复|action required|rsvp",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    internal static List<FollowUp> Collect(string note, DateTime edited, IReadOnlyList<MailMessageSummary> mail,
        DateTime now, IReadOnlyCollection<string> hidden)
    {
        var results = new List<FollowUp>();
        void Add(string key, string source, string text, DateTime reference)
        {
            text = text.Trim();
            if (text.Length is < 2 or > 145 || text.Any(char.IsControl) ||
                text.IndexOfAny(['\u202e', '\u202d', '\u2066', '\u2067', '\u2068']) >= 0 ||
                results.Any(x => string.Equals(x.Text, text, StringComparison.OrdinalIgnoreCase))) return;
            var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key + "\n" + text)));
            if (!hidden.Contains(id)) results.Add(new FollowUp(id, source, text, reference));
        }

        foreach (var message in mail)
        {
            if (message.IsRead || message.Received is not { } received || received.LocalDateTime < now.Date.AddDays(-6)
                || received.LocalDateTime > now || message.Subject.Length > 145 || !ActionSubject.IsMatch(message.Subject))
                continue;
            Add($"mail:{message.Key.Inbox}:{message.Key.Uid}", "未读邮件", message.Subject, received.LocalDateTime);
            if (results.Count == 6) break;
        }

        foreach (var line in note.AsSpan().EnumerateLines())
        {
            var trimmed = line.Trim();
            if (trimmed.Length is < 3 or > 160) continue;
            var match = Marker.EnumerateMatches(trimmed);
            if (!match.MoveNext()) continue;
            var text = trimmed[match.Current.Length..].Trim();
            if (text.StartsWith("[x]", StringComparison.OrdinalIgnoreCase) || text.StartsWith("已完成")) continue;
            Add("note", "笔记", text.ToString(), edited);
            if (results.Count == 12) break;
        }
        return results;
    }

    // 相对日期按收信或笔记更新时间计算，昨天的「明天」指今天。
    internal Plan Preview(DateTime now)
    {
        var text = Regex.Replace(Text, @"(今天|明天|后天|(?:下|本|这)?周[一二三四五六日天])的", "$1");
        var plan = Plan.Parse(text, Reference);
        if (plan.Days > 0 && plan.Date <= now)
        {
            var repeat = new Reminder("", plan.Title, plan.Date, plan.Days, plan.Date);
            return plan with { Date = repeat.Following(now) };
        }
        if (!plan.Timed && plan.Date == Reference.Date &&
            !Regex.IsMatch(Text, @"今天|本周|这周|周[一二三四五六日天]|星期|\d[-月]\d"))
            return plan with { Date = now.Date };
        if (plan.Date.Date < now.Date || plan.Timed && plan.Date <= now)
            throw new FormatException("原文时间已过，请手动调整日期或时间");
        return plan;
    }
}
