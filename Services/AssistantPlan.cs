using System.Globalization;
using System.Text.RegularExpressions;

namespace DeskWidgets.Services;

// 所有提醒使用本地墙钟时间，周期按日历推进，休眠期间错过多次只补一次。
internal sealed record Reminder(string Id, string Title, DateTime At, int Days, DateTime? Alert, bool Pending = false)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public DateTime Display => Pending ? At : Alert ?? At;

    public DateTime Following(DateTime now)
    {
        var elapsed = Math.Max(0, (now.Date - At.Date).Days);
        var next = At.AddDays(elapsed / Days * Days);
        return next > now ? next : next.AddDays(Days);
    }

    public Reminder Fire(DateTime now)
    {
        var next = Days == 0 ? (DateTime?)null : Following(now);
        var at = next?.AddDays(-Days) ?? At;
        return this with { At = at, Alert = next, Pending = true };
    }

    public Reminder? Complete(DateTime now)
    {
        if (Days == 0) return null;
        var next = Following(now < At ? At : now);
        return this with { At = next, Alert = next, Pending = false };
    }
}

internal sealed record Plan(string Title, DateTime Date, bool Timed, int Days)
{
    public string Summary => (Days == 7 ? $"每周{ "日一二三四五六"[(int)Date.DayOfWeek]}" :
        Days == 1 ? "每天" : Date.ToString("MM月dd日")) +
        (Timed ? $" {Date:HH:mm} 提醒" : " 待办") + $" · {Title}";

    // 只接受能确定含义的时间，并展示解析结果，确认后才保存。
    public static Plan Parse(string input, DateTime now)
    {
        var text = input.Trim().Replace('：', ':').Replace("星期", "周");
        if (text.Length is 0 or > 180) throw new FormatException("请输入 1 到 180 字的事项");
        text = text.Replace("每个周", "每周").Replace("今晚", "今天晚上")
            .Replace("明早", "明天早上").Replace("明晚", "明天晚上").Replace("明天早晨", "明天早上");
        text = Regex.Replace(text, @"^(?:请)?(?:提醒我)?在(?=今天|明天|后天|周|下周|上午|下午|晚上|早上|\d)", "");
        var day = now.Date;
        var days = 0;
        bool explicitDay = false;
        const string number = @"(?:[0-9]{1,3}|[零〇一二两三四五六七八九十]{1,3})";
        var relative = Regex.Match(text, $"(?<n>{number})(?<unit>分钟|小时)后");
        if (relative.Success)
        {
            var n = Number(relative.Groups["n"].Value);
            if (n < 1) throw new FormatException("请设置未来的时间");
            var at = now.AddMinutes(relative.Groups["unit"].Value == "小时" ? 60 * n : n);
            return new Plan(Clean(text.Remove(relative.Index, relative.Length)), at, true, 0);
        }
        var date = Regex.Match(text, @"每天|每日|今天|明天|后天|[每本下这]?周[一二三四五六日天]|(?:\d{4}[-年])?\d{1,2}[-月]\d{1,2}[日号]?");
        if (date.Success)
        {
            explicitDay = true;
            var d = date.Value;
            if (d is "每日" or "每天") days = 1;
            else if (d == "明天") day = day.AddDays(1);
            else if (d == "后天") day = day.AddDays(2);
            else if (d.Contains('周'))
            {
                var target = "一二三四五六日".IndexOf(d[^1] == '天' ? '日' : d[^1]);
                int offset = target - ((int)day.DayOfWeek + 6) % 7;
                if (d[0] == '每') days = 7;
                if (d[0] == '下' || (offset < 0 && d[0] is '周' or '每')) offset += 7;
                day = day.AddDays(offset);
            }
            else if (d != "今天")
            {
                var parts = Regex.Split(d.TrimEnd('日','号'), "[-年月]").Select(int.Parse).ToArray();
                try { day = new DateTime(parts.Length == 3 ? parts[0] : now.Year, parts[^2], parts[^1]); }
                catch (ArgumentOutOfRangeException) { throw new FormatException("日期无效，请检查月份和日期"); }
                if (parts.Length == 2 && day < now.Date) day = day.AddYears(1);
            }
            text = text.Remove(date.Index, date.Length);
        }
        var clock = Regex.Match(text, $@"(?<part>凌晨|早上|上午|中午|下午|晚上)?\s*(?<h>{number})(?:点|时|:)(?<m>半|一刻|三刻|{number}分?)?");
        if (!clock.Success)
        {
            if (days != 0 || Regex.IsMatch(text, "提醒|每天|每周|每月|上午|下午|晚上|分钟后|小时后|早上|明早|今晚|工作日|下周"))
                throw new FormatException("请写明时间，如「每周五下午五点写周报」");
            return new Plan(Clean(text), day, false, 0);
        }
        int h = Number(clock.Groups["h"].Value);
        var min = clock.Groups["m"].Value.TrimEnd('分');
        var m = min switch { "" => 0, "一刻" => 15, "半" => 30, "三刻" => 45, _ => Number(min) };
        var part = clock.Groups["part"].Value;
        if (clock.Value.Contains(':') && (min.Length == 0 || min == "半" || min.EndsWith("刻")) || h > 23 || m > 59 ||
            (part.Length != 0 && h is < 1 or > 12)) throw new FormatException("时间无效，请使用 24 小时制，如 15:30");
        if (part is "下午" or "晚上" && h < 12 || part == "中午" && h < 6) h += 12;
        if (part is "凌晨" or "上午" or "早上" && h == 12) h = 0;
        var when = day.AddHours(h).AddMinutes(m);
        if (when <= now)
        {
            if (days == 0 && explicitDay) throw new FormatException("该时间已过，请改为未来时间");
            when = when.AddDays(days == 7 ? 7 : 1);
        }
        return new Plan(Clean(text.Remove(clock.Index, clock.Length)), when, true, days);
    }

    private static string Clean(string text)
    {
        var title = Regex.Replace(text.Trim(' ', '，', ',', '。'), @"^(?:请提醒我|帮我|提醒我|提醒|记得|添加待办|添加提醒|[，,\s])+", "").Trim();
        if (title.Length == 0) throw new FormatException("请补充要做的事情");
        if (Regex.IsMatch(title, "每周|每日|每天|每月|工作日|明早|今晚|明晚|周[一二三四五六日天]|今天|明天|后天|上午|下午|晚上|分钟后|小时后|[0-9][:点时]"))
            throw new FormatException("一次请只写一个时间，如「明天 15:00 打电话」");
        return title;
    }

    private static int Number(string value)
    {
        if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var n)) return n;
        var s = value.Replace('两', '二').Replace('〇','零');
        int Digit(char c) => "零一二三四五六七八九".IndexOf(c);
        var i = s.IndexOf('十');
        if (i >= 0 && i <= 1 && s.Length <= i + 2 && i == s.LastIndexOf('十'))
            return (i == 0 ? 1 : Digit(s[0])) * 10 + (s.Length == i + 1 ? 0 : Digit(s[^1]));
        if (i < 0 && s.Length <= 2) return s.Length == 1 ? Digit(s[0]) : Digit(s[0])*10 + Digit(s[1]);
        throw new FormatException("时间无法识别，试试 15:30");
    }
}
