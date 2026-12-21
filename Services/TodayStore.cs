using System.Globalization;
using System.Text.Json;

namespace DeskWidgets.Services;

internal sealed record AgendaItem(string Id, string Title, string Day);
internal sealed record Agenda(int Total, int Done, int Overdue, List<AgendaItem> Tasks, int Tomorrow = 0);
internal sealed record AssistantOptions(bool Automatic = true, bool IncludeTitles = false, bool Quiet = true, bool FollowUps = true, bool ExtraAnalysis = true);
internal readonly record struct BriefStats(int Total, int Done, int Overdue, int Pending, int Morning, int Later, int Tomorrow = 0)
{
    internal static BriefStats Read(Agenda agenda, IReadOnlyList<Reminder> reminders, DateTime now)
    {
        int pending = 0, morning = 0, later = 0;
        for (var i = 0; i < reminders.Count; i++)
        {
            var r = reminders[i];
            if (r.Pending) pending++;
            else if (r.Display.Date == now.Date)
            {
                if (r.Display.Hour < 12) morning++;
                else later++;
            }
        }
        return new(agenda.Total, agenda.Done, agenda.Overdue, pending, morning, later, agenda.Tomorrow);
    }
}

internal sealed record DailyBrief(string Day, string Text, bool IncludesTitles, string Time = "", BriefStats? Snapshot = null,
    int Period = 0, bool IncludesMemory = false, bool Protected = false);

public sealed partial class Store
{
    internal (string Text, DateTime Edited) NoteTail(string id)
    {
        using var con = Open();
        using var cmd = con.CreateCommand();
        cmd.CommandText = "SELECT substr(body,-16385), updated_at FROM notes WHERE id=$id AND deleted=0";
        cmd.Parameters.AddWithValue("$id", id);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return ("", DateTime.Today);
        var text = reader.GetString(0);
        if (text.Length > 16384)
        {
            var start = text.IndexOf('\n');
            text = start < 0 ? "" : text[(start + 1)..];
        }
        return (text, DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(1)).LocalDateTime);
    }

    internal bool HasTask(string title, string day)
    {
        using var con = Open();
        using var cmd = con.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM todos WHERE title=$title COLLATE NOCASE AND due_date=$day AND deleted=0 LIMIT 1";
        cmd.Parameters.AddWithValue("$title", title);
        cmd.Parameters.AddWithValue("$day", day);
        return cmd.ExecuteScalar() != null;
    }

    internal void CompleteTodayTask(string id)
    {
        using var con = Open();
        using var cmd = con.CreateCommand();
        cmd.CommandText = "UPDATE todos SET done=1, updated_at=$ts WHERE id=$id AND done=0 AND deleted=0";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$ts", NowMs());
        cmd.ExecuteNonQuery();
    }

    // 复用现有本机 meta 表。提醒不参与 Microsoft To Do 同步。
    internal T? LoadAssistant<T>(string key) where T : class
    {
        using var con = Open();
        var value = GetMeta(con, "assistant." + key);
        return value == null ? null : JsonSerializer.Deserialize<T>(value);
    }

    internal void SaveAssistant<T>(string key, T value) =>
        SetMeta("assistant." + key, JsonSerializer.Serialize(value));

    internal Agenda ReadAgenda(DateTime date, string focus = "")
    {
        using var con = Open();
        using var cmd = con.CreateCommand();
        cmd.Parameters.AddWithValue("$tomorrow", date.AddDays(1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$focus", focus);
        cmd.Parameters.AddWithValue("$today", date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        cmd.CommandText =
            """
            SELECT COUNT(*) FILTER (WHERE due_date=$today),
                   COUNT(*) FILTER (WHERE due_date=$today AND done=1),
                   COUNT(*) FILTER (WHERE due_date<$today AND done=0),
                   COUNT(*) FILTER (WHERE due_date=$tomorrow AND done=0)
            FROM todos WHERE deleted=0 AND due_date>'' AND due_date<=$tomorrow;

            SELECT id, substr(title,1,96), due_date FROM todos
            WHERE deleted=0 AND done=0 AND due_date>'' AND due_date<=$today
            ORDER BY CASE WHEN $focus<>'' THEN instr(lower(title),lower($focus))>0 ELSE 0 END DESC,
                     due_date=$today DESC, due_date, sort_order, updated_at DESC LIMIT 6;
            """;
        using var reader = cmd.ExecuteReader();
        reader.Read();
        var tasks = new List<AgendaItem>(6);
        var agenda = new Agenda(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2), tasks, reader.GetInt32(3));
        reader.NextResult();
        while (reader.Read())
            tasks.Add(new AgendaItem(reader.GetString(0), reader.GetString(1), reader.GetString(2)));
        return agenda;
    }
}
